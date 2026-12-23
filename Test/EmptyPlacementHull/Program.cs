using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Shared.Tools;

// SE-2906: what can be checked of EmptyPlacementHullPatch without Havok. Harmony applies the patch class to the
// game's MyCubeBlockCollector, which fails when the target is gone or a patch parameter no longer matches, and the
// instance overload that builds grid bodies stays as it is. The replacement of an empty hull needs Havok: that is
// the cluster scenario P2-PLACEMENT-HULL (Test/scenarios_placement_hull.py) and the shadow-storm case of
// Test/flip_scenario.py.

string dedicated64 = typeof(EmptyPlacementHullChecks)
    .Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
    .First(a => a.Key == "Dedicated64Dir")
    .Value;
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    string path = Path.Combine(dedicated64, new AssemblyName(e.Name).Name + ".dll");
    return File.Exists(path) ? Assembly.LoadFrom(path) : null;
};
return EmptyPlacementHullChecks.Run();

static class EmptyPlacementHullChecks
{
    private static int m_failed;

    private static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine($"{(ok ? "ok    " : "FAILED")} {name} {detail}");
        if (!ok)
            m_failed++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Run()
    {
        new Harmony("SE-2906.test")
            .CreateClassProcessor(typeof(Shared.Patches.EmptyPlacementHullPatch))
            .Patch();
        var overloads = AccessTools
            .GetDeclaredMethods(
                AccessTools.TypeByName("Sandbox.Game.Entities.Cube.MyCubeBlockCollector")
            )
            .Where(method => method.Name == "AddConvexShape")
            .ToList();
        Check("the game has two AddConvexShape overloads", overloads.Count == 2);
        foreach (MethodInfo overload in overloads)
        {
            Patches patches = Harmony.GetPatchInfo(overload);
            int count = (patches?.Prefixes.Count ?? 0) + (patches?.Postfixes.Count ?? 0);
            Check(
                overload.IsStatic
                    ? "the static overload (placement checks) has the prefix and the postfix"
                    : "the instance overload (grid bodies) is not patched",
                count == (overload.IsStatic ? 2 : 0),
                $"{count} patches"
            );
        }

        var gate = new LogGate(1000);
        Check("log gate: the first line passes", gate.Pass(5000, out int held) && held == 0);
        Check("log gate: a line within the interval is held back", !gate.Pass(5999, out _));
        Check("log gate: so is the next", !gate.Pass(5999, out _));
        Check(
            "log gate: the line after the interval passes and tells of the two held back",
            gate.Pass(6000, out held) && held == 2
        );
        Check(
            "log gate: the count starts over",
            !gate.Pass(6500, out _) && gate.Pass(7000, out held) && held == 1
        );

        Console.WriteLine(m_failed == 0 ? "PASS" : $"FAIL ({m_failed})");
        return m_failed == 0 ? 0 : 1;
    }
}
