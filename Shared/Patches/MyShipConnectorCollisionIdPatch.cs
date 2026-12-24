using HarmonyLib;
using Sandbox;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using VRage.Utils;

namespace Shared.Patches;

/// <summary>
/// SE-3064: when its grid gets a new Havok collision id, a connector queues the update of its own bodies for the next
/// frame. Vanilla checks only that the grid has physics by then. A connector body without a rigid body threw a
/// NullReferenceException there, and an exception in that queue ends the game loop. It stopped a live node 10 ms after a
/// ship was taken back. GhostGrids.ToGhosts no longer makes such bodies. This guard keeps any other source of them,
/// a closed connector and a grid without a body from stopping the node.
/// The whole handler is replaced: the queued delegate is compiler generated and has UpdateHavokCollisionSystemID inlined.
/// </summary>
[HarmonyPatch(typeof(MyShipConnector), nameof(MyShipConnector.CubeGrid_OnHavokSystemIDChanged))]
public static class MyShipConnectorCollisionIdPatch
{
    [HarmonyPrefix]
    private static bool Prefix(MyShipConnector __instance)
    {
        MySandboxGame.Static.Invoke(
            () => Update(__instance),
            "MyShipConnector::CubeGrid_OnHavokSystemIDChanged"
        );
        return false;
    }

    internal static void Update(MyShipConnector connector)
    {
        if (
            connector.MarkedForClose
            || connector.Closed
            || connector.CubeGrid?.GetPhysicsBody() is not { } grid
            || grid.RigidBody == null
        )
            return;
        if (Lost(connector.m_connectorDummy) || Lost(connector.Physics))
        {
            MyLog.Default?.WriteLineAndConsole(
                "[ClusterPlugin] connector "
                    + connector.EntityId
                    + " of grid "
                    + connector.CubeGrid.EntityId
                    + " has a body without a rigid body, its collision id is not updated"
            );
            return;
        }
        connector.UpdateHavokCollisionSystemID(grid.HavokCollisionSystemID);
    }

    private static bool Lost(MyPhysicsBody body) => body != null && body.RigidBody == null;
}
