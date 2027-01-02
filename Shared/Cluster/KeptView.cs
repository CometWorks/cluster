using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Replication;
using Sandbox.Game.Replication.StateGroups;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks.SafeZone;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Library.Collections;
using VRage.Library.Utils;
using VRage.Network;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Replication;
using VRage.Serialization;
using VRage.Utils;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3007: a client keeps its grids when another node takes it over, and when a node replaces the entity of a grid the
/// client sees. The old copy leaves the client's view here without a destroy (<see cref="Release"/>, <see cref="Hold"/>)
/// and is held for the client. When the game is about to create the new copy for the client, the client's copy is taken
/// over instead (<see cref="Claim"/>): both have the same network ids (<see cref="StableNetworkIds"/>), the changed blocks
/// go as the game's own events (<see cref="GridBlocks"/>), the state groups are sent whole. SE-3072: safe zones, floating
/// objects and bags as well.
/// <para>
/// What the new node does not have after <c>flip.keepViewSeconds</c> is destroyed on the client, as everything was before.
/// Each fallback is for one grid, is logged as <c>kept_view_*</c> and counted (<see cref="Status"/>). SE-3139: a grid the
/// client may have only in part (<see cref="Unconfirmed"/>) is held as well, but not taken over: it is destroyed just
/// before the client gets the new copy, so it stays on the screen until then. That goes one grid at a time
/// (<see cref="View.TakesTurn"/>).
/// </para>
/// Game thread only.
/// </summary>
internal static partial class KeptView
{
    /// <summary>More than this in one view: the rest is streamed again. The handover state has a limit of 100,000.</summary>
    internal const int MaxReplicables = 60000;

    /// <summary>How long a client keeps another player's body that this node has as another entity (a puppet instead of
    /// the body, or the reverse) and that hasn't come yet. It stands still meanwhile.</summary>
    private const long BodyHoldMs = 3000;

    /// <summary>SE-3072: how long a client keeps a safe zone this node doesn't have, and one that arrives a floating object
    /// or a bag. What went with a unit is here before the client: such an object was picked up, merged or despawned, or
    /// stayed behind.</summary>
    private const long ZoneHoldMs = 5000,
        LooseHoldMs = 3000;

    /// <summary>How long a pilot whose body the client has waits for the client to have the seat.</summary>
    private const long SeatWaitMs = 15_000;

    /// <summary>The longest that one unconfirmed grid keeps the others in line (<see cref="View.TakesTurn"/>).</summary>
    private const long TurnMs = 10_000;

    private sealed class Held
    {
        public ClientReplicableState State;
        public long Deadline;

        /// <summary>The deadline moves no further than this (<see cref="StillThere"/>).</summary>
        public long Latest;

        /// <summary>The grid's node had it still, and the deadline moved.</summary>
        public bool Waited;

        /// <summary>This node's copy, which the client gets when its turn comes (<see cref="View.TakesTurn"/>).</summary>
        public IMyReplicable InLine;

        /// <summary>This node has its copy, and waits for the client to say that it has loaded the old one
        /// (<see cref="ClientReplicableState.IsOpen"/>).</summary>
        public bool Asked;
    }

    private sealed partial class View
    {
        public readonly Dictionary<ulong, Held> ByKey = new();

        /// <summary>Every network id the client uses for what is held, state groups included.</summary>
        public readonly Dictionary<uint, ulong> Ids = new();

        /// <summary>The blocks of the client's copy of a grid, while they are not known to be the owner's: the grid is
        /// held, or this node shows a shell of it, or a ghost that differs.</summary>
        public readonly Dictionary<long, GridBlocks> Blocks = new();

        /// <summary>SE-3117: of <see cref="Blocks"/> the held grids whose copy has blocks of a piece that waits for it
        /// (<see cref="WaitsForMoved"/>), and until when it does.</summary>
        public readonly Dictionary<long, long> Awaited = new();

        /// <summary>The pieces that wait, and whether they are to be asked for again now: the game's own refresh would come
        /// to them only seconds later.</summary>
        public readonly HashSet<IMyReplicable> Pieces = new();
        public bool AskForPieces;

        public void Arrived(long grid) => AskForPieces |= Awaited.Remove(grid);

        /// <summary>The pieces on their way to the client whose blocks it still has in an old copy
        /// (<see cref="TakeMoved"/>).</summary>
        public readonly HashSet<IMyReplicable> Moving = new();

        /// <summary>SE-3107: by grid and cell the hash of the texts the client has of a block without having the block's own
        /// replicable, which it gets later (<see cref="TickTexts"/>). No text reaches it until then.</summary>
        public readonly Dictionary<long, Dictionary<Vector3I, uint>> Texts = new();

        /// <summary>The blocks whose texts were corrected since the client came, and when the log gets the number; 0 once
        /// it has it.</summary>
        public int TextsSent;
        public long TextsLogMs;

        /// <summary>SE-3114: until then the client is given no blocks with ids of their own that it lacks
        /// (<see cref="WaitsForIds"/>).</summary>
        public long IdsFreeMs;

        /// <summary>SE-3143: the grid the client sits in waits as well: it is a piece of a ship that went from the client
        /// just now. Until the client has confirmed something sent after that, at most.</summary>
        public bool SeatWaits;

        /// <summary>Pilots on their way to the client as standing bodies: each sits down once the client has it and its
        /// seat. With the time to stop waiting for the seat, 0 until the client has the body.</summary>
        public readonly Dictionary<IMyReplicable, long> Seating = new();

        /// <summary>The grids whose copy the client kept, or had from this node before their pilots sat down
        /// (<see cref="PilotsToCome"/>): this node never sent it their pilots.</summary>
        public readonly HashSet<long> Kept = new();

        /// <summary>What becomes of the grids the client came with, until that is logged.</summary>
        public Report Report;

        /// <summary>The last grid that replaced an unconfirmed one, and when the next may go at the latest.</summary>
        private IMyReplicable m_replaced;
        private long m_nextTurn;

        /// <summary>SE-3139: the client loses an unconfirmed grid when it is told of this node's copy, and has nothing in its
        /// place until the data is there. So they go one at a time: the next when the data of the last one is out
        /// (<paramref name="sent"/>). They wait in line on the client's screen.</summary>
        public bool TakesTurn(
            Held held,
            IMyReplicable grid,
            Func<IMyReplicable, bool> sent,
            long now
        )
        {
            if (!IsFree(sent, now))
            {
                held.InLine = grid;
                return false;
            }
            held.InLine = null;
            m_replaced = grid;
            m_nextTurn = now + TurnMs;
            return true;
        }

        public bool IsFree(Func<IMyReplicable, bool> sent, long now) =>
            m_replaced == null || now >= m_nextTurn || sent(m_replaced);

        public void Add(ClientReplicableState state, long deadline)
        {
            Forget(state.Key);
            ByKey[state.Key] = new Held
            {
                State = state,
                Deadline = For(state, deadline, Environment.TickCount64),
                Latest = Environment.TickCount64 + FetchMs,
            };
            Ids[state.NetworkId] = state.Key;
            for (int i = 0; i < state.Groups; i++)
                Ids[StableNetworkIds.IdOf(StableNetworkIds.GroupKey(state.Key, i))] = state.Key;
        }

        private static long For(ClientReplicableState state, long deadline, long now) =>
            state.IsBody ? Math.Min(deadline, now + BodyHoldMs) : deadline;

        /// <summary>What hangs under these roots is held until <paramref name="deadline"/>, but not beyond its latest time,
        /// which starts again for a root that is true here. Returns how many roots that is new for.</summary>
        public int Renew(Dictionary<ulong, bool> roots, long deadline, long now)
        {
            int added = 0;
            foreach (Held held in ByKey.Values)
            {
                if (!roots.TryGetValue(held.State.RootKey, out bool silent))
                    continue;
                if (silent)
                    held.Latest = Math.Max(held.Latest, now + FetchMs);
                held.Deadline = Math.Max(
                    held.Deadline,
                    Math.Min(For(held.State, deadline, now), held.Latest)
                );
                if (!held.Waited && held.State.Key == held.State.RootKey)
                    added++;
                held.Waited = true;
            }
            return added;
        }

        public ClientReplicableState Forget(ulong key)
        {
            if (!ByKey.Remove(key, out Held held))
                return null;
            Ids.Remove(held.State.NetworkId);
            for (int i = 0; i < held.State.Groups; i++)
                Ids.Remove(StableNetworkIds.IdOf(StableNetworkIds.GroupKey(key, i)));
            return held.State;
        }
    }

    private static readonly Dictionary<ulong, View> Views = new();

    private static readonly SortedDictionary<string, long> Counters = new();

    /// <summary>Clients whose position was their body's at least once since they arrived (<see cref="KeepPosition"/>).</summary>
    private static readonly HashSet<ulong> AtBody = new();

    internal static void Count(string name, long by = 1)
    {
        lock (Counters)
            Counters[name] = Counters.TryGetValue(name, out long was) ? was + by : by;
    }

    internal static bool Enabled => StableNetworkIds.Enabled;

    private static long Deadline =>
        Environment.TickCount64 + ClusterConfig.GetInt("flip.keepViewSeconds") * 1000L;

    private static View ViewOf(ulong client)
    {
        if (!Views.TryGetValue(client, out View view))
            Views[client] = view = new View();
        return view;
    }

    private static void Log(string text) => GhostGrids.Log(text);

    // ================================================================== letting go

    /// <summary>The replicables below and with <paramref name="root"/> that the client has whole, the root first; null when
    /// the root is not one of them. One it only has in part is left out with all below it; <paramref name="open"/> says how
    /// many, each a removal of its own when the root is kept. <paramref name="unconfirmed"/>: also what it will have once
    /// all that was sent is there (<see cref="MayHave"/>).</summary>
    private static List<IMyReplicable> Whole(
        MyReplicationServer server,
        MyClient client,
        IMyReplicable root,
        Func<IMyReplicable, bool> takes,
        out int open,
        bool unconfirmed = false
    )
    {
        open = 0;
        List<IMyReplicable> all = new List<IMyReplicable>();
        if (Takes(root))
            all.Add(root);
        for (int i = 0; i < all.Count; i++)
            foreach (IMyReplicable child in server.m_replicables.GetChildren(all[i]))
                if (Takes(child))
                    all.Add(child);
                else if (client.Replicables.ContainsKey(child))
                    open++;
        return all.Count == 0 ? null : all;

        bool Takes(IMyReplicable one) =>
            client.Replicables.TryGetValue(one, out MyReplicableClientData data)
            && (!data.IsPending && !data.IsStreaming || unconfirmed && MayHave(server, client, one))
            && !ReplicationNetworkIdPatch.IsDetachedProxy(one)
            && StableNetworkIds.Has(server, one, StableNetworkIds.KeyOf(one))
            && takes(one);
    }

    /// <summary>SE-3111: the most removals of single parts for a client that leaves. The Gateway holds them while the client
    /// changes its node, 65,536 messages and 48 MiB in all, and reconnects it above that.</summary>
    internal const int MaxRemovals = 1000;

