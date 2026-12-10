namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2199 (0.3.48 on the two-machine bed, case 1/eu): the target fell silent, the client went back to the held
    /// source and was re-adopted there at 20 s, but its paused line came only from the balance pass at 42 s. The relay
    /// had not marked the source attach as acked when the source answered the adopt, so the line waited for the end of a
    /// switch that stays open until reconciliation settles the handover. The adopt's answer now decides.
    /// </summary>
    private static void TestHeldLineLaggingAttach()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("held-line-lagging-attach: " + what);
        }
        DirectGateway.SwitchTimeoutOverride = TimeSpan.FromSeconds(1);
        try
        {
            ScriptedHandover? a = null;
            using (
                a = new ScriptedHandover(
                    (call, _) =>
                    {
                        if (call == "source adopt")
                            a!.Gateway.LagAttachForTest(ScriptedHandover.Client);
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
                var notices = a.HeldNotices();
                Exception? failure = a.Handover();
                Console.WriteLine(
                    $"held-line-lagging-attach: failure={failure?.GetType().Name ?? "none"} notices=[{string.Join(", ", notices)}] "
                        + $"readopts={a.Count("source adopt")} reached=[{string.Join(", ", a.ReachedAtNotice)}]"
                );
                Check(failure != null, "the handover did not fail");
                Check(a.Count("source adopt") == 1, "the source did not re-adopt the client");
                Check(
                    notices.SequenceEqual([(ScriptedHandover.Partition, true)]),
                    "the hold was not reported: " + string.Join(", ", notices)
                );
                Check(
                    a.ReachedAtNotice.FirstOrDefault(),
                    "the paused line waited for the switch although the source had adopted the client"
                );
            }
        }
        finally
        {
            DirectGateway.SwitchTimeoutOverride = null;
        }
    }
}
