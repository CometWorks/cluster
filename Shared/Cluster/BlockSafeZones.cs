using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Sandbox;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks.SafeZone;
using VRage;
using VRage.Game;
using VRage.Game.ObjectBuilders.Components.Beacon;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// SE1-0231: the safe zone of a safe zone block travels inside the block's object builder.
/// <para>
/// The zone is a separate <see cref="MySafeZone"/> entity, not a partition member, so neither a handover
/// nor a partition save carried it. The source's close of the grid then removed it (vanilla
/// <c>MySafeZoneBlock.OnRemovedFromScene</c>), and the block arrived pointing at a zone id no node had.
/// Vanilla only creates a zone while that id is 0, so the base stayed unprotected until a player switched
/// the block off and on.
/// </para>
/// <para>
/// The zone's builder is written into the block's builder as a <see cref="BlockBuilderEntry"/> (<see cref="Key"/>).
/// Flips, unit saves, offline units and recovery all move the block's builder, so they all
/// carry the zone. A node that adds the block to its scene and has no entity under the block's zone id
/// creates the zone from the entry, with the same id and settings. The zone chips and the upkeep clock
/// are the block's own state and travel anyway. A node that closes the block still removes its zone, as
/// vanilla does: the copy left on the source of a handover is the one that has to go.
/// </para>
/// </summary>
internal static partial class BlockSafeZones
{
    /// <summary>The entry the block's builders carry: the zone's builder as XML, null when it has no zone.</summary>
    private sealed class State
    {
        public string Value;
        public bool PendingPower;
        public double PendingCreditMilliseconds;

        /// <summary>SE-1997: the settings the players set (<see cref="Settings"/>), null until first seen.</summary>
        public string Settings;

        /// <summary>The differing live settings already logged on this node, so one drift is one log line.</summary>
        public string LoggedDrift;

        /// <summary>SE-3319: the last <see cref="Report"/>, and when.</summary>
        public string Reported;
        public double ReportedAt;

        /// <summary>When the restored zone began to wait for power.</summary>
        public double PendingSince;
    }

    private static readonly ConditionalWeakTable<MySafeZoneBlock, State> States =
        new ConditionalWeakTable<MySafeZoneBlock, State>();

    private static bool Active =>
        ClusterRuntime.IsClustered && !ClusterRuntime.IsWorldAuthority && Sync.IsServer;

    private static bool OnGameThread =>
        MySandboxGame.Static != null && Thread.CurrentThread == MySandboxGame.Static.UpdateThread;

    internal static bool AwaitingPower(MySafeZoneBlock block) =>
        States.TryGetValue(block, out var state)
        && state.PendingPower
        && block.Enabled
        && block.m_safeZoneManager != null
        && block.m_safeZoneManager.SafeZoneEntityId != 0;

    /// <summary>MySafeZoneBlock.Init postfix, any thread: take the entry off the arriving builder.</summary>
    internal static void Initialized(MySafeZoneBlock block, MyObjectBuilder_CubeBlock builder)
    {
        if (!Active)
            return;
        States.AddOrUpdate(
            block,
            new State
            {
                Value = BlockBuilderEntry.Read(builder, Key),
                Settings = BlockBuilderEntry.Read(builder, SettingsKey),
            }
        );
        BlockBuilderEntry.Forget(block, Key);
        BlockBuilderEntry.Forget(block, SettingsKey);
    }

    /// <summary>MySafeZoneBlock.GetObjectBuilderCubeBlock postfix: write the entry into the builder.</summary>
    internal static void Saving(MySafeZoneBlock block, MyObjectBuilder_CubeBlock builder, bool copy)
    {
        // A copy (blueprint, clipboard) does not carry the zone id either: a pasted block makes its own zone.
        if (!Active || copy || builder == null)
            return;
        State state = States.GetValue(block, _ => new State());
        // Off the game thread the last value stands. While the zone waits to be restored, the arrived value does.
        if (OnGameThread)
        {
            long zoneId = block.m_safeZoneManager?.SafeZoneEntityId ?? 0;
            if (
                state.PendingPower && (zoneId == 0 || !block.Enabled || Zone(block, zoneId) == null)
            )
                StaysOff(block, state, Zone(block, zoneId));
            if (zoneId == 0)
                state.Value = null;
            else if (state.PendingPower)
            {
                // A save during cold producer startup retains the desired enabled
                // entry and paused credit, never a new activation or lost paid time.
                var component = builder
                    .ComponentContainer?.Components.Select(c => c.Component)
                    .OfType<MyObjectBuilder_SafeZoneComponent>()
                    .FirstOrDefault();
                if (component != null)
                    component.UpkeepTime = state.PendingCreditMilliseconds;
            }
            else if (Zone(block, zoneId) is MySafeZone zone)
            {
                try
                {
                    var live = (MyObjectBuilder_SafeZone)zone.GetObjectBuilder();
                    CheckSettings(block, zone, live, "save");
                    state.Value = Serialize(live);
                }
                catch (Exception error)
                {
                    // The previous entry stands; a save must not fail over the zone.
                    MyLog.Default?.WriteLineAndConsole(
                        "[ClusterPlugin] safe zone not serialized block="
                            + block.EntityId
                            + ": "
                            + error.Message
                    );
                }
            }
        }
        if (state.Value != null)
            BlockBuilderEntry.Write(builder, Key, state.Value);
        if (state.Settings != null)
            BlockBuilderEntry.Write(builder, SettingsKey, state.Settings);
    }

