using System.Collections.Generic;
using System.Linq;
using ClusterPlugin;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-3407 (first_build_scenario.py --cases close): what a docked ship does in the first frames after its node
/// starts to simulate it, and what damages it.</summary>
internal static class DockWatchRoutes
{
    /// <summary>Frames after a start that are looked at one by one.</summary>
    private const int Frames = 300;

    private sealed class Ship
    {
        public bool Simulated;
        public MyCubeGrid Entity;
        public int Frame = Frames;
        public MatrixD First;
        public int Starts;
        public readonly List<int> Loose = new(),
            Open = new(),
            Apart = new();
        public double MaxShift,
            MaxSpeed;
        public readonly List<string> First10 = new();
    }

    private static readonly Dictionary<long, Ship> Ships = new();
    private static readonly Dictionary<string, int> Damage = new();
    private static long m_base,
        m_pushed;
    private static MyDamageSystem m_hooked;

    public static void Register()
    {
        // POST /dock-watch?base=&ships=a,b[&push=b]: starts over with these ships. A pushed one is pulled down onto the base and against the ship beside it, as gravity would.
        TestRoutes.Add(
            "POST",
            "/dock-watch",
            context =>
            {
                long root = TestRoutes.Long(context, "base");
                long.TryParse(context.Request.QueryString["push"], out long push);
                long[] ships = context
                    .Request.QueryString["ships"]
                    .Split(',')
                    .Select(long.Parse)
                    .ToArray();
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        m_base = root;
                        m_pushed = push;
                        Damage.Clear();
                        Ships.Clear();
                        foreach (long ship in ships)
                            Ships[ship] = new Ship
                            {
                                Entity = MyEntities.GetEntityById(ship) as MyCubeGrid,
                                Simulated = Simulated(ship) != null,
                            };
                        if (MyDamageSystem.Static != m_hooked)
                            (m_hooked = MyDamageSystem.Static).RegisterAfterDamageHandler(
                                0,
                                Damaged
                            );
                        return new { ships };
                    })
                );
            }
        );
        // GET /dock-watch: per ship the frames after a start in which it had no constraint, was not connected, or was in
        // another physical group than the base; its largest shift against the base and speed; blocks, bones and damage.
        TestRoutes.Add(
            "GET",
            "/dock-watch",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        new
                        {
                            damage = Damage,
                            ships = Ships.ToDictionary(
                                ship => ship.Key.ToString(),
                                ship =>
                                {
                                    var grid = MyEntities.GetEntityById(ship.Key) as MyCubeGrid;
                                    return new
                                    {
                                        ship.Value.Starts,
                                        ship.Value.Frame,
                                        ship.Value.Loose,
                                        ship.Value.Open,
                                        ship.Value.Apart,
                                        ship.Value.MaxShift,
                                        ship.Value.MaxSpeed,
                                        ship.Value.First10,
                                        blocks = grid?.BlocksCount ?? 0,
                                        bones = grid?.Skeleton.Bones.Count ?? 0,
                                        integrity = grid?.CubeBlocks.Sum(block =>
                                            (double)block.Integrity
                                        ) ?? 0,
                                    };
                                }
                            ),
                        }
                    )
                )
        );
    }

    private static MyCubeGrid Simulated(long id) =>
        MyEntities.GetEntityById(id) is MyCubeGrid { Closed: false } grid
        && !GhostGrids.IsGhost(grid)
            ? grid
            : null;

    private static void Damaged(object target, MyDamageInformation info)
    {
        if (target is not MySlimBlock block || !Ships.ContainsKey(block.CubeGrid.EntityId))
            return;
        string what = block.CubeGrid.EntityId + " " + info.Type + " by " + info.AttackerId;
        Damage[what] = Damage.GetValueOrDefault(what) + 1;
    }

    /// <summary>Game thread, once a frame.</summary>
    public static void Update()
    {
        if (Ships.Count == 0)
            return;
        MyCubeGrid root = Simulated(m_base);
        foreach ((long id, Ship ship) in Ships)
        {
            MyCubeGrid grid = Simulated(id);
            if (grid == null || root == null)
            {
                ship.Simulated = false;
                continue;
            }
            if (!ship.Simulated)
            {
                ship.Simulated = true;
                ship.Entity = grid;
                ship.Starts++;
                ship.Frame = 0;
                ship.First = grid.WorldMatrix * root.PositionComp.WorldMatrixInvScaled;
            }
            if (id == m_pushed && grid.Physics != null)
                grid.Physics.AddForce(
                    MyPhysicsForceType.APPLY_WORLD_FORCE,
                    new Vector3(0, -9.81f, -3) * grid.Physics.Mass,
                    null,
                    null
                );
            if (ship.Frame >= Frames)
                continue;
            int frame = ship.Frame++;
            MyShipConnector[] connectors = grid.GetFatBlocks<MyShipConnector>().ToArray();
            if (connectors.Any(connector => !connector.InConstraint))
                ship.Loose.Add(frame);
            if (connectors.Any(connector => !connector.Connected))
                ship.Open.Add(frame);
            if (!MyCubeGridGroups.Static.Physical.HasSameGroup(root, grid))
                ship.Apart.Add(frame);
            MatrixD now = grid.WorldMatrix * root.PositionComp.WorldMatrixInvScaled;
            ship.MaxShift = MathHelper.Max(
                ship.MaxShift,
                (now.Translation - ship.First.Translation).Length(),
                // The far end of a ship of about 25 m.
                (now.Forward - ship.First.Forward).Length() * 25
            );
            if (frame < 10)
                ship.First10.Add(
                    $"{now.Translation - ship.First.Translation:0.####} {grid.Physics?.LinearVelocity.Length():0.###} m/s {grid.Physics?.RigidBody?.GetMotionType()} active={grid.Physics?.RigidBody?.IsActive} blocks={grid.BlocksCount}"
                );
            if (grid.Physics != null)
                ship.MaxSpeed = System.Math.Max(
                    ship.MaxSpeed,
                    grid.Physics.LinearVelocity.Length()
                );
        }
    }
}
