using System;
using System.Linq;
using Havok;
using Sandbox;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-3064 rig (Test/flip_scenario.py, the *-bodies cases), for a station spawned with <c>bodies=1</c>.
/// <c>GET /block-bodies?grid=</c>: the physics bodies of the grid's blocks and subparts, each with its rigid body, whether
/// that is in the Havok world and in the grid's collision group, and how far it is from where the block has it.
/// <c>POST /block-bodies-dock?grid=</c>: a second ship with a connector in front of the grid's connector.
/// <c>POST /block-bodies-connect?grid=</c>: locks the grid's connector when something is in reach.
/// <c>POST /block-bodies-callback?grid=&amp;arm=closed|nobody</c>: raises the connector's collision id event, then closes
/// the connector's grid or takes the rigid body of its detector away, before the queued update runs.
/// </summary>
internal static class BlockBodyTestRoutes
{
    public static void Register()
    {
        Route("GET", "/block-bodies", Bodies);
        Route("POST", "/block-bodies-dock", Dock);
        Route("POST", "/block-bodies-connect", Connect);
        TestRoutes.Add(
            "POST",
            "/block-bodies-callback",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                string arm = TestRoutes.Query(context, "arm", "closed");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Callback(Grid(grid), arm))
                );
            }
        );
    }

    private static void Route(string method, string path, Func<MyCubeGrid, object> body) =>
        TestRoutes.Add(
            method,
            path,
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => body(Grid(grid))));
            }
        );

    private static MyCubeGrid Grid(long id) =>
        MyEntities.GetEntityById(id) as MyCubeGrid
        ?? throw new InvalidOperationException("No grid " + id + " on this node");

    private static MyShipConnector Connector(MyCubeGrid grid) =>
        grid.GetFatBlocks<MyShipConnector>().First();

    private static object Bodies(MyCubeGrid grid)
    {
        var children = new System.Collections.Generic.HashSet<VRage.ModAPI.IMyEntity>();
        grid.Hierarchy.GetChildrenRecursive(children);
        int group = grid.Physics.HavokCollisionSystemID;
        var rows = children
            .OfType<MyEntity>()
            .Where(entity => entity is not MyCharacter) // a pilot has a character proxy
            .Select(entity => (Name: Name(entity), Body: entity.Physics as MyPhysicsBody))
            .Append(("connector detector", Connector(grid).m_connectorDummy))
            .Where(row => row.Item2 != null)
            .Select(row => Row(row.Item1, row.Item2, group))
            .OrderBy(row => row.name, StringComparer.Ordinal)
            .ToArray();
        return new
        {
            group,
            bodies = rows,
            status = ((Sandbox.ModAPI.Ingame.IMyShipConnector)Connector(grid)).Status.ToString(),
        };
    }

    private static string Name(MyEntity entity) =>
        entity is MyCubeBlock ? entity.GetType().Name : entity.Parent?.GetType().Name + " subpart";

    private sealed record BodyRow(
        string name,
        bool body,
        bool inWorld,
        bool gridGroup,
        double offset,
        bool enabled
    );

    private static BodyRow Row(string name, MyPhysicsBody body, int group)
    {
        HkRigidBody rigid = body.RigidBody;
        if (rigid == null)
            return new BodyRow(name, false, false, false, 0, body.Enabled);
        body.GetRigidBodyMatrix(out Matrix wanted);
        return new BodyRow(
            name,
            true,
            rigid.InWorld,
            HkGroupFilter.GetSystemGroupFromFilterInfo(rigid.GetCollisionFilterInfo()) == group,
            Math.Round(Vector3.Distance(wanted.Translation, rigid.Position), 2),
            body.Enabled
        );
    }

    private static object Dock(MyCubeGrid grid)
    {
        MatrixD port = Connector(grid).WorldMatrix;
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.CreatePhysics = true;
        builder.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            port.Translation + port.Forward * 2.6,
            port.Backward,
            port.Up
        );
        builder.DisplayName = "block-bodies-dock";
        var connector =
            MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_ShipConnector>(
                "Connector"
            );
        connector.Enabled = true;
        connector.ShareMode = MyOwnershipShareModeEnum.All;
        builder.CubeBlocks.Add(connector);
        var battery = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_BatteryBlock>(
            "LargeBlockBatteryBlock"
        );
        battery.Min = new SerializableVector3I(0, 0, 1);
        battery.CurrentStoredPower = 3f;
        battery.Enabled = true;
        builder.CubeBlocks.Add(battery);
        if (MyEntities.CreateFromObjectBuilderAndAdd(builder, false) is not MyCubeGrid ship)
            throw new InvalidOperationException("The docking ship was not created");
        return new { grid = ship.EntityId };
    }

    private static object Connect(MyCubeGrid grid)
    {
        Connector(grid).TryConnect();
        return Bodies(grid);
    }

    private static object Callback(MyCubeGrid grid, string arm)
    {
        MyShipConnector connector = Connector(grid);
        connector.CubeGrid_OnHavokSystemIDChanged(grid.Physics.HavokCollisionSystemID);
        if (arm == "closed")
            grid.Close();
        else
        {
            HkRigidBody taken = connector.Physics.RigidBody;
            connector.Physics.m_rigidBody = null;
            // Back after the queued update of this frame, so the block's next updates find what they had.
            MySandboxGame.Static.Invoke(
                () => connector.Physics.m_rigidBody = taken,
                "BlockBodyTestRoutes"
            );
        }
        return new { arm, connector = connector.EntityId };
    }
}
