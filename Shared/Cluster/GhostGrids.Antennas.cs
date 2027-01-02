using System;
using System.Collections.Generic;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using VRage.Game.Entity;

namespace ClusterPlugin;

/// <summary>
/// SE-3479: the antennas of a ghost relay. A node finds who reaches whom by walking from receiver to receiver
/// (MyAntennaSystem.GetAllRelayedBroadcasters), for programmable blocks, remote access and remote control alike. An antenna
/// switches itself on and looks for others in its own updates, which a ghost never gets, and the antenna of a ghost
/// takes the place of the proxy antenna that did both (<see cref="AntennaGraphService"/>). So this does it for the ghosts,
/// as often as for a proxy antenna near this node's units.
///
/// Whether an antenna is on comes from the antenna graph, where its node lists only those that work and broadcast: a
/// ghost has no power system of its own. Its radius comes from there as well.
///
/// A laser antenna of a ghost stays out of the antenna system. Its state machine doesn't run here, and the far end of
/// its link needs the facts the graph has (<see cref="ClusterLaserLink"/>), which it gets for a proxy only. So the laser
/// proxy stays beside the ghost, and <see cref="JoinLaserProxy"/> makes it an antenna of the ghost's grid.
/// </summary>
internal static partial class GhostGrids
{
    /// <summary>How long (ms) at most an antenna that isn't in the graph stays as it was after its unit left this node: the
    /// graph lacks it from this node's last report until the new node's first. Once the new node has listed it, it is off
    /// when it isn't in the graph. The new node reports it at once and the authority publishes every 5 s, so this is enough
    /// for two of them.</summary>
    private const long AntennaHandoverMs = 12_000,
        LaserHoldMs = 30_000;

    private static readonly List<MyDataReceiver> m_ghostReceivers = new();

    /// <summary>Game thread, every frame for each ghost: switches its antennas and refreshes what they receive when it is due.</summary>
    private static void TickAntennas(Ghost ghost)
    {
        MyCubeGrid grid = ghost.Entity;
        if (ghost.AntennasOf == grid && (m_frame + ghost.Phase) % m_antennaFrames != 0)
            return;
        ghost.AntennasOf = grid;
        if (grid?.GridSystems?.RadioSystem is not { } radio || radio.Broadcasters.Count == 0)
            return;
        bool leaving =
            ghost.LeftMs != 0 && Environment.TickCount64 - ghost.LeftMs < AntennaHandoverMs;
        m_ghostReceivers.Clear();
        foreach (MyDataBroadcaster broadcaster in radio.Broadcasters)
        {
            // The antenna of a character in a seat is the character's.
            if (broadcaster.Entity is not MyCubeBlock block)
                continue;
            bool? on = AntennaGraphService.IsOn(block.EntityId, out AntennaGraphEntry elsewhere);
            if (elsewhere != null && leaving)
                ghost.AntennasListed.Add(block.EntityId);
            if (on == null && leaving && !ghost.AntennasListed.Contains(block.EntityId))
                on = broadcaster is MyRadioBroadcaster { Enabled: true };
            if (broadcaster is MyRadioBroadcaster own)
            {
                // Parsed already, when the graph was applied.
                if (elsewhere is { IsLaser: false })
                    own.BroadcastRadius = AntennaGraphCodec
                        .ReadBuilderShared(elsewhere)
                        .BroadcastRadius;
                own.Enabled = on == true;
            }
            else if (block is MyLaserAntenna laser && !HoldsLink(ghost, laser, leaving, elsewhere))
                LeaveAntennaSystem(laser, broadcaster);
            if (broadcaster.Receiver is not { } receiver)
                continue;
            receiver.Enabled =
                broadcaster is MyRadioBroadcaster
                    ? on == true
                    : IsRegisteredLaser(block.EntityId, broadcaster);
            m_ghostReceivers.Add(receiver);
        }
        // After all of them are switched: each finds the others.
        foreach (MyDataReceiver receiver in m_ghostReceivers)
            receiver.UpdateBroadcastersInRange();
        m_ghostReceivers.Clear();
        // The refresh dropped the laser proxies of the group.
        HashSet<MyDataBroadcaster> group = new();
        MyAntennaSystem.GetCubeGridGroupBroadcasters(grid, group);
        foreach (MyDataBroadcaster member in group)
            if (
                member is MyLaserBroadcaster
                && MyAntennaSystem.Static.LaserAntennas.TryGetValue(
                    member.AntennaEntityId,
                    out MyLaserBroadcaster proxy
                )
                && proxy.Receiver is { } far
            )
                JoinLaserProxy(far);
    }

