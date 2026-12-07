using System.Collections.Generic;
using System.Linq;
using Sandbox.Game.Entities;
using Sandbox.Game.Multiplayer;
using SpaceEngineers.Game.Entities.Blocks;
using SpaceEngineers.Game.ModAPI.Ingame;
using VRage.Game.Entity;

namespace ClusterPlugin;

/// <summary>
/// SE-2432: a landing gear or magnetic plate that arrives locked (a handover import, a staged recovery load) is locked
/// again to the partner and the pivots it carried in, the way a client re-forms a lock (<c>RetryLockClient</c>).
/// <para>
/// Vanilla re-forms it on the server with <c>RetryLockServer</c>: a penetration query under the gear
/// (<c>FindBody</c>) in each of its first frames, and after four empty ones <c>ResetLockConstraint(false)</c>, which
/// turns the lock off for good. A gear on rock whose voxel physics cells this node had not built yet came back
/// <c>Unlocked</c> after an offline wake (P2-OFF-DOCKED on main). The saved partner and pivots need no query, so the
/// thaw uses them; anything it cannot attach (partner missing, no body) is left to the vanilla retry as before.
/// </para>
/// </summary>
internal static class LandingGearRelock
{
    /// <summary>Game thread, after a thaw enabled the bodies of <paramref name="entities"/>: (relocked, left to vanilla).</summary>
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
    private static bool Pending(MyLandingGear gear) =>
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
            || !MyEntities.TryGetEntityById(state.OtherEntityId.Value, out MyEntity other)
            || other.MarkedForClose
            || other.GetTopMostParent()?.Physics?.RigidBody == null
        )
            return false;
        gear.Attach(other, state.GearPivotPosition.Value, state.OtherPivot.Value.Matrix);
        if (gear.m_constraint == null)
            return false;
        // The lock stands: no FindBody retry, which would undo it when the query comes back empty.
        gear.m_needsToRetryLock = false;
        gear.m_retryCounter = 0;
        return true;
    }
}
