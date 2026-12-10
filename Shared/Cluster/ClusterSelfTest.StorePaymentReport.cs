using System;
using System.Text.Json;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// SE-2647: the World Authority runs a command that arrived while it was starting from its queue, on the game
    /// thread. A node's store payment report taken there queued its work on the game thread and waited for it, so the
    /// World Authority hung on the first report after a deploy. The report must be answered on the game thread too.
    /// </summary>
    private static void StorePaymentReportOnGameThread()
    {
        string answer = null;
        Exception failure = null;
        using var done = new System.Threading.ManualResetEventSlim();
        Sandbox.MySandboxGame.Static.Invoke(
            () =>
            {
                try
                {
                    answer = StorePaymentOrphans.HandleReport(
                        "self-test-se2647",
                        JsonSerializer.Serialize(
                            new StorePaymentOrphans.Report(1, Array.Empty<Guid>(), default)
                        )
                    );
                }
                catch (Exception error)
                {
                    failure = error;
                }
                finally
                {
                    done.Set();
                }
            },
            "self-test store-payment-report"
        );
        Assert(
            done.Wait(TimeSpan.FromSeconds(30)),
            "store-payment-report: a report taken on the game thread did not answer within 30 s (the game thread waits on itself)"
        );
        if (failure != null)
            throw failure;
        Assert(answer == "ok", "store-payment-report: the report answers ok, not " + answer);
    }
}
