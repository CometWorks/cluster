using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Replication;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Library.Collections;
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
/// go as the game's own events (<see cref="GridBlocks"/>), the state groups are sent whole.
/// <para>
/// What the new node does not have after <c>flip.keepViewSeconds</c> is destroyed on the client, as everything was before.
/// Each fallback is for one grid, is logged as <c>kept_view_*</c> and counted (<see cref="Status"/>).
/// </para>
/// Game thread only.
/// </summary>
internal static class KeptView
{
    /// <summary>More than this in one view: the rest is streamed again. The handover state has a limit of 100,000.</summary>
    private const int MaxReplicables = 60000;

    private sealed class Held
    {
        public ClientReplicableState State;
        public long Deadline;
    }

    private sealed class View
    {
        public readonly Dictionary<ulong, Held> ByKey = new();

        /// <summary>Every network id the client uses for what is held, state groups included.</summary>
        public readonly Dictionary<uint, ulong> Ids = new();

        /// <summary>The blocks of the client's copy of a grid, while they are not known to be the owner's: the grid is
        /// held, or this node shows a shell of it, or a ghost that differs.</summary>
        public readonly Dictionary<long, GridBlocks> Blocks = new();

        /// <summary>The grids whose copy the client kept: this node never sent it their pilots.</summary>
        public readonly HashSet<long> Kept = new();