    /// <summary>Which grids stay with a client, by the number of parts it hasn't confirmed yet: those with the fewest first,
    /// until <see cref="MaxRemovals"/> are used up over all of them. Any other goes whole, with one message.</summary>
    internal static bool[] FewestRemovals(IReadOnlyList<int> open)
    {
        bool[] stays = new bool[open.Count];
        long removals = 0;
        foreach (int i in Enumerable.Range(0, open.Count).OrderBy(i => open[i]))
            stays[i] = (removals += open[i]) <= MaxRemovals;
        return stays;
    }

    /// <summary>SE-3139: the entry of a grid that this node has sent to the client whole, but that it isn't sure of: the
    /// client hasn't confirmed the grid, or too many of its parts. The confirmations of what appeared in the last seconds
    /// are often still under way. Null when the client can't be showing it.</summary>
    private static ClientReplicableState Unconfirmed(
        MyReplicationServer server,
        MyClient client,
        IMyReplicable root
    )
    {
        ulong key = StableNetworkIds.KeyOf(root);
        if (
            root is not MyCubeGridReplicable { Instance: not null }
            || !StableNetworkIds.Has(server, root, key)
            || !SentWhole(server, client, client.State.EndpointId, root)
        )
            return null;
        ClientReplicableState entry = ReplicationClientViewPatch
            .ExportKept(server, client, [root])
            .Replicables.SingleOrDefault();
        if (entry == null)
            return null;
        entry.Key = entry.RootKey = key;
        entry.Groups = ClientReplicableState.NotConfirmed;
        return entry;
    }

    /// <summary>Everything of this one object is on its way to the client or there.</summary>
    internal static bool SentWhole(
        MyReplicationServer server,
        MyClient client,
        Endpoint endpoint,
        IMyReplicable one
    ) =>
        client.Replicables.ContainsKey(one)
        && server.m_replicableGroups.TryGetValue(one, out List<IMyStateGroup> groups)
        && groups.All(group => ReplicationClientViewPatch.StreamSent(group, endpoint));

    /// <summary>What the client keeps when it leaves for another node: every grid and living body it has whole, its own
    /// standing body only as <see cref="CarriedBody"/> allows. Roots stand before what hangs under them. At most
    /// <paramref name="most"/> replicables, with what is held for the client. <paramref name="unconfirmed"/>: the grids it
    /// may show besides (<see cref="Unconfirmed"/>).</summary>
    internal static List<List<IMyReplicable>> Leaving(
        ulong clientId,
        MyCharacter standing,
        int most,
        out Dictionary<IMyReplicable, ClientReplicableState> unconfirmed
    )
    {
        MyReplicationServer server = Server();
        List<List<IMyReplicable>> trees = new();
        unconfirmed = new();
        if (!TryClient(server, clientId, out MyClient client))
            return trees;
        bool body = standing != null && CarriedBody.MayStay(clientId, standing);
        int count = Views.TryGetValue(clientId, out View view) ? view.ByKey.Count : 0,
            refused = 0;
        bool floorLeaves = false;
        List<(IMyReplicable Root, List<IMyReplicable> Tree, int Open)> found = new();
        int had = count;
        foreach (IMyReplicable root in client.Replicables.Keys.ToArray())
        {
            if (
                !(
                    root is MyCubeGridReplicable or MyCharacterReplicable or MySafeZoneReplicable
                    || GhostGrids.CarriesLoose && IsLoose(root)
                )
                || root.GetParent() != null
            )
                continue;
            int open = 0;
            List<IMyReplicable> tree =
                had >= most
                    ? null
                    : Whole(
                        server,
                        client,
                        root,
                        one =>
                            one is not MyCharacterReplicable { Instance: var each }
                            || !each.IsDead && (each != standing || body),
                        out open,
                        unconfirmed: root is MyCubeGridReplicable
                    );
            had += tree?.Count ?? 0;
            found.Add((root, tree, open));
        }
        bool[] stays = FewestRemovals(found.ConvertAll(each => each.Open));
        for (int i = 0; i < found.Count; i++)
        {
            (IMyReplicable root, List<IMyReplicable> tree, _) = found[i];
            if (!stays[i])
                Count("releaseUnconfirmed");
            if (!stays[i] || tree == null || count + tree.Count > most)
            {
                refused++;
                floorLeaves |=
                    standing != null
                    && root is MyCubeGridReplicable { Instance: { } grid }
                    && grid.PositionComp.WorldAABB.GetInflated(3)
                        .Contains(standing.PositionComp.GetPosition()) == ContainmentType.Contains;
                if (count < most && Unconfirmed(server, client, root) is { } entry)
                {
                    count++;
                    unconfirmed[root] = entry;
                }
                continue;
            }
            count += tree.Count;
            trees.Add(tree);
        }
        // On a planet a body kept without its floor sinks on its player's screen until the grid is back.
        if (floorLeaves && body && !CarriedBody.Floats(standing))
            trees.RemoveAll(tree =>
                tree[0] is MyCharacterReplicable { Instance: var each } && each == standing
            );
        Count("released", trees.Count);
        Count("releasedUnconfirmed", unconfirmed.Count);
        Count("releaseRefused", refused);
        return trees;
    }

    /// <summary>Whether the state can be sent. <paramref name="last"/>: it has nothing in it that could be left out, so
    /// the client loses what is held for it instead.</summary>
    internal static bool Fits(ulong clientId, ClientHandoverState state, bool last)
    {
        Views.TryGetValue(clientId, out View view);
        long bytes =
            ClientHandoverCodec.KeptBytes(state.Replicables)
            + (
                view == null
                    ? 0
                    : ClientHandoverCodec.KeptBytes(view.ByKey.Values.Select(held => held.State))
            );
        if (bytes <= ClientHandoverCodec.MaxKeptBytes)
            return true;
        Count("tooBig");
        Log(
            $"kept_view_too_big client={clientId} bytes={bytes} replicables={state.Replicables.Count}"
        );
        if (last)
            DropHeld(clientId, "size");
        return last;
    }

    /// <summary>The client loses what is held for it.</summary>
    internal static void DropHeld(ulong clientId, string reason)
    {
        if (Views.TryGetValue(clientId, out View view))
            foreach (ulong key in view.ByKey.Keys.ToArray())
                DestroyHeld(Server(), clientId, view, key, reason);
    }

    /// <summary>Marks the entries of <paramref name="state"/> that belong to <paramref name="trees"/> as kept, and adds the
    /// blocks of the grids.</summary>
    private static void Mark(
        MyReplicationServer server,
        ulong clientId,
        ClientHandoverState state,
        List<List<IMyReplicable>> trees
    )
    {
        Views.TryGetValue(clientId, out View view);
        Dictionary<uint, ClientReplicableState> byId = state.Replicables.ToDictionary(x =>
            x.NetworkId
        );
        foreach (List<IMyReplicable> tree in trees)
        {
            ulong root = StableNetworkIds.KeyOf(tree[0]);
            foreach (IMyReplicable one in tree)
            {
                ClientReplicableState entry = byId[server.GetNetworkIdByObject(one).Value];
                entry.Key = StableNetworkIds.KeyOf(one);
                entry.RootKey = root;
                entry.Groups = (byte)server.m_replicableGroups[one].Count;
                entry.IsOpen = entry.IsPending;
                entry.Stamp = Properties(server, one)
                    .SelectMany(group => group.m_propertyTimestamps)
                    .Select(time => time.Milliseconds)
                    .DefaultIfEmpty()
                    .Max();
                if (one is MyCharacterReplicable { Instance: { } body })
                {
                    entry.IsBody = true;
                    entry.Identity = body.GetPlayerIdentityId();
                }
                else if (one is MySafeZoneReplicable { Instance: { } zone })
                {
                    entry.IsZone = true;
                    entry.Stamp = BlockZoneReplicas.SettingsOf(
                        (MyObjectBuilder_SafeZone)zone.GetObjectBuilder()
                    );
                }
                else
                    entry.IsLoose = IsLoose(one);
            }
            if (tree[0] is MyCubeGridReplicable { Instance: { } grid })
            {
                GridBlocks had = HadOf(view, grid, tree);
                if (LateIntegrity.Unsure(clientId, grid) is { } unsure)
                {
                    had = had.Own();
                    had.Unsure = unsure;
                }
                state.Grids.Add(had);
            }
        }
    }

    /// <summary>The blocks of the client's copy of a grid as it leaves this node or this entity.
    /// <paramref name="whole"/>: what the client has whole. The texts of other blocks may not have reached it.</summary>
    private static GridBlocks HadOf(View view, MyCubeGrid grid, List<IMyReplicable> whole)
    {
        GridBlocks unmatched = view?.Blocks.GetValueOrDefault(grid.EntityId);
        if (unmatched is { Rest: null })
            return unmatched.Current();
        if (unmatched != null)
        {
            // Matched but for the rest: what this node did since isn't noted.
            List<(Vector3I At, uint Hash)> rest = unmatched.RestLeft();
            List<Vector3I> fresh =
                rest.Count == 0 ? new() : unmatched.NewSince(GridBlocks.Of(grid));
            view.Blocks.Remove(grid.EntityId);
            GridBlocks both = HadOf(view, grid, whole).Own();
            foreach (Vector3I at in fresh)
                both.Show(at, null);
            foreach ((Vector3I at, uint hash) in rest)
                both.Show(at, hash);
            return both.Current();
        }
        GridBlocks had = GridBlocks.Of(grid, true);
        HashSet<IMyReplicable> has = whole.ToHashSet();
        Dictionary<Vector3I, uint> late = view?.Texts.GetValueOrDefault(grid.EntityId);
        Dictionary<Vector3I, uint> open = new();
        foreach (Vector3I at in had.Names.Keys)
            if (late != null && late.TryGetValue(at, out uint hash))
                open[at] = hash;
            else if (
                MyExternalReplicable.FindByObject(BlockTexts.At(grid, at)) is IMyReplicable one
                && !has.Contains(one)
            )
                open[at] = BlockTexts.Unknown;
        if (open.Count == 0)
            return had;
        had = had.Own();
        had.Names = new Dictionary<Vector3I, uint>(had.Names);
        foreach ((Vector3I at, uint hash) in open)
            had.Names[at] = hash;
        had.Texts = BlockTexts.SumOf(had.Names);
        return had;
    }

