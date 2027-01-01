using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using ClusterPlugin;
using HarmonyLib;

namespace ClusterTestPlugin;

/// <summary>SE-3372: makes one part of taking the bodies aboard fail while their unit stops for another node
/// (<c>CharacterUnits.Pilots</c> and <c>AtStop</c>): the "place" of a body on foot, all of a "body" on foot, or a
/// "pilot".</summary>
internal static class StopFault
{
    private static string s_part = "";

    internal static int Thrown;

    internal static void Set(string part)
    {
        s_part = part;
        Thrown = 0;
        if (part == "")
            return;
        MethodBase method = part switch
        {
            "place" => AccessTools.Method(typeof(GridPlace), nameof(GridPlace.Of)),
            "body" => AccessTools.Method(typeof(CharacterUnits), "FloorOf"),
            "pilot" => AccessTools.Method(typeof(CharacterUnits), "RealClient"),
            _ => throw new ArgumentException("part: place, body or pilot"),
        };
        Harmony harmony = new("ClusterTestPlugin.StopFault");
        harmony.UnpatchAll(harmony.Id);
        harmony.Patch(method, prefix: new HarmonyMethod(typeof(StopFault), nameof(Throw)));
    }

    private static void Throw()
    {
        if (
            s_part == ""
            || !new StackTrace()
                .GetFrames()
                .Any(frame => frame.GetMethod()?.Name.Contains("StopUnitNow") == true)
        )
            return;
        Thrown++;
        throw new InvalidOperationException("test: the " + s_part + " fails");
    }
}
