using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using Sandbox.Game.World;
using Sandbox.Game.World.Generator;
using VRage.Game;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// The game generates procedural asteroids around entities it tracks, and leaves out those with <c>Save</c> off
/// (<c>MyEntityTracker.ShouldGenerate</c>): every ghost. So a node with nobody else near has no asteroid around a shadow,
/// and one would appear around the ship just after the start, whole, until its journal is replayed. Here the asteroids
/// near a unit are generated before it starts, by the game's own generator: same names, seeds and entity ids as on every
/// other node. An asteroid with journaled edits is then replayed (<see cref="ReplayAppearedStorages"/>), which also
/// turns its <c>Save</c> on, so the generator does not unload it again.
/// <para>
/// Any other voxel map (a boulder, one that was pasted, an asteroid deleted here) isn't made by this generator.
/// </para>
/// </summary>
internal sealed partial class VoxelJournalService
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static readonly FieldInfo AsteroidModule = typeof(MyProceduralWorldGenerator).GetField(
        "m_asteroidsModule",
        Hidden
    );

    internal static readonly FieldInfo RemovedSeeds = typeof(MyProceduralWorldGenerator).GetField(
        "m_existingObjectsSeeds",
        Hidden
    );

    private static int m_asteroidFrame;
    private static double m_asteroidFrameMs;

    /// <summary>
    /// Game thread: from now on the asteroids within <see cref="FenceMarginMeters"/> of these grids exist on this node.
    /// False: this frame has made asteroids for <c>unit.buildBudgetMs</c> already, ask again in the next one.
    /// </summary>
    internal static bool MakeAsteroids(IEnumerable<BoundingSphereD> grids)
    {
        if (
            MyProceduralWorldGenerator.Static is not { Enabled: true } generator
            || AsteroidModule.GetValue(generator) is not MyProceduralWorldModule asteroids
        )
            return true;
        int frame = MySession.Static.GameplayFrameCounter;
        if (frame != m_asteroidFrame)
            (m_asteroidFrame, m_asteroidFrameMs) = (frame, 0);
        if (m_asteroidFrameMs > ClusterConfig.GetInt("unit.buildBudgetMs"))
            return false;
        long started = Stopwatch.GetTimestamp();
        int before = MySession.Static.VoxelMaps.Instances.Count;
        List<MyObjectSeed> seeds = new();
        foreach (BoundingSphereD grid in grids)
            asteroids.GetObjectSeeds(
                new BoundingSphereD(grid.Center, grid.Radius + FenceMarginMeters),
                seeds,
                scale: false
            );
        asteroids.GenerateObjects(
            seeds,
            (HashSet<MyObjectSeedParams>)RemovedSeeds.GetValue(generator),
            null
        );
        double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        m_asteroidFrameMs += ms;
        int made = MySession.Static.VoxelMaps.Instances.Count - before;
        if (made > 0)
            Console.WriteLine(
                FormattableString.Invariant(
                    $"[ClusterPlugin] voxel_asteroids_made count={made} ms={ms:F1}: around a unit that is to start here"
                )
            );
        return true;
    }
}
