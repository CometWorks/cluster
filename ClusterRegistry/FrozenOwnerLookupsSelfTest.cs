using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using PluginSdk.Clustering;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-3448 (2027-01-01): in a Gateway swap's freeze each owner lookup for the World Authority blocked a pool thread
    /// while it waited. Nodes that had just restarted sent hundreds of them, no heartbeat was answered, every node was
    /// declared dead and the freeze never ended. Here 400 lookups wait and a node's request has to be answered at once.
    /// </summary>
    private static void TestFrozenOwnerLookups()
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic;
        const int lookups = 400;
        string root = Path.Combine(Path.GetTempPath(), "frozen-lookups-" + Guid.NewGuid());
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        var endpoint = new IPEndPoint(IPAddress.Loopback, 28419);
        try
        {
            using var gateway = new DirectGateway(
                new GatewayOptions(
                    endpoint,
                    endpoint,
                    new IPEndPoint(IPAddress.Loopback, port),
                    false,
                    null,
                    null,
                    null,
                    root,
                    TimeSpan.FromSeconds(10),
                    Admission,
                    null,
                    []
                )
            );
            object? Call(string name, params object[] arguments) =>
                typeof(DirectGateway).GetMethod(name, members)!.Invoke(gateway, arguments);
            typeof(DirectGateway).GetField("_running", members)!.SetValue(gateway, true);
            Call("StartControl");
            Call("Freeze", 1L);

            using var http = new HttpClient(
                new SocketsHttpHandler { MaxConnectionsPerServer = lookups + 1 }
            )
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}"),
                Timeout = TimeSpan.FromSeconds(30),
            };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                CurrentToken
            );
            Task<string> Post(PluginTargetKind kind) =>
                http.PostAsync(
                        "/registry/plugins/v1",
                        new StringContent(
                            System.Text.Json.JsonSerializer.Serialize(
                                new PluginRequest
                                {
                                    Plugin = "example",
                                    Action = "owner",
                                    Target = new PluginTarget { Kind = kind },
                                }
                            ),
                            Encoding.UTF8,
                            "application/json"
                        )
                    )
                    .ContinueWith(answer =>
                        answer.Result.EnsureSuccessStatusCode().Content.ReadAsStringAsync()
                    )
                    .Unwrap();
            Task<string>[] held = Enumerable
                .Range(0, lookups)
                .Select(_ => Post(PluginTargetKind.WorldAuthority))
                .ToArray();
            Thread.Sleep(500); // The lookups are in.
            Assert(!held.Any(answer => answer.IsCompleted));
            var watch = Stopwatch.StartNew();
            Post(PluginTargetKind.Partition).GetAwaiter().GetResult();
            long answered = watch.ElapsedMilliseconds;
            Console.WriteLine(
                $"frozen-owner-lookups: answered in {answered} ms with {lookups} lookups waiting"
            );
            Assert(answered < 1000);

            // The thaw answers the waiting lookups, before their 3 s are over.
            watch.Restart();
            Call("Thaw", new Dictionary<string, string>());
            Assert(Task.WaitAll(held, TimeSpan.FromSeconds(10)));
            Assert(watch.ElapsedMilliseconds < 2000);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
