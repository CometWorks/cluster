using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using HarmonyLib;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Replication;
using VRage.Network;

namespace ClusterPlugin;

/// <summary>
/// SE-3200: what a node has sent to a client that leaves it, and the client hasn't confirmed yet, stays with the client as
/// well (<see cref="ClientReplicableState.IsOpen"/>). The next node takes each object over when the client's own message
/// comes that it has loaded it: the ids are the same there. Until then the grid stands on the screen as it is.
/// <para>
/// The relay numbers these messages of a client, whichever node it is on, and gives the latest to a node just before it
/// attaches the client there (gateway-rs, nodelink.rs ReadyLog). A node counts on from there, so the view that leaves it
/// says which message it has handled last, and only later ones count for that view. One about an earlier copy of an object
/// is not among them, unless the node took the object away before the message came: that is <see cref="Doubtful"/>.
/// </para>
/// A client doesn't say that it failed to load something. An object without a message goes and is sent again once the client
/// has confirmed nothing for <see cref="QuietMs"/>, not counting the time in which it is silent altogether.
/// </summary>
internal static partial class KeptView
{
    private const long QuietMs = 10_000;

    /// <summary>On this channel the relay sends the messages from before an attach.</summary>
    internal const byte ReadyLogChannel = 255;

    /// <summary>The relay's list for a client that is attached here, and the number of the last message handled here.</summary>
    private sealed class ReadyLog
    {
        public ulong Id;
        public uint At;
        public uint[] Latest; // up to the attach
    }

    private static readonly ConcurrentDictionary<ulong, ReadyLog> ReadyLogs = new();

    /// <summary>The objects that were taken from a client before it had confirmed them. If the same id is given to it again,
    /// the next message about it may still be about the earlier copy. Not any more once the client has confirmed something
    /// that was sent after the removal: it handles both in that order, and sends nothing about a copy that is gone. However
    /// long it takes.</summary>
    private sealed class Doubts
    {
        // When each was taken away, and what the client was sent since: in one order.
        private readonly Dictionary<(ulong Client, uint Id), long> m_taken = new(),
            m_sent = new();
        private long m_order;

        public List<ulong> Clients => m_taken.Keys.Select(one => one.Client).Distinct().ToList();

        public List<uint> Of(ulong client) =>
            m_taken.Keys.Where(one => one.Client == client).Select(one => one.Id).ToList();

        public bool Has(ulong client, uint id) => m_taken.ContainsKey((client, id));

        public void Taken(ulong client, uint id)
        {
            m_taken[(client, id)] = ++m_order;
            m_sent.Remove((client, id));
        }

        public void Sent(ulong client, uint id)
        {
            if (!Has(client, id) && m_taken.Keys.Any(one => one.Client == client))
                m_sent[(client, id)] = ++m_order;
        }

        public void Ready(ulong client, uint id)
        {
            if (m_sent.TryGetValue((client, id), out long sent))
                Forget(client, sent);
        }

        public void Forget(ulong client, long until = long.MaxValue)
        {
            foreach (var kept in new[] { m_taken, m_sent })
            foreach ((var one, long at) in kept)
                if (one.Client == client && at <= until)
                    kept.Remove(one);
        }
    }

    private static readonly Doubts Doubtful = new();

    // ================================================================== the node the client leaves

    /// <summary>The client gets it, or has it, but hasn't said so.</summary>
    private static bool MayHave(MyReplicationServer server, MyClient client, IMyReplicable one) =>
        one is not MyCharacterReplicable
        && SentWhole(server, client, client.State.EndpointId, one)
        && !Doubtful.Has(client.State.EndpointId.Id.Value, server.GetNetworkIdByObject(one).Value);

    internal static void Taken(MyReplicationServer server, MyClient client, IMyReplicable one)
    {
        if (client.Replicables.TryGetValue(one, out var data) && data.IsPending)
            Doubtful.Taken(
                client.State.EndpointId.Id.Value,
                server.GetNetworkIdByObject(one).Value
            );
    }

    /// <summary>The client is told of a new object.</summary>
    internal static void Sent(ulong client, uint id) => Doubtful.Sent(client, id);

    /// <summary>With the view of a client that leaves.</summary>
    internal static void WriteReady(ulong client, ClientHandoverState state)
    {
        if (ReadyLogs.TryGetValue(client, out ReadyLog log))
            (state.ReadyLog, state.ReadyAt) = (log.Id, log.At);
        state.Doubtful = Doubtful.Of(client);
    }

    // ================================================================== the node it comes to

