using System.Globalization;

namespace ClusterRegistry;

/// <summary>A live node on a gone holder's host that serves that holder's catalogued save files (T-0323).</summary>
internal sealed record HolderProxy(string Node, string Endpoint);

/// <summary>
/// T-0323: save holders that stopped for good, and the registry rows they leave behind.
///
/// Under node control (T-0320) every start, recycle and remove gives a node a fresh id that never comes back, so a
/// stopped node's <see cref="NodeRegistration"/> row stays Empty (or Dead) forever while its data dir still holds
/// catalogued saves. Such a node is a GONE holder: a regular row, Empty or Dead, not in the node-control plan while
/// node control is active (only planned ids may register then, so it can never register again).
///
/// Reachability. <see cref="HolderUsable"/> keeps treating an Empty holder as usable, and that is only true while
/// something can serve its files: its own process is gone. A gone holder's files are therefore served by a PROXY, a live
/// regular node on the gone holder's host (<see cref="HostKey"/>; a pre-T-0320 row without a host is on the gateway
/// host).
///
/// Dead holders (T-0348). A crashed or killed node's registered files survive the process, and every fetch is
/// checksum-verified by the requester. Unlike an Empty holder, a Dead one is usable only WHILE a proxy exists
/// (<see cref="DeadHolderServed"/>): Dead is also what a host cut leaves. A Dead row that node control still lists
/// (Failed, until its replacement serves) is not gone; a lapsed lease alone (Active/Closed) is not gone either.
///
/// Release. Nothing ever removed these rows. <see cref="ReleaseGoneRows"/> (after each retention pass) drops a gone
/// holder's location from a global save being deleted or one that live holders already cover, then removes the row of
/// a gone node that nothing names any more: no global save, voxel base or journal. The node history (the audit record)
/// is not touched.
///
/// T-0340 step 6: in host-store mode a holder whose row was released is still served through its host
/// (<see cref="ReleasedHolderHost"/>, HostStore.cs). #1210: a managed deployment releases the same way
/// (<see cref="ReleaseByHost"/>); a slot a new generation dropped is gone.
/// </summary>
internal sealed partial class GatewayRegistry
{
    internal int ReleasedRows { get; private set; }
    internal int DroppedGoneLocations { get; private set; }

    /// <summary>Settable for the self-test only: its fixtures name their hosts, and must not depend on the machine they run on.</summary>
    internal static string MachineHost = Environment.MachineName.Split('.')[0];

    /// <summary>Self-test switches that restore the pre-T-0323 behaviour, to earn each red: no proxy for a gone holder,
    /// no release pass.</summary>
    internal static bool ProxyGoneHolders = true,
        ReleaseGoneRowsEnabled = true;

    /// <summary>Self-test switch: serve dead holders' endpoints as before SE-2299, to earn the red.</summary>
    internal static bool HideDeadHolderEndpoints = true;

    /// <summary>
    /// SE-2299: a served copy leaves out the endpoint of a holder the registry knows is dead. After a restore the save
    /// rows still named the backup's hosts, and the new World Authority asked those dead peers for the global save
    /// every 10 s; next to a running source cluster that reached the live one. Only the served copy changes: a holder
    /// with no endpoint counts as usable on trust, so the stored rows keep theirs, and a holder that registers again
    /// refreshes it and is served at once. Caller holds _lock.
    /// </summary>
    private void DropDeadEndpoint(Dictionary<string, string> endpoints, string holder)
    {
        if (HideDeadHolderEndpoints && HolderKnownDead(holder))
            endpoints.Remove(holder);
    }

    /// <summary>Self-test switch that restores the pre-T-0348 rule (only an Empty gone holder's files are servable), to earn the red.</summary>
    internal static bool ServeDeadGoneHolders = true;

    /// <summary>Self-test switch that restores the pre-#1210 rule (no row is gone in managed mode), to earn the red.</summary>
    internal static bool ManagedRemovedSlotsGone = true;

