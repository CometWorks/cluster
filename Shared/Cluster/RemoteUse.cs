using System.Collections.Generic;
using System.Linq;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Replication;
using Sandbox.Game.World;
using VRage.Network;

namespace ClusterPlugin;

/// <summary>Game-thread snapshot of vanilla's remote terminal/camera pins and remote controllers.
/// No lease: closing the UI, releasing control or disconnecting removes presence on the next pass.</summary>
internal static class RemoteUse
{
    internal static bool BlocksProfiling(IEnumerable<long> grids)
    {
        var ids = grids.ToHashSet();
        if (MyMultiplayer.Static?.ReplicationLayer is not MyReplicationServer server)
            return false;
        return server.m_clientStates.Values.Any(client =>
                client
                    .PermanentReplicables.Keys.OfType<MyCubeGridReplicable>()
                    .Any(pin => pin.Instance != null && ids.Contains(pin.Instance.EntityId))
            ) || RemotePullService.WaitingUsers().Any(p => ids.Contains(p.Entity));
    }

    /// <summary>
    /// SE-2941: the units this node simulates that a client here uses from afar (a pinned terminal or camera, a remote
    /// control) while its body is elsewhere. A unit is kept here by summoning it again while the use lasts
    /// (OfflineUnitService). Game thread.
    /// </summary>
    internal static HashSet<long> CaptureUnits()
    {
        var units = new HashSet<long>();
        if (
            !UnitService.HasUnits
            || MyMultiplayer.Static?.ReplicationLayer is not MyReplicationServer server
        )
            return units;
        HashSet<long> owned = UnitService.Owned().Select(x => x.Unit).ToHashSet();
        foreach (var pair in server.m_clientStates)
        {
            MySession.Static.Players.TryGetPlayerBySteamId(pair.Key.Id.Value, out MyPlayer player);
            // SE-3034: a body on foot is at home on the unit it stands on. Its top parent is the body itself, so
            // the respawn screen's preview pin of the station a player had just spawned on read as a remote use.
            long home =
                player?.Character is not { } body ? 0
                : ClusterConfig.GetBool("control.ignoreLateRespawn")
                    ? CharacterUnits.CarrierOf(body)
                : UnitService.UnitOf(body.GetTopMostParent()?.EntityId ?? 0);
            void Add(long grid)
            {
                long unit = UnitService.UnitOf(grid);
                if (unit != 0 && unit != home && owned.Contains(unit))
                    units.Add(unit);
            }
            foreach (var pin in pair.Value.PermanentReplicables.Keys)
                if (pin is MyCubeGridReplicable grid && grid.Instance != null)
                    Add(grid.Instance.EntityId);
            Add(player?.Controller?.ControlledEntity?.Entity?.GetTopMostParent()?.EntityId ?? 0);
        }
        return units;
    }
}