    /// <summary>The source's last step for a client that moves to another node: <paramref name="state"/> says what the
    /// client keeps, and all of it leaves the client's view here without a destroy. <paramref name="unconfirmed"/> has left
    /// it already.</summary>
    internal static void Release(
        ulong clientId,
        ClientHandoverState state,
        List<List<IMyReplicable>> trees,
        Dictionary<IMyReplicable, ClientReplicableState> unconfirmed
    )
    {
        MyReplicationServer server = Server();
        Mark(server, clientId, state, trees);
        foreach (List<IMyReplicable> tree in trees)
            ReplicationServerPatch.LetGo(clientId, tree[0]);
        Views.Remove(clientId, out View view);
        EndReport(clientId, view, Environment.TickCount64);
        foreach ((IMyReplicable root, ClientReplicableState entry) in unconfirmed)
        {
            state.Replicables.Add(entry);
            // The blocks tell the next node whether the grid has shrunk (DropShrunk).
            if (root is MyCubeGridReplicable { Instance: { } grid })
                state.Grids.Add(HadOf(view, grid, [root]));
        }
        if (view == null)
            return;
        LogTexts(clientId, view);
        // Held here since a grid was replaced or closed, or missing in this node's shell of a grid: it goes along.
        state.Replicables.AddRange(view.ByKey.Values.Select(held => held.State));
        HashSet<long> listed = state.Grids.Select(grid => grid.Grid).ToHashSet();
        state.Grids.AddRange(
            view.Blocks.Values.Where(grid => !listed.Contains(grid.Grid))
                .Select(grid => grid.Current())
        );
        // The codec's order: a root, then what hangs under it.
        List<ClientReplicableState> ordered = state
            .Replicables.Where(entry => entry.Key == 0)
            .ToList();
        foreach (
            IGrouping<ulong, ClientReplicableState> tree in state
                .Replicables.Where(entry => entry.Key != 0)
                .GroupBy(entry => entry.RootKey)
        )
            if (tree.Any(entry => entry.Key == tree.Key))
                ordered.AddRange(tree.OrderByDescending(entry => entry.Key == tree.Key));
            else
                foreach (ClientReplicableState left in tree)
                    Destroy(server, clientId, left.NetworkId);
        state.Replicables.Clear();
        state.Replicables.AddRange(ordered);
    }

    /// <summary>The entity of a grid closes here and another one of the same grid is to come: the clients that have it keep
    /// it. Called before the close. <paramref name="ghost"/>: it is a plain ghost with all blocks.
    /// <paramref name="shrinks"/>: the other one has fewer blocks, and the rest may be in grids that come after it.</summary>
    internal static void Hold(MyEntity entity, bool ghost = false, bool shrinks = false)
    {
        if (
            !Enabled
            || entity is not MyCubeGrid grid
            || MyMultiplayer.Static?.ReplicationLayer is not MyReplicationServer server
            || MyExternalReplicable.FindByObject(grid) is not IMyReplicable root
        )
            return;
        // The zones of its blocks close with it.
        foreach (MySafeZoneBlock block in grid.GetFatBlocks<MySafeZoneBlock>())
            if (
                MyEntities.TryGetEntityById(
                    block.m_safeZoneManager?.SafeZoneEntityId ?? 0,
                    out MySafeZone zone,
                    false
                )
                && zone.SafeZoneBlockId == block.EntityId
            )
                HoldWhole(zone);
        foreach (MyClient client in server.m_clientStates.Values.ToArray())
        {
            if (!client.IsReady || !client.Replicables.ContainsKey(root))
                continue;
            ulong id = client.State.EndpointId.Id.Value;
            List<IMyReplicable> tree = Whole(
                server,
                client,
                root,
                one => one is not MyCharacterReplicable { Instance: { IsDead: true } },
                out _
            );
            if (tree == null)
            {
                Count("holdRefused");
                continue;
            }
            View view = ViewOf(id);
            GridBlocks open = view.Blocks.GetValueOrDefault(grid.EntityId);
            if (open is null or { Rest: not null })
            {
                GridBlocks had = HadOf(view, grid, tree).Own();
                had.OfGhost = ghost;
                if (shrinks || open != null)
                    had.SplitMs = Environment.TickCount64;
                view.Blocks[grid.EntityId] = had;
            }
            view.Texts.Remove(grid.EntityId);
            HoldTree(server, client, tree, Deadline);
        }
    }

    private static bool IsLoose(IMyReplicable root) =>
        root
            is MyFloatingObjectReplicable
                or MyInventoryBagReplicable
                or MyCargoContainerInventoryBagReplicable;

    /// <summary>SE-3072: a safe zone, a floating object or a bag closes here, and it comes back or goes where the clients
    /// that <paramref name="goes"/> names go. Called before the close.</summary>
    internal static void HoldWhole(MyEntity entity, Func<ulong, bool> goes = null)
    {
        if (
            !Enabled
            || MyMultiplayer.Static?.ReplicationLayer is not MyReplicationServer server
            || MyExternalReplicable.FindByObject(entity) is not IMyReplicable root
        )
            return;
        foreach (MyClient client in server.m_clientStates.Values.ToArray())
            if (
                client.IsReady
                && goes?.Invoke(client.State.EndpointId.Id.Value) != false
                && Whole(server, client, root, _ => true, out _) is { } tree
            )
                HoldTree(
                    server,
                    client,
                    tree,
                    entity is MySafeZone
                        ? Math.Min(Deadline, Environment.TickCount64 + ZoneHoldMs)
                        : Deadline
                );
    }

    private static void HoldTree(
        MyReplicationServer server,
        MyClient client,
        List<IMyReplicable> tree,
        long deadline
    )
    {
        ulong id = client.State.EndpointId.Id.Value;
        HashSet<IMyReplicable> taken = tree.ToHashSet();
        ClientHandoverState state = ReplicationClientViewPatch.ExportKept(server, client, tree);
        Mark(server, id, state, new List<List<IMyReplicable>> { tree });
        // The rest goes from the client now: nobody would name it again.
        foreach (IMyReplicable one in tree)
        foreach (IMyReplicable child in server.m_replicables.GetChildren(one))
            if (!taken.Contains(child) && client.Replicables.ContainsKey(child))
                Destroy(server, id, server.GetNetworkIdByObject(child).Value);
        server.RemoveForClient(tree[0], client, false);
        View view = ViewOf(id);
        foreach (ClientReplicableState entry in state.Replicables)
            view.Add(entry, deadline);
        Count("held");
    }

    // ================================================================== taking over

    /// <summary>The target, before the adopt: takes the kept part out of <paramref name="state"/>.</summary>
    internal static List<ClientReplicableState> Take(ClientHandoverState state)
    {
        List<ClientReplicableState> kept = state.Replicables.FindAll(entry => entry.Key != 0);
        if (kept.Count != 0)
            state.Replicables.RemoveAll(entry => entry.Key != 0);
        return kept;
    }

    /// <summary>The target, after the adopt: what this node has already is taken over now, the rest when it comes.</summary>
    internal static void Arrive(
        ulong clientId,
        List<ClientReplicableState> kept,
        List<GridBlocks> grids,
        long leftGrid = 0
    )
    {
        // Whatever was held here from an earlier visit, the client's copies of now are in this list.
        Views.Remove(clientId);
        AtBody.Remove(clientId);
        MyReplicationServer server = Server();
        if (kept.Count == 0 || !TryClient(server, clientId, out MyClient client))
            return;
        GhostGrids.RenewLeases();
        View view = ViewOf(clientId);
        view.TextsLogMs = Environment.TickCount64 + 15_000;
        long deadline = Deadline;
        foreach (ClientReplicableState entry in kept)
            view.Add(
                entry,
                entry.IsZone ? Math.Min(deadline, Environment.TickCount64 + ZoneHoldMs)
                    : entry.IsLoose ? Math.Min(deadline, Environment.TickCount64 + LooseHoldMs)
                    : deadline
            );
        foreach (GridBlocks grid in grids)
            view.Blocks[grid.Grid] = grid;
        view.Report = new Report(
            kept.Where(IsGrid).Select(entry => entry.Key),
            Environment.TickCount64
        );
        DropShrunk(server, clientId, view);
        if (leftGrid != 0)
        {
            view.IdsFreeMs = Environment.TickCount64 + IdsWaitMs;
            view.SeatWaits = true;
            DestroyHeld(
                server,
                clientId,
                view,
                StableNetworkIds.KeyOfGrid(leftGrid),
                "broke apart"
            );
        }
        int roots = 0,
            claimed = 0;
        foreach (ClientReplicableState root in kept.Where(entry => entry.Key == entry.RootKey))
        {
            roots++;
            if (
                server.GetObjectByNetworkId(new NetworkId(root.NetworkId)) is not IMyReplicable here
                || StableNetworkIds.KeyOf(here) != root.Key
                // A body that stood there and sits here: it comes with the grid of its seat.
                || here.GetParent() != null
            )
                continue;
            server.AddForClient(here, client.State.EndpointId, client, true);
            if (!client.Replicables.TryGetValue(here, out _) || view.ByKey.ContainsKey(root.Key))
                continue;
            if (!root.IsUnconfirmed)
                claimed++;
            if (root.Layer >= 0 && root.Layer < client.UpdateLayers.Length)
            {
                client.ReplicableToLayer[here] = client.UpdateLayers[root.Layer];
                client.UpdateLayers[root.Layer].Replicables.Add(here);
            }
        }
        // Its own body the client gets anew when this node doesn't have it. Another player's may be a puppet here, or
        // come in a moment: it stays until then (TickBodies).
        long own = MySession.Static.Players.TryGetIdentityId(clientId);
        foreach (ClientReplicableState entry in kept)
            if (entry.IsBody && entry.Identity == own && view.ByKey.ContainsKey(entry.Key))
                DestroyHeld(server, clientId, view, entry.Key, "body");
        Log(
            $"kept_view_arrive client={clientId} replicables={kept.Count} roots={roots} claimed={claimed} waiting={view.ByKey.Count}"
        );
    }

    /// <summary>SE-3092: a client's packet names the entity it sees the world from. When that isn't its player's here (the
    /// pilot isn't in the control system of a grid that was just built), the game leaves the client without a position,
    /// and the next pass destroys all it sees. It is where its body is then.</summary>
    internal static void KeepPosition(MyClientState state)
    {
        if (
            state.Position.HasValue
            || !Enabled
            || state.GetPlayer()?.Character is not { MarkedForClose: false, Closed: false } body
        )
            return;
        state.m_positionEntityServer = body;
        Count("positions");
        if (AtBody.Add(state.EndpointId.Id.Value))
            Log(
                $"kept_view_position client={state.EndpointId.Id.Value} gate={state.ClusterLastGate}"
            );
    }

