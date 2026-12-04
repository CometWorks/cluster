using System.Diagnostics;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2199 (mr-design's freeze case 3 on package s): the source froze on the switch line, before its tee was durable.
    /// The target imported and adopted the client; the Gateway's tee-status call to the frozen source timed out, the
    /// handover rolled back, the client was sent to the frozen source and its session ended. Now a source that does not
    /// answer is asked again for as long as the Registry holds it live: here its tee-status fails in transport for 4 s
    /// (past the 20 quick retries) and then answers, and the handover commits with the client on the target, never sent
    /// back to the source.
    /// </summary>
    private static void TestHandoverSilentSourceTee()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("handover-silent-source-tee: " + what);
        }
        Stopwatch? silentSince = null;
        using var scripted = new ScriptedHandover(
            (call, _) =>
            {
                if (call != "source tee-status")
                    return 200;
                silentSince ??= Stopwatch.StartNew();
                return silentSince.Elapsed < TimeSpan.FromSeconds(4) ? null : 200;
            }
        );
        Exception? failure = scripted.Handover();
        string[] frames = [.. scripted.SwitchFrames];
        int attach = Array.IndexOf(frames, "target attach");
        Console.WriteLine(
            $"handover-silent-source-tee: failure={failure?.Message ?? "none"} owner={scripted.Owner} "
                + $"disconnected={scripted.ClientDisconnected} teeCalls={scripted.Count("source tee-status")} "
                + $"frames=[{string.Join(", ", frames)}]"
        );
        Check(failure == null, "the handover failed: " + failure?.Message);
        Check(scripted.Owner == "target", "the partition is owned by " + scripted.Owner);
        Check(!scripted.ClientDisconnected, "the client's session was ended");
        Check(
            scripted.Count("source tee-status") > DirectGateway.TransportAttempts,
            "the silent source was not asked past the quick retries"
        );
        Check(
            attach >= 0 && Array.IndexOf(frames, "source attach", attach) < 0,
            "the client was sent back to the silent source: " + string.Join(", ", frames)
        );
    }
}

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2199 (mr-design's Gateway restart on package s): gateway-rs outlived the Gateway with its node links, and the
    /// node still had the client bound from the session the restart ended. The rejoin's Attach was acked as already done,
    /// no session started, and the client's world request waited out its 40 s. A session's first Attach on each link now
    /// follows a Detach on the same ordered channel: at the join and at the first handover to a node, never again on a
    /// link the session already uses.
    /// </summary>
    private static void TestFirstAttachDetachesStaleBinding()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("first-attach-detaches-stale-binding: " + what);
        }
        using var scripted = new ScriptedHandover((_, _) => 200);
        string[] joined = [.. scripted.SwitchFrames];
        Check(
            joined.Length >= 2 && joined[0] == "source detach" && joined[1] == "source attach",
            "the join's attach did not follow a detach: " + string.Join(", ", joined)
        );
        Exception? failure = scripted.Handover();
        string[] moved = [.. scripted.SwitchFrames.Skip(joined.Length)];
        Console.WriteLine(
            $"first-attach-detaches-stale-binding: failure={failure?.Message ?? "none"} joined=[{string.Join(", ", joined)}] "
                + $"moved=[{string.Join(", ", moved)}]"
        );
        Check(failure == null, "the handover failed: " + failure?.Message);
        int attach = Array.IndexOf(moved, "target attach");
        Check(
            attach > 0 && moved[attach - 1] == "target detach",
            "the first attach to the target did not follow a detach: " + string.Join(", ", moved)
        );
        Check(
            moved.Count(x => x == "target detach") == 1 && !scripted.ClientDisconnected,
            "the target was detached more than once, or the session ended: "
                + string.Join(", ", moved)
        );
    }
}
