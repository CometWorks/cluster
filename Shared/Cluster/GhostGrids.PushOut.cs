using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.GameSystems;
using Sandbox.Game.SessionComponents;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3484: the way out for two units that rest inside each other on two nodes. The guard (<see cref="StartOverlap"/>)
/// refuses the takeover for as long as they overlap, and nothing else parts them. After a refusal the unit that gives way
/// slides out of the ghost at <c>ghost.pushOutMps</c> on the node that simulates it, stops where it is clear, and the
/// takeover follows. The target picks that unit (<see cref="ArrivingGivesWay"/>), since it alone knows all grids of both:
/// never one with a static grid, else the one with fewer blocks.
///
/// The way is the shortest straight one that ends clear of every grid. On it the unit enters no grid it is not in
/// already, stays in the safe zones that hold it, goes no deeper into another one, and never goes down in natural
/// gravity (<see cref="PushSearch"/>, on a worker thread with a copy of the cells near the unit). Terrain is not looked
/// at: a unit that something holds gives up after <see cref="PushTries"/> ways. While a body that is in no seat is near
/// the unit's path, the unit does not move.
/// A unit that was not taken over in natural gravity is lowered back to where it was, so that it does not fall.
/// </summary>
internal static partial class GhostGrids
{
    private enum PushPhase
    {
        Waiting,
        Searching,
        Sliding,
        Holding,
        Returning,
    }

    private sealed class Push
    {
        public PushPhase Phase;
        public long LastAskedMs;

        /// <summary>A takeover was refused since the last try.</summary>
        public bool Asked;
        public int Tries;

        /// <summary>Waiting: at rest since, or in the future: paused until.</summary>
        public long SinceMs;
        public PushSearch Finder;
        public Task<PushSearch.Result> Search;

        /// <summary>The place of every grid the search knew about.</summary>
        public Dictionary<long, Vector3D> Known;
        public Vector3D Start;
        public Vector3D Way;
        public double Meters;
        public long UntilMs;
        public long LastLookMs;
        public bool InTheWay;
        public readonly HashSet<Vector3D> Blocked = new();
        public Vector3 Lost;
        public Vector3 Wanted;
        public long Ticks;
        public long LongestTicks;
    }

    private const int PushSettleMs = 1000;
    private const int PushHoldMs = 10_000;
    private const int PushLookMs = 100;
    private const int PushTries = 3;
    private const int PushPauseMs = 300_000;

    /// <summary>Meters a slide may be off its straight way at the edge of a safe zone.</summary>
    private const double PushZoneSlack = 0.2;

    /// <summary>A unit no refusal was heard of for this long is forgotten.</summary>
    private const int PushForgetMs = 5000;

    private static readonly Dictionary<long, Push> Pushes = new();
    private static int m_pushed;
    private static int m_pushFailed;
    private static long m_pushLongestTicks;

    private static object PushStatus(bool reset)
    {
        object status = new
        {
            units = Pushes.Count,
            pushed = m_pushed,
            failed = m_pushFailed,
            longestFrameUs = Us(m_pushLongestTicks),
        };
        if (reset)
            (m_pushed, m_pushFailed, m_pushLongestTicks) = (0, 0, 0);
        return status;
    }

    /// <summary>Which of the two slides out: null for neither, both have a static grid.</summary>
    private static bool? ArrivingGivesWay(IEnumerable<MyCubeGrid> arriving, long unitHere)
    {
        List<MyCubeGrid> come = arriving.ToList();
        List<MyCubeGrid> here = UnitGrids(unitHere);
        bool comeStatic = come.Any(grid => grid.IsStatic);
        bool hereStatic = here.Any(grid => grid.IsStatic);
        if (comeStatic || hereStatic)
            return comeStatic && hereStatic ? null : hereStatic;
        return come.Sum(grid => grid.BlocksCount) <= here.Sum(grid => grid.BlocksCount);
    }

