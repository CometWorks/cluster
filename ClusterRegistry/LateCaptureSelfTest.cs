using System.Collections.Concurrent;
using System.Net;
using System.Reflection;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2328: the Gateway gave up on a handover before its capture request reached the source (a slow or cut link, a
    /// Gateway restart), so the source does not know the transfer and the record is Begun. Reconciliation decides Abort.
    /// It sent the source no thaw, because the probe answered "unknown transfer", and the capture that arrived later
    /// froze the partition with no record left to thaw it. The source must get the thaw (which leaves a tombstone on the
    /// node that refuses the late capture) before the record is aborted. Scripted nodes.
    /// </summary>
    private static void TestLateCaptureThaw()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("late-capture-thaw: " + what);
        }
        string directory = Path.Combine(Path.GetTempPath(), "late-capture-" + Guid.NewGuid());
        int sourcePort = FreeTcpPort(),
            targetPort = FreeTcpPort();
        var sourceCalls = new ConcurrentQueue<string>();

        HttpListener Unknown(int port, ConcurrentQueue<string>? calls)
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
                    string action = path[(path.LastIndexOf('/') + 1)..];
                    if (action != "status")
                        calls?.Enqueue(action + ":" + context.Request.QueryString["transferId"]);
                    // The node never saw the transfer: every call about it is answered 404, as ClusterControlServer does.
                    context.Response.StatusCode = 404;
                    context.Response.Close();
                }
            })
            {
                IsBackground = true,
                Name = "Late-Capture-Fake-" + port,
            }.Start();
            return listener;
        }

        using HttpListener source0 = Unknown(sourcePort, sourceCalls);
        using HttpListener target0 = Unknown(targetPort, null);
        var options = new GatewayOptions(
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeUdpPort()),
            null,
            false,
            null,
            null,
            null,
            directory,
            TimeSpan.FromSeconds(30),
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
            long generation = registry.ClaimPartition(7, source.Node, source.Epoch, 0).Generation;
            registry.Begin(
                "h-late-capture",
                7,
                source.Node,
                source.Epoch,
                generation,
                target.Node,
                target.Epoch
            );
            (
                (Task)
                    typeof(DirectGateway)
                        .GetMethod(
                            "ReconcileHandovers",
                            BindingFlags.NonPublic | BindingFlags.Instance
                        )!
                        .Invoke(gateway, null)!
            )
                .GetAwaiter()
                .GetResult();
            string[] calls = [.. sourceCalls];
            HandoverState state = registry.Get("h-late-capture")!.State;
            Console.WriteLine(
                $"late-capture-thaw: source calls [{string.Join(", ", calls)}] h-late-capture={state}"
            );
            Check(state == HandoverState.Aborted, $"the handover was not aborted ({state})");
            Check(
                calls.Contains("thaw:h-late-capture"),
                "the source that did not know the transfer got no thaw, so a capture still in flight freezes it for good"
            );
            Check(
                registry.GetPartitionOwner(7).Node == source.Node,
                "the partition stays with its source"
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