    /// <summary>A laser antenna turns and links again on its new node, which takes seconds. Until then the one here holds the
    /// link. The first report from there still has the state from before the move. An antenna that links again is never idle
    /// and keeps its target: otherwise somebody has ended the link.</summary>
    private static bool HoldsLink(
        Ghost ghost,
        MyLaserAntenna laser,
        bool leaving,
        AntennaGraphEntry elsewhere
    )
    {
        if (ghost.LeftMs == 0 || laser.State != MyLaserAntenna.StateEnum.connected)
            return false;
        if (
            elsewhere != null
            && (
                elsewhere.LaserState == (byte)MyLaserAntenna.StateEnum.idle
                || elsewhere.LaserTargetId != (laser.TargetId ?? 0)
            )
        )
            return false;
        bool linked =
            elsewhere == null
            || elsewhere.LaserState == (byte)MyLaserAntenna.StateEnum.connected
                && elsewhere.LaserRotationFinished;
        return leaving || !linked && Environment.TickCount64 - ghost.LeftMs < LaserHoldMs;
    }

    /// <summary>The laser antenna was simulated here. Its proxy takes its place once the graph has it from the new node.</summary>
    private static void LeaveAntennaSystem(MyLaserAntenna laser, MyDataBroadcaster broadcaster)
    {
        if (IsRegisteredLaser(laser.EntityId, broadcaster))
            MyAntennaSystem.Static.RemoveLaser(laser.EntityId);
    }

    /// <summary>False when the entry under the laser antenna's id is that of its proxy, or there is none.</summary>
    internal static bool IsRegisteredLaser(long id, MyDataBroadcaster broadcaster) =>
        MyAntennaSystem.Static?.LaserAntennas.TryGetValue(id, out MyLaserBroadcaster entry) == true
        && ReferenceEquals(entry, broadcaster);

    /// <summary>Game thread: the grid is simulated again. Its antennas are switched as their own updates would have left
    /// them: from now on they only follow a change of power or of a setting.</summary>
    private static void StartAntennas(MyCubeGrid grid)
    {
        if (grid.GridSystems?.RadioSystem is not { } radio)
            return;
        foreach (MyDataBroadcaster broadcaster in radio.Broadcasters)
        {
            if (broadcaster.Entity is not MyCubeBlock block)
                continue;
            if (broadcaster is MyRadioBroadcaster own)
                own.Enabled =
                    block.IsWorking
                    && (block is not MyRadioAntenna antenna || antenna.EnableBroadcasting);
            if (broadcaster.Receiver is { } receiver)
                receiver.Enabled = block.IsWorking;
            // One that hasn't run yet registers itself in its first update.
            if (
                block is MyLaserAntenna { m_onceUpdated: true }
                && broadcaster is MyLaserBroadcaster laser
                && grid.Physics != null
                && !IsRegisteredLaser(block.EntityId, laser)
            )
                MyAntennaSystem.Static.AddLaser(block.EntityId, laser);
        }
    }

    /// <summary>
    /// After a receiver or a ghost's antennas were refreshed: the proxy of a laser antenna whose grid stands here as a
    /// ghost and the radio antennas of that grid find each other, as the antennas of one grid do. Without it a link that
    /// comes in by laser ends at the proxy.
    /// </summary>
    internal static void JoinLaserProxy(MyDataReceiver receiver)
    {
        if (
            !Any
            || receiver.Entity is not MyProxyAntenna { Active: true } proxy
            || proxy.Broadcaster is not MyLaserBroadcaster own
            || MyEntities.GetEntityById(proxy.AntennaEntityId) is not MyLaserAntenna laser
            || !IsGhost(laser)
        )
            return;
        HashSet<MyDataBroadcaster> group = new();
        MyAntennaSystem.GetCubeGridGroupBroadcasters(laser.CubeGrid, group);
        foreach (MyDataBroadcaster radio in group)
        {
            if (radio is not MyRadioBroadcaster { Enabled: true })
                continue;
            receiver.BroadcastersInRange.Add(radio);
            if (radio.Receiver is not { Enabled: true } other)
                continue;
            own.ReceiversInRange.Add(other);
            other.BroadcastersInRange.Add(own);
            radio.ReceiversInRange.Add(receiver);
        }
    }
}