        public void Add(ClientReplicableState state, long deadline)
        {
            Forget(state.Key);
            ByKey[state.Key] = new Held { State = state, Deadline = deadline };
            Ids[state.NetworkId] = state.Key;
            for (int i = 0; i < state.Groups; i++)
                Ids[StableNetworkIds.IdOf(StableNetworkIds.GroupKey(state.Key, i))] = state.Key;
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

    private static void Count(string name, long by = 1)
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
    /// the root is not one of them. One it only has in part is left out with all below it.</summary>
    private static List<IMyReplicable> Whole(
        MyReplicationServer server,
        MyClient client,
        IMyReplicable root,
        Func<IMyReplicable, bool> takes
    )
    {
        List<IMyReplicable> all = new List<IMyReplicable>();
        if (Takes(root))
            all.Add(root);
        for (int i = 0; i < all.Count; i++)
            foreach (IMyReplicable child in server.m_replicables.GetChildren(all[i]))
                if (Takes(child))
                    all.Add(child);
        return all.Count == 0 ? null : all;

        bool Takes(IMyReplicable one) =>
            client.Replicables.TryGetValue(one, out MyReplicableClientData data)
            && !data.IsPending
            && !data.IsStreaming
            && !ReplicationNetworkIdPatch.IsDetachedProxy(one)
            && StableNetworkIds.Has(server, one, StableNetworkIds.KeyOf(one))
            && takes(one);
    }

    /// <summary>What the client keeps when it leaves for another node: every grid and living body it has whole, its own
    /// standing body only as <see cref="CarriedBody"/> allows. Roots stand before what hangs under them.</summary>
    internal static List<List<IMyReplicable>> Leaving(ulong clientId, MyCharacter standing)
    {
        MyReplicationServer server = Server();
        List<List<IMyReplicable>> trees = new();
        if (!TryClient(server, clientId, out MyClient client))
            return trees;
        bool body = standing != null && CarriedBody.MayStay(clientId, standing);
        int count = 0,
            refused = 0;
        bool floorLeaves = false;
        foreach (IMyReplicable root in client.Replicables.Keys.ToArray())
        {
            if (
                root is not (MyCubeGridReplicable or MyCharacterReplicable)
                || root.GetParent() != null
            )
                continue;
            List<IMyReplicable> tree =
                count > MaxReplicables
                    ? null
                    : Whole(
                        server,
                        client,
                        root,
                        one =>
                            one is not MyCharacterReplicable { Instance: var each }
                            || !each.IsDead && (each != standing || body)
                    );
            if (tree == null)
            {
                refused++;
                floorLeaves |=
                    standing != null
                    && root is MyCubeGridReplicable { Instance: { } grid }
                    && grid.PositionComp.WorldAABB.GetInflated(3)
                        .Contains(standing.PositionComp.GetPosition()) == ContainmentType.Contains;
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
        Count("releaseRefused", refused);
        return trees;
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
                entry.IsBody = one is MyCharacterReplicable;
            }
            if (tree[0] is MyCubeGridReplicable { Instance: { } grid })
                state.Grids.Add(
                    view != null && view.Blocks.TryGetValue(grid.EntityId, out GridBlocks unmatched)
                        ? unmatched
                        : GridBlocks.Of(grid)
                );
        }
    }

    /// <summary>The source's last step for a client that moves to another node: <paramref name="state"/> says what the
    /// client keeps, and all of it leaves the client's view here without a destroy.</summary>
    internal static void Release(
        ulong clientId,
        ClientHandoverState state,
        List<List<IMyReplicable>> trees
    )
    {
        MyReplicationServer server = Server();
        Mark(server, clientId, state, trees);
        foreach (List<IMyReplicable> tree in trees)
            ReplicationServerPatch.LetGo(clientId, tree[0]);
        if (!Views.Remove(clientId, out View view))
            return;
        // Held here since a grid was replaced or closed, or missing in this node's shell of a grid: it goes along.
        state.Replicables.AddRange(view.ByKey.Values.Select(held => held.State));
        HashSet<long> listed = state.Grids.Select(grid => grid.Grid).ToHashSet();
        state.Grids.AddRange(view.Blocks.Values.Where(grid => !listed.Contains(grid.Grid)));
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
    /// it. Called before the close.</summary>
    internal static void Hold(MyEntity entity)
    {
        if (
            !Enabled
            || entity is not MyCubeGrid grid
            || MyMultiplayer.Static?.ReplicationLayer is not MyReplicationServer server
            || MyExternalReplicable.FindByObject(grid) is not IMyReplicable root
        )
            return;
        GridBlocks blocks = null;
        foreach (MyClient client in server.m_clientStates.Values.ToArray())
        {
            if (!client.IsReady || !client.Replicables.ContainsKey(root))
                continue;
            ulong id = client.State.EndpointId.Id.Value;
            List<IMyReplicable> tree = Whole(
                server,
                client,
                root,
                // Another player's body comes back as another entity: a puppet, or the body in place of one.
                one => one is not MyCharacterReplicable || one == client.State.CharacterReplicable
            );
            if (tree == null)
            {
                Count("holdRefused");
                continue;
            }
            HashSet<IMyReplicable> taken = tree.ToHashSet();
            ClientHandoverState state = ReplicationClientViewPatch.ExportKept(server, client, tree);
            View view = ViewOf(id);
            if (!view.Blocks.ContainsKey(grid.EntityId))
                view.Blocks[grid.EntityId] = blocks ??= GridBlocks.Of(grid);
            Mark(server, id, state, new List<List<IMyReplicable>> { tree });
            // The rest goes from the client now: nobody would name it again.
            foreach (IMyReplicable one in tree)
            foreach (IMyReplicable child in server.m_replicables.GetChildren(one))
                if (!taken.Contains(child) && client.Replicables.ContainsKey(child))
                    Destroy(server, id, server.GetNetworkIdByObject(child).Value);
            server.RemoveForClient(root, client, false);
            long deadline = Deadline;
            foreach (ClientReplicableState entry in state.Replicables)
                view.Add(entry, deadline);
            Count("held");
        }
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
        List<GridBlocks> grids
    )
    {
        // Whatever was held here from an earlier visit, the client's copies of now are in this list.
        Views.Remove(clientId);
        MyReplicationServer server = Server();
        if (kept.Count == 0 || !TryClient(server, clientId, out MyClient client))
            return;
        View view = ViewOf(clientId);
        long deadline = Deadline;
        foreach (ClientReplicableState entry in kept)
            view.Add(entry, deadline);
        foreach (GridBlocks grid in grids)
            view.Blocks[grid.Grid] = grid;
        int roots = 0,
            claimed = 0;
        foreach (ClientReplicableState root in kept.Where(entry => entry.Key == entry.RootKey))
        {
            roots++;
            if (
                server.GetObjectByNetworkId(new NetworkId(root.NetworkId)) is not IMyReplicable here
                || StableNetworkIds.KeyOf(here) != root.Key
            )
                continue;
            server.AddForClient(here, client.State.EndpointId, client, true);
            if (!client.Replicables.TryGetValue(here, out _) || view.ByKey.ContainsKey(root.Key))
                continue;
            claimed++;
            if (root.Layer >= 0 && root.Layer < client.UpdateLayers.Length)
            {
                client.ReplicableToLayer[here] = client.UpdateLayers[root.Layer];
                client.UpdateLayers[root.Layer].Replicables.Add(here);
            }
        }
        // A body this node doesn't have by now is a puppet here, another entity: the client would see the player twice.
        HashSet<ulong> held = view.ByKey.Keys.ToHashSet();
        foreach (ClientReplicableState entry in kept)
            if (held.Contains(entry.Key) && entry.IsBody)
                DestroyHeld(server, clientId, view, entry.Key, "body");
        Log(
            $"kept_view_arrive client={clientId} replicables={kept.Count} roots={roots} claimed={claimed} waiting={view.ByKey.Count}"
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
        ulong key = StableNetworkIds.KeyOf(replicable);
        if (key != 0 && view.ByKey.TryGetValue(key, out Held held))
        {
            string refused =
                !StableNetworkIds.Has(server, replicable, key) ? "ids"
                : server.m_replicableGroups[replicable].Count != held.State.Groups ? "groups"
                : RootKeyOf(replicable) != held.State.RootKey ? "root"
                : null;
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
                    // the owner's state is here.
                    if (damaged != null)
                        changes?.Only(damaged);
                    else if (changes == null)
                        refused = "blocks";
                    if (damaged == null || GridBlocks.Of(grid).Sum == blocks.Sum)
                        view.Blocks.Remove(grid.EntityId);
                    else
                        Count("claimedOldGhost");
                }
            }
            if (refused == null)
            {
                TakeOver(server, replicable, client, view.Forget(key));
                if (grid != null)
                {
                    view.Kept.Add(grid.EntityId);
                    if (changes != null)
                        PatchBlocks(clientId, changes);
                }
                foreach (
                    IMyReplicable child in server.m_replicables.GetChildren(replicable).ToArray()
                )
                    // A grid's other children come with its streaming group's next send, as the game does it.
                    if (grid == null || view.ByKey.ContainsKey(StableNetworkIds.KeyOf(child)))
                        server.AddForClient(child, client.State.EndpointId, client, true);
                return true;
            }
            DestroyHeld(server, clientId, view, key, refused);
        }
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
        }
        else if (replicable is MyCharacterReplicable { Instance: { } pilot })
            return SeatInKeptGrid(server, replicable, pilot, client, view);
        return false;

        void Collide(uint id)
        {
            if (view.Ids.TryGetValue(id, out ulong other))
                DestroyHeld(server, clientId, view, other, "id used by another object");
        }
    }