    /// <summary>Game thread: a takeover was refused, and this unit, simulated here, is the one to give way.</summary>
    private static void AskPush(long unit)
    {
        if (unit == 0 || ClusterConfig.GetInt("ghost.pushOutMps") <= 0)
            return;
        long now = Environment.TickCount64;
        if (!Pushes.TryGetValue(unit, out Push push))
            Pushes[unit] = push = new Push { SinceMs = now };
        push.LastAskedMs = now;
        push.Asked = true;
    }

    /// <summary>The unit is on its way out: taken over now it would drift on.</summary>
    private static bool IsSliding(long unit) =>
        Pushes.TryGetValue(unit, out Push push)
        && push.Phase is PushPhase.Sliding or PushPhase.Returning;

    /// <summary>Game thread, every frame.</summary>
    private static void TickPushes(long nowMs)
    {
        if (Pushes.Count == 0)
            return;
        foreach ((long unit, Push push) in Pushes.ToArray())
        {
            long started = Stopwatch.GetTimestamp();
            bool keep = TickPush(unit, push, nowMs);
            long ticks = Stopwatch.GetTimestamp() - started;
            push.Ticks += ticks;
            push.LongestTicks = Math.Max(push.LongestTicks, ticks);
            m_pushLongestTicks = Math.Max(m_pushLongestTicks, ticks);
            if (keep)
                continue;
            Pushes.Remove(unit);
            if (push.Search != null)
                Log(
                    $"push-out of unit {unit} ends: {Us(push.Ticks)} us in all on the game thread, longest frame {Us(push.LongestTicks)} us"
                );
        }
    }

    private static bool TickPush(long unit, Push push, long nowMs)
    {
        List<MyCubeGrid> grids = UnitGrids(unit);
        // Taken over, unloaded, or held by something that does not move.
        if (
            grids.Count == 0
            || grids.Any(grid =>
                grid.MarkedForClose || grid.IsStatic || grid.Physics is not { Enabled: true }
            )
        )
            return false;
        int mps = ClusterConfig.GetInt("ghost.pushOutMps");
        // Somebody flies it: theirs to get out.
        if (mps <= 0 || Steered(grids))
            return false;
        return push.Phase switch
        {
            PushPhase.Waiting => WaitToPush(unit, push, grids, nowMs),
            PushPhase.Searching => TakeWay(unit, push, grids, nowMs, mps),
            _ => Slide(unit, push, grids, nowMs, mps),
        };
    }

    private static bool Steered(List<MyCubeGrid> grids) =>
        grids.Any(grid =>
            grid.Components.Get<MyEntityThrustComponent>() is { } thrust
            && thrust.ControlThrust.LengthSquared() > 0.0001f
        );

    private static bool WaitToPush(long unit, Push push, List<MyCubeGrid> grids, long nowMs)
    {
        if (nowMs < push.SinceMs)
            return true;
        if (nowMs - push.LastAskedMs > PushForgetMs)
            return false;
        float rest = ClusterConfig.GetInt("unit.restSpeedCms") / 100f;
        if (grids.Any(grid => grid.Physics.LinearVelocity.LengthSquared() > rest * rest))
            push.SinceMs = nowMs;
        if (!push.Asked || nowMs - push.SinceMs < PushSettleMs)
            return true;
        BoundingBoxD box = BoxOf(grids);
        // One at a time: two ships on their way out would run into each other.
        foreach ((long other, Push busy) in Pushes)
            if (
                other != unit
                && busy.Phase != PushPhase.Waiting
                && MyEntities.GetEntityById(other) is { } entity
                && entity.PositionComp.WorldAABB.GetInflated(2 * PushSearch.Reach).Intersects(box)
            )
                return true;
        // A ship docked to a unit of its own pulls that one along, and is held by a station.
        HashSet<MyCubeGrid> own = grids.ToHashSet();
        if (
            MyCubeGridGroups
                .Static.GetGroups(GridLinkTypeEnum.Physical)
                .GetGroupNodes(grids[0])
                .Any(grid => !own.Contains(grid))
        )
            return true;
        if (BodyNear(box.GetInflated(0.5)))
        {
            push.SinceMs = nowMs;
            return true;
        }
        StartSearch(push, grids, box);
        return true;
    }

