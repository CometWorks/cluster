using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-2728 routes: loose ore near a voxel reset (P2-VOX-RESET-LOOSE). SE-3072: floating objects and bags around a
/// change of the node (keep_objects_scenario.py).</summary>
internal static class LooseRoutes
{
    public static void Register()
    {
        // POST /test-spawn-floating?x=&y=&z= - ten kilograms of loose iron ore at the point, as a hand drill drops it
        TestRoutes.Add(
            "POST",
            "/test-spawn-floating",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var ore = MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_Ore>(
                            "Iron"
                        );
                        MyFloatingObjects.Spawn(
                            new MyPhysicalInventoryItem((MyFixedPoint)10, ore),
                            at,
                            Vector3D.Forward,
                            Vector3D.Up
                        );
                        return new { spawned = true };
                    })
                );
            }
        );
        // SE-3072: GET /loose-state -> every floating object and bag this node has, with its amount, place and speed.
        TestRoutes.Add(
            "GET",
            "/loose-state",
            context => TestRoutes.Json(context, 200, TestRoutes.OnGameThread(State))
        );
        // POST /loose-limit?max= - the world's floating object limit; the game deletes what is above it.
        TestRoutes.Add(
            "POST",
            "/loose-limit",
            context =>
            {
                short max = short.Parse(TestRoutes.Query(context, "max", "16"));
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        new { max = MySession.Static.Settings.MaxFloatingObjects = max }
                    )
                );
            }
        );
        // POST /loose-spawn?x=&y=&z=&count=[&spacing=3][&vy=][&loot=true] -> {ids}: ore, or a destroyed
        // container's loot bags, in rows of ten, at rest or moving up at vy.
        TestRoutes.Add(
            "POST",
            "/loose-spawn",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                int count = int.Parse(TestRoutes.Query(context, "count", "1"));
                double spacing = double.Parse(TestRoutes.Query(context, "spacing", "3"));
                bool loot = TestRoutes.Query(context, "loot", "false") == "true";
                float speed = float.Parse(TestRoutes.Query(context, "vy", "0"));
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => SpawnMany(at, count, spacing, speed, loot))
                );
            }
        );
        // POST /loose-change?id=&op=close|move|amount[&value=]: what a pickup, a push (value meters along x) or a merge
        // (value more of it) does to one.
        TestRoutes.Add(
            "POST",
            "/loose-change",
            context =>
            {
                long id = TestRoutes.Long(context, "id");
                string op = TestRoutes.Query(context, "op");
                double value = double.Parse(TestRoutes.Query(context, "value", "0"));
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Change(id, op, value)));
            }
        );
        // POST /loose-zone-radius?block=&radius=: the owner changes the size of the block's safe zone.
        TestRoutes.Add(
            "POST",
            "/loose-zone-radius",
            context =>
            {
                long block = TestRoutes.Long(context, "block");
                float radius = (float)TestRoutes.Double(context, "radius");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var zone = (MySafeZone)
                            MyEntities
                                .GetEntities()
                                .First(x => x is MySafeZone z && z.SafeZoneBlockId == block);
                        var settings = (MyObjectBuilder_SafeZone)zone.GetObjectBuilder();
                        settings.Radius = radius;
                        MySessionComponentSafeZones.UpdateSafeZone(settings, sync: true);
                        return new { radius = zone.Radius };
                    })
                );
            }
        );
        // GET /test-floating?x=&y=&z=&radius= - the floating objects within radius meters of the point
        TestRoutes.Add(
            "GET",
            "/test-floating",
            context =>
            {
                BoundingSphereD sphere = new(
                    new Vector3D(
                        TestRoutes.Double(context, "x"),
                        TestRoutes.Double(context, "y"),
                        TestRoutes.Double(context, "z")
                    ),
                    TestRoutes.Double(context, "radius")
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        List<MyEntity> found = MyEntities.GetTopMostEntitiesInSphere(ref sphere);
                        long[] ids = found
                            .Where(x => x is MyFloatingObject && !x.MarkedForClose && !x.Closed)
                            .Select(x => x.EntityId)
                            .ToArray();
                        found.Clear();
                        return new { floating = ids };
                    })
                );
            }
        );
    }

    private static bool IsLoose(MyEntity entity) =>
        entity is MyFloatingObject or MyInventoryBagEntity or MyCargoContainerInventoryBagEntity;

    private static object State() =>
        new
        {
            objects = MyEntities
                .GetEntities()
                .Where(x => IsLoose(x) && !x.MarkedForClose)
                .Select(x => new
                {
                    id = x.EntityId,
                    kind = x.GetType().Name,
                    amount = x is MyFloatingObject item
                        ? (double)item.Item.Amount
                        : x.GetInventory()?.GetItems().Sum(each => (double)each.Amount) ?? 0,
                    at = new[]
                    {
                        x.PositionComp.GetPosition().X,
                        x.PositionComp.GetPosition().Y,
                        x.PositionComp.GetPosition().Z,
                    },
                    speed = x.Physics?.LinearVelocity.Length() ?? 0,
                })
                .ToArray(),
        };

    private static object SpawnMany(Vector3D at, int count, double spacing, float speed, bool loot)
    {
        // The world's limit would remove the oldest ones.
        MySession.Static.Settings.MaxFloatingObjects = 1000;
        List<long> ids = new();
        for (int i = 0; i < count; i++)
        {
            Vector3D place = at + new Vector3D(i % 10, 0, i / 10) * spacing;
            MyEntity made = loot ? LootBag(place) : Ore(place);
            if (made == null)
                continue;
            if (made.Physics != null)
            {
                made.Physics.LinearVelocity = new Vector3(0, speed, 0);
                made.Physics.AngularVelocity = Vector3.Zero;
            }
            ids.Add(made.EntityId);
        }
        return new { ids };
    }

    private static MyEntity Ore(Vector3D at) =>
        MyEntities.CreateFromObjectBuilderAndAdd(
            new MyObjectBuilder_FloatingObject
            {
                PositionAndOrientation = new MyPositionAndOrientation(
                    MatrixD.CreateTranslation(at)
                ),
                PersistentFlags =
                    MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.Enabled,
                Item = new MyObjectBuilder_InventoryItem
                {
                    Amount = 10,
                    PhysicalContent =
                        MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Ore>("Iron"),
                },
            },
            fadeIn: false
        );

    private static MyEntity LootBag(Vector3D at)
    {
        MyEntity bag = MyEntities.CreateFromComponentContainerDefinitionAndAdd(
            MyDefinitionManager.Static.GetLootBagDefinition(MyCubeSize.Large).ContainerDefinition,
            fadeIn: false
        );
        bag.PositionComp.SetPosition(at);
        bag.GetInventory()
            .AddItems(
                (MyFixedPoint)1,
                MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Ingot>("Iron")
            );
        return bag;
    }

    private static object Change(long id, string op, double value)
    {
        if (!MyEntities.TryGetEntityById(id, out MyEntity entity) || entity.MarkedForClose)
            throw new KeyNotFoundException("No loose entity " + id + " on this node");
        switch (op)
        {
            case "close":
                entity.Close();
                break;
            case "move":
                entity.PositionComp.SetPosition(
                    entity.PositionComp.GetPosition() + new Vector3D(value, 0, 0)
                );
                break;
            case "amount":
                var item = (MyFloatingObject)entity;
                item.Amount.Value = item.Item.Amount + (MyFixedPoint)value;
                break;
            default:
                throw new System.ArgumentException("Unknown op " + op);
        }
        return new { id };
    }
}
