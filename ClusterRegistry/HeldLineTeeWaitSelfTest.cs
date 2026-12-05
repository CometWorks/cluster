using System.Diagnostics;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2199 (0.3.50 case 6/eu): the source's control endpoint went silent after the client was adopted on the target,
    /// the Gateway logged tee-waits-for-source, and the client heard no paused line: the line's recipients were the
    /// sessions whose registry route names the partition, and this client's join-time route named another one. Here
    /// the real notice path runs with the route elsewhere; the paused line must reach the client during the wait.
    /// </summary>
    private static void TestHeldLineTeeWait()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("held-line-tee-wait: " + what);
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
        DirectGateway gateway = GatewayOf(scripted);
        var sent = new List<(ulong Client, string Text, int TeeCalls)>();
        gateway.TestNoticeSink = (_, client, text) =>
        {
            lock (sent)
                sent.Add((client, text, scripted.Count("source tee-status")));
        };
        gateway.HeldPartitionChanged = gateway.HeldPartitionNotice;
        gateway.RouteElsewhereForTest(ScriptedHandover.Client, ScriptedHandover.Partition + 1);
        Exception? failure = scripted.Handover();
        RegionNoticeOptions notice = RegionPolicy.Default.Notice;
        Console.WriteLine(
            $"held-line-tee-wait: failure={failure?.Message ?? "none"} owner={scripted.Owner} "
                + $"sent=[{string.Join(", ", sent.Select(x => $"{x.Client}/{(x.Text == notice.PausedText ? "paused" : x.Text == notice.ResumedText ? "resumed" : x.Text)}/tee{x.TeeCalls}"))}]"
        );
        Check(failure == null, "the handover failed: " + failure?.Message);
        Check(
            sent.Any(x => x.Client == ScriptedHandover.Client && x.Text == notice.PausedText),
            "the client held on the target during the tee wait got no paused line"
        );
        Check(
            sent.Any(x => x.Client == ScriptedHandover.Client && x.Text == notice.ResumedText),
            "the client got no resumed line when the source answered"
        );
    }
}
