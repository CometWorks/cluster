using System;
using ClusterPlugin;
using HarmonyLib;

namespace ClusterTestPlugin;

/// <summary>SE-3243: holds back that this node simulates a unit after a flip. The heartbeat repeats the unit's entry from
/// before the start, so the Registry commits the flip late, as it does when the heartbeat is slow.</summary>
internal static class StartedReportHold
{
    private static readonly object Lock = new();
    private static bool s_patched;
    private static long s_unit;
    private static long s_ms;
    private static long s_sinceMs;
    private static object s_before;

    internal static void Set(long unit, long ms)
    {
        lock (Lock)
        {
            if (!s_patched)
                new Harmony("ClusterTestPlugin.StartedReportHold").Patch(
                    AccessTools.Method(typeof(UnitService), "Reports"),
                    postfix: new HarmonyMethod(typeof(StartedReportHold), nameof(Hold))
                );
            s_patched = true;
            (s_unit, s_ms, s_sinceMs, s_before) = (unit, ms, 0, null);
        }
    }

    private static void Hold(object[] __result)
    {
        if (__result == null)
            return;
        lock (Lock)
        {
            if (s_unit == 0)
                return;
            int at = Array.FindIndex(__result, x => (long)Of(x, "Unit") == s_unit);
            if (at < 0)
                return;
            if ((string)Of(__result[at], "Role") != UnitNodeState.Sim)
            {
                s_before = __result[at];
                return;
            }
            if (s_before == null)
                return;
            long now = Environment.TickCount64;
            if (s_sinceMs == 0)
            {
                s_sinceMs = now;
                Plugin.Log(
                    $"started-report-hold: unit {s_unit} is simulated here, not reported for {s_ms} ms"
                );
            }
            if (now - s_sinceMs < s_ms)
            {
                __result[at] = s_before;
                return;
            }
            Plugin.Log($"started-report-hold: unit {s_unit} is reported now");
            s_unit = 0;
        }
    }

    private static object Of(object report, string name) =>
        report.GetType().GetProperty(name).GetValue(report);
}
