using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using SpaceEngineers.Game.Entities.Blocks;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3458: two connectors that are docked by their state while their grids are far apart. A start on a node that had the
/// unit before could lose what holds them together (<see cref="GhostGrids"/>.HoldKept). The saves kept the connection, and the
/// game docks such a pair again at the distance it finds: a rigid link kilometers long. The two also stay one unit. They
/// undock instead.
/// </summary>
[HarmonyPatch(typeof(MyShipConnector), nameof(MyShipConnector.UpdateConnectionStateConnecting))]
internal static class FarDocks
{
    /// <summary>Docked connectors touch. The margin is for grids that come into the world some frames apart while they
    /// fly.</summary>
    private const double MaxMeters = 50;

    /// <summary>For two grids that are in the world and lost their link: a new one holds them at the distance they have, so
    /// a pair that drifted further than this undocks.</summary>
    internal const double RelinkMeters = 5;

    internal static bool Apart(
        MyShipConnector block,
        MyShipConnector other,
        double meters = MaxMeters
    ) => Vector3D.DistanceSquared(Face(block), Face(other)) > meters * meters;

    internal static bool Apart(MyLandingGear gear, MyCubeGrid linked) =>
        linked.PositionComp.WorldAABB.DistanceSquared(gear.PositionComp.GetPosition())
        > MaxMeters * MaxMeters;

    private static Vector3D Face(MyShipConnector block) =>
        Vector3D.Transform(block.ConnectionPosition, block.CubeGrid.WorldMatrix);

    /// <summary>Game thread: neither is docked by its state any more.</summary>
    internal static void Undock(MyShipConnector block, MyShipConnector other)
    {
        block.m_connectionState.Value = MyShipConnector.State.DetachedMaster;
        if (other.m_connectionState.Value.OtherEntityId == block.EntityId)
            other.m_connectionState.Value = MyShipConnector.State.Detached;
        foreach (MyShipConnector half in new[] { block, other })
        {
            half.m_approaching.Value = false;
            half.m_connecting.Value = false;
        }
        GhostGrids.Log(
            "connectors "
                + block.EntityId
                + " of grid "
                + block.CubeGrid.EntityId
                + " and "
                + other.EntityId
                + " of grid "
                + other.CubeGrid.EntityId
                + " were docked "
                + Vector3D.Distance(Face(block), Face(other)).ToString("F0")
                + " m apart: undocked"
        );
    }

    [HarmonyPrefix]
    private static bool Prefix(MyShipConnector __instance)
    {
        if (
            !Sandbox.Game.Multiplayer.Sync.IsServer
            || !Sandbox.Game.Entities.MyEntities.TryGetEntityById(
                __instance.m_connectionState.Value.OtherEntityId,
                out MyShipConnector other,
                false
            )
            // A ghost shows where its grid was a moment ago, and the unit's start has the say about its locks.
            || GhostGrids.IsGhost(__instance)
            || GhostGrids.IsGhost(other)
            || !Apart(__instance, other)
        )
            return true;
        Undock(__instance, other);
        return false;
    }
}