    private static ulong RootKeyOf(IMyReplicable replicable)
    {
        IMyReplicable root = replicable;
        while (root.GetParent() is { } parent)
            root = parent;
        return StableNetworkIds.KeyOf(root);
    }

    /// <summary>The client has this replicable: known here as delivered, its state groups sent whole.</summary>
    private static void TakeOver(
        MyReplicationServer server,
        IMyReplicable replicable,
        MyClient client,
        ClientReplicableState held
    )
    {
        server.AddClientReplicable(replicable, client, false);
        replicable.OnReplication();
        ReplicationClientViewPatch.ImportKept(server, client, replicable, held);
        MyReplicableClientData data = client.Replicables[replicable];
        data.IsPending = false;
        data.IsStreaming = false;
        client.PendingReplicables--;
        Count(replicable is MyCubeGridReplicable ? "claimedGrids" : "claimedParts");
    }

    private static void PatchBlocks(ulong clientId, GridBlocks.Changes changes)
    {
        GridBlocks.Send(clientId, changes);
        if (changes.Texts)
            Count("textsDiffer");
        if (changes.Count > 0)
        {
            Count("patchedGrids");
            Count("patchedBlocks", changes.Count);
        }
        if (changes.Count > 0 || changes.Texts)
            Log(
                $"kept_view_patch client={clientId} grid={changes.Grid.EntityId} removed={changes.Remove.Count} built={changes.Build.Count} changed={changes.Change.Count} texts={changes.Texts}"
            );
    }

    /// <summary>
    /// A pilot in a grid the client kept. The game sends a seated body as "the pilot of that seat", because the grid's
    /// stream brought the body along; here no stream did. It goes out as a body of its own that stands at the seat, and
    /// the seat's own event puts it in, which the client repeats until it has the body.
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
        GridBlocks.Only(
            client.State.EndpointId.Id.Value,
            () =>
                MyMultiplayer.RaiseEvent(
                    seat,
                    x => x.NotifyClientPilotChanged,
                    pilot.EntityId,
                    seat.m_pilotRelativeWorld,
                    seat.m_sitAnimation
                )
        );
        Count("pilotsSeated");
        return true;
    }

    private static bool m_standing;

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
        bool root = state.Key == state.RootKey;
        if (root)
        {
            foreach (long grid in view.Blocks.Keys.ToArray())
                if (StableNetworkIds.KeyOfGrid(grid) == key)
                    view.Blocks.Remove(grid);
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
        Count((root ? "droppedRoot:" : "droppedPart:") + reason);
        if (root)
            Log(
                $"kept_view_drop client={clientId} networkId={state.NetworkId} body={state.IsBody} reason={reason}"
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
        if (Views.Count == 0)
            return;
        uint id = server.GetNetworkIdByObject(obj).Value;
        recipients.RemoveAll(client =>
            Views.TryGetValue(client.Value, out View view) && view.Ids.ContainsKey(id)
        );
    }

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

    /// <summary>Every update.</summary>
    internal static void Tick()
    {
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
            if (!TryClient(server, clientId, out _))
            {
                Views.Remove(clientId);
                continue;
            }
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
        }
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
                || GhostGrids.DamagedLately(grid) != null
                || MyExternalReplicable.FindByObject(grid) is not IMyReplicable root
                || !TryClient(server, clientId, out MyClient client)
                || !client.Replicables.ContainsKey(root)
            )
                continue;
            GridBlocks.Changes changes = GridBlocks.Differences(view.Blocks[id], grid);
            view.Blocks.Remove(id);
            if (changes != null)
                PatchBlocks(clientId, changes);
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
                stableIds = StableNetworkIds.Given,
                takenIds = StableNetworkIds.Taken,
                waiting = Views.ToDictionary(x => x.Key.ToString(), x => x.Value.ByKey.Count),
                shells = Views.ToDictionary(x => x.Key.ToString(), x => x.Value.Blocks.Count),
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
