using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.Network;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// lobbySpawn=v1, regular node, game thread: the respawn block on the lobby station that guests land at
/// (<see cref="LobbySpawnPolicy"/>). The node that owns the lobby station's partition watches the station's respawn
/// blocks (Custom Data, working state, blocks added or removed) and re-evaluates the choice only when one of them
/// changes. The current state reaches the Gateway with every liveness heartbeat (<see cref="LobbySpawn"/>).
/// </summary>
internal static partial class AdminSafeZones
{
    internal sealed record LobbySpawnReport(long GridId, long MoveRevision, LobbySpawnState Spawn);

    /// <summary>Null unless this node owns the lobby station.</summary>
    internal static volatile LobbySpawnReport LobbySpawn;

    private static MyCubeGrid s_spawnGrid;
    private static long s_spawnMoveRevision;
    private static readonly HashSet<MyTerminalBlock> s_spawnBlocks = [];
    private static bool s_spawnDirty;
    private static long s_spawnChosen;

    /// <summary>The chosen block's spawn pose, or null when the lobby has no landing on this node.</summary>
    private static MatrixD? LobbySpawnPose(long grid)
    {
        if (
            s_spawnGrid?.EntityId != grid
            || s_spawnChosen == 0
            || !MyEntities.TryGetEntityById(s_spawnChosen, out MyTerminalBlock block)
            || block.MarkedForClose
            || !block.IsWorking
            || RespawnOf(block) is not { } respawn
        )
            return null;
        return respawn.GetSpawnPosition();
    }

    private static MyRespawnComponent RespawnOf(MyCubeBlock block) =>
        block?.Components.Get<MyEntityRespawnComponentBase>() as MyRespawnComponent;

    /// <summary>
    /// Follows the lobby station while this node owns it: attaches to a newly bound or arriving station and detaches
    /// when the lobby moves, is replaced, or its partition is handed over or closed.
    /// </summary>
    private static void TrackLobbySpawn(Lobby lobby)
    {
        MyCubeGrid grid = null;
        if (
            lobby != null
            && MyEntities.TryGetEntityById(lobby.Grid, out MyCubeGrid found)
            && !found.MarkedForClose
            && !ClusterRuntime.IsFrozen(found.EntityId)
            && ClusterControlServer.OwnedGeneration(
                ClusterControlServer.StandingPartitionOfEntity(found.EntityId)
            ) != 0
        )
            grid = found;
        if (grid != s_spawnGrid)
        {
            DetachLobbySpawn();
            if (grid != null)
                AttachLobbySpawn(grid);
        }
        if (grid == null)
            return;
        if (s_spawnDirty || lobby.MoveRevision != s_spawnMoveRevision || LobbySpawn == null)
        {
            s_spawnDirty = false;
            s_spawnMoveRevision = lobby.MoveRevision;
            var spawn = EvaluateLobbySpawn(s_spawnBlocks);
            long chosen = spawn.Block?.EntityId ?? 0;
            if (chosen != s_spawnChosen)
                s_nextPadProbe = 0; // Recompute the landing now rather than on the next probe.
            s_spawnChosen = chosen;
            LobbySpawn = new(grid.EntityId, lobby.MoveRevision, spawn);
        }
    }

    /// <summary>The selection for a station's respawn blocks, also answered when the lobby is set.</summary>
    internal static LobbySpawnState EvaluateLobbySpawn(MyCubeGrid grid) =>
        EvaluateLobbySpawn(
            grid.GetFatBlocks().OfType<MyTerminalBlock>().Where(block => RespawnOf(block) != null)
        );

    private static LobbySpawnState EvaluateLobbySpawn(IEnumerable<MyTerminalBlock> blocks) =>
        LobbySpawnPolicy.Select(
            blocks.Where(block => !block.MarkedForClose).Select(DescribeSpawnBlock)
        );

    private static LobbySpawnBlockState DescribeSpawnBlock(MyTerminalBlock block)
    {
        var id = block.BlockDefinition.Id;
        string type = id.TypeId.ToString();
        const string prefix = "MyObjectBuilder_";
        if (type.StartsWith(prefix))
            type = type.Substring(prefix.Length);
        string fault =
            block.IsWorking ? null
            : !block.IsFunctional ? "damaged"
            : block is MyFunctionalBlock { Enabled: false } ? "off"
            : "unpowered";
        return new(
            block.EntityId,
            block.DisplayNameText ?? "",
            type + "/" + id.SubtypeName,
            block.IsWorking,
            LobbySpawnPolicy.IsMarked(block.CustomData),
            fault
        );
    }

