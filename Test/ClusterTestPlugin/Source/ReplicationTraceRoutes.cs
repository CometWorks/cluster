using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.Replication;
using Sandbox.Game.Replication.StateGroups;
using VRage;
using VRage.Library.Collections;
using VRage.Network;
using VRage.Replication;

namespace ClusterTestPlugin;

/// <summary>What this node tells its clients of text panels and cockpits, their components and grids, and what they
/// confirm.</summary>
internal static class ReplicationTraceRoutes
{
    private record Row(
        DateTime At,
        string What,
        ulong Client,
        uint Id,
        string Type,
        long Entity,
        long Grid,
        string More
    );

    private static readonly List<Row> Rows = new();

    /// <summary>When a client confirmed a grid or a block last, by client and entity id; the block's with its grid.</summary>
    private static readonly Dictionary<(ulong, long), DateTime> GridReady = new();
    private static readonly Dictionary<
        (ulong, long),
        (long Grid, DateTime At, DateTime Sent)
    > BlockReady = new();

    /// <summary>When a block's create went out last.</summary>
    private static readonly Dictionary<(ulong, long), DateTime> BlockSent = new();
    private static bool m_patched;

    public static void Register()
    {
        // POST /replication-trace: starts it.
        TestRoutes.Add(
            "POST",
            "/replication-trace",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        if (!m_patched)
                            Patch();
                        m_patched = true;
                        return new { on = true };
                    })
                )
        );
        // GET /replication-trace?block= -> lines of this block, its component and the grids it was on, by time.
        TestRoutes.Add(
            "GET",
            "/replication-trace",
            context =>
            {
                long block = TestRoutes.Long(context, "block");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Lines(block)));
            }
        );
        // GET /replication-waits?client= -> {GRID: [[ms, ms]]}: for each grid the client confirmed, how long after it the
        // create of each of its blocks went out, below 0 if before it, and how long after that the block was confirmed.
        TestRoutes.Add(
            "GET",
            "/replication-waits",
            context =>
            {
                ulong client = (ulong)TestRoutes.Long(context, "client");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Waits(client)));
            }
        );
    }

    private static object Waits(ulong client)
    {
        lock (Rows)
            return BlockReady
                .Where(one =>
                    one.Key.Item1 == client && GridReady.ContainsKey((client, one.Value.Grid))
                )
                .GroupBy(one => one.Value.Grid)
                .ToDictionary(
                    grid => grid.Key.ToString(),
                    grid =>
                        grid.Select(one =>
                                new[]
                                {
                                    one.Value.Sent - GridReady[(client, grid.Key)],
                                    one.Value.At - one.Value.Sent,
                                }
                                    .Select(time => Math.Round(time.TotalMilliseconds))
                                    .ToArray()
                            )
                            .ToArray()
                );
    }

    private static void Patch()
    {
        var harmony = new Harmony("ClusterTestPlugin.replication-trace");
        void On(string method, string prefix) =>
            harmony.Patch(
                AccessTools.Method(typeof(MyReplicationServer), method)
                    ?? throw new MissingMethodException(method),
                prefix: new HarmonyMethod(typeof(ReplicationTraceRoutes), prefix)
                {
                    priority = Priority.First,
                }
            );
        On("SendReplicationCreate", nameof(Create));
        On("SendReplicationDestroy", nameof(Destroy));
        On("SendStreamingEntry", nameof(Data));
        On("ReplicableReady", nameof(Ready));
        harmony.Patch(
            AccessTools.Method(typeof(MyClient), nameof(MyClient.OnClientAcks)),
            prefix: new HarmonyMethod(typeof(ReplicationTraceRoutes), nameof(Acks))
        );
        // A block's own values, like its switch.
        foreach (
            (string method, string prefix) in new[]
            {
                (nameof(MyPropertySyncStateGroup.Serialize), nameof(Values)),
                (nameof(MyPropertySyncStateGroup.OnAck), nameof(ValuesArrived)),
            }
        )
            harmony.Patch(
                AccessTools.Method(typeof(MyPropertySyncStateGroup), method),
                prefix: new HarmonyMethod(typeof(ReplicationTraceRoutes), prefix)
            );
    }

    private static void Create(MyReplicationServer __instance, IMyReplicable obj, MyClient client)
    {
        if (obj is MyTerminalReplicable { Instance: { } block })
            lock (Rows)
                BlockSent[(client.State.EndpointId.Id.Value, block.EntityId)] = DateTime.UtcNow;
        Add(
            __instance,
            "create sent",
            obj,
            client.State.EndpointId.Id.Value,
            obj.GetParent() is { } parent
                ? $"parent {__instance.GetNetworkIdByObject(parent).Value} pending {client.Replicables.TryGetValue(parent, out var data) && data.IsPending}"
                : ""
        );
    }

    private static void Destroy(
        MyReplicationServer __instance,
        IMyReplicable obj,
        List<EndpointId> recipients
    )
    {
        foreach (EndpointId client in recipients)
            Add(__instance, "destroy sent", obj, client.Value, "");
    }

    private static void Data(
        MyReplicationServer __instance,
        MyClient client,
        MyStateDataEntry entry
    ) =>
        Add(
            __instance,
            "data",
            entry.Group.Owner,
            client.State.EndpointId.Id.Value,
            entry.Group.IsProcessingForClient(client.State.EndpointId).ToString()
        );

    private static void Values(
        MyPropertySyncStateGroup __instance,
        BitStream stream,
        MyClientInfo forClient,
        byte packetId
    )
    {
        if (
            stream.Writing
            && __instance.Owner is MyTerminalReplicable { Instance: MyTextPanel }
            && MyMultiplayer.ReplicationLayer is MyReplicationServer server
        )
            Add(
                server,
                "values sent",
                __instance.Owner,
                forClient.EndpointId.Id.Value,
                $"packet {packetId}, ids started anew {s_resets}"
            );
    }

    /// <summary>How often a client had confirmed none of the last 250 packets, so the next ones got other ids.</summary>
    private static int s_resets;

    private static void Acks(MyClient __instance)
    {
        if (__instance.m_waitingForReset)
            s_resets++;
    }

    private static void ValuesArrived(
        MyPropertySyncStateGroup __instance,
        MyClientStateBase forClient,
        byte packetId,
        bool delivered
    )
    {
        if (
            __instance.Owner is MyTerminalReplicable { Instance: MyTextPanel }
            && MyMultiplayer.ReplicationLayer is MyReplicationServer server
        )
            Add(
                server,
                "values arrived",
                __instance.Owner,
                forClient.EndpointId.Id.Value,
                $"{delivered}, packet {packetId}, ids started anew {s_resets}"
            );
    }

    private static void Ready(MyReplicationServer __instance, MyPacket packet)
    {
        BitStream stream = packet.BitStream;
        long position = stream.BitPosition;
        NetworkId id = stream.ReadNetworkId();
        bool loaded = stream.ReadBool();
        stream.SetBitPositionRead(position);
        if (__instance.GetObjectByNetworkId(id) is IMyReplicable obj)
        {
            lock (Rows)
                if (loaded && obj is MyCubeGridReplicable { Instance: { } grid })
                    GridReady[(packet.Sender.Id.Value, grid.EntityId)] = DateTime.UtcNow;
                else if (
                    loaded
                    && obj is MyTerminalReplicable { Instance: { } block }
                    && BlockSent.TryGetValue(
                        (packet.Sender.Id.Value, block.EntityId),
                        out DateTime sent
                    )
                )
                    BlockReady[(packet.Sender.Id.Value, block.EntityId)] = (
                        block.CubeGrid.EntityId,
                        DateTime.UtcNow,
                        sent
                    );
            Add(__instance, "ready", obj, packet.Sender.Id.Value, $"loaded {loaded}");
        }
        else
            lock (Rows)
                Rows.Add(
                    new(
                        DateTime.UtcNow,
                        "ready",
                        packet.Sender.Id.Value,
                        id.Value,
                        "none here",
                        0,
                        0,
                        $"loaded {loaded}"
                    )
                );
    }

    private static void Add(
        MyReplicationServer server,
        string what,
        IMyReplicable obj,
        ulong client,
        string more
    )
    {
        MyCubeBlock block = obj switch
        {
            MyTerminalReplicable one => one.Instance,
            MyEventProxyEntityComponentReplicable part => part.Instance?.Entity as MyCubeBlock,
            _ => null,
        };
        MyCubeGrid grid = (obj as MyCubeGridReplicable)?.Instance ?? block?.CubeGrid;
        if (grid == null || (block is not (null or MyTextPanel or MyCockpit)))
            return;
        lock (Rows)
            Rows.Add(
                new(
                    DateTime.UtcNow,
                    what,
                    client,
                    server.GetNetworkIdByObject(obj).Value,
                    obj.GetType().Name,
                    block?.EntityId ?? grid.EntityId,
                    grid.EntityId,
                    more
                )
            );
    }

    private static string[] Lines(long block)
    {
        lock (Rows)
        {
            HashSet<long> grids = Rows.Where(row => row.Entity == block)
                .Select(row => row.Grid)
                .ToHashSet();
            HashSet<uint> ids = Rows.Where(row => row.Entity == block || grids.Contains(row.Entity))
                .Select(row => row.Id)
                .ToHashSet();
            // A grid's data is asked for in every frame until it is there: the first and the last of each run of these.
            var rows = Rows.Where(row => ids.Contains(row.Id)).ToList();
            return rows.Where(
                    (row, i) =>
                        row.What != "data"
                        || i == 0
                        || i == rows.Count - 1
                        || (rows[i - 1].What, rows[i - 1].Id, rows[i - 1].More)
                            != (row.What, row.Id, row.More)
                        || (rows[i + 1].What, rows[i + 1].Id, rows[i + 1].More)
                            != (row.What, row.Id, row.More)
                )
                .Select(row =>
                    $"{row.At:HH:mm:ss.fff} {row.What} client={row.Client} id={row.Id} {row.Type} entity={row.Entity} grid={row.Grid} {row.More}"
                )
                .ToArray();
        }
    }
}