    private static void StartSearch(Push push, List<MyCubeGrid> grids, BoundingBoxD box)
    {
        HashSet<long> own = grids.Select(grid => grid.EntityId).ToHashSet();
        List<MyEntity> near = new();
        BoundingBoxD reach = box.GetInflated(PushSearch.Reach);
        MyEntities.GetTopMostEntitiesInBox(ref reach, near);
        List<PushSearch.Obstacle> others = new();
        push.Known = new Dictionary<long, Vector3D>();
        foreach (MyEntity entity in near)
            if (
                entity is MyCubeGrid { MarkedForClose: false } other
                && !own.Contains(other.EntityId)
                && push.Known.TryAdd(other.EntityId, other.PositionComp.GetPosition())
            )
                others.Add(
                    new PushSearch.Obstacle(
                        CellsOf(other),
                        other.PositionComp.WorldAABB,
                        IsGhost(other),
                        other.EntityId
                    )
                );
        Vector3D down = (Vector3D)
            MyGravityProviderSystem.CalculateNaturalGravityInPoint(box.Center);
        push.Finder = new PushSearch(
            grids.Select(grid => new PushSearch.Obstacle(
                CellsOf(grid),
                grid.PositionComp.WorldAABB,
                false
            )),
            others,
            ZonesNear(reach),
            Shifts()
                .Select(way => (Vector3D)way)
                .Where(way =>
                    !push.Blocked.Contains(way)
                    && (down.LengthSquared() < 0.01 || Vector3D.Dot(way, down) < 0.01)
                ),
            WallTolerance
        );
        push.Start = grids[0].PositionComp.GetPosition();
        push.Asked = false;
        push.Phase = PushPhase.Searching;
        push.Search = Task.Run(push.Finder.Run);
    }

    /// <summary>A copy of the grid's blocks for the worker thread, which builds the cell lookup from it.</summary>
    private static UnitOverlap.Body CellsOf(MyCubeGrid grid)
    {
        (Vector3I, Vector3I, bool)[] blocks = new (Vector3I, Vector3I, bool)[grid.BlocksCount];
        int count = 0;
        foreach (var block in grid.GetBlocks())
            if (count < blocks.Length)
                blocks[count++] = (block.Min, block.Max, false);
        return new UnitOverlap.Body
        {
            World = grid.WorldMatrix,
            CellSize = grid.GridSize,
            Min = grid.Min,
            Max = grid.Max,
            Count = count,
            Blocks = blocks,
        };
    }

    private static List<(long, PushSearch.Zone)> ZonesNear(BoundingBoxD box) =>
        MySessionComponentSafeZones
            .SafeZones.Where(zone =>
                zone.Enabled && !zone.MarkedForClose && zone.PositionComp.WorldAABB.Intersects(box)
            )
            .Select(zone =>
            {
                bool sphere = zone.Shape == MySafeZoneShape.Sphere;
                MatrixD world = zone.WorldMatrix;
                if (!sphere)
                    world.Translation = zone.PositionComp.WorldAABB.Center;
                return (
                    zone.EntityId,
                    new PushSearch.Zone(
                        world,
                        sphere ? Vector3D.Zero : (Vector3D)zone.PositionComp.LocalAABB.HalfExtents,
                        sphere ? zone.Radius : 0
                    )
                );
            })
            .ToList();