    /// <summary>Link thread, before the attach: [id of the list, 8 bytes][number of the last message, 4][ids, 4 each].</summary>
    internal static void OnReadyLog(ulong client, ReadOnlySpan<byte> payload) =>
        ReadyLogs[client] = new ReadyLog
        {
            Id = BinaryPrimitives.ReadUInt64LittleEndian(payload),
            At = BinaryPrimitives.ReadUInt32LittleEndian(payload[8..]),
            Latest = MemoryMarshal.Cast<byte, uint>(payload[12..]).ToArray(),
        };

    /// <summary>Link thread.</summary>
    internal static void Detached(ulong client) => ReadyLogs.TryRemove(client, out _);

    /// <summary>The messages of <paramref name="latest"/>, the last of which is number <paramref name="last"/>, that came
    /// after number <paramref name="handled"/>.</summary>
    internal static uint[] Later(uint[] latest, uint last, uint handled) =>
        last <= handled ? [] : latest[^(int)Math.Min(last - handled, (uint)latest.Length)..];

    /// <summary>The client has arrived with its view. Its own messages come only after that.</summary>
    internal static void TakeReady(ulong client, ClientHandoverState state)
    {
        Doubtful.Forget(client);
        foreach (uint id in state.Doubtful)
            Doubtful.Taken(client, id);
        ReadyLogs.TryGetValue(client, out ReadyLog log);
        uint[] latest = log?.Latest;
        if (!Views.TryGetValue(client, out View view))
            return;
        int open = view.ByKey.Values.Count(held => held.State.IsOpen);
        if (open == 0)
            return;
        bool known = latest != null && log.Id == state.ReadyLog;
        uint[] later = known ? Later(latest, log.At, state.ReadyAt) : [];
        int confirmed = later.Count(view.Confirm);
        Log(
            $"kept_view_ready client={client} open={open} confirmed={confirmed} messages={later.Length} listBytes={(latest?.Length ?? 0) * 4} known={known} missed={(known ? log.At - state.ReadyAt - later.Length : 0)}"
        );
    }

    /// <summary>The client says that it has loaded an object, or failed to. True: it is one that is held for it here.</summary>
    internal static bool Ready(ulong client, uint id, bool loaded)
    {
        if (ReadyLogs.TryGetValue(client, out ReadyLog log))
            log.At++;
        Doubtful.Ready(client, id);
        return loaded && Views.TryGetValue(client, out View view) && view.Confirm(id);
    }

    private static void TickDoubtful()
    {
        foreach (ulong client in Doubtful.Clients)
            if (!TryClient(Server(), client, out _))
                Doubtful.Forget(client);
    }

    private sealed partial class View
    {
        /// <summary>Confirmed since the last tick, a grid before its parts.</summary>
        public readonly Queue<ulong> Loaded = new();
        private long m_quietMs,
            m_packetMs,
            m_checkedMs;
        private byte m_packet;

        public bool Confirm(uint id)
        {
            if (
                !Ids.TryGetValue(id, out ulong key)
                || !ByKey.TryGetValue(key, out Held held)
                || held.State.NetworkId != id
                || !held.State.IsOpen
            )
                return false;
            m_quietMs = 0;
            // A client loads a part only into its grid.
            foreach (ulong one in new[] { held.State.RootKey, key })
                if (ByKey.TryGetValue(one, out Held loaded) && loaded.State.IsOpen)
                {
                    loaded.State.IsOpen = false;
                    Loaded.Enqueue(one);
                }
            return true;
        }

        /// <summary>What the client will not confirm any more. <paramref name="packet"/> changes with every
        /// update from the client.</summary>
        public List<Held> NeverLoaded(byte packet, long now)
        {
            List<Held> never = new();
            if (packet != m_packet)
                (m_packet, m_packetMs) = (packet, now);
            if (now - m_checkedMs < 250)
                return never;
            if (now - m_packetMs < 1000)
                m_quietMs += Math.Min(now - m_checkedMs, 1000);
            m_checkedMs = now;
            foreach (Held held in ByKey.Values)
            {
                if (held.State.IsOpen && m_quietMs > QuietMs)
                    never.Add(held);
                // What waits for the client doesn't run out, nor what hangs under it.
                if (
                    held.Asked && held.State.IsOpen
                    || ByKey.GetValueOrDefault(held.State.RootKey)
                        is { Asked: true, State.IsOpen: true }
                )
                    held.Deadline = Math.Max(held.Deadline, KeptView.Deadline);
            }
            return never;
        }
    }