    /// <summary>The game is about to create <paramref name="replicable"/> for the client. True: the client has its copy
    /// already, and it was taken over.</summary>
    internal static bool Claim(
        MyReplicationServer server,
        IMyReplicable replicable,
        MyClient client
    )
    {
        if (Views.Count == 0 || client?.State == null)
            return false;
        ulong clientId = client.State.EndpointId.Id.Value;
        if (
            !Views.TryGetValue(clientId, out View view)
            // The game's own checks (AddForClient): it does nothing for these.
            || !replicable.IsReadyForReplication
            || client.HasReplicable(replicable)
            || !replicable.IsValid
            || !replicable.ShouldReplicate(new MyClientInfo(client))
        )
            return false;
        if (
            WaitsForMoved(server, clientId, view, replicable)
            || WaitsForIds(clientId, view, replicable)
            // The client would take the old grid's block for it. They come right after the piece's data.
            || view.Moving.Count != 0
                && replicable.GetParent() != null
                && view.Moving.Contains(RootOf(replicable))
        )
            return true;
        ulong key = StableNetworkIds.KeyOf(replicable);
        if (key != 0 && view.ByKey.TryGetValue(key, out Held held))
        {
            if (held.State.IsOpen)
            {
                held.Asked = true;
                return true;
            }
            if (
                held.State.IsUnconfirmed
                && !(
                    replicable is MyCubeGridReplicable { Instance: { } seated }
                    && SitsIn(clientId, seated)
                )
                && !view.TakesTurn(
                    held,
                    replicable,
                    one => IsOut(server, client, one),
                    Environment.TickCount64
                )
            )
            {
                Count("waitedForTurn");
                return true;
            }
            string refused =
                held.State.IsUnconfirmed ? "unconfirmed"
                : !StableNetworkIds.Has(server, replicable, key) ? "ids"
                : server.m_replicableGroups[replicable].Count != held.State.Groups ? "groups"
                : RootKeyOf(replicable) != held.State.RootKey ? "root"
                : null;
            // What a restored zone lacks until its block has power again comes then (BlockSafeZones.Restore).
            MySafeZone zone = (replicable as MySafeZoneReplicable)?.Instance;
            MyObjectBuilder_SafeZone settings = (MyObjectBuilder_SafeZone)zone?.GetObjectBuilder();
            if (
                settings != null
                && (
                    BlockZoneReplicas.SettingsOf(settings) == held.State.Stamp
                    || MyEntities.TryGetEntityById(
                        zone.SafeZoneBlockId,
                        out MySafeZoneBlock block,
                        false
                    ) && BlockSafeZones.AwaitingPower(block)
                )
            )
                settings = null;
            // The client would not take them.
            if (settings != null && BlockZoneReplicas.Overlaps(zone, settings))
                refused ??= "zones overlap";
            GridBlocks.Changes changes = null;
            MyCubeGrid grid = (replicable as MyCubeGridReplicable)?.Instance;
            if (refused == null && grid != null)
            {
                if (GhostGrids.IsShell(grid))
                    Count("claimedShell");
                else if (view.Blocks.TryGetValue(grid.EntityId, out GridBlocks blocks))
                {
                    changes = GridBlocks.Differences(blocks, grid);
                    HashSet<Vector3I> damaged = GhostGrids.DamagedLately(grid);
                    // A ghost shows what its grid was when it was built, plus damage. The client may come from the
                    // grid's owner and know better: it gets the damage of the last seconds, the rest is compared once
                    // the owner's state is here. A copy of the ghost before this one is older in every block.
                    if (damaged == null && changes == null)
                        refused = "blocks";
                    if (damaged != null && !blocks.OfGhost)
                    {
                        // Not where it has another block: which one is newer isn't known.
                        blocks.Lacks = changes?.Build.Except(changes.Remove).ToList();
                        blocks.LacksMs = Environment.TickCount64;
                        changes?.Only(damaged);
                    }
                    if (
                        changes != null
                        && blocks.SplitMs != 0
                        && (damaged == null || blocks.OfGhost)
                    )
                    {
                        blocks.SplitMs = Environment.TickCount64;
                        blocks.LeaveRest(changes);
                        Count("claimedSplit");
                    }
                    else if (damaged == null || changes != null && (changes.Same || blocks.OfGhost))
                        view.Blocks.Remove(grid.EntityId);
                    else
                        Count("claimedOldGhost");
                }
            }
            if (refused == null)
            {
                TakeOver(server, replicable, client, view.Forget(key));
                view.Report?.Claimed(key, Environment.TickCount64);
                if (
                    replicable is MyTerminalReplicable { Instance: { } kept }
                    && !GhostGrids.IsGhost(kept.CubeGrid)
                )
                    DeltaAppliers.TellUnsynced(clientId, kept);
                if (settings != null)
                    GridBlocks.Only(
                        clientId,
                        () =>
                            MyMultiplayer.RaiseStaticEvent(
                                (IMyEventOwner x) =>
                                    MySessionComponentSafeZones.UpdateSafeZone_Broadcast,
                                settings
                            )
                    );
                if (grid != null)
                {
                    view.Kept.Add(grid.EntityId);
                    view.Arrived(grid.EntityId);
                    if (changes != null)
                    {
                        PatchBlocks(clientId, changes);
                        if (view.Blocks.TryGetValue(grid.EntityId, out GridBlocks open))
                            Patched(open, changes);
                    }
                }
                foreach (
                    IMyReplicable child in server.m_replicables.GetChildren(replicable).ToArray()
                )
                    // A grid's other children come with its streaming group's next send, as the game does it. That can
                    // take seconds, and a player in a seat is missing until then.
                    if (
                        grid == null
                        || child is MyCharacterReplicable
                        || view.ByKey.ContainsKey(StableNetworkIds.KeyOf(child))
                    )
                        server.AddForClient(child, client.State.EndpointId, client, true);
                if (changes != null)
                    SendTexts(clientId, client, view, changes);
                return true;
            }
            DestroyHeld(server, clientId, view, key, refused);
        }
        DropParts(server, clientId, view, replicable);
        // A new object under an id the client still uses for something held.
        if (view.Ids.Count != 0)
        {
            Collide(server.GetNetworkIdByObject(replicable).Value);
            if (server.m_replicableGroups.TryGetValue(replicable, out List<IMyStateGroup> groups))
                foreach (IMyStateGroup group in groups)
                    Collide(server.GetNetworkIdByObject(group).Value);
        }
        if (replicable is MyCubeGridReplicable { Instance: { } created })
        {
            view.Kept.Remove(created.EntityId);
            view.Blocks.Remove(created.EntityId);
            view.Texts.Remove(created.EntityId);
            ReleaseSeats(clientId, created);
        }
        else if (replicable is MyCharacterReplicable { Instance: { } pilot })
            return WaitsForGrid(server, replicable, pilot, client)
                || SeatInKeptGrid(server, replicable, pilot, client, view);
        return false;

        void Collide(uint id)
        {
            if (view.Ids.TryGetValue(id, out ulong other))
                DestroyHeld(server, clientId, view, other, "id used by another object");
        }
    }

    /// <summary>Game thread: the ghost <paramref name="grid"/> now shows what happened to these cells, and so do the
    /// clients that have it. One whose copy is still to be compared with the owner's state has them noted: a block that
    /// went and was built again is missing on the client (SE-3116).</summary>
    /// <param name="built">As blocks the clients didn't have.</param>
    internal static void Shown(MyCubeGrid grid, List<Vector3I> cells, bool built = false)
    {
        if (cells.Count == 0 || Views.Count == 0)
            return;
        IMyReplicable root = MyExternalReplicable.FindByObject(grid);
        foreach ((ulong clientId, View view) in Views)
            if (
                root != null
                && view.Blocks.TryGetValue(grid.EntityId, out GridBlocks blocks)
                // Not while its copy is held: it gets no events then, and what it lacks is compared when it is claimed.
                && TryClient(Server(), clientId, out MyClient client)
                && client.Replicables.ContainsKey(root)
            )
                blocks.Show(grid, cells, built);
    }

    /// <summary>
    /// SE-3114: the client frees the ids of a grid's blocks only at the end of the frame in which it removes them, and
    /// until then it refuses the same blocks in another grid, for good. So after a loss the grids that bring blocks with
    /// ids wait <see cref="IdsWaitMs"/>. SE-3117: a grid that lost many, a station that split for example, stays on the
    /// screen, and each piece takes its own blocks from it (<see cref="WaitsForMoved"/>). Only a copy that the client may
    /// not have whole, or whose blocks are not known, goes before anything else is sent.
    /// </summary>
    private static void DropShrunk(MyReplicationServer server, ulong clientId, View view)
    {
        foreach ((long id, GridBlocks had) in view.Blocks.ToArray())
        {
            if (
                !MyEntities.TryGetEntityById(id, out MyEntity entity)
                || entity is not MyCubeGrid { MarkedForClose: false } grid
                // A plain ghost can be older than what the client has.
                || GhostGrids.DamagedLately(grid) != null
                || had.Count <= grid.CubeBlocks.Count
            )
                continue;
            ulong key = StableNetworkIds.KeyOfGrid(id);
            bool confirmed = !(
                view.ByKey.TryGetValue(key, out Held held) && held.State.IsUnconfirmed
            );
            bool many = had.Count - grid.CubeBlocks.Count > GridBlocks.MaxPatches;
            // The patch of one that the client is still loading comes later than the ids would be free.
            if (confirmed && (many || held?.State.IsOpen == true) && had.Blocks != null)
            {
                had.SplitMs = Environment.TickCount64;
                continue;
            }
            view.IdsFreeMs = Environment.TickCount64 + IdsWaitMs;
            if (confirmed && !many)
                continue; // Its lost blocks go with the patch, at once.
            DestroyHeld(server, clientId, view, key, "shrunk");
            view.Blocks.Remove(id);
        }
    }

    /// <summary>
    /// SE-3117: a new grid with blocks that the client still has in its copy of another one: a station broke apart while
    /// the client changed its node. The client would refuse the whole piece and say all the same that it has it, so the
    /// player would never see it. The blocks go from the old copy when the piece's data goes out (<see cref="TakeMoved"/>).
    /// As long as this node has nothing of the old grid, its copy stays on the screen as it is, and the piece waits.
    /// </summary>
    private static bool WaitsForMoved(
        MyReplicationServer server,
        ulong clientId,
        View view,
        IMyReplicable replicable
    )
    {
        if (
            view.Blocks.Count == 0
            || replicable is not MyCubeGridReplicable { Instance: { } piece }
            || view.Blocks.ContainsKey(piece.EntityId)
        )
            return false;
        bool waits = false;
        foreach ((long id, _) in MovedTo(view, piece))
        {
            ulong key = StableNetworkIds.KeyOfGrid(id);
            if (!view.ByKey.ContainsKey(key))
            {
                view.Moving.Add(replicable);
                continue;
            }
            if (WaitsForHeld(server, clientId, view, id, piece))
            {
                view.Pieces.Add(replicable);
                waits = true;
            }
        }
        return waits;
    }

    /// <summary>No for too long, or the player sits in the piece: then the client loses the old copy instead.</summary>
    private static bool WaitsForHeld(
        MyReplicationServer server,
        ulong clientId,
        View view,
        long grid,
        MyCubeGrid piece
    )
    {
        long now = Environment.TickCount64;
        bool aboard = SitsIn(clientId, piece);
        if (!aboard && view.Awaited.TryAdd(grid, now + 3 * (Deadline - now)))
            Count("waitedForOldGrid");
        if (!aboard && now < view.Awaited[grid])
            return true;
        DestroyHeld(
            server,
            clientId,
            view,
            StableNetworkIds.KeyOfGrid(grid),
            aboard ? "player in its piece" : "its piece waited too long"
        );
        return false;
    }