    /// <summary>A regular node that stopped for good: Empty or Dead, and not in the plan while node control is active.
    /// #1210: in managed mode, not in the current inventory (a later generation dropped its slot, e.g. a hot spare
    /// count lowered): the Host never starts that node id again, so its row would otherwise stay Empty forever.</summary>
    private bool IsGone(string node, NodeRegistration row) =>
        row.Role == NodeRole.Regular
        && row.State is NodeState.Empty or NodeState.Dead
        && (
            NodeControlActive
                ? !Control.Live.ContainsKey(node)
                : ManagedRemovedSlotsGone
                    && _state.ManagedDeployment is { } managed
                    && !managed.Slots.Any(slot => slot.Node == node)
        )
        // T-0340: with the host store in force a host's row is a store, judged by its state, never a stopped node.
        && !(_hostStore && IsHostHolder(node));

    /// <summary>T-0348: a Dead holder counts as usable (<see cref="HolderUsable"/>) exactly while it is gone and a live node on
    /// its host can serve its files. No proxy (a host cut, or no node on that host yet): unusable, as every Dead holder was.</summary>
    private bool DeadHolderServed(NodeRegistration row) =>
        ServeDeadGoneHolders
        && ProxyGoneHolders
        && row.State == NodeState.Dead
        && IsGone(row.Node, row)
        && ProxyFor(row) != null;

    /// <summary>The host a node's files live on. A row from before T-0320 has none: every such save was written on the gateway host.</summary>
    private string HostKey(NodeRegistration row) => row.Host ?? GatewayHost ?? MachineHost;

    /// <summary>A live regular node on <paramref name="gone"/>'s host that can serve its files: Active before Closed, then by id.</summary>
    private NodeRegistration? ProxyFor(NodeRegistration gone)
    {
        string host = HostKey(gone);
        DateTimeOffset now = _clock();
        NodeRegistration? best = null;
        foreach (NodeRegistration row in _state.Nodes.Values)
        {
            if (
                row.Role != NodeRole.Regular
                || row.State is not (NodeState.Active or NodeState.Closed)
                || row.LeaseExpires <= now
                || string.IsNullOrWhiteSpace(row.ControlEndpoint)
                || !string.Equals(HostKey(row), host, StringComparison.OrdinalIgnoreCase)
            )
                continue;
            if (best == null)
                best = row;
            else if ((row.State == NodeState.Active) != (best.State == NodeState.Active))
            {
                if (row.State == NodeState.Active)
                    best = row;
            }
            else if (string.CompareOrdinal(row.Node, best.Node) < 0)
                best = row;
        }
        return best;
    }

    /// <summary>
    /// Drops what no longer needs a gone holder and removes the rows of gone nodes that nothing names (see the class
    /// summary). Runs after each retention pass. What is in memory pins a row (<see cref="NamedInMemory"/>): a location
    /// a stopped node still holds, a voxel base or journal. In store mode and in managed mode a released row leaves its
    /// host in the alias map (<see cref="ReleaseByHost"/>), so a save that still names the id is served through that
    /// host (<see cref="ReleasedHolderHost"/>).
    /// </summary>
    internal string[] ReleaseGoneRows()
    {
        if (!ReleaseGoneRowsEnabled)
            return [];
        lock (_lock)
        {
            (string[] candidates, int dropped, int goneCount) = PrepareGoneRowRelease();
            return FinishGoneRowRelease(candidates, dropped, goneCount);
        }
    }

    /// <summary>Step 6's release: the released row's host frozen in the alias map, its files served through that host
    /// (<see cref="ReleasedHolderHost"/>). In store mode, and in managed mode (#1210): there no location a node id holds
    /// is ever re-keyed or deleted.</summary>
    private bool ReleaseByHost => _hostStore || _state.ManagedDeployment is not null;

    /// <summary>The ids that a gone holder's in-memory references could be (see <see cref="ReleaseGoneRows"/>). Caller holds _lock.</summary>
    private HashSet<string> NamedInMemory()
    {
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (GlobalSaveRegistration global in _state.GlobalSaves.Values)
        foreach (string location in global.Locations)
            named.Add(global.LocationHolders.GetValueOrDefault(location, global.Node));
        foreach (VoxelBaseRegistration voxel in _state.VoxelBases.Values)
            named.Add(voxel.Node);
        foreach (VoxelJournalRegistration journal in _state.VoxelJournals.Values)
            named.Add(journal.Node);
        return named;
    }

