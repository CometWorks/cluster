using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2362 and SE-2327: reconciliation must not thaw a frozen source whose copy is no longer the partition's.
    ///
    /// h-late (SE-2362): an uncommitted handover; the source's lease expires while its process runs on (behind a cut
    /// region link) and another node recovers the partition at a later generation. The source still answers its control
    /// endpoint with its frozen capture. Reconciliation decided Recover and thawed it: two live copies until the source
    /// noticed its fence.
    ///
    /// h-committed (SE-2327): a committed handover whose target restarted before it took the commit. Recover thawed the
    /// source at the generation the Registry had moved past, and released the row for a recovery from the saves.
    ///
    /// In both the source's copy must be released (closed), never thawed. Scripted nodes; leases of 1 s.
    /// </summary>
    private static void TestStaleSourceRelease()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("stale-source-release: " + what);
        }
        string directory = Path.Combine(Path.GetTempPath(), "stale-source-" + Guid.NewGuid());
        int sourcePort = FreeTcpPort(),
            targetPort = FreeTcpPort(),
            deadPort = FreeTcpPort();
        var sourceCalls = new ConcurrentQueue<string>();
        const string Frozen =
            """{"captured":true,"imported":false,"stateVerified":false,"adopted":false,"clientless":true,"committedGeneration":0,"released":false,"thawed":false,"discarded":false}""";
        const string Imported =
            """{"captured":false,"imported":true,"stateVerified":false,"adopted":false,"clientless":true,"committedGeneration":0,"released":false,"thawed":false,"discarded":false}""";

        HttpListener Fake(int port, Func<string, string, string?> answer)
        {
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/cluster/");
            listener.Start();
            new Thread(() =>
            {
                while (listener.IsListening)
                {
                    HttpListenerContext context;
                    try
                    {
                        context = listener.GetContext();
                    }
                    catch (Exception)
                    {
                        return;
                    }
                    string path = context.Request.Url!.AbsolutePath;
                    string id = context.Request.QueryString["transferId"] ?? "";
                    string? body = answer(path[(path.LastIndexOf('/') + 1)..], id);
                    byte[] bytes = System.Text.Encoding.UTF8.GetBytes(body ?? "{}");
                    context.Response.StatusCode = body == null ? 404 : 200;
                    context.Response.ContentType = "application/json";
                    context.Response.OutputStream.Write(bytes);
                    context.Response.Close();
                }
            })
            {
                IsBackground = true,
                Name = "Stale-Source-Fake-" + port,
            }.Start();
            return listener;
        }

        using HttpListener source0 = Fake(
            sourcePort,
            (action, id) =>
            {
                if (action == "status")
                    return Frozen;
                sourceCalls.Enqueue(action + ":" + id);
                return "{}";
            }
        );
        using HttpListener target0 = Fake(
            targetPort,
            (action, id) => action == "status" ? Imported : "{}"
        );
        var options = new GatewayOptions(
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeUdpPort()),
            null,
            false,
            null,
            null,
            null,
            directory,
            TimeSpan.FromSeconds(1),
            Admission,
            null,
            []
        );
        using var gateway = new DirectGateway(options);
        try
        {
            GatewayRegistry registry = (GatewayRegistry)
                typeof(DirectGateway)
                    .GetField("_registry", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .GetValue(gateway)!;
            Func<Task> reconcile = () =>
                (Task)
                    typeof(DirectGateway)
                        .GetMethod(
                            "ReconcileHandovers",
                            BindingFlags.NonPublic | BindingFlags.Instance
                        )!
                        .Invoke(gateway, null)!;
            NodeRegistration source = registry.RegisterNode(
                Join("node-1", "127.0.0.1:27201", Guid.NewGuid()) with
                {
                    ControlEndpoint = $"127.0.0.1:{sourcePort}",
                }
            );
            NodeRegistration target = registry.RegisterNode(
                Join("node-2", "127.0.0.1:27202", Guid.NewGuid()) with
                {
                    ControlEndpoint = $"127.0.0.1:{targetPort}",
                }
            );
            NodeRegistration lostTarget = registry.RegisterNode(
                Join("node-3", "127.0.0.1:27203", Guid.NewGuid()) with
                {
                    ControlEndpoint = $"127.0.0.1:{deadPort}",
                }
            );
            // h-committed's source lives on (SE-2327); it shares the scripted control endpoint.
            NodeRegistration liveSource = registry.RegisterNode(
                Join("node-5", "127.0.0.1:27205", Guid.NewGuid()) with
                {
                    ControlEndpoint = $"127.0.0.1:{sourcePort}",
                }
            );
            NodeRegistration recoverer = registry.RegisterNode(
                Join("node-4", "127.0.0.1:27204", Guid.NewGuid())
            );

            long late = registry.ClaimPartition(5, source.Node, source.Epoch, 0).Generation;
            registry.Begin("h-late", 5, source.Node, source.Epoch, late, target.Node, target.Epoch);
            PartitionOwnership committed = registry.ClaimPartition(
                6,
                liveSource.Node,
                liveSource.Epoch,
                0
            );
            registry.Begin(
                "h-committed",
                6,
                liveSource.Node,
                liveSource.Epoch,
                committed.Generation,
                lostTarget.Node,
                lostTarget.Epoch
            );
            registry.Commit(registry.Activate("h-committed").Id);

            // The source stops heartbeating (a cut link, a crash); node-2, the recovering node-4 and the committed
            // handover's source node-5 stay. The sweep runs every 100 ms: a sweep gap of half a lease (SE-2298's stall
            // shield) would renew the lapsed lease instead.
            Stopwatch waited = Stopwatch.StartNew();
            while (
                waited.Elapsed < TimeSpan.FromSeconds(5)
                && registry.HasLiveNode(source.Node, source.Epoch)
            )
            {
                registry.Heartbeat(target.Node, target.Epoch, []);
                registry.Heartbeat(recoverer.Node, recoverer.Epoch, []);
                registry.Heartbeat(liveSource.Node, liveSource.Epoch, []);
                registry.ExpireLeases();
                Thread.Sleep(100);
            }
            registry.ExpireLeases();
            Check(!registry.HasLiveNode(source.Node, source.Epoch), "node-1's lease lapsed");
            // The committed handover's target crashed before it took the commit and came back as a new incarnation
            // (Commit gives its old one a 20 s finalization lease, so a lapse would take that long).
            registry.RegisterNode(
                Join("node-3", "127.0.0.1:27203", Guid.NewGuid()) with
                {
                    ControlEndpoint = $"127.0.0.1:{deadPort}",
                }
            );
            Check(
                !registry.HasLiveNode(lostTarget.Node, lostTarget.Epoch),
                "node-3's old incarnation is gone"
            );
            PartitionOwnership released = registry.GetPartitionOwner(5);
            Check(
                string.IsNullOrEmpty(released.Node) && released.Generation > late,
                $"partition 5 was released past the handover's generation: {released.Node} gen {released.Generation}"
            );
            PartitionOwnership recovered = registry.ClaimPartition(
                5,
                recoverer.Node,
                recoverer.Epoch,
                released.Generation
            );
            Check(recovered.Node == recoverer.Node, "node-4 recovered partition 5");

            for (int pass = 0; pass < 2; pass++)
            {
                registry.Heartbeat(target.Node, target.Epoch, []);
                registry.Heartbeat(recoverer.Node, recoverer.Epoch, []);
                registry.Heartbeat(liveSource.Node, liveSource.Epoch, []);
                reconcile().GetAwaiter().GetResult();
            }
            string[] calls = [.. sourceCalls];
            Console.WriteLine(
                $"stale-source-release: source calls [{string.Join(", ", calls)}] h-late={registry.Get("h-late")!.State} "
                    + $"h-committed={registry.Get("h-committed")!.State}"
            );
            Check(
                !calls.Contains("thaw:h-late"),
                "the source of an uncommitted handover was thawed after its lease expired and node-4 recovered the partition"
            );
            Check(
                !calls.Contains("thaw:h-committed"),
                "the source of a committed handover was thawed after its target was lost"
            );
            Check(
                calls.Contains("release:h-late"),
                "the stale source's copy of h-late was released"
            );
            Check(
                calls.Contains("release:h-committed"),
                "the stale source's copy of h-committed was released"
            );
            Check(
                registry.GetPartitionOwner(5).Node == recoverer.Node,
                "reconciliation left node-4's recovered row alone"
            );
        }
        finally
        {
            source0.Stop();
            target0.Stop();
            try
            {
                Directory.Delete(directory, true);
            }
            catch (IOException) { }
        }
    }
}
