using System;
using System.Collections.Generic;
using System.Linq;

namespace ClusterPlugin;

/// <summary>
/// When the World Authority drops a node's online report (WA-1, SE-2310). A node that stops reporting is dead after
/// <see cref="BaseMilliseconds"/>. A node on a region host also says how long its host's region link may be lost
/// (the Registry's link-loss window, the same hold the Gateway keeps its relay's sessions for); its players stay in
/// the cluster list that long, so the F3 list and the Steam rows keep them through the same cut. Pure, so the node
/// self-test section online-report-expiry and Test/OnlineReportExpiry run the same checks.
/// </summary>
internal static class OnlineReportExpiry
{
    /// <summary>Dead-node expiry, mirroring the PCU ledger: live nodes refresh every second.</summary>
    public const double BaseMilliseconds = 30000;

    /// <summary>How long after its last report a node's players stay listed.</summary>
    public static double MillisecondsFor(double holdSeconds) =>
        Math.Max(BaseMilliseconds, holdSeconds * 1000);

    /// <summary>The origins whose last report is older than their own expiry.</summary>
    public static string[] Expired(
        IEnumerable<(string Origin, double Received, double HoldSeconds)> reports,
        double now
    ) =>
        reports
            .Where(report => now - report.Received >= MillisecondsFor(report.HoldSeconds))
            .Select(report => report.Origin)
            .ToArray();
}

internal static class OnlineReportExpiryChecks
{
    public static void Run(Action<bool, string> check)
    {
        check(
            OnlineReportExpiry.MillisecondsFor(0) == 30000,
            "a main-host node (no hold) expires after 30 s"
        );
        check(
            OnlineReportExpiry.MillisecondsFor(180) == 180000,
            "a region-host node with a 180 s hold expires after 180 s"
        );
        check(
            OnlineReportExpiry.MillisecondsFor(10) == 30000,
            "a hold shorter than 30 s never shortens the expiry"
        );
        var reports = new[] { ("main-1", 0.0, 0.0), ("region-1", 0.0, 180.0) };
        check(OnlineReportExpiry.Expired(reports, 29999).Length == 0, "both listed before 30 s");
        check(
            OnlineReportExpiry.Expired(reports, 30000).SequenceEqual(new[] { "main-1" }),
            "at 30 s only the main-host node expires; the region node is held"
        );
        check(
            OnlineReportExpiry.Expired(reports, 179999).SequenceEqual(new[] { "main-1" }),
            "the region node is still listed just before its hold ends"
        );
        check(
            OnlineReportExpiry
                .Expired(reports, 180000)
                .SequenceEqual(new[] { "main-1", "region-1" }),
            "the region node expires when its hold ends"
        );
        check(
            OnlineReportExpiry.Expired(new[] { ("region-1", 100000.0, 180.0) }, 200000).Length == 0,
            "a report during the hold starts it again"
        );
    }
}
