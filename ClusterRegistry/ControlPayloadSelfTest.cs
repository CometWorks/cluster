using System.Net;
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
                Assert(ControlBody.Read(context, "state") == view);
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
        Console.WriteLine(
            "control-payload: 64 MiB client view, large escaped metadata, legacy query passed"
        );
    }
}