    /// <summary>The old copies on the client that have blocks of this piece, and the cells of these.</summary>
    private static List<(long Grid, List<Vector3I> Cells)> MovedTo(View view, MyCubeGrid piece)
    {
        List<(long, List<Vector3I>)> moved = new();
        List<(Vector3I At, uint Hash)> withIds = piece
            .GetFatBlocks()
            .Select(block => (block.Position, GridBlocks.HashOf(block.SlimBlock)))
            .ToList();
        foreach ((long id, GridBlocks had) in view.Blocks)
        {
            MyEntities.TryGetEntityById(id, out MyEntity entity);
            // A block that the old grid still has here isn't in the piece, whatever the hashes say.
            bool Moved(Vector3I at, uint hash) =>
                had.MayHave(at, hash) && (entity as MyCubeGrid)?.GetCubeBlock(at) == null;
            if (withIds.Exists(block => Moved(block.At, block.Hash)))
                moved.Add(
                    (
                        id,
                        piece
                            .CubeBlocks.Where(block =>
                                Moved(block.Position, GridBlocks.HashOf(block))
                            )
                            .Select(block => block.Position)
                            .ToList()
                    )
                );
        }
        return moved;
    }

    /// <summary>
    /// The data of <paramref name="group"/>, or the last part of it, goes to the client next: takes the blocks of a piece
    /// off the client's old copy (<see cref="WaitsForMoved"/>). That needs no pause: both go in order, the client builds
    /// the piece aside with a list of ids of its own, and compares it with the rest only after it has freed the ids of all
    /// it removed (MyEntityCreationThread.ConsumeResult).
    /// </summary>
    /// <returns>False: not yet, this node has just replaced its ghost of the old grid. The game tries again.</returns>
    internal static bool TakeMoved(MyReplicationServer server, MyClient client, IMyStateGroup group)
    {
        ulong clientId = client.State.EndpointId.Id.Value;
        if (
            !Views.TryGetValue(clientId, out View view)
            || !view.Moving.Contains(group.Owner)
            || !ReplicationClientViewPatch.StreamEnds(group, client.State.EndpointId)
        )
            return true;
        if (group.Owner is not MyCubeGridReplicable { Instance: { } piece })
            return true;
        List<(long Grid, List<Vector3I> Cells)> all = MovedTo(view, piece);
        if (
            all.Any(old =>
                view.ByKey.ContainsKey(StableNetworkIds.KeyOfGrid(old.Grid))
                && WaitsForHeld(server, clientId, view, old.Grid, piece)
            )
        )
            return false;
        view.Moving.Remove(group.Owner);
        foreach ((long id, List<Vector3I> moved) in all)
        {
            if (!view.Blocks.TryGetValue(id, out GridBlocks had))
                continue;
            if (
                !MyEntities.TryGetEntityById(id, out MyCubeGrid grid)
                || MyExternalReplicable.FindByObject(grid) is not IMyReplicable root
                || !client.Replicables.ContainsKey(root)
            )
            {
                view.Blocks.Remove(id); // The client was told of its end meanwhile.
                continue;
            }
            Take(clientId, had, grid, moved);
            had.SplitMs = Environment.TickCount64;
            Count("movedBlocks", moved.Count);
        }
        return true;
    }

    private static void Take(ulong clientId, GridBlocks had, MyCubeGrid grid, List<Vector3I> cells)
    {
        GridBlocks.Changes changes = new() { Grid = grid };
        changes.Remove.AddRange(cells);
        PatchBlocks(clientId, changes);
        had.Show(grid, cells);
    }

    private static void Patched(GridBlocks had, GridBlocks.Changes changes)
    {
        foreach (Vector3I cell in changes.Remove)
            had.Show(cell, null);
        had.Show(changes.Grid, changes.Change);
        had.Show(changes.Grid, changes.Build, built: true);
    }

    /// <summary>The rest of the old grid is compared once no more pieces come. One that comes later still finds its
    /// place free, but its blocks are off the screen until then.</summary>
    private const int PiecesQuietMs = 5000;

    /// <summary>Longer than the Gateway holds back what the new node sends during a change: what comes out of that at
    /// once is one frame for the client.</summary>
    private const int IdsWaitMs = 2500;

    /// <summary>The game isn't to give the client this grid yet; it asks again with every refresh. Not for the grid the
    /// client sits in, unless that is a piece of what it lost.</summary>
    private static bool WaitsForIds(ulong clientId, View view, IMyReplicable replicable)
    {
        if (
            view.IdsFreeMs == 0
            || replicable is not MyCubeGridReplicable { Instance: { } grid }
            || Environment.TickCount64 >= view.IdsFreeMs
            || !view.SeatWaits && SitsIn(clientId, grid)
        )
            return false;
        bool brings = view.Blocks.TryGetValue(grid.EntityId, out GridBlocks had)
            ? GridBlocks
                .Differences(had, grid, names: false)
                ?.Build.Any(at => grid.GetCubeBlock(at)?.FatBlock != null) != false
            : grid.GetFatBlocks().Count > 0;
        if (brings)
            Count("waitedForIds");
        return brings;
    }

    /// <summary>SE-2848: the grid is simulated from now on, and its ghost was built anew while clients kept their copy of the
    /// one before. A ghost tells them nothing, since a client may know better from the grid's owner.</summary>
    internal static void TellUnsynced(MyCubeGrid grid)
    {
        if (
            !Enabled
            || MyMultiplayer.Static?.ReplicationLayer is not MyReplicationServer server
            || grid.GetFatBlocks().Where(block => block is MyGasTank or MyAssembler).ToList()
                is not { Count: > 0 } blocks
        )
            return;
        foreach (MyClient client in server.m_clientStates.Values.ToArray())
        foreach (MyCubeBlock block in blocks)
            if (
                client.IsReady
                && MyExternalReplicable.FindByObject(block) is IMyReplicable replicable
                && client.Replicables.ContainsKey(replicable)
            )
                DeltaAppliers.TellUnsynced(client.State.EndpointId.Id.Value, block);
    }

    private static bool SitsIn(ulong clientId, MyCubeGrid grid) =>
        grid.GetFatBlocks<MyCockpit>().Any(seat => seat.Pilot?.ControlSteamId == clientId);

    /// <summary>Nothing of this object is still to be sent to the client.</summary>
    private static bool IsOut(MyReplicationServer server, MyClient client, IMyReplicable one) =>
        !client.Replicables.ContainsKey(one)
        || SentWhole(server, client, client.State.EndpointId, one);

    /// <summary>The nearest of the unconfirmed grids in line gets its turn, if it is free. The game's own refresh would come
    /// to it only seconds later.</summary>
    private static void TickLine(MyReplicationServer server, MyClient client, View view, long now)
    {
        List<Held> line = view.ByKey.Values.Where(held => held.InLine != null).ToList();
        if (line.Count == 0)
            return;
        foreach (Held held in line)
            held.Deadline = Math.Max(held.Deadline, Deadline);
        if (!view.IsFree(one => IsOut(server, client, one), now))
            return;
        Vector3D at = client.State.Position ?? Vector3D.Zero;
        Held next = line.MinBy(held => held.InLine.GetAABB().DistanceSquared(at));
        IMyReplicable grid = next.InLine;
        // It is asked for again when it is still in the client's range; if not, its time runs out.
        next.InLine = null;
        if (grid.IsValid)
            server.RefreshReplicable(grid, client.State.EndpointId, client);
    }

    /// <summary>The pieces that waited for an old grid (<see cref="WaitsForMoved"/>), once it is here or late.</summary>
    private static void TickPieces(MyReplicationServer server, MyClient client, View view, long now)
    {
        if (view.Pieces.Count == 0)
            return;
        if (!view.AskForPieces && view.Awaited.Values.All(until => now < until))
            return;
        view.AskForPieces = false;
        IMyReplicable[] pieces = view.Pieces.ToArray();
        view.Pieces.Clear();
        foreach (IMyReplicable piece in pieces)
            if (piece.IsValid)
                server.RefreshReplicable(piece, client.State.EndpointId, client);
    }

    private static IEnumerable<MyPropertySyncStateGroup> Properties(
        MyReplicationServer server,
        IMyReplicable replicable
    ) => server.m_replicableGroups[replicable].OfType<MyPropertySyncStateGroup>();

    private static ulong RootKeyOf(IMyReplicable replicable) =>
        StableNetworkIds.KeyOf(RootOf(replicable));

    private static IMyReplicable RootOf(IMyReplicable replicable)
    {
        IMyReplicable root = replicable;
        while (root.GetParent() is { } parent)
            root = parent;
        return root;
    }

    /// <summary>A stamp the client takes for newer than <paramref name="ms"/>, the last one it got.</summary>
    internal static MyTimeSpan NewerThan(double ms) => MyTimeSpan.FromMilliseconds(ms + 1);

    /// <summary>The client has this replicable: known here as delivered, its state groups sent whole.</summary>
    private static void TakeOver(
        MyReplicationServer server,
        IMyReplicable replicable,
        MyClient client,
        ClientReplicableState held
    )
    {
        // A property that last changed here before it changed at the node the client comes from: the client would take
        // this node's value for an old one. The client's own stamp isn't enough: a stamp travels as milliseconds, and the
        // game's conversion there and back can lose a tick, so the client would refuse the value at every node change.
        MyTimeSpan stamp = NewerThan(held.Stamp);
        foreach (MyPropertySyncStateGroup group in Properties(server, replicable))
            for (int i = 0; i < group.m_propertyTimestamps.Count; i++)
                if (group.m_propertyTimestamps[i] < stamp)
                    group.m_propertyTimestamps[i] = stamp;
        server.AddClientReplicable(replicable, client, false);
        replicable.OnReplication();
        ReplicationClientViewPatch.ImportKept(server, client, replicable, held);
        MyReplicableClientData data = client.Replicables[replicable];
        data.IsPending = false;
        data.IsStreaming = false;
        client.PendingReplicables--;
        Count(
            replicable switch
            {
                MyCubeGridReplicable => "claimedGrids",
                MySafeZoneReplicable => "claimedZones",
                _ when IsLoose(replicable) => "claimedLoose",
                _ => "claimedParts",
            }
        );
    }

    private static void PatchBlocks(ulong clientId, GridBlocks.Changes changes)
    {
        GridBlocks.Send(clientId, changes);
        LateIntegrity.Patched(clientId, changes.Grid.EntityId, changes.Change);
        if (changes.Count > 0)
        {
            Count("patchedGrids");
            Count("patchedBlocks", changes.Count);
        }
        if (changes.Count > 0)
            Log(
                $"kept_view_patch client={clientId} grid={changes.Grid.EntityId} removed={changes.Remove.Count} built={changes.Build.Count} changed={changes.Change.Count} texts={changes.Renamed.Count}"
            );
    }

    /// <summary>
    /// SE-3498: a seated body whose grid is still queued for the client goes out with the grid's data or right after it, as
    /// the game does it. Announced before that as "the pilot of that seat", a body that leaves the seat before the data
    /// is taken would be missing for good: the client doesn't find it in the seat, and the server waits for its answer.
    /// </summary>
    private static bool WaitsForGrid(
        MyReplicationServer server,
        IMyReplicable replicable,
        MyCharacter pilot,
        MyClient client
    ) =>
        !m_standing
        && pilot.Parent is MyCockpit
        && client.State.CharacterReplicable != replicable
        && replicable.GetParent() is MyCubeGridReplicable grid
        && client.Replicables.ContainsKey(grid)
        && IsQueued(server, grid, client);