    private static bool TakeWay(long unit, Push push, List<MyCubeGrid> grids, long nowMs, int mps)
    {
        if (!push.Search.IsCompleted)
            return true;
        if (push.Search.Exception is { } failed)
            Log($"the search for a way out of unit {unit} failed: {failed.InnerException}");
        PushSearch.Result found =
            push.Search.Status == TaskStatus.RanToCompletion ? push.Search.Result : default;
        if (found.Meters <= 0)
        {
            Log(
                $"unit {unit} has no way out within {PushSearch.Reach} m ({found.Tests} tests, {found.Ms} ms)"
            );
            return PausePush(push, nowMs);
        }
        push.Phase = PushPhase.Waiting;
        // It moved while the way was looked for.
        if ((grids[0].PositionComp.GetPosition() - push.Start).LengthSquared() > 0.01)
        {
            push.SinceMs = nowMs;
            return true;
        }
        push.Phase = PushPhase.Sliding;
        push.Way = found.Way;
        push.Meters = found.Meters;
        push.UntilMs = nowMs + TimeFor(push.Meters, mps);
        push.LastLookMs = 0;
        Log(
            $"unit {unit} slides out of {string.Join(", ", push.Finder.In.Select(GhostLabel))}: {push.Meters:F1} m along {push.Way.ToString("F2")} ({found.Tests} tests, {found.Ms} ms)"
        );
        return true;
    }

    private static string GhostLabel(long grid) =>
        ByEntity.TryGetValue(grid, out Ghost ghost)
            ? $"grid {ghost.SourceGrid} of {ghost.Source}"
            : $"grid {grid}";

    private static long TimeFor(double meters, int mps) => 2000 + (long)(meters / mps * 2000);

    private static bool PausePush(Push push, long nowMs)
    {
        m_pushFailed++;
        push.Phase = PushPhase.Waiting;
        push.Blocked.Clear();
        push.Tries = 0;
        push.SinceMs = nowMs + PushPauseMs;
        return true;
    }

    /// <summary>One frame of the way out, of the stop at its end, or of the way back.</summary>
    private static bool Slide(long unit, Push push, List<MyCubeGrid> grids, long nowMs, int mps)
    {
        double gone = Vector3D.Dot(grids[0].PositionComp.GetPosition() - push.Start, push.Way);
        bool back = push.Phase == PushPhase.Returning;
        Vector3D heading = back ? -push.Way : push.Way;
        if (push.Phase == PushPhase.Holding)
        {
            if (nowMs <= push.UntilMs)
            {
                Drive(push, grids, Vector3.Zero);
                return true;
            }
            Log($"unit {unit} was not taken over");
            push.Tries = PushTries;
            return GoBack(push, grids, nowMs, gone, mps);
        }
        if (back ? gone <= 0.05 : gone >= push.Meters)
        {
            Drive(push, grids, Vector3.Zero);
            if (back)
                return EndReturn(push, nowMs);
            push.Phase = PushPhase.Holding;
            push.UntilMs = nowMs + PushHoldMs;
            m_pushed++;
            Log($"unit {unit} is out after {gone:F1} m");
            return true;
        }
        if (nowMs - push.LastLookMs >= PushLookMs)
        {
            push.LastLookMs = nowMs;
            double left = back ? gone : push.Meters - gone;
            push.InTheWay = SomethingAhead(push, grids, heading * Math.Min(left, 1));
            if (push.InTheWay)
                // Waiting costs no time of the way.
                push.UntilMs += PushLookMs;
        }
        if (push.InTheWay)
        {
            Drive(push, grids, Vector3.Zero);
            if (back)
                return true;
            Log($"unit {unit} stops on its way out after {gone:F1} m: something came into its way");
            return GoBack(push, grids, nowMs, gone, mps);
        }
        if (nowMs > push.UntilMs)
        {
            Drive(push, grids, Vector3.Zero);
            // On the way back it lies on something.
            if (back)
                return EndReturn(push, nowMs);
            Log($"unit {unit} did not get out along {push.Way.ToString("F2")}: something holds it");
            push.Blocked.Add(push.Way);
            push.Tries++;
            return GoBack(push, grids, nowMs, gone, mps);
        }
        Drive(push, grids, (Vector3)(heading * mps));
        return true;
    }

