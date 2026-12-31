using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using Sandbox;
using Sandbox.Game.Entities;

namespace ClusterPlugin;

/// <summary>
/// The node's load report (<c>GET /cluster/partitions</c>, Docs/Gateway/NodeAPI.md, "Partition report"), which the
/// Registry polls for placement and scaling, and the measured load of the units this node simulates behind it.
/// </summary>
internal sealed class NodeLoad
{
    // ---- CLUSTER-SIM-COST: per-unit CPU proxy ------------------------------------------------------
    // Two measured inputs, both already accumulated by the engine at nanosecond-scale per-frame cost:
    //   1. MyEntity.SimCostTicks - wall time of the entity's Update*/Simulate calls, charged by the
    //      update orchestrator with chained timestamps.
    //   2. MyPhysicsSeams.StepWallTicks - wall time of the whole physics step (per-cluster timing is
    //      impossible in the parallel Havok path), distributed here over the units' grids by
    //      active-rigid-body weight. The attribution is a proxy, consistent across nodes, not an
    //      accounting identity.
    // Sampled as deltas at most twice a second on the game thread (ReportJson is Invoke'd), smoothed
    // with a ~10 s EMA so load and JIT spikes do not whipsaw placement. Unit: microseconds of
    // simulation work per wall-clock second.

    private const double SimLoadMinSampleSeconds = 0.5;
    private const double SimLoadEmaTauSeconds = 10.0;
    private Dictionary<long, (long Ticks, double Since)> m_lastSimTicks = new();
    private long m_lastSampleStamp;
    private long m_lastPhysTicks;

    // SE-2939: each unit's measured load here, us/s, smoothed; replaced whole per sample.
    private Dictionary<long, double> m_unitLoadUs = new Dictionary<long, double>();

    /// <summary>SE-2939: the summed load of the units this node simulates, us/s, as of the last sample (the report's
    /// <c>unitsLoadUs</c>). Any thread.</summary>
    public double UnitsLoadUs => Volatile.Read(ref m_unitLoadUs).Values.Sum();

    // SE-2483: each grid's measured cost, us/s, smoothed like the unit's; replaced whole per sample.
    private Dictionary<long, double> m_memberCostUs = new Dictionary<long, double>();

    /// <summary>SE-2483: a grid's measured simulation cost on this node, us/s (EMA ~10 s), -1 when it is not a unit's
    /// grid here or not sampled yet. Any thread.</summary>
    public double MemberCostUs(long entityId) =>
        Volatile.Read(ref m_memberCostUs).TryGetValue(entityId, out double value) ? value : -1;

    /// <summary><c>Func&lt;long, double&gt;</c>: <see cref="MemberCostUs"/>, for the Octahedron plugin and placement
    /// (GhostGrids.Placement.cs).</summary>
    public const string GridCostSlot = "CometWorks.Cluster.GridCost.v1";

    internal void InstallSlots() =>
        AppDomain.CurrentDomain.SetData(GridCostSlot, (Func<long, double>)MemberCostUs);

