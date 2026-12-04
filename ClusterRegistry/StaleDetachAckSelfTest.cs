using System.Collections.Concurrent;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2199 (mr-design's freeze case 2 on package q): a handover rolled back without the target's detach ack, the target
    /// came back and was sent the client's detach again, and seconds later the next handover attached the same client
    /// there. The client lost its character. The scripted target models the node's binding: a detach it receives unbinds
    /// the client, an attach while it is still bound resumes the old binding (the lost character), one after starts a new
    /// session. The ack of the stale detach comes before the new handover, between its attach and the AttachAck, after
    /// the AttachAck, or never (the frame was lost). Each time the client must start fresh on the target and keep that
    /// binding.
    /// </summary>
    private static void TestHandoverStaleDetachAck()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("handover-stale-detach-ack: " + what);
        }
        const ulong partition = ScriptedHandover.Partition;
        DirectGateway.SwitchTimeoutOverride = TimeSpan.FromSeconds(1);
        try
        {
            foreach (string mode in new[] { "before", "during", "after", "lost" })
            {
                bool cut = true,
                    holding = false,
                    bound = false,
                    resumed = false;
                var withheld = new ConcurrentQueue<string>();
                ScriptedHandover? h = null;
                bool Frame(string action)
                {
                    if (!action.StartsWith("target ", StringComparison.Ordinal))
                        return true;
                    if (action == "target detach")
                    {
                        // A frozen target gets nothing, and in "lost" the first stale detach goes missing too.
                        if (Volatile.Read(ref cut))
                            return false;
                        if (mode == "lost" && Volatile.Read(ref holding))
                        {
                            Volatile.Write(ref holding, false);
                            return false;
                        }
                        Volatile.Write(ref bound, false);
                        if (Volatile.Read(ref holding))
                        {
                            withheld.Enqueue(action);
                            return false;
                        }
                        return true;
                    }
                    // target attach
                    if (Volatile.Read(ref bound))
                        Volatile.Write(ref resumed, true);
                    Volatile.Write(ref bound, true);
                    if (!Volatile.Read(ref holding))
                        return true;
                    Volatile.Write(ref holding, false);
                    if (mode == "during")
                    {
                        while (withheld.TryDequeue(out string? stale))
                            h!.Acknowledge(stale);
                        return true;
                    }
                    h!.Acknowledge(action);
                    while (withheld.TryDequeue(out string? stale))
                        h!.Acknowledge(stale);
                    return false;
                }
                using (
                    h = new ScriptedHandover(
                        (call, _) =>
                        {
                            if (!Volatile.Read(ref cut))
                                return call == "target status" ? 404 : 200;
                            if (!call.StartsWith("target ", StringComparison.Ordinal))
                                return 200;
                            if (call != "target import")
                                return null;
                            h!.PresentImportGrant(partition);
                            return 200;
                        },
                        acknowledge: Frame
                    )
                )
                {
                    Check(
                        h.Handover() != null && !h.ClientDisconnected,
                        mode + ": the cut handover did not keep the client on the source"
                    );
                    Check(
                        Volatile.Read(ref bound),
                        mode + ": the cut target never got the client's attach"
                    );
                    int detaches = h.SwitchFrames.Count(x => x == "target detach");
                    Volatile.Write(ref holding, mode != "before");
                    Volatile.Write(ref cut, false);
                    h.Reconcile();
                    for (
                        int waited = 0;
                        waited < 50 && h.SwitchFrames.Count(x => x == "target detach") == detaches;
                        waited++
                    )
                        Thread.Sleep(100);
                    Check(
                        h.SwitchFrames.Count(x => x == "target detach") > detaches,
                        mode + ": the returning target was not sent the stale detach"
                    );
                    if (mode == "before")
                        for (int waited = 0; waited < 50 && h.StaleTargetBindings() != 0; waited++)
                            Thread.Sleep(100);
                    int before = h.SwitchFrames.Count;
                    Exception? again = h.Handover();
                    Thread.Sleep(500);
                    string[] moved = [.. h.SwitchFrames.Skip(before)];
                    string binding = h.Binding();
                    Console.WriteLine(
                        $"handover-stale-detach-ack: {mode}: failure={again?.GetType().Name ?? "none"} owner={h.Owner} "
                            + $"resumed={Volatile.Read(ref resumed)} binding=[{binding}] stale={h.StaleTargetBindings()} "
                            + $"frames=[{string.Join(", ", moved)}]"
                    );
                    Check(again == null, mode + ": the next handover failed: " + again?.Message);
                    Check(h.Owner == "target", mode + ": the partition is owned by " + h.Owner);
                    Check(!h.ClientDisconnected, mode + ": the client's session was ended");
                    Check(
                        !Volatile.Read(ref resumed),
                        mode
                            + ": the target resumed the stale binding (no character): "
                            + string.Join(", ", moved)
                    );
                    int attach = Array.LastIndexOf(moved, "target attach");
                    Check(
                        attach >= 0 && Array.IndexOf(moved, "target detach", attach) < 0,
                        mode
                            + ": the target was detached after the new attach: "
                            + string.Join(", ", moved)
                    );
                    Check(
                        mode == "before"
                            ? !moved.Contains("target detach")
                            : Array.IndexOf(moved, "target detach") is >= 0 and int d && d < attach,
                        mode
                            + ": the stale detach did not go out just ahead of the attach (and only then): "
                            + string.Join(", ", moved)
                    );
                    Check(
                        binding == "link=target attached=target attaching=none detaching=none",
                        mode + ": the client's binding is " + binding
                    );
                    Check(h.StaleTargetBindings() == 0, mode + ": the stale binding was left open");
                }
            }
        }
        finally
        {
            DirectGateway.SwitchTimeoutOverride = null;
        }
    }
}
