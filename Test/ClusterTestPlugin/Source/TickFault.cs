using System;
using System.Diagnostics;
using System.Linq;
using ClusterPlugin;
using HarmonyLib;

namespace ClusterTestPlugin;

/// <summary>SE-3379: one unit fails in the flips of the ghost grid tick (<c>GhostGrids.TickFlips</c>), or each time its
/// state is taken for a save.</summary>
internal static class TickFault
{
    private static bool s_patched;
    private static long s_unit;
    private static bool s_save;
    private static int s_thrown;

    internal static int Set(long unit, bool save)
    {
        if (!s_patched)
        {
            Harmony harmony = new("ClusterTestPlugin.TickFault");
            harmony.Patch(
                AccessTools.Method(typeof(UnitService), nameof(UnitService.FlipOf)),
                prefix: new HarmonyMethod(typeof(TickFault), nameof(InFlips))
            );
            harmony.Patch(
                AccessTools.Method(typeof(GhostGrids), nameof(GhostGrids.CaptureLoose)),
                prefix: new HarmonyMethod(typeof(TickFault), nameof(InSave))
            );
        }
        s_patched = true;
        s_save = save;
        s_unit = unit;
        int thrown = s_thrown;
        s_thrown = 0;
        return thrown;
    }

    private static void InFlips(long unit)
    {
        if (
            !s_save
            && unit == s_unit
            && new StackTrace()
                .GetFrames()
                .Any(frame => frame.GetMethod()?.Name.Contains("TickFlips") == true)
        )
            Throw(unit);
    }

    private static void InSave(long unit)
    {
        if (s_save && unit == s_unit)
            Throw(unit);
    }

    private static void Throw(long unit)
    {
        s_thrown++;
        throw new InvalidOperationException("test: unit " + unit + " fails");
    }
}