    private static void AttachLobbySpawn(MyCubeGrid grid)
    {
        s_spawnGrid = grid;
        // The ModAPI events: the publicized game assemblies expose each event's backing field under the same name.
        ((IMyCubeGrid)grid).OnBlockAdded += SpawnBlockAdded;
        ((IMyCubeGrid)grid).OnBlockRemoved += SpawnBlockRemoved;
        ((IMyEntity)grid).OnMarkForClose += SpawnGridClosing;
        foreach (var block in grid.GetFatBlocks())
            WatchSpawnBlock(block);
        s_spawnDirty = true;
    }

    private static void DetachLobbySpawn()
    {
        if (s_spawnGrid != null)
        {
            ((IMyCubeGrid)s_spawnGrid).OnBlockAdded -= SpawnBlockAdded;
            ((IMyCubeGrid)s_spawnGrid).OnBlockRemoved -= SpawnBlockRemoved;
            ((IMyEntity)s_spawnGrid).OnMarkForClose -= SpawnGridClosing;
        }
        foreach (var block in s_spawnBlocks)
            UnwatchSpawnBlock(block);
        s_spawnBlocks.Clear();
        s_spawnGrid = null;
        s_spawnChosen = 0;
        s_spawnDirty = false;
        LobbySpawn = null;
    }

    private static void WatchSpawnBlock(MyCubeBlock block)
    {
        if (
            block is not MyTerminalBlock terminal
            || RespawnOf(block) == null
            || !s_spawnBlocks.Add(terminal)
        )
            return;
        ((IMyCubeBlock)terminal).IsWorkingChanged += SpawnBlockWorkingChanged;
        ((IMyTerminalBlock)terminal).CustomDataChanged += SpawnBlockTextChanged;
        ((IMyTerminalBlock)terminal).CustomNameChanged += SpawnBlockTextChanged;
        s_spawnDirty = true;
    }

    private static void UnwatchSpawnBlock(MyTerminalBlock block)
    {
        ((IMyCubeBlock)block).IsWorkingChanged -= SpawnBlockWorkingChanged;
        ((IMyTerminalBlock)block).CustomDataChanged -= SpawnBlockTextChanged;
        ((IMyTerminalBlock)block).CustomNameChanged -= SpawnBlockTextChanged;
    }

    // One instance each, so unsubscribing removes exactly what was added.
    private static readonly Action<IMySlimBlock> SpawnBlockAdded = slim =>
        WatchSpawnBlock(slim?.FatBlock as MyCubeBlock);
    private static readonly Action<IMySlimBlock> SpawnBlockRemoved = OnSpawnBlockRemoved;
    private static readonly Action<IMyCubeBlock> SpawnBlockWorkingChanged = _ =>
        s_spawnDirty = true;
    private static readonly Action<IMyTerminalBlock> SpawnBlockTextChanged = _ =>
        s_spawnDirty = true;
    private static readonly Action<IMyEntity> SpawnGridClosing = grid =>
    {
        if (ReferenceEquals(grid, s_spawnGrid))
            DetachLobbySpawn();
    };

    private static void OnSpawnBlockRemoved(IMySlimBlock slim)
    {
        if (slim?.FatBlock is MyTerminalBlock terminal && s_spawnBlocks.Remove(terminal))
        {
            UnwatchSpawnBlock(terminal);
            s_spawnDirty = true;
        }
    }

    /// <summary>
    /// A guest approved while dead was never shown the respawn screen (the guest path answers instead). Tell the client
    /// its respawn failed so it asks again: vanilla then answers as the world settings say, with the respawn screen or
    /// an automatic respawn. A living body is left alone; the guest path no longer moves it.
    /// </summary>
    private static void ReleaseApprovedGuests()
    {
        while (MyPlayerCollectionPatch.ReleasedGuests.TryDequeue(out ulong client))
        {
            if (MyPlayerCollectionPatch.AccessLobbyFor(client) != null)
                continue;
            var player = MySession.Static.Players.GetPlayerById(new MyPlayer.PlayerId(client, 0));
            if (
                player?.Identity == null
                || player.Character is { IsDead: false }
                || player.SavedCharacters.Any(saved => !saved.IsDead)
            )
                continue;
            MyMultiplayer.RaiseStaticEvent(
                (IMyEventOwner s) => MyPlayerCollection.OnRespawnRequestFailure,
                0,
                new EndpointId(client)
            );
        }
    }
}
