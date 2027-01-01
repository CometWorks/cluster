using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using PluginSdk.Clustering;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-3449: in a swap's freeze each player moderation read and player access update held a pool thread for up to
    /// 120 s, the updates behind one lock. Here 200 reads and 20 updates come in during a freeze: all of them and a
    /// node's request have to be answered at once.
    /// </summary>
    private static void TestFrozenRoleRequests()
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic;
        const int reads = 200;
        const int updates = 20;
        string root = Path.Combine(Path.GetTempPath(), "frozen-roles-" + Guid.NewGuid());
        int port = FreeTcpPort();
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
                    "manage",
                    []
                )
            );
            object? Call(string name, params object[] arguments) =>
                typeof(DirectGateway).GetMethod(name, members)!.Invoke(gateway, arguments);
            var registry = (GatewayRegistry)
                typeof(DirectGateway).GetField("_registry", members)!.GetValue(gateway)!;
            typeof(DirectGateway).GetField("_running", members)!.SetValue(gateway, true);
            Call("StartControl");
            Call("Freeze", 1L);

            using var http = new HttpClient(
                new SocketsHttpHandler { MaxConnectionsPerServer = reads + updates + 1 }
            )
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}"),
                Timeout = TimeSpan.FromSeconds(30),
            };
            async Task<(int Status, string Body)> Send(
                HttpMethod method,
                string path,
                string token,
                object? body = null
            )
            {
                using var request = new HttpRequestMessage(method, path);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (body != null)
                    request.Content = new StringContent(
                        JsonSerializer.Serialize(body),
                        Encoding.UTF8,
                        "application/json"
                    );
                using var response = await http.SendAsync(request);
                return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
            }

            var now = DateTimeOffset.UtcNow;
            var policy = new Admin.PlayerAccessPolicy(
                1,
                "cluster:" + registry.AdminStatus(0).ClusterId,
                1,
                now,
                now.AddMinutes(2),
                true,
                false,
                []
            );
            var watch = Stopwatch.StartNew();
            var moderation = Enumerable
                .Range(0, reads)
                .Select(_ => Send(HttpMethod.Get, "/admin/v1/players/moderation", "manage"))
                .ToArray();
            var access = Enumerable
                .Range(0, updates)
                .Select(_ => Send(HttpMethod.Put, "/admin/v1/players/access", "manage", policy))
                .ToArray();
            Thread.Sleep(500); // They are in.
            var node = Stopwatch.StartNew();
            var lookup = Send(
                HttpMethod.Post,
                "/registry/plugins/v1",
                CurrentToken,
                new PluginRequest
                {
                    Plugin = "example",
                    Action = "owner",
                    Target = new PluginTarget { Kind = PluginTargetKind.Partition },
                }
            );
            Assert(lookup.GetAwaiter().GetResult().Status == 200);
            Console.WriteLine(
                $"frozen-role-requests: a node's request answered in {node.ElapsedMilliseconds} ms with "
                    + $"{moderation.Concat(access).Count(answer => !answer.IsCompleted)} role requests waiting"
            );
            Assert(node.ElapsedMilliseconds < 1000);
            Assert(Task.WaitAll([.. moderation, .. access], TimeSpan.FromSeconds(10)));
            Console.WriteLine(
                $"frozen-role-requests: {reads + updates} role requests answered in {watch.ElapsedMilliseconds} ms"
            );
            Assert(
                moderation.All(answer =>
                    answer.Result.Status == 200 && answer.Result.Body.Contains("frozen")
                )
            );
            // The admission part of the policy applies in a freeze too; only the roles wait for the next update.
            Assert(
                access.All(answer =>
                    answer.Result.Status == 503
                    && answer.Result.Body.Contains("promotion_not_ready")
                )
            );
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