    /// <summary>MySafeZoneBlock.OnAddedToScene postfix: restore the zone on the next frame, once the add is done.</summary>
    internal static void AddedToScene(MySafeZoneBlock block)
    {
        if (!Active || GhostGrids.IsGhost(block.CubeGrid))
            return;
        bool restores = States.TryGetValue(block, out State state) && state.Value != null;
        BlockZoneReplicas.Forget(block.EntityId, returns: restores);
        if (!restores)
            return;
        MySandboxGame.Static?.Invoke(() => Restore(block), "SE1-0231 safe zone");
    }

    /// <summary>Game thread: the block's grid is simulated elsewhere from now on and stays here as a ghost. Its zone goes,
    /// and the clients keep theirs until the other node's is there. The block still names the zone, as a ghost built from
    /// its state does.</summary>
    internal static void Leaves(MySafeZoneBlock block)
    {
        // Else the ghost's block makes a new zone when it gets power.
        block.m_readyToRecieveEvents = false;
        if (Zone(block, block.m_safeZoneManager?.SafeZoneEntityId ?? 0) is not { } zone)
            return;
        KeptView.HoldWhole(zone);
        ClusterCloseScope.Run(zone.Close);
    }

    private static void Restore(MySafeZoneBlock block)
    {
        if (block.MarkedForClose || block.Closed || GhostGrids.IsGhost(block.CubeGrid))
            return;
        if (MySession.Static?.Ready != true)
        {
            MySandboxGame.Static?.Invoke(() => Restore(block), "SE1-0231 safe zone");
            return;
        }
        if (!States.TryGetValue(block, out State state) || state.Value == null)
            return;
        long zoneId = block.m_safeZoneManager?.SafeZoneEntityId ?? 0;
        if (state.PendingPower)
        {
            var pending = Zone(block, zoneId);
            if (
                zoneId == 0
                || pending == null
                || !block.Enabled
                || !block.IsFunctional
                || !block.CubeGrid.IsStatic
            )
            {
                StaysOff(block, state, pending);
                return;
            }
            block.m_safeZoneManager.m_upkeepTime = TimeSpan.FromMilliseconds(
                MySandboxGame.TotalGamePlayTimeInMilliseconds + state.PendingCreditMilliseconds
            );
            block.m_safeZoneManager.m_timeLeft = TimeSpan.FromMilliseconds(
                state.PendingCreditMilliseconds
            );
            if (!block.m_readyToRecieveEvents || !CanSupplyRestoredZone(block))
            {
                if (ClusterRuntime.LocalMilliseconds - state.PendingSince > RepeatMs)
                {
                    state.PendingSince = double.MaxValue;
                    Report(
                        block,
                        block.m_safeZoneManager,
                        "is still off",
                        "waiting for enough power",
                        block.OwnerId
                    );
                }
                MySandboxGame.Static.Invoke(
                    () => Restore(block),
                    "safe zone awaiting native power"
                );
                return;
            }
            state.PendingPower = false;
            var manager = block.m_safeZoneManager;
            manager.m_upkeepTime = TimeSpan.FromMilliseconds(
                MySandboxGame.TotalGamePlayTimeInMilliseconds + state.PendingCreditMilliseconds
            );
            manager.m_timeLeft = TimeSpan.Zero;
            Sandbox.Engine.Multiplayer.MyMultiplayer.RaiseEvent(
                manager,
                (SpaceEngineers.Game.EntityComponents.Blocks.MySafeZoneComponent m) =>
                    m.SetUpkeepCountdown_Client,
                state.PendingCreditMilliseconds / 60000
            );
            // This zone was on before the block came here, so it is not checked against the zones in its way, as a
            // world load checks none. Vanilla's UpdateSafeZoneEnabled would leave it off beside a copy of another
            // node's zone (BlockZoneReplicas). A zone switched on by a player still goes through that check.
            var enabled = (MyObjectBuilder_SafeZone)pending.GetObjectBuilder();
            enabled.Enabled = true;
            BlockZoneReplicas.Apply(pending, enabled);
            manager.SaveSafeZoneSettings();
            block.OnSafeZoneChanged();
            block.CubeGrid.GridSystems.ResourceDistributor.ResourceStateByType(
                MyResourceDistributorComponent.ElectricityId,
                withRecompute: true,
                block.CubeGrid
            );
            // Re-entrant native/mod callbacks may change supply during activation.
            // Never leave protection enabled after a failed real allocation.
            if (!block.ResourceSink.IsPoweredByType(MyResourceDistributorComponent.ElectricityId))
                manager.SafeZoneRemove_Server();
            return;
        }
        // Switched off since, or already here (a world file that holds the zone, a second add to the scene).
        if (zoneId == 0 || Zone(block, zoneId) != null)
            return;
        try
        {
            if (MyEntities.EntityExists(zoneId))
                throw new InvalidOperationException(
                    "entity " + zoneId + " exists and is not this block's zone"
                );
            if (!block.CubeGrid.IsStatic)
                throw new InvalidOperationException("the grid is not static");
            MyObjectBuilder_SafeZone zone = Parse(state.Value);
            if (zone.EntityId != zoneId || zone.SafeZoneBlockId != block.EntityId)
                throw new InvalidOperationException(
                    "the entry is zone " + zone.EntityId + " of block " + zone.SafeZoneBlockId
                );
            // Where vanilla puts a block's zone: on the block.
            zone.PositionAndOrientation = new MyPositionAndOrientation(block.WorldMatrix);
            bool enabled = zone.Enabled;
            if (zone.Enabled)
            {
                state.PendingPower = true;
                state.PendingSince = ClusterRuntime.LocalMilliseconds;
                state.PendingCreditMilliseconds = Math.Max(
                    0,
                    block.m_safeZoneManager.m_upkeepTime.TotalMilliseconds
                        - MySandboxGame.TotalGamePlayTimeInMilliseconds
                );
                zone.Enabled = false;
            }
            MyEntities.CreateFromObjectBuilderAndAdd(zone, fadeIn: false);
            block.OnSafeZoneChanged();
            if (Zone(block, zoneId) is MySafeZone restored)
                CheckSettings(
                    block,
                    restored,
                    (MyObjectBuilder_SafeZone)restored.GetObjectBuilder(),
                    "restore"
                );
            if (state.PendingPower)
                MySandboxGame.Static.Invoke(
                    () => Restore(block),
                    "safe zone awaiting native power"
                );
            MyLog.Default?.WriteLineAndConsole(
                "[ClusterPlugin] safe zone restored block="
                    + block.EntityId
                    + " zone="
                    + zoneId
                    + " enabled="
                    + enabled
            );
        }
        catch (Exception error)
        {
            // The block keeps its entry and its zone id, so a later save still carries the zone.
            MyLog.Default?.WriteLineAndConsole(
                "[ClusterPlugin] safe zone not restored block="
                    + block.EntityId
                    + " zone="
                    + zoneId
                    + ": "
                    + error.GetType().Name
                    + ": "
                    + error.Message
            );
        }
    }