    /// <summary>
    /// The load report. The node's load is what says whether it is keeping up. threadLoad is Partitioning.md 7.2's
    /// metric, but NOT a percentage: Game.cs:183 divides Parallel.Scheduler.ReadAndClearExecutionTime() - which
    /// PrioritizedScheduler.cs:420 SUMS ACROSS THE WHOLE WORKER POOL - by ONE frame budget. So the scale is
    /// "worker-seconds per frame-budget-second x100" and runs to roughly workers x 100. Headroom is therefore NOT
    /// 100 - threadLoad. See findings/threadload-is-aggregate-worker-time-not-a-percentage.md.
    /// </summary>
    public string ReportJson()
    {
        SampleSimLoad();
        // wire: Registries before SE-2946 read "partitions" as an array and iterate it.
        return string.Format(
            CultureInfo.InvariantCulture,
            "{{\"syncDistance\":{0:R},\"margin\":{1:R},\"simulationRatio\":{2:R},\"threadLoad\":{3:R},\"simLoadSupported\":true,\"unitsLoadUs\":{4:R},\"freeMemoryMb\":{7},\"encounters\":{{{5}}},\"partitions\":[],\"evaluatedAt\":{6:R}}}",
            VRage.Network.MyLayers.GetSyncDistance(),
            // The Registry's co-location envelope around the units is the sync distance plus this.
            (double)ClusterConfig.GetInt("partition.margin"),
            // A dormant node ticks at dormant.hz by design, which isn't slow (as in DiagSnapshot).
            ClusterRuntime.IsDormant
                ? 1f
                : Sandbox.Game.Multiplayer.Sync.ServerSimulationRatio,
            Sandbox.Game.Multiplayer.Sync.ServerThreadLoadSmooth,
            UnitsLoadUs,
            string.Join(
                ',',
                EncounterDirectorService
                    .ActiveDeadlines()
                    .Select(pair =>
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "\"{0}\":{1}",
                            pair.Key,
                            pair.Value
                        )
                    )
            ),
            ClusterRuntime.ClusterMilliseconds(),
            FreeMemoryMb()
        );
    }

    // SE-3262: of the host, as of the last garbage collection, which a node does several times a minute.
    private static long FreeMemoryMb()
    {
        GCMemoryInfo memory = GC.GetGCMemoryInfo();
        return Math.Max(1, (memory.TotalAvailableMemoryBytes - memory.MemoryLoadBytes) >> 20);
    }

    /// <summary>
    /// Main-thread cost of one SIMULATED second, in microseconds - the figure the per-unit loads must sum to
    /// (T-0120).
    ///
    /// <c>Game.CPUTimeSmooth</c> is the smoothed wall time of one frame in ms, measured in
    /// <c>RunSingleFrame</c> around <c>UpdateInternal</c>. A simulated second is 60 frames, so the
    /// cost of a simulated second is that times 60. Expressed per SIMULATED second rather than per
    /// wall second on purpose: a node that cannot keep up stretches wall time, and a per-wall-second
    /// figure would hide exactly the overload placement needs to see - it saturates at 1000 ms/s
    /// however far behind the node falls, while this rises without bound.
    ///
    /// Returns 0 when it cannot be read, which leaves the attributed terms only rather than inventing
    /// a number: a DORMANT node throttles its whole loop to dormant.hz, so its frames are few and far
    /// between and multiplying one frame's cost by 60 would report a spare as the busiest node in the
    /// cluster.
    /// </summary>
    private static double MainThreadUsPerSimSecond()
    {
        if (ClusterRuntime.IsDormant)
            return 0;
        string source = ClusterConfig.Get("balance.unattributedLoad"); // thread | cpu | off
        if (string.Equals(source, "thread", StringComparison.OrdinalIgnoreCase))
        {
            // Sync.ServerThreadLoadSmooth returns MySandboxGame.Static.ThreadLoadSmooth on a
            // server, and that is NOT milliseconds and NOT a percentage:
            //     ThreadLoad = workerSecondsThisFrame / (1/60) * 100  =  workerSeconds * 6000
            // so it runs 0..workers*100 (findings/threadload-is-aggregate-worker-time-not-a-
            // percentage.md). Converting to microseconds of worker time per SIMULATED second:
            //     workerSeconds/frame = TLS / 6000
            //     x 60 frames         = TLS / 100   seconds per simulated second
            //     x 1e6               = TLS * 10000 microseconds
            return Math.Max(0, Sandbox.Game.Multiplayer.Sync.ServerThreadLoadSmooth) * 10_000.0;
        }
        if (!string.Equals(source, "cpu", StringComparison.OrdinalIgnoreCase))
            return 0; // "off", or anything unrecognised
        MySandboxGame game = MySandboxGame.Static;
        double msPerFrame = game?.CPUTimeSmooth ?? 0f;
        return msPerFrame > 0 ? msPerFrame * 60.0 * 1000.0 : 0;
    }

    private void SampleSimLoad()
    {
        long stamp = Stopwatch.GetTimestamp();
        if (m_lastSampleStamp == 0)
        {
            m_lastSampleStamp = stamp;
            m_lastPhysTicks = MyPhysicsSeams.StepWallTicks;
            return;
        }
        double elapsedSeconds = (stamp - m_lastSampleStamp) / (double)Stopwatch.Frequency;
        if (elapsedSeconds < SimLoadMinSampleSeconds)
            return;
        long physTicks = MyPhysicsSeams.StepWallTicks;
        double physDeltaTicks = physTicks - m_lastPhysTicks;
        Dictionary<long, (long Ticks, double Since)> seenTicks = new(m_lastSimTicks.Count);
        double nowSeconds = stamp / (double)Stopwatch.Frequency;
        // SE-2483: the same per grid, for the per-grid cost.
        List<(long Id, double Ticks, bool Active)> memberRows = new List<(long, double, bool)>(
            m_lastSimTicks.Count
        );
        double totalActiveBodies = 0;
        // SE-2939: raw update-tick deltas and physics weights per unit this node simulates, plus the node-wide
        // active weight the physics share divides by.
        Dictionary<long, (double UpdateTicks, int ActiveBodies, int Grids)> rawUnits =
            new Dictionary<long, (double, int, int)>();
        foreach ((long unit, long _) in UnitService.Owned())
        {
            double updateTicks = 0;
            int activeBodies = 0;
            int grids = 0;
            foreach (MyCubeGrid grid in GhostGrids.UnitGrids(unit))
            {
                bool active = grid.Physics != null && grid.Physics.IsActive;
                if (active)
                    totalActiveBodies++;
                if (
                    MemberCosts.Delta(
                        m_lastSimTicks,
                        seenTicks,
                        grid.EntityId,
                        grid.SimCostTicks,
                        nowSeconds
                    )
                    is not { } delta
                )
                    continue;
                updateTicks += delta;
                if (active)
                    activeBodies++;
                grids++;
                memberRows.Add((grid.EntityId, delta, active));
            }
            if (grids == 0)
                continue;
            rawUnits[unit] = (updateTicks, activeBodies, grids);
        }
        m_lastSimTicks = seenTicks; // swap = prune of departed entities
        double ticksToUsPerSecond = 1_000_000.0 / Stopwatch.Frequency / elapsedSeconds;
        double alpha = 1.0 - Math.Exp(-elapsedSeconds / SimLoadEmaTauSeconds);

        // T-0120: charge the REST of the game thread, not just the two terms above. SimCostTicks alone left the
        // fullest node advertising itself as the cheapest. The true figure is the main-thread cost of a simulated
        // second (MainThreadUsPerSimSecond); the remainder over the attributed terms is spread by grid count. Like
        // the physics share this is a proxy, not an accounting identity: it buys a correct per-NODE total, and a
        // node's unattributable background (antenna proxies, the plugin's own timers, voxels, replication) is real
        // cost that the node pays for holding what it holds.
        double attributedUs = 0;
        foreach ((double updateTicks, int activeBodies, int _) in rawUnits.Values)
            attributedUs += Math.Max(
                0,
                (
                    updateTicks
                    + (
                        totalActiveBodies > 0
                            ? physDeltaTicks * activeBodies / totalActiveBodies
                            : 0
                    )
                ) * ticksToUsPerSecond
            );
        double totalGrids = rawUnits.Values.Sum(unit => unit.Grids);
        double unattributedUs = Math.Max(0, MainThreadUsPerSimSecond() - attributedUs);
        Dictionary<long, double> unitLoads = new Dictionary<long, double>(rawUnits.Count);
        foreach ((long unit, (double updateTicks, int activeBodies, int grids)) in rawUnits)
        {
            double physShare =
                totalActiveBodies > 0 ? physDeltaTicks * activeBodies / totalActiveBodies : 0;
            // A rewound counter (entity replaced under the same id) yields a negative delta; clamp instead of
            // poisoning the EMA.
            double sample = Math.Max(0, (updateTicks + physShare) * ticksToUsPerSecond);
            if (unattributedUs > 0 && totalGrids > 0)
                sample += unattributedUs * grids / totalGrids;
            unitLoads[unit] = m_unitLoadUs.TryGetValue(unit, out double ema)
                ? ema + alpha * (sample - ema)
                : sample;
        }
        Volatile.Write(ref m_unitLoadUs, unitLoads);

        // SE-2483: per grid, the measured terms only (its own updates with its blocks', subparts' and PB scripts',
        // which the SimCost patches charge to it, and its physics share), without the remainder spread by count:
        // that share is the same for every grid and says nothing about which one costs.
        Volatile.Write(
            ref m_memberCostUs,
            MemberCosts.Smooth(
                m_memberCostUs,
                memberRows,
                physDeltaTicks,
                totalActiveBodies,
                ticksToUsPerSecond,
                alpha
            )
        );
        m_lastSampleStamp = stamp;
        m_lastPhysTicks = physTicks;
    }
}