    /// <summary>The grid's data is still to be taken for the client, with everything in it at that time. Not so for a part
    /// of a split grid: the client makes that itself.</summary>
    private static bool IsQueued(MyReplicationServer server, IMyReplicable grid, MyClient client) =>
        server.m_replicableGroups.TryGetValue(grid, out List<IMyStateGroup> groups)
        && groups.Any(group =>
            ReplicationClientViewPatch.StreamQueued(group, client.State.EndpointId)
        );

    /// <summary>
    /// A pilot in a grid the client kept. The game sends a seated body as "the pilot of that seat", because the grid's
    /// stream brought the body along; here no stream did. It goes out as a body of its own that stands at the seat, and
    /// the seat's own event puts it in once the client has it (<see cref="TickBodies"/>).
    /// </summary>
    private static bool SeatInKeptGrid(
        MyReplicationServer server,
        IMyReplicable replicable,
        MyCharacter pilot,
        MyClient client,
        View view
    )
    {
        if (
            m_standing
            || pilot.Parent is not MyCockpit seat
            || !view.Kept.Contains(seat.CubeGrid.EntityId)
            || !client.Replicables.ContainsKey(replicable.GetParent())
        )
            return false;
        m_standing = true;
        try
        {
            server.AddForClient(replicable, client.State.EndpointId, client, true);
        }
        finally
        {
            m_standing = false;
        }
        view.Seating[replicable] = 0;
        // A client that still loads the seat keeps its events until then: the pilot sits in the frame the seat comes in.
        if (
            MyExternalReplicable.FindByObject(seat) is IMyReplicable block
            && client.IsReplicablePending(block)
        )
            TellSeated(client.State.EndpointId.Id.Value, seat, pilot);
        Count("pilotsSeated");
        return true;
    }

    /// <summary>Game thread: the pilots of <paramref name="grid"/>, until now a ghost, are about to sit down in it. A
    /// client whose copy was taken before this got the grid without them. SE-3498: a grid still queued for a client goes
    /// out with its pilots inside. If they came as bodies of their own too, a client that gets both in one frame would
    /// refuse the grid for the duplicate id, and never show it.</summary>
    internal static void PilotsToCome(MyCubeGrid grid)
    {
        if (!Enabled || MyExternalReplicable.FindByObject(grid) is not IMyReplicable root)
            return;
        MyReplicationServer server = Server();
        foreach (MyClient client in server.m_clientStates.Values)
        {
            if (!client.Replicables.ContainsKey(root))
                continue;
            // Also for a queued grid: a client that logged in on this node has no view yet, and Claim only asks
            // WaitsForGrid for one that has.
            View view = ViewOf(client.State.EndpointId.Id.Value);
            if (!IsQueued(server, root, client))
                view.Kept.Add(grid.EntityId);
        }
    }

    /// <summary>SE-3497, game thread: the data of a ghost grid is being written for a client without the puppet in one of
    /// its seats. True: the puppet goes to that client as a body of its own (<see cref="SeatInKeptGrid"/>). False while
    /// views aren't kept: then it has to be in the data.</summary>
    internal static bool PilotLeftOut(MyCubeGrid grid, MyCharacter puppet)
    {
        if (!Enabled)
            return false;
        ulong clientId = MyReplicationLayer.CurrentSerializationDestinationEndpoint.Id.Value;
        View view = ViewOf(clientId);
        view.Kept.Add(grid.EntityId);
        // It stood at the seat while the grid was queued, so the client has it already and isn't given it again.
        if (
            TryClient(Server(), clientId, out MyClient client)
            && MyExternalReplicable.FindByObject(puppet) is IMyReplicable body
            && client.Replicables.ContainsKey(body)
        )
            view.Seating[body] = 0;
        return true;
    }

    private static void TellSeated(ulong clientId, MyCockpit seat, MyCharacter pilot) =>
        GridBlocks.Only(
            clientId,
            () =>
                MyMultiplayer.RaiseEvent(
                    seat,
                    x => x.NotifyClientPilotChanged,
                    pilot.EntityId,
                    seat.m_pilotRelativeWorld,
                    seat.m_sitAnimation
                )
        );

    private static bool m_standing;

    /// <summary>Another player's body that this node has as another entity: the client keeps the old one until it has the
    /// new one, so the player never sees the place empty.</summary>
    private static void TickBodies(
        MyReplicationServer server,
        ulong clientId,
        MyClient client,
        View view
    )
    {
        foreach ((IMyReplicable pilot, long since) in view.Seating.ToArray())
        {
            bool there = client.Replicables.TryGetValue(pilot, out MyReplicableClientData data);
            if (there && (data.IsPending || data.IsStreaming))
                continue;
            if (
                !there
                || pilot is not MyCharacterReplicable { Instance: { Parent: MyCockpit seat } body }
            )
            {
                view.Seating.Remove(pilot);
                continue;
            }
            // The game drops an event of a block that the client wasn't given: the player would stand for good, unable to
            // walk or to leave the seat. In a grid that the client has only just confirmed, the seat comes later.
            long until = since;
            bool waits = WaitsForSeat(
                client,
                MyExternalReplicable.FindByObject(seat),
                ref until,
                Environment.TickCount64
            );
            if (since == 0 && until != 0)
                Count("pilotsWaited");
            if (waits)
            {
                view.Seating[pilot] = until;
                continue;
            }
            view.Seating.Remove(pilot);
            // First, or the client would put the old one out of the seat, onto its feet.
            Succeed(body.GetPlayerIdentityId());
            TellSeated(clientId, seat, body);
        }
        if (!view.ByKey.Values.Any(held => held.State.IsBody))
            return;
        foreach ((IMyReplicable one, MyReplicableClientData data) in client.Replicables.ToArray())
            if (
                !data.IsPending
                && !data.IsStreaming
                && one is MyCharacterReplicable { Instance: { } body }
                && !view.Seating.ContainsKey(one)
            )
                Succeed(body.GetPlayerIdentityId());

        void Succeed(long identity)
        {
            foreach (Held old in view.ByKey.Values.ToArray())
                if (old.State.IsBody && old.State.Identity == identity)
                    DestroyHeld(server, clientId, view, old.State.Key, "succeeded");
        }
    }

    /// <summary>True: the client doesn't have <paramref name="seat"/> yet, and there is time left. <paramref name="until"/>
    /// is when it runs out, 0 before the first question.</summary>
    internal static bool WaitsForSeat(MyClient client, IMyReplicable seat, ref long until, long now)
    {
        if (seat != null && client.IsReplicableReady(seat))
            return false;
        if (until == 0)
            until = now + SeatWaitMs;
        return now < until;
    }

    /// <summary>SE-3143: a player who leaves a seat while the client changes its node: the client never hears of it, on any
    /// node it comes to after that. It would take control of the empty seat once it gets a grid with it, a ghost of the
    /// piece for example, and the body couldn't move any more. Sent ahead of the grid. Not for remote controls: a ghost's
    /// may be the player's.</summary>
    private static void ReleaseSeats(ulong clientId, MyCubeGrid grid)
    {
        foreach (MyCockpit seat in grid.GetFatBlocks<MyCockpit>())
        {
            if (seat.Pilot != null || MySession.Static.Players.GetControllingPlayer(seat) != null)
                continue;
            MySession.Static.Players.ClusterNotifyReleased(clientId, seat.EntityId);
            Count("releasedSeats");
        }
    }

    /// <summary>A standing body, or the puppet of one, closes here and the same player's other one is to come: the clients
    /// that have it keep it that long. Called before the close.</summary>
    internal static void HoldBody(MyCharacter body)
    {
        if (
            !Enabled
            || body == null
            || body.IsDead
            || body.Parent != null
            || MyMultiplayer.Static?.ReplicationLayer is not MyReplicationServer server
            || MyExternalReplicable.FindByObject(body) is not IMyReplicable root
        )
            return;
        foreach (MyClient client in server.m_clientStates.Values.ToArray())
            if (
                client.IsReady
                && client.State.CharacterReplicable != root
                && Whole(server, client, root, _ => true, out _) is { } tree
            )
                HoldTree(server, client, tree, Deadline);
    }

    /// <summary>Writes a seated pilot as a standing body (<see cref="SeatInKeptGrid"/>). False: not asked for.</summary>
    internal static bool SaveStanding(MyCharacter pilot, BitStream stream, Endpoint endpoint)
    {
        if (!m_standing || pilot?.Parent == null)
            return false;
        MyObjectBuilder_Character builder;
        using (
            MyReplicationLayer.StartSerializingReplicable(
                MyExternalReplicable.FindByObject(pilot),
                endpoint
            )
        )
            builder = (MyObjectBuilder_Character)pilot.GetObjectBuilder();
        builder.MovementState = MyCharacterMovementEnum.Standing;
        builder.PositionAndOrientation = new MyPositionAndOrientation(pilot.WorldMatrix);
        stream.WriteBool(false);
        MyObjectBuilder_EntityBase value = builder;
        MySerializer.Write(stream, ref value, MyObjectBuilderSerializerKeen.Dynamic);
        return true;
    }

    // ================================================================== giving up

    /// <summary>
    /// SE-3258: the client gets this object anew, so it lost its old copy with all that hung under it, and gets that anew
    /// as well. What is still held of it would be taken for something the client has: a pilot who changed the node in a
    /// grid their client hadn't confirmed kept old health, oxygen and inventory. Here and not in
    /// <see cref="DestroyHeld"/>, as a held part knows only its root, the grid for a pilot's, and this node may not have
    /// the object yet when the client loses it. A grid is a root: its parts went with it.
    /// </summary>
    private static void DropParts(
        MyReplicationServer server,
        ulong clientId,
        View view,
        IMyReplicable anew
    )
    {
        if (view.ByKey.Count == 0 || anew is MyCubeGridReplicable)
            return;
        foreach (IMyReplicable part in server.m_replicables.GetChildren(anew))
        {
            if (view.Forget(StableNetworkIds.KeyOf(part)) is { } state)
            {
                if (state.IsOpen)
                    Doubtful.Taken(clientId, state.NetworkId);
                Count("droppedPart:parent anew");
            }
            DropParts(server, clientId, view, part);
        }
    }

