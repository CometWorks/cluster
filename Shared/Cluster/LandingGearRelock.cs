using System.Collections.Generic;
using System.Linq;
using Sandbox.Engine.Physics;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Entities;
using Sandbox.Game.Multiplayer;
using SpaceEngineers.Game.Entities.Blocks;
using SpaceEngineers.Game.ModAPI.Ingame;
using VRage.Game.Entity;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2432: a landing gear or magnetic plate that arrives locked (a unit started from a save, a parked copy or another node's state) is locked
/// again to the partner and the pivots it carried in, the way a client re-forms a lock (<c>RetryLockClient</c>).
/// <para>
/// Vanilla re-forms it on the server with <c>RetryLockServer</c>: a penetration query under the gear
/// (<c>FindBody</c>) in each of its first frames, and after four empty ones <c>ResetLockConstraint(false)</c>, which
/// turns the lock off for good. A gear on rock whose voxel physics cells this node had not built yet came back
/// <c>Unlocked</c> after an offline wake (P2-OFF-DOCKED on main). The saved partner and pivots need no query, so the
/// start uses them; anything it cannot attach (partner missing, no body) is left to the vanilla retry as before.
/// </para>
/// <para>
/// SE-2572: a gear on a planet is locked to a physics sector (<c>MyVoxelPhysics</c>), which the planet creates only near
/// moving entities, every tenth frame, and closes when they leave. Its id is derived from the planet and the sector, so
/// the saved id holds on every node, but a node that the grids left earlier has closed it, and a sector it creates
/// gets its rigid body only on its next tenth frame. Vanilla's four retries can all come before that and unlock the
/// gear. The start creates the sector and builds its body first.
/// </para>
/// </summary>
internal static class LandingGearRelock
{
    /// <summary>Game thread, after <paramref name="entities"/> were added to the world: (relocked, left to vanilla).</summary>
    internal static (int Relocked, int Left) Relock(IEnumerable<MyEntity> entities)
    {
        int relocked = 0,
            left = 0;
        if (!Sync.IsServer)
            return (0, 0);
        foreach (MyCubeGrid grid in entities.OfType<MyCubeGrid>())
        {
            if (grid.MarkedForClose)
                continue;
            foreach (MyLandingGear gear in grid.GetFatBlocks<MyLandingGear>())
            {
                if (!Pending(gear))
                    continue;
                if (TryAttach(gear))
                    relocked++;
                else
                    left++;
            }
        }
        return (relocked, left);
    }

    /// <summary>Locked, not attached, and waiting for vanilla's first retry: what Init leaves for a builder with IsLocked.</summary>
    internal static bool Pending(MyLandingGear gear) =>
        !gear.MarkedForClose
        && gear.LockMode == LandingGearMode.Locked
        && gear.m_needsToRetryLock
        && gear.m_attachedTo == null
        && gear.m_constraint == null;

    private static bool TryAttach(MyLandingGear gear)
    {
        MyLandingGear.State state = gear.m_attachedState.Value;
        if (
            !state.OtherEntityId.HasValue
            || !state.GearPivotPosition.HasValue
            || !state.OtherPivot.HasValue
            || gear.CubeGrid?.Physics?.Enabled != true
        )
            return false;
        long otherId = state.OtherEntityId.Value;
        if (!MyEntities.EntityExists(otherId))
            CreatePlanetSectors(gear.CubeGrid);
        if (!MyEntities.TryGetEntityById(otherId, out MyEntity other) || other.MarkedForClose)
            return false;
        var body = other.GetTopMostParent()?.Physics as MyPhysicsBody;
        if (body is MyVoxelPhysicsBody { m_bodiesInitialized: false, m_world: not null } voxel)
            voxel.CreateRigidBodies();
        if (body?.RigidBody == null || body.HavokWorld != gear.CubeGrid.Physics.HavokWorld)
            return false;
        gear.Attach(other, state.GearPivotPosition.Value, state.OtherPivot.Value.Matrix);
        if (gear.m_constraint == null)
            return false;
        // The lock stands: no FindBody retry, which would undo it when the query comes back empty.
        gear.m_needsToRetryLock = false;
        gear.m_retryCounter = 0;
        return true;
    }

    /// <summary>What <c>MyPlanet.UpdatePlanetPhysics</c> does for the grid on the planet's next tenth frame.</summary>
    private static void CreatePlanetSectors(MyCubeGrid grid)
    {
        BoundingBoxD box = grid.PositionComp.WorldAABB.GetInflated(32);
        MyPlanet planet = MyGamePruningStructure.GetClosestPlanet(ref box);
        if (planet?.Storage == null)
            return;
        Vector3I increment = planet.Storage.Size / (planet.m_numCells + 1);
        planet.GeneratePhysicalShapeForBox(ref increment, ref box);
    }
}
