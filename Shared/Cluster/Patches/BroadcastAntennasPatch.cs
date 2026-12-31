using System;
using System.Collections.Generic;
using HarmonyLib;
using Sandbox.Game.Entities;
using SpaceEngineers.Game.EntityComponents.Blocks;
using VRage.ObjectBuilders;

namespace ClusterPlugin;

/// <summary>
/// SE-3398: a broadcast controller looks up all antennas of its ship again with each block that is added, and subscribes to
/// all of them. A ship of 10,032 blocks with 12 controllers and 20 antennas took 120,000 lookups, over two thirds of the
/// time it takes to make it. Here each controller looks once, when the last block is there.
/// </summary>
internal static class BroadcastAntennas
{
    /// <summary>The controllers of the grid this thread is making, null while it makes none.</summary>
    [ThreadStatic]
    private static HashSet<MyChatBroadcastEntityComponent> t_waiting;

    /// <summary>How often a controller looked for its antennas, for the self-test.</summary>
    [ThreadStatic]
    internal static int Lookups;

    [HarmonyPatch(typeof(MyCubeGrid), nameof(MyCubeGrid.Init), typeof(MyObjectBuilder_EntityBase))]
    private static class GridInit
    {
        private static void Prefix(out HashSet<MyChatBroadcastEntityComponent> __state)
        {
            __state = t_waiting;
            t_waiting = new();
        }

        private static void Finalizer(HashSet<MyChatBroadcastEntityComponent> __state)
        {
            HashSet<MyChatBroadcastEntityComponent> waiting = t_waiting;
            t_waiting = __state;
            foreach (MyChatBroadcastEntityComponent controller in waiting)
                if (controller.Entity != null)
                    controller.GetCubeGridAntennas();
        }
    }

    [HarmonyPatch(typeof(MyChatBroadcastEntityComponent), "OnCubeGridBlockAddedOrRemoved")]
    private static class BlockAdded
    {
        private static bool Prefix(MyChatBroadcastEntityComponent __instance)
        {
            if (t_waiting == null)
                return true;
            t_waiting.Add(__instance);
            return false;
        }
    }

    [HarmonyPatch(typeof(MyChatBroadcastEntityComponent), "GetCubeGridAntennas")]
    private static class Lookup
    {
        private static void Prefix() => Lookups++;
    }
}
