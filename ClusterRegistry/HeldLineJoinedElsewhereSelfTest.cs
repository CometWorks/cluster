namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2199 (0.3.50 on the two-machine bed, cases 1/eu, 2/us and 6/eu): the paused line of a held source went out
    /// only with the notice pass after the frozen node came back (42 s instead of 20 s), and the line for the client the
    /// handover kept was never even considered: the Gateway picked the line's recipients by each session's registry
    /// route, which is the one the client joined with and named another partition. Here the real notice path runs
    /// (not the handover tests' seam), with the client's route on another partition, and the line must reach the client
    /// as the re-adopt ends.
    /// </summary>
    private static void TestHeldLineJoinedElsewhere()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("held-line-joined-elsewhere: " + what);
        }
        DirectGateway.SwitchTimeoutOverride = TimeSpan.FromSeconds(1);
        try
        {
            ScriptedHandover? a = null;
            using (
                a = new ScriptedHandover(
                    (call, _) =>
                    {
                        if (!call.StartsWith("target ", StringComparison.Ordinal))
                            return 200;
                        if (call != "target import")
                            return null;
                        a!.PresentImportGrant(ScriptedHandover.Partition);
                        return 200;
                    },
                    acknowledge: action => action != "target detach"
                )
            )
            {
                DirectGateway gateway = a.Gateway;
                var sent = new List<(string Node, ulong Client, string Text, bool Handing)>();
                bool handing = true;
                gateway.TestNoticeSink = (node, client, text) =>
                {
                    lock (sent)
                        sent.Add((node, client, text, Volatile.Read(ref handing)));
                };
                gateway.HeldPartitionChanged = gateway.HeldPartitionNotice;
                gateway.RouteElsewhereForTest(
                    ScriptedHandover.Client,
                    ScriptedHandover.Partition + 1
                );
                Exception? failure = a.Handover();
                Volatile.Write(ref handing, false);
                string paused = RegionPolicy.Default.Notice.PausedText;
                Console.WriteLine(
                    $"held-line-joined-elsewhere: failure={failure?.GetType().Name ?? "none"} readopts={a.Count("source adopt")} "
                        + $"sent=[{string.Join(", ", sent.Select(x => $"{x.Node}/{x.Client}/{(x.Text == paused ? "paused" : x.Text)}/{(x.Handing ? "during" : "after")}"))}]"
                );
                Check(failure != null, "the handover did not fail");
                Check(a.Count("source adopt") == 1, "the source did not re-adopt the client");
                Check(
                    sent.Any(x =>
                        x.Client == ScriptedHandover.Client && x.Text == paused && x.Handing
                    ),
                    "the paused line did not go to the re-adopted client while the handover held it"
                );
            }
        }
        finally
        {
            DirectGateway.SwitchTimeoutOverride = null;
        }
    }
}
