using System.Net;
using System.Net.Sockets;
using System.Text;
using ClusterProtocol;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    private static void TestControlPayload()
    {
        string address = $"http://127.0.0.1:{FreeTcpPort()}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(address);
        listener.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        void RoundTrip(Task<HttpResponseMessage> pending, Action<HttpListenerContext> check)
        {
            var next = listener.GetContextAsync();
            if (
                Task.WhenAny(pending, next)
                    .WaitAsync(TimeSpan.FromSeconds(15))
                    .GetAwaiter()
                    .GetResult() == pending
            )
                throw new IOException(
                    "Listener rejected request before dispatch: "
                        + pending.GetAwaiter().GetResult().StatusCode
                );
            var context = next.GetAwaiter().GetResult();
            using (context.Response)
            {
                Assert(context.Request.RawUrl!.Length < 256);
                check(context);
            }
            using var reply = pending.GetAwaiter().GetResult();
            reply.EnsureSuccessStatusCode();
        }

        string view = new('v', 64 << 20);
        RoundTrip(
            http.PostAsync(address + "cluster/adopt-ready?client=23", new StringContent(view)),
            context =>
            {
                Assert(context.Request.QueryString["state"] == null);
                long before = GC.GetAllocatedBytesForCurrentThread();
                string? received = ControlBody.Read(context, "state");
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert(received == view);
                Console.WriteLine(
                    $"control-payload: {view.Length} bytes, receiver allocated {allocated} bytes"
                );
                Assert(allocated < 3L * view.Length);
            }
        );
        string value = new string('+', 128 * 1024) + "&= /%雪#";
        string encoded = Uri.EscapeDataString(value);
        foreach (string key in new[] { "homes", "partitions", "storage" })
        {
            RoundTrip(
                ControlBody.PostMetadataAsync(
                    http,
                    address
                        + "registry/saves?"
                        + key
                        + "="
                        + encoded
                        + "&node=us&location="
                        + encoded
                ),
                context =>
                {
                    Assert(context.Request.Url!.Query == "?node=us");
                    var fields = ControlBody.Metadata(context);
                    Assert(fields[key] == value && fields["location"] == value);
                }
            );
        }
        RoundTrip(
            http.PostAsync(address + "cluster/adopt?state=%2B%26%3D", null),
            context => Assert(ControlBody.Read(context, "state") == "+&=")
        );
        using var chunked = new HttpRequestMessage(HttpMethod.Post, address + "cluster/adopt")
        {
            Content = new StringContent(value),
        };
        chunked.Headers.TransferEncodingChunked = true;
        RoundTrip(
            http.SendAsync(chunked),
            context =>
            {
                Assert(context.Request.ContentLength64 == -1);
                Assert(ControlBody.Read(context, "state") == value);
            }
        );

        string zone = address + "cluster/zone-evacuate";
        static StringContent Form(string data) =>
            new(data, Encoding.UTF8, "application/x-www-form-urlencoded");
        RoundTrip(
            http.PostAsync(zone, Form("name=A%2BB&dryRun=1&exclude=1%2C2")),
            context =>
            {
                var options = ControlBody.ReadZoneOptions(context);
                Assert(
                    options.DryRun && options.Name == "A+B" && options.Exclude.SetEquals([1, 2])
                );
            }
        );
        RoundTrip(
            http.PostAsync(zone + "?dryRun=true&exclude=42", Form("name=Station")),
            context =>
            {
                var options = ControlBody.ReadZoneOptions(context);
                Assert(
                    options.DryRun && options.Name == "Station" && options.Exclude.SetEquals([42])
                );
            }
        );
        RoundTrip(
            http.PostAsync(zone + "?dryRun=0&gridId=23", null),
            context =>
            {
                var options = ControlBody.ReadZoneOptions(context);
                Assert(!options.DryRun && options.GridId == 23);
            }
        );
        static void ExpectInvalidZone(HttpListenerContext context)
        {
            try
            {
                ControlBody.ReadZoneOptions(context);
            }
            catch (ArgumentException error)
                when (error.Message.Contains("dryRun") || error.Message.Contains("name=value"))
            {
                return;
            }
            throw new InvalidOperationException("Accepted unsafe zone options");
        }
        foreach (
            string options in new[] { "dryRun=0&dryRun=1", "dryRun=invalid", "dryRun=", "dryRun" }
        )
            RoundTrip(http.PostAsync(zone, Form("name=Station&" + options)), ExpectInvalidZone);
        RoundTrip(
            http.PostAsync(zone + "?dryRun=1", Form("name=Station&dryRun=0")),
            ExpectInvalidZone
        );
        RoundTrip(http.PostAsync(zone + "?dryRun", Form("name=Station")), ExpectInvalidZone);
        foreach (string path in new[] { "adopt-ready", "adopt" })
        {
            using var slow = new TcpClient();
            int port = new Uri(address).Port;
            slow.Connect(IPAddress.Loopback, port);
            using var stream = slow.GetStream();
            stream.Write(
                Encoding.ASCII.GetBytes(
                    $"POST /cluster/{path}?client=23 HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nContent-Length: 6\r\n\r\na"
                )
            );
            byte[] rest = Encoding.UTF8.GetBytes("雪ab");
            stream.WriteByte(rest[0]);
            var context = listener
                .GetContextAsync()
                .WaitAsync(TimeSpan.FromSeconds(5))
                .GetAwaiter()
                .GetResult();
            var started = new TaskCompletionSource();
            var completed = new TaskCompletionSource<string?>();
            Assert(
                ControlBody.DispatchAdoption(
                    context,
                    () =>
                    {
                        using (context.Response)
                        {
                            started.SetResult();
                            completed.SetResult(ControlBody.Read(context, "state"));
                        }
                    },
                    error => completed.TrySetException(error)
                )
            );
            started.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            RoundTrip(
                http.GetAsync(address + "cluster/status"),
                probe =>
                {
                    Assert(probe.Request.Url!.AbsolutePath == "/cluster/status");
                    Assert(!completed.Task.IsCompleted);
                }
            );
            stream.Write(rest.AsSpan(1));
            Assert(
                completed.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult()
                    == "a雪ab"
            );
        }
        Console.WriteLine(
            "control-payload: large and chunked bodies, legacy queries, zone previews and paused adoption uploads passed"
        );
    }
}