    /// <summary>Step 1 (caller holds _lock): drop the locations nothing needs and pick the gone ids no in-memory state
    /// names.</summary>
    private (string[] Candidates, int Dropped, int Gone) PrepareGoneRowRelease()
    {
        var gone = new HashSet<string>(
            _state.Nodes.Where(x => IsGone(x.Key, x.Value)).Select(x => x.Key),
            StringComparer.Ordinal
        );
        if (gone.Count == 0)
            return ([], 0, 0);
        int dropped = 0;
        foreach (GlobalSaveRegistration global in _state.GlobalSaves.Values.ToArray())
        {
            if (!global.LocationHolders.Values.Any(gone.Contains))
                continue;
            // (A released holder serves no global save - there is no proxied global fetch - so it covers none.)
            if (
                !global.PendingDelete
                && !global.LocationHolders.Values.Any(holder =>
                    !gone.Contains(holder)
                    && ReleasedHolderHost(holder) == null
                    && HolderUsable(holder)
                )
            )
                continue;
            string[] locations = global
                .Locations.Where(location =>
                    gone.Contains(global.LocationHolders.GetValueOrDefault(location, global.Node))
                )
                .ToArray();
            foreach (string location in locations)
            {
                string holder = global.LocationHolders.GetValueOrDefault(location, global.Node);
                global.Locations.Remove(location);
                global.LocationHolders.Remove(location);
                if (!global.LocationHolders.ContainsValue(holder))
                    global.HolderEndpoints.Remove(holder);
            }
            if (locations.Length != 0)
            {
                Touch(global);
                dropped += locations.Length;
            }
            // SE-1346: a global retention released whose last copy was on a gone holder is done.
            if (global.PendingDelete && global.Locations.Count == 0)
                RemoveGlobal(global.SaveId);
        }
        DroppedGoneLocations += dropped;
        if (dropped != 0)
            Persist();
        HashSet<string> named = NamedInMemory();
        // Never below the id counter: a released id must stay unallocatable (AllocateNodeId floors on the rows too).
        // Managed ids are the inventory's, never allocated: a later inventory that names one again starts a fresh row.
        bool managed = _state.ManagedDeployment is not null;
        string[] candidates = gone.Where(node =>
                !named.Contains(node)
                && (managed || NodeNumber(node) == 0 || NodeNumber(node) < Control.NextNodeNumber)
            )
            .Order(StringComparer.Ordinal)
            .ToArray();
        return (candidates, dropped, gone.Count);
    }

    /// <summary>Step 2 (caller holds _lock): release the candidates.</summary>
    private string[] FinishGoneRowRelease(string[] candidates, int dropped, int goneCount)
    {
        bool storeRelease = ReleaseByHost;
        string[] released = candidates
            .Where(node =>
                _state.Nodes.TryGetValue(node, out NodeRegistration? row)
                && IsGone(node, row)
                // Step 6: the row goes only once its host is in the alias map.
                && (!storeRelease || FreezeReleasedHost(node))
            )
            .ToArray();
        foreach (string node in released)
        {
            NodeRegistration row = _state.Nodes[node];
            _state.Nodes.Remove(node);
            foreach (
                string key in _state
                    .VoxelReplicas.Where(x => x.Value.Node == node)
                    .Select(x => x.Key)
                    .ToArray()
            )
                _state.VoxelReplicas.Remove(key);
            ReleasedRows++;
            Emit(
                "node.row-released",
                node,
                new Dictionary<string, string>
                {
                    ["state"] = row.State.ToString(),
                    ["host"] = HostKey(row),
                    ["epoch"] = row.Epoch.ToString(CultureInfo.InvariantCulture),
                }
            );
        }
        if (dropped != 0 || released.Length != 0)
            Console.WriteLine(
                $"registry: gone holders: dropped {dropped} location(s) no recovery needs, released {released.Length} row(s)"
                    + (released.Length == 0 ? "" : $" ({string.Join(",", released)})")
                    + $"; {goneCount - released.Length} gone row(s) kept"
            );
        if (released.Length != 0)
            Persist();
        return released;
    }

    /// <summary>The release pass on demand (self-test; production runs it after each retention pass).</summary>
    internal string[] ReleaseGoneRowsNow() => ReleaseGoneRows();
}