    /// <summary>The restored zone is not switched on again. A client that kept it over the change (SE-3072) still shows
    /// it on.</summary>
    private static void StaysOff(MySafeZoneBlock block, State state, MySafeZone zone)
    {
        state.PendingPower = false;
        // Without a zone id the block took the zone away itself, and Removing has said so.
        if (block.m_safeZoneManager is { SafeZoneEntityId: not 0 } manager && Reports(block))
            Report(
                block,
                manager,
                "stays off",
                zone == null ? "the zone is gone" : OffReason(block, manager),
                block.OwnerId
            );
        if (zone != null)
            BlockZoneReplicas.Announce(zone, (MyObjectBuilder_SafeZone)zone.GetObjectBuilder());
    }

    private static bool CanSupplyRestoredZone(MySafeZoneBlock block)
    {
        var grid = block.CubeGrid;
        var distributor = grid.GridSystems.ResourceDistributor;
        var electricity = MyResourceDistributorComponent.ElectricityId;
        if (MyEntities.IsAsyncUpdateInProgress || !block.ResourceSink.IsPoweredByType(electricity))
            return false;
        distributor.ResourceStateByType(electricity, withRecompute: true, grid);
        if (!distributor.TryGetTypeIndex(ref electricity, out int type))
            return false;
        var groups = distributor.m_dataPerType[type].ElectricalDistributionGroups;
        int index = distributor.GetElectricalGroupIndex(ref electricity, grid);
        if (
            index < 0
            || index >= groups.Count
            || !groups[index].GridsEntityIds.Contains(grid.EntityId)
        )
            return false;
        var data = groups[index].SinkDataByPriority[
            MyResourceDistributorComponent.m_sinkSubtypeToPriority[block.ResourceSink.Group]
        ];
        // Native remaining capacity is already after higher-priority groups. Replace
        // this inactive bubble's standby demand in its actual native priority group;
        // no speculative load is applied to other live consumers during the check.
        double required =
            data.RequiredInput
            - block.ResourceSink.RequiredInputByType(electricity)
            + block.m_safeZoneManager.GetMaxPowerDrain();
        return data.IsAdaptible
            ? data.RemainingAvailableResource > 0
            : required <= data.RemainingAvailableResource + 1e-6;
    }

    private static MySafeZone Zone(MySafeZoneBlock block, long zoneId) =>
        MyEntities.TryGetEntityById(zoneId, out MySafeZone zone)
        && !zone.MarkedForClose
        && zone.SafeZoneBlockId == block.EntityId
            ? zone
            : null;
}