    /// <summary>Node self-test, game thread: <paramref name="grid"/> has a pilot, and the client came with both.</summary>
    internal static void PartsOfNewBody(MyCubeGrid grid, Action<bool, string> check)
    {
        const ulong clientId = 3258; // no Steam id
        MyReplicationServer server = Server();
        MyCharacter pilot = grid.GetFatBlocks<MyCockpit>().First().Pilot;
        var body = (IMyReplicable)MyExternalReplicable.FindByObject(pilot);
        var stats = (IMyReplicable)MyExternalReplicable.FindByObject(pilot.StatComp);
        ulong root = StableNetworkIds.KeyOfGrid(grid.EntityId);
        check(
            body != null && stats?.GetParent() == body && RootKeyOf(stats) == root,
            "the pilot's health hangs under the body, and that under the grid (the fixture is wrong)"
        );
        MyClientState state = ((MyMultiplayerServerBase)MyMultiplayer.Static).CreateClientState();
        state.EndpointId = new Endpoint(new EndpointId(clientId), 0);
        var client = new MyClient(state, server.m_callback);
        List<IMyReplicable> parts = server.m_replicables.GetChildren(body).ToList();
        View view = ViewOf(clientId);
        try
        {
            void Add(ulong key, bool isBody = false) =>
                view.Add(
                    new ClientReplicableState
                    {
                        NetworkId = StableNetworkIds.IdOf(key),
                        Key = key,
                        RootKey = root,
                        IsBody = isBody,
                    },
                    Deadline
                );
            Add(root);
            Add(7);
            Add(StableNetworkIds.KeyOf(body), true);
            foreach (IMyReplicable part in parts)
                Add(StableNetworkIds.KeyOf(part));
            DestroyHeld(server, clientId, view, StableNetworkIds.KeyOf(body), "body");
            check(!Claim(server, body, client), "the body is sent anew");
            check(
                parts.Contains(stats)
                    && !parts.Any(part => view.ByKey.ContainsKey(StableNetworkIds.KeyOf(part))),
                "a body that is sent anew brings its health and other parts along"
            );
            check(!Claim(server, stats, client), "its health is sent");
            check(
                view.ByKey.Count == 2 && view.ByKey.ContainsKey(root) && view.ByKey.ContainsKey(7),
                "the grid and its other parts stay with the client"
            );
        }
        finally
        {
            Views.Remove(clientId);
        }
    }

    private static void DestroyHeld(
        MyReplicationServer server,
        ulong clientId,
        View view,
        ulong key,
        string reason
    )
    {
        if (view.Forget(key) is not { } state)
            return;
        if (state.IsOpen)
            Doubtful.Taken(clientId, state.NetworkId);
        bool root = state.Key == state.RootKey;
        if (root)
        {
            foreach (long grid in view.Blocks.Keys.ToArray())
                if (StableNetworkIds.KeyOfGrid(grid) == key)
                {
                    view.Blocks.Remove(grid);
                    view.Arrived(grid);
                }
            // The client destroys what hangs under it as well.
            foreach (
                ulong below in view
                    .ByKey.Values.Where(x => x.State.RootKey == key)
                    .Select(x => x.State.Key)
                    .ToArray()
            )
                view.Forget(below);
        }
        Destroy(server, clientId, state.NetworkId);
        view.Report?.Lost(key, reason, Environment.TickCount64);
        Count((root ? "droppedRoot:" : "droppedPart:") + reason);
        // A seated player is a part of the grid (SE-3261).
        if (root || state.IsBody)
            Log(
                $"kept_view_drop client={clientId} networkId={state.NetworkId} body={state.IsBody} root={root} reason={reason}"
            );
    }

    /// <summary>
    /// The game tells every client of an object's end, also those that don't have it from here. A client that keeps the
    /// object has it under the same id, so it must not hear of the end of this node's old copy.
    /// </summary>
    internal static void SpareHolders(
        MyReplicationServer server,
        IMyReplicable obj,
        List<EndpointId> recipients
    )
    {
        if (!Enabled)
            return;
        uint id = server.GetNetworkIdByObject(obj).Value;
        recipients.RemoveAll(client =>
            // Not ready: on its way here (nothing is adopted yet, and the Gateway passes on what this node sends it
            // meanwhile) or away from here. Nothing of its view is this node's to end.
            TryClient(server, client.Value, out MyClient state)
                && !state.IsReady
                && state != ReplicationClientViewPatch.Pruning
            || Holds(client.Value, id)
        );
    }

    /// <summary>The client kept an object with this id through its change to this node, which hasn't taken it over yet.
    /// </summary>
    internal static bool Holds(ulong client, uint id) =>
        Views.TryGetValue(client, out View view) && view.Ids.ContainsKey(id);

    /// <summary>
    /// The client says that it has the object. The game looks it up by its id alone, and a grid that was built again has
    /// the id of the copy before it: a message about that one can still be under way. Taken for the new copy, it would
    /// make the client's view say that the client has a grid it doesn't (<see cref="Whole"/>). False: it isn't about this
    /// copy, whose stream isn't out yet.
    /// </summary>
    internal static bool TakesReady(
        MyReplicationServer server,
        MyClient client,
        Endpoint endpoint,
        IMyReplicable obj
    )
    {
        if (!client.Replicables.TryGetValue(obj, out MyReplicableClientData data))
            return true;
        if (!data.IsPending)
        {
            client.PendingReplicables++; // The game takes one off for every message.
            return true;
        }
        if (
            !server.m_replicableGroups.TryGetValue(obj, out List<IMyStateGroup> groups)
            || groups.All(group => ReplicationClientViewPatch.StreamSent(group, endpoint))
        )
        {
            // The client has handled what was sent before this object, the removal of its old ship included.
            if (Views.TryGetValue(endpoint.Id.Value, out View view) && view.SeatWaits)
                (view.SeatWaits, view.IdsFreeMs) = (false, 0);
            return true;
        }
        Count("readyIgnored");
        if (Interlocked.Increment(ref m_readyIgnored) <= 20)
            Log($"kept_view_ready_ignored client={endpoint.Id.Value} object={obj.GetType().Name}");
        return false;
    }

    private static int m_readyIgnored;

    private static void Destroy(MyReplicationServer server, ulong clientId, uint networkId) =>
        ReplicationClientViewPatch.SendDestroy(
            server,
            new Endpoint(new EndpointId(clientId), 0),
            networkId
        );

    /// <summary>A grid that is gone for good: the clients that wait for its next copy lose theirs now.</summary>
    internal static void Gone(long grid)
    {
        if (
            Views.Count == 0
            || MyMultiplayer.Static?.ReplicationLayer is not MyReplicationServer server
        )
            return;
        ulong key = StableNetworkIds.KeyOfGrid(grid);
        foreach ((ulong client, View view) in Views)
            DestroyHeld(server, client, view, key, "grid gone");
    }

    /// <summary>
    /// SE-3141: the Registry's new list has these grids, and this node doesn't have them yet: it fetches a few at a time,
    /// and none from a node that is silent (true), as long as the Registry doesn't hold that node for dead. The clients
    /// keep them for as long, and then for the usual time.
    /// Only a list does that, so nothing is held for good: a grid that is gone, or whose node is dead, is in no list, and
    /// without a Registry there is none. One that can't be fetched goes after <see cref="FetchMs"/>; the time in which its
    /// node is silent doesn't count.
    /// </summary>
    internal static void StillThere(IEnumerable<(long Grid, bool Silent)> grids)
    {
        if (Views.Values.All(view => view.ByKey.Count == 0))
            return;
        Dictionary<ulong, bool> roots = grids.ToDictionary(
            x => StableNetworkIds.KeyOfGrid(x.Grid),
            x => x.Silent
        );
        foreach (View view in Views.Values)
            Count("waitedForFetch", view.Renew(roots, Deadline, Environment.TickCount64));
    }

    /// <summary>A change with 110 grids in view on a link with loss took 17 s to fetch the last one, when their node stood
    /// still for 5 s of it.</summary>
    private const long FetchMs = 120_000;

    private static long m_ticked;

    /// <summary>How long this node itself stood still before this update: nothing could arrive in that time, so it is off
    /// no deadline.</summary>
    internal static long StoodStill(ref long last, long now)
    {
        long since = last == 0 ? 0 : now - last;
        last = now;
        return since > 1000 ? since : 0;
    }

    /// <summary>Node self-test.</summary>
    internal static bool WaitsForFetches()
    {
        ulong grid = StableNetworkIds.KeyOfGrid(42),
            other = StableNetworkIds.KeyOfGrid(43);
        long now = Environment.TickCount64,
            first = now + 1000;
        View view = new();
        void Add(ulong key, ulong root, bool body = false) =>
            view.Add(
                new ClientReplicableState
                {
                    Key = key,
                    RootKey = root,
                    IsBody = body,
                },
                first
            );
        Add(grid, grid);
        Add(7, grid);
        Add(8, grid, body: true);
        Add(other, other);
        bool Are(params long[] deadlines) =>
            new[] { grid, 7UL, 8UL, other }
                .Select(key => view.ByKey[key].Deadline)
                .Zip(deadlines, (at, expected) => Math.Abs(at - expected) < 500)
                .All(right => right);
        int Listed(long at, bool silent = false) =>
            view.Renew(new() { [grid] = silent }, now + at + 10_000, now + at);
        bool renewed =
            Listed(5000) == 1 && Are(now + 15_000, now + 15_000, now + 5000 + BodyHoldMs, first);
        bool again = Listed(2000) == 0 && Are(now + 15_000, now + 15_000, now + 8000, first);
        // It can't be fetched: the time ends, however often it is listed.
        Listed(FetchMs - 1000);
        Listed(FetchMs + 9000);
        long end = now + FetchMs;
        bool ends = Are(end, end, end, first);
        // Unless its node is silent.
        Listed(FetchMs + 9000, silent: true);
        bool waits = Are(end + 19_000, end + 19_000, end + 9000 + BodyHoldMs, first);
        return renewed && again && ends && waits;
    }

    /// <summary>Node self-test.</summary>
    internal static bool TakesTurns()
    {
        View view = new();
        Held[] held = [new(), new(), new()];
        IMyReplicable[] grids =
        [
            new MyCubeGridReplicable(),
            new MyCubeGridReplicable(),
            new MyCubeGridReplicable(),
        ];
        HashSet<IMyReplicable> sent = new();
        bool Turn(int i, long now) =>
            view.TakesTurn(held[i], grids[i], sent.Contains, now)
            && held[i].InLine == null
            && !view.IsFree(sent.Contains, now);
        bool first = Turn(0, 1000);
        bool waits = !Turn(1, 1000) && !Turn(2, 5000) && held.Count(x => x.InLine != null) == 2;
        sent.Add(grids[0]);
        bool next = Turn(2, 5000) && !Turn(1, 5000) && held[1].InLine == grids[1];
        // The data of one never gets out.
        bool ends = !Turn(1, 5000 + TurnMs - 1) && Turn(1, 5000 + TurnMs);
        return first && waits && next && ends;
    }

    /// <summary>Every update.</summary>
    internal static void Tick()
    {
        GridBlocks.Tick();
        long stood = StoodStill(ref m_ticked, Environment.TickCount64);
        BlockTexts.Tick();
        LateIntegrity.Tick();
        TickDoubtful();
        if (Views.Count == 0)
            return;
        if (MyMultiplayer.Static?.ReplicationLayer is not MyReplicationServer server)
        {
            Views.Clear();
            return;
        }
        long now = Environment.TickCount64;
        foreach ((ulong clientId, View view) in Views.ToArray())
        {
            if (!TryClient(server, clientId, out MyClient client))
            {
                Views.Remove(clientId);
                continue;
            }
            TickBodies(server, clientId, client, view);
            if (stood != 0)
                foreach (Held held in view.ByKey.Values)
                {
                    held.Deadline += stood;
                    held.Latest += stood;
                }
            TickLoaded(server, clientId, client, view, now);
            TickLine(server, client, view, now);
            TickPieces(server, client, view, now);
            foreach (Held held in view.ByKey.Values.Where(x => now >= x.Deadline).ToArray())
                // What this node's shell of a grid lacks waits for the full ghost.
                if (
                    held.State.Key != held.State.RootKey
                    && !view.ByKey.ContainsKey(held.State.RootKey)
                    && view.Blocks.Count != 0
                    && view.Blocks.Keys.Any(grid =>
                        StableNetworkIds.KeyOfGrid(grid) == held.State.RootKey
                    )
                )
                    held.Deadline = Deadline;
                else
                    DestroyHeld(server, clientId, view, held.State.Key, "expired");
            Match(server, clientId, view);
            TickReport(server, clientId, client, view, now);
            TickTexts(clientId, client, view);
            if (now >= view.TextsLogMs)
                LogTexts(clientId, view);
        }
    }

