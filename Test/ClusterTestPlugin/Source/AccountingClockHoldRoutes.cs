using System;
using System.Threading;
using ClusterPlugin;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2231 bench route on the World Authority: hold its accounting clock samples. Each sample the Registry takes commits
/// every pending row, so while they are held a SIGKILL of the Gateway loses the saves registered since the last commit.
/// </summary>
internal static class AccountingClockHoldRoutes
{
    private static long m_until; // DateTime.UtcNow ticks; 0 = no hold

    public static void Register()
    {
        // POST /accounting-clock-hold?ms=N - no accounting clock sample for N ms from now (0 ends the hold).
        TestRoutes.Add(
            "POST",
            "/accounting-clock-hold",
            context =>
            {
                long ms = long.Parse(
                    TestRoutes.Query(context, "ms"),
                    System.Globalization.CultureInfo.InvariantCulture
                );
                if (ms is < 0 or > 600000)
                    throw new ArgumentOutOfRangeException("ms");
                Interlocked.Exchange(
                    ref m_until,
                    ms == 0 ? 0 : DateTime.UtcNow.AddMilliseconds(ms).Ticks
                );
                ClusterSeams.AccountingClockHeld =
                    ms == 0 ? null : () => DateTime.UtcNow.Ticks < Interlocked.Read(ref m_until);
                Plugin.Log($"accounting-clock-hold ms={ms} (SE-2231)");
                TestRoutes.Json(context, 200, new { until = Interlocked.Read(ref m_until) });
            }
        );
    }
}