    /// <summary>Node self-test: when a message about an object can no longer be about a copy that was taken away.</summary>
    internal static bool DoubtEnds()
    {
        const ulong client = 1,
            other = 2;
        Doubts doubts = new();
        doubts.Sent(client, 5);
        doubts.Taken(client, 7);
        doubts.Taken(other, 7);
        doubts.Sent(client, 7); // the new copy
        doubts.Sent(client, 8);
        doubts.Taken(client, 9);
        doubts.Sent(client, 10);
        doubts.Ready(client, 5);
        doubts.Ready(client, 7);
        bool waits = doubts.Of(client).SequenceEqual([7U, 9U]);
        doubts.Ready(client, 8);
        bool first = doubts.Of(client).SequenceEqual([9U]);
        doubts.Ready(client, 10);
        return waits && first && doubts.Of(client).Count == 0 && doubts.Has(other, 7);
    }

    /// <summary>Node self-test.</summary>
    internal static bool TakesConfirmed()
    {
        ulong grid = StableNetworkIds.KeyOfGrid(42),
            other = StableNetworkIds.KeyOfGrid(43);
        View view = new();
        void Add(uint id, ulong key, ulong root) =>
            view.Add(
                new ClientReplicableState
                {
                    NetworkId = id,
                    Key = key,
                    RootKey = root,
                    Groups = 2,
                    IsOpen = true,
                },
                0
            );
        Add(1, grid, grid);
        Add(2, 7, grid);
        Add(3, 8, grid);
        Add(4, other, other);
        bool part =
            view.Confirm(2)
            && view.Loaded.SequenceEqual([grid, 7UL])
            && !view.Confirm(2)
            && !view.Confirm(1)
            && !view.Confirm(99)
            // A state group's id is not the object's.
            && !view.Confirm(StableNetworkIds.IdOf(StableNetworkIds.GroupKey(other, 0)));
        // The other part and the other grid: nothing for 10 s, while the client is there.
        int Never(long from, long to, bool sends)
        {
            int never = 0;
            for (long now = from; now <= to; now += 500)
                never = view.NeverLoaded((byte)(sends ? now / 500 : 1), now).Count;
            return never;
        }
        bool silent = Never(1_000_000, 1_060_000, false) == 0;
        bool waits = Never(1_060_500, 1_068_000, true) == 0;
        bool ends = Never(1_068_500, 1_075_000, true) == 2;
        return part && silent && waits && ends;
    }

    private static void TickLoaded(
        MyReplicationServer server,
        ulong clientId,
        MyClient client,
        View view,
        long now
    )
    {
        while (view.Loaded.TryDequeue(out ulong key))
            if (view.ByKey.TryGetValue(key, out Held held))
                Give(held.State);
        foreach (Held held in view.NeverLoaded(client.m_lastProcessedClientPacketId, now))
        {
            ClientReplicableState state = held.State;
            if (!view.ByKey.ContainsKey(state.Key))
                continue;
            Count("neverLoaded");
            if (state.Key == state.RootKey)
            {
                Log($"kept_view_not_confirmed client={clientId} networkId={state.NetworkId}");
                // From here on as a grid that the client may have in part: it goes just before this node's copy is sent.
                (state.IsOpen, state.Groups) = (false, ClientReplicableState.NotConfirmed);
            }
            else
                DestroyHeld(server, clientId, view, state.Key, "never loaded");
            Give(state);
        }

        void Give(ClientReplicableState state)
        {
            if (
                server.GetObjectByNetworkId(new NetworkId(state.NetworkId))
                    is not IMyReplicable here
                || StableNetworkIds.KeyOf(here) != state.Key
            )
                return;
            if (state.Key == state.RootKey)
                server.RefreshReplicable(here, client.State.EndpointId, client);
            else if (here.GetParent() is { } parent && client.Replicables.ContainsKey(parent))
                server.AddForClient(here, client.State.EndpointId, client, true);
        }
    }
}

[HarmonyPatch(typeof(MyReplicationServer), "RemoveClientReplicable")]
internal static class KeptDoubtPatch
{
    [HarmonyPrefix]
    private static void Prefix(
        MyReplicationServer __instance,
        IMyReplicable replicable,
        MyClient client
    )
    {
        if (KeptView.Enabled)
            KeptView.Taken(__instance, client, replicable);
    }
}

[HarmonyPatch(typeof(MyReplicationServer), "SendReplicationCreate")]
internal static class KeptSentPatch
{
    [HarmonyPrefix]
    private static void Prefix(
        MyReplicationServer __instance,
        IMyReplicable obj,
        Endpoint clientEndpoint
    ) => KeptView.Sent(clientEndpoint.Id.Value, __instance.GetNetworkIdByObject(obj).Value);
}