    /// <summary>In natural gravity the unit is lowered to where it was, elsewhere it stays.</summary>
    private static bool GoBack(Push push, List<MyCubeGrid> grids, long nowMs, double gone, int mps)
    {
        Drive(push, grids, Vector3.Zero);
        Vector3 gravity = MyGravityProviderSystem.CalculateNaturalGravityInPoint(
            grids[0].PositionComp.GetPosition()
        );
        if (gravity.LengthSquared() < 0.01f || gone <= 0.05)
            return EndReturn(push, nowMs);
        push.Phase = PushPhase.Returning;
        push.InTheWay = false;
        push.LastLookMs = 0;
        push.UntilMs = nowMs + TimeFor(gone, mps);
        return true;
    }

    private static bool EndReturn(Push push, long nowMs)
    {
        if (push.Tries >= PushTries)
            return PausePush(push, nowMs);
        push.Phase = PushPhase.Waiting;
        push.SinceMs = push.LastAskedMs = nowMs;
        return true;
    }

    /// <summary>What the search did not know: a body near the next meter of the way, or a grid or a safe zone that was
    /// not there or has moved.</summary>
    private static bool SomethingAhead(Push push, List<MyCubeGrid> grids, Vector3D heading)
    {
        BoundingBoxD box = BoxOf(grids);
        BoundingBoxD ahead = new(
            Vector3D.Min(box.Min, box.Min + heading),
            Vector3D.Max(box.Max, box.Max + heading)
        );
        if (BodyNear(ahead.GetInflated(0.5)))
            return true;
        // All zones within reach of the start, as the way back is held to the same limits.
        Vector3D moved = grids[0].PositionComp.GetPosition() - push.Start;
        if (
            push.Finder.ZoneInTheWay(
                ZonesNear(box.GetInflated(PushSearch.Reach)),
                moved + heading,
                PushZoneSlack
            )
        )
            return true;
        List<MyEntity> near = new();
        MyEntities.GetTopMostEntitiesInBox(ref ahead, near);
        foreach (MyEntity entity in near)
            if (
                entity is MyCubeGrid { MarkedForClose: false } other
                && !grids.Contains(other)
                && !(
                    push.Known.TryGetValue(other.EntityId, out Vector3D was)
                    && (other.PositionComp.GetPosition() - was).LengthSquared() < 0.0625
                )
            )
                foreach (MyCubeGrid grid in grids)
                {
                    MatrixD world = grid.WorldMatrix;
                    world.Translation += heading;
                    if (
                        UnitOverlap
                            .Test(
                                OverlapBody(grid, world),
                                OverlapBody(other, other.WorldMatrix),
                                WallTolerance,
                                cubesOnly: false
                            )
                            .Cells > 0
                    )
                        return true;
                }
        return false;
    }

    private static BoundingBoxD BoxOf(List<MyCubeGrid> grids)
    {
        BoundingBoxD box = grids[0].PositionComp.WorldAABB;
        foreach (MyCubeGrid grid in grids)
            box.Include(grid.PositionComp.WorldAABB);
        return box;
    }

    /// <summary>A body in no seat, of this node or of another one. One in a seat goes along with the ship.</summary>
    private static bool BodyNear(BoundingBoxD box)
    {
        List<MyEntity> near = new();
        MyEntities.GetTopMostEntitiesInBox(ref box, near);
        return near.Any(entity => entity is MyCharacter { MarkedForClose: false, Parent: null });
    }

    /// <summary>The velocity for the next step, and on top of it what gravity and thrust take off every step.</summary>
    private static void Drive(Push push, List<MyCubeGrid> grids, Vector3 velocity)
    {
        Vector3 off = push.Wanted - grids[0].Physics.LinearVelocity;
        // More than a few g of a frame: it hit something, which is no loss to make up for.
        push.Lost = off.LengthSquared() < 0.25f ? push.Lost + off : Vector3.Zero;
        if (push.Lost.LengthSquared() > 1)
            push.Lost = Vector3.Zero;
        push.Wanted = velocity;
        foreach (MyCubeGrid grid in grids)
        {
            grid.Physics.LinearVelocity = velocity + push.Lost;
            grid.Physics.AngularVelocity = Vector3.Zero;
        }
    }
}