    /// <summary>One line for each arrival.</summary>
    private static void LogTexts(ulong clientId, View view)
    {
        if (view.TextsLogMs == 0)
            return;
        view.TextsLogMs = 0;
        Log(
            $"kept_view_texts client={clientId} corrected={view.TextsSent} waiting={view.Texts.Values.Sum(late => late.Count)}"
        );
    }

    /// <summary>SE-3107: after the blocks. A block whose replicable the client lacks waits, whether its texts differ now or
    /// not: a change before it has the replicable would not reach it either.</summary>
    private static void SendTexts(
        ulong clientId,
        MyClient client,
        View view,
        GridBlocks.Changes changes
    )
    {
        if (changes.Names == null)
            return;
        Dictionary<Vector3I, uint> texts = new(changes.Names);
        // A client numbers the default name of a block that it builds itself: "Gyroscope 5" for the node's "Gyroscope 4".
        foreach (Vector3I at in changes.Build)
            if (BlockTexts.At(changes.Grid, at) != null)
                texts[at] = BlockTexts.Unknown;
        view.Texts[changes.Grid.EntityId] = texts;
        SendTexts(
            clientId,
            client,
            view,
            changes.Grid,
            changes.Renamed.Concat(changes.Build).ToHashSet()
        );
    }

    /// <summary>Sends what the client can take now, and leaves the rest in the view.</summary>
    private static void SendTexts(
        ulong clientId,
        MyClient client,
        View view,
        MyCubeGrid grid,
        HashSet<Vector3I> differ
    )
    {
        Dictionary<Vector3I, uint> rest = new();
        int sent = 0;
        foreach ((Vector3I at, uint had) in view.Texts[grid.EntityId])
        {
            if (
                BlockTexts.At(grid, at) is not { } owner
                || MyExternalReplicable.FindByObject(owner) is not IMyReplicable one
            )
                continue;
            if (!client.Replicables.ContainsKey(one))
                rest[at] = had;
            else if (differ?.Contains(at) ?? BlockTexts.HashOf(owner) != had)
            {
                if (!BlockTexts.Fits(owner))
                {
                    rest[at] = had;
                    continue;
                }
                BlockTexts.Send(clientId, owner);
                sent++;
            }
        }
        if (sent > 0)
            Count(differ == null ? "textsLate" : "textsSent", sent);
        view.TextsSent += sent;
        if (rest.Count == 0)
            view.Texts.Remove(grid.EntityId);
        else
            view.Texts[grid.EntityId] = rest;
    }

    private static void TickTexts(ulong clientId, MyClient client, View view)
    {
        foreach (long id in view.Texts.Keys.ToArray())
            if (
                MyEntities.TryGetEntityById(id, out MyEntity entity)
                && entity is MyCubeGrid { MarkedForClose: false } grid
                && MyExternalReplicable.FindByObject(grid) is IMyReplicable root
                && client.Replicables.ContainsKey(root)
            )
                SendTexts(clientId, client, view, grid, null);
            else
                view.Texts.Remove(id);
    }

    /// <summary>SE-3185: the client came from the grid's owner, and blocks were built between its leaving and the ghost's
    /// snapshot. Nobody else tells it. By now the feed has taken off the ghost what the client knew to be gone.</summary>
    private static void SendLacking(ulong clientId, GridBlocks had, MyCubeGrid grid)
    {
        if (had.Lacks == null || Environment.TickCount64 - had.LacksMs <= PiecesQuietMs)
            return;
        GridBlocks.Changes changes = new() { Grid = grid };
        changes.Build.AddRange(
            had.Lacks.Where(at =>
                grid.GetCubeBlock(at) is { } block
                && block.Position == at
                && !had.Has(at, GridBlocks.HashOf(block))
            )
        );
        had.Lacks = null;
        PatchBlocks(clientId, changes);
        Patched(had, changes);
    }

    /// <summary>A grid the client kept over an old ghost or a shell, and the same entity now has its owner's state.</summary>
    private static void Match(MyReplicationServer server, ulong clientId, View view)
    {
        foreach (long id in view.Blocks.Keys.ToArray())
        {
            if (
                !MyEntities.TryGetEntityById(id, out MyEntity entity)
                || entity is not MyCubeGrid { MarkedForClose: false } grid
                || GhostGrids.IsShell(grid)
                || MyExternalReplicable.FindByObject(grid) is not IMyReplicable root
                || !TryClient(server, clientId, out MyClient client)
                || !client.Replicables.ContainsKey(root)
            )
                continue;
            GridBlocks had = view.Blocks[id];
            if (GhostGrids.DamagedLately(grid) != null || had.Rest != null)
            {
                SendLacking(clientId, had, grid);
                if (
                    had.SplitMs == 0
                    || view.Moving.Any(client.Replicables.ContainsKey)
                    || Environment.TickCount64 - had.SplitMs <= PiecesQuietMs
                )
                    continue;
                had.SplitMs = 0;
                if (had.Rest != null)
                {
                    GridBlocks.Changes rest = new() { Grid = grid };
                    rest.Remove.AddRange(had.RestLeft().Select(one => one.At));
                    // Built in such a place since: the client had no room for it. A bigger one has its position elsewhere.
                    if (rest.Remove.Count > 0)
                        rest.Build.AddRange(
                            rest.Remove.Where(at => grid.GetCubeBlock(at)?.Position == at)
                                .Union(had.NewSince(GridBlocks.Of(grid)))
                        );
                    view.Blocks.Remove(id);
                    PatchBlocks(clientId, rest);
                    continue;
                }
                Take(clientId, had, grid, had.Gone(at => grid.GetCubeBlock(at) != null));
                // The texts wait for the owner's state.
                if (GridBlocks.Differences(had, grid, names: false) is { } newer)
                {
                    PatchBlocks(clientId, newer);
                    Patched(had, newer);
                }
                continue;
            }
            GridBlocks.Changes changes = GridBlocks.Differences(had, grid);
            if (changes != null && had.SplitMs != 0)
                had.LeaveRest(changes);
            else
                view.Blocks.Remove(id);
            if (changes != null)
            {
                PatchBlocks(clientId, changes);
                Patched(had, changes);
                SendTexts(clientId, client, view, changes);
            }
            else
            {
                // Too much to patch: the game streams the grid again.
                Count("droppedRoot:blocks");
                Log($"kept_view_drop client={clientId} grid={id} reason=blocks");
                server.RemoveForClient(root, client, true);
            }
        }
    }

    private static MyReplicationServer Server() =>
        (MyReplicationServer)MyMultiplayer.Static.ReplicationLayer;

    private static bool TryClient(MyReplicationServer server, ulong client, out MyClient view) =>
        server.m_clientStates.TryGetValue(new Endpoint(new EndpointId(client), 0), out view);

    /// <summary><c>GET /cluster/keep-view</c>. The Gateway reads <c>keeps</c> before it has the source keep a view.</summary>
    internal static object Status()
    {
        lock (Counters)
            return new
            {
                keeps = Enabled,
                smallViews = true, // SE-3241: ClientHandoverCodec.WriteSmall
                stableIds = StableNetworkIds.Given,
                takenIds = StableNetworkIds.Taken,
                takenRoots = StableNetworkIds.TakenRoots,
                hashed = GridBlocks.Cost,
                waiting = Views.ToDictionary(x => x.Key.ToString(), x => x.Value.ByKey.Count),
                shells = Views.ToDictionary(x => x.Key.ToString(), x => x.Value.Blocks.Count),
                // How many network ids each client knows: what the odds of two objects with one id depend on.
                ids = MyMultiplayer.GetReplicationServer() is { } server
                    ? server.m_clientStates.ToDictionary(
                        x => x.Key.Id.Value.ToString(),
                        x =>
                            x.Value.Replicables.Keys.Sum(one =>
                                1 + (server.m_replicableGroups.GetValueOrDefault(one)?.Count ?? 0)
                            )
                    )
                    : null,
                counters = new SortedDictionary<string, long>(Counters),
            };
    }
}

[HarmonyPatch(typeof(MyCharacterReplicable), nameof(MyCharacterReplicable.OnSave))]
internal static class StandingPilotSavePatch
{
    [HarmonyPrefix]
    private static bool Prefix(
        MyCharacterReplicable __instance,
        BitStream stream,
        Endpoint clientEndpoint,
        ref bool __result
    )
    {
        if (!KeptView.SaveStanding(__instance.Instance, stream, clientEndpoint))
            return true;
        __result = true;
        return false;
    }
}

/// <summary>SE-3117: what a piece took from an old grid goes from the client's copy of that right before the piece.
/// </summary>
[HarmonyPatch(typeof(MyReplicationServer), "SendStreamingEntry")]
internal static class KeptViewMovedPatch
{
    [HarmonyPrefix]
    private static bool Prefix(
        MyReplicationServer __instance,
        MyClient client,
        MyStateDataEntry entry
    ) => KeptView.TakeMoved(__instance, client, entry.Group);
}

[HarmonyPatch(typeof(MyReplicationServer), "SendReplicationDestroy")]
internal static class KeptDestroyPatch
{
    [HarmonyPrefix]
    private static bool Prefix(
        MyReplicationServer __instance,
        IMyReplicable obj,
        List<EndpointId> recipients
    )
    {
        KeptView.SpareHolders(__instance, obj, recipients);
        return recipients.Count > 0;
    }
}

[HarmonyPatch(typeof(MyReplicationServer), nameof(MyReplicationServer.ReplicableReady))]
internal static class KeptReadyPatch
{
    [HarmonyPrefix]
    private static bool Prefix(MyReplicationServer __instance, MyPacket packet)
    {
        if (!KeptView.Enabled)
            return true;
        BitStream stream = packet.BitStream;
        long position = stream.BitPosition;
        NetworkId id = stream.ReadNetworkId();
        bool loaded = stream.ReadBool();
        stream.SetBitPositionRead(position);
        if (KeptView.Ready(packet.Sender.Id.Value, id.Value, loaded))
        {
            packet.Return();
            return false;
        }
        if (
            !loaded
            || !__instance.m_clientStates.TryGetValue(packet.Sender, out MyClient client)
            || __instance.GetObjectByNetworkId(id) is not IMyReplicable obj
            || KeptView.TakesReady(__instance, client, packet.Sender, obj)
        )
            return true;
        packet.Return();
        return false;
    }
}
