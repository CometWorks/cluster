using System.Security.Cryptography;
using System.Text.Json;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

/// <summary>
/// SE-2942: unit saves as durable as partition saves were (Models/UnitSaves, Docs/Gateway/StateDurability.md, "Unit
/// saves"). The Registry store holds the newest save of every unit; this adds what partition saves had around them:
/// <list type="bullet">
/// <item>Group commit. A periodic save is answered only once registry.db holds it, at most one commit per
/// <see cref="UnitCommitInterval"/> for all of them, so a Registry crash never loses a save its owner was told is
/// kept.</item>
/// <item>A copy on every host. A node of each host that runs regular nodes copies every unit's current save into
/// its store (GET /registry/unit-copies/next), so a unit loads from a local file on any host and the saves outlive
/// the Registry host. Each host keeps the newest <c>UnitCopies.Keep</c> (10) copies per unit. The copies are paced
/// per host by their own byte budget and stop while the node is in a unit flip or its simulation lags.
/// Beside them each host keeps the unit index (UnitIndex.cs). <c>--import-unit-copies</c> rebuilds the units and the
/// characters from both after the loss of the Registry, into a restored backup or an empty registry.</item>
/// <item>The clean stop. A Closed node writes a final save of every unit it simulates before it reports Empty
/// (GhostGrids.Final.cs). The stop's dirty list names a unit without one, its manifest and snapshot list every unit's
/// save, and the next start is warm only when every unit's save is the one the manifest names.</item>
/// <item>Online snapshots and the recovery readiness report cover units.</item>
/// </list>
/// </summary>
internal sealed partial class GatewayRegistry
{
    /// <summary>The longest a periodic unit save waits for its commit (CLUSTER_UNIT_SAVE_COMMIT_MS, default 500).</summary>
    internal static TimeSpan UnitCommitInterval = TimeSpan.FromMilliseconds(
        EnvInt("CLUSTER_UNIT_SAVE_COMMIT_MS", 500)
    );

    /// <summary>Byte budget per second for the unit save copies to one host (CLUSTER_UNIT_COPY_BYTES_PER_SECOND,
    /// default 1 MiB/s, about 8 Mb/s: the 211 MB of a converted live world's 4,763 unit saves in under four minutes, and
    /// a node's 4 saves a second of 33 KB average with room to spare).</summary>
    internal static int UnitCopyBytesPerSecond = EnvInt(
        "CLUSTER_UNIT_COPY_BYTES_PER_SECOND",
        1 << 20
    );

    private readonly object _unitCommitGate = new();
    private DateTime _unitCommitAt;
    private readonly Dictionary<string, ByteBudget> _unitCopyBudgets = new(
        StringComparer.OrdinalIgnoreCase
    );
    private readonly Dictionary<
        (long Unit, string Host),
        (string Node, DateTimeOffset Until)
    > _unitCopyReservations = [];

    /// <summary>
    /// SE-2943 (NodeLifecycle U-F1): why a Closed node may not report Empty yet, or null. A unit flip into the node is
    /// pending, or the node owns a unit at the row's epoch whose newest save another node or an older epoch wrote: it was
    /// given the unit (a reassignment, a flip that committed after its final pass) and has not saved it, so its resume
    /// or its simulation would run on after Empty while the sweep gives the unit to another node. The node's final pass
    /// takes such a unit once it is live and writes its final save; the drain asks again. A unit it never builds (an
    /// unreadable save) holds the node until the drain is forced (<see cref="NodeRegistration.ForceDrainAt"/>), as a
    /// node that never reports Empty always did. Caller holds _lock.
    /// </summary>
    private string? UnitsHoldingEmpty(string node, long epoch)
    {
        var self = new UnitNode(node, epoch);
        foreach (UnitRow row in _state.Units.Values)
        {
            if (row.Grant?.Target == self)
                return $"unit {row.Unit} has a pending flip into it";
            if (
                !row.Offline
                && row.Owner == self
                && _state.UnitSaves.TryGetValue(row.Unit, out UnitSave? save)
                && save.Grids > 0
                && (save.Node != node || save.Epoch != row.Epoch)
            )
                return $"it owns unit {row.Unit} at epoch {row.Epoch} and has not saved it";
        }
        return null;
    }

    /// <summary>Unit save commits that waited for the group commit, for the self-test and the status.</summary>
    internal long UnitGroupCommits { get; private set; }

    /// <summary>
    /// Returns once registry.db holds the state up to <paramref name="sequence"/>. One caller at a time commits; the
    /// others find their save committed by it. A commit is at most one per <see cref="UnitCommitInterval"/>, so the
    /// saves that arrive within one share it. Not under _lock.
    /// </summary>
    private void CommitUnitSave(long sequence)
    {
        lock (_unitCommitGate)
        {
            lock (_lock)
                if (_durableSequence >= sequence)
                    return;
            TimeSpan wait = _unitCommitAt + UnitCommitInterval - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
                Thread.Sleep(wait);
            Flush();
            _unitCommitAt = DateTime.UtcNow;
            UnitGroupCommits++;
        }
    }

    // ------------------------------------------------------------------ copies

    /// <summary>The host a node's copies count for: the host its row names, else the node itself.</summary>
    private string UnitCopyHost(NodeRegistration row) => HostOfRow(row) ?? row.Host ?? row.Node;

    /// <summary>Every host that runs an Active regular node: each keeps a copy of every unit's save.</summary>
    private HashSet<string> UnitCopyHosts() =>
        _state
            .Nodes.Values.Where(x => x.Role == NodeRole.Regular && x.State == NodeState.Active)
            .Select(UnitCopyHost)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The save has a counted copy at its stamp on <paramref name="host"/>. A copy counts while its node's row
    /// is there and not Dead: an Empty node (stopped cleanly) keeps its files, a restarted one too (same id, new epoch).
    /// A Dead node's data dir may be wiped or replaced.</summary>
    private bool UnitCopiedOn(UnitSave save, string host) =>
        save.Copies.Any(x =>
            x.Stamp == save.Stamp
            && string.Equals(x.Host, host, StringComparison.OrdinalIgnoreCase)
            && _state.Nodes.TryGetValue(x.Node, out NodeRegistration? row)
            && row.State != NodeState.Dead
        );

    /// <summary>The node takes part in a unit flip: its link carries the shadow and the final state now.</summary>
    private bool InUnitFlip(string node) =>
        _state.Units.Values.Any(x =>
            x.Grant != null && (x.Owner.Node == node || x.Grant.Target.Node == node)
        );

    /// <summary>
    /// GET /registry/unit-copies/next: the unit copy <paramref name="node"/> should make next, under _lock. That is the
    /// save kept longest ago without a counted copy on the node's host, none reserved by another node of that host,
    /// within the host's byte budget. A node in a unit flip gets none, so the copies take only what the game leaves
    /// of the link. The node reads the save from the Gateway (GET /registry/unit-copies/save).
    /// </summary>
    internal ReplicaDirective? NextUnitCopy(string node, long epoch)
    {
        lock (_lock)
        {
            NodeRegistration requester = RequireLiveNode(node, epoch);
            DateTimeOffset now = _clock();
            if (
                _state.UnitSaves.Count + _state.CharacterUnits.Count == 0
                || requester.State != NodeState.Active
                || requester.Role != NodeRole.Regular
                || InUnitFlip(node)
            )
                return null;
            string host = UnitCopyHost(requester);
            _unitCopyBudgets.TryGetValue(host, out ByteBudget budget);
            if (!budget.Available(UnitCopyBytesPerSecond, now))
            {
                _unitCopyBudgets[host] = budget;
                return null;
            }
            // The unit index first: it is small, and a host that holds copies without it can't rebuild the rows.
            if (
                UnitIndexDue(host, now)
                && !(
                    _unitCopyReservations.TryGetValue((0, host), out var indexing)
                    && indexing.Node != node
                    && indexing.Until > now
                )
            )
            {
                budget.Spend(_unitIndexBytes);
                _unitCopyBudgets[host] = budget;
                _unitCopyReservations[(0, host)] = (node, now + ReplicaReservation);
                return new ReplicaDirective(
                    new SaveId(0, 0, _state.StateSequence),
                    _unitIndexBytes,
                    "",
                    [],
                    Index: true
                );
            }
            UnitSave? next = null;
            foreach (UnitSave save in _state.UnitSaves.Values)
            {
                if (next != null && save.Received >= next.Received)
                    continue;
                if (UnitCopiedOn(save, host))
                    continue;
                if (
                    _unitCopyReservations.TryGetValue((save.Unit, host), out var reserved)
                    && reserved.Node != node
                    && reserved.Until > now
                )
                    continue;
                next = save;
            }
            if (next == null)
            {
                _unitCopyBudgets[host] = budget;
                return null;
            }
            budget.Spend(next.Body.Length);
            _unitCopyBudgets[host] = budget;
            _unitCopyReservations[(next.Unit, host)] = (node, now + ReplicaReservation);
            if (_unitCopyReservations.Count > 4096)
                foreach (
                    var stale in _unitCopyReservations
                        .Where(x => x.Value.Until <= now)
                        .Select(x => x.Key)
                        .ToArray()
                )
                    _unitCopyReservations.Remove(stale);
            return new ReplicaDirective(
                new SaveId(0, 0, next.Stamp),
                next.Body.Length,
                next.Sha256,
                [],
                Unit: next.Unit
            );
        }
    }

    /// <summary>GET /registry/unit-copies/stamp: the stamp of the unit's save, 0 for none. A node that holds a copy at
    /// that stamp loads the unit from it instead of reading the save over the network.</summary>
    internal long UnitSaveStamp(long unit)
    {
        lock (_lock)
            return _state.UnitSaves.TryGetValue(unit, out UnitSave? save) ? save.Stamp : 0;
    }

    /// <summary>GET /registry/unit-copies/save: the unit's save as stored (without its copies), or null when its stamp is
    /// not <paramref name="stamp"/> any more: a newer save replaced it, and the node takes the next directive.</summary>
    internal UnitSave? UnitSaveForCopy(long unit, long stamp)
    {
        lock (_lock)
        {
            if (!_state.UnitSaves.TryGetValue(unit, out UnitSave? save) || save.Stamp != stamp)
                return null;
            return CopyOf(save);
        }
    }

    private static UnitSave CopyOf(UnitSave save) =>
        new()
        {
            Unit = save.Unit,
            Node = save.Node,
            Epoch = save.Epoch,
            Stamp = save.Stamp,
            WallTicks = save.WallTicks,
            Grids = save.Grids,
            Body = save.Body,
            Sha256 = save.Sha256,
            Profiles = save.Profiles,
            Sphere = save.Sphere,
            Box = save.Box,
            GridBoxes = save.GridBoxes,
            AtRest = save.AtRest,
            Static = save.Static,
            Received = save.Received,
            Lineage = save.Lineage,
            Bodies = save.Bodies,
            Place = save.Place,
            LoadUs = save.LoadUs,
        };

    /// <summary>POST /registry/unit-copies/holders: <paramref name="node"/> wrote the copy of the unit's save at
    /// <paramref name="stamp"/> to <paramref name="location"/>. False when the save moved on meanwhile (the node keeps
    /// its file until a newer copy replaces it). Not a commit point: a lost copy row is made again.</summary>
    internal bool RegisterUnitCopy(long unit, long stamp, string node, long epoch, string location)
    {
        lock (_lock)
        {
            NodeRegistration row = RequireLiveNode(node, epoch);
            string host = UnitCopyHost(row);
            _unitCopyReservations.Remove((unit, host));
            if (!_state.UnitSaves.TryGetValue(unit, out UnitSave? save) || save.Stamp != stamp)
                return false;
            save.Copies.RemoveAll(x => x.Node == node || x.Stamp != stamp);
            save.Copies.Add(new UnitCopy(node, host, stamp, location));
            _state.UnitSaves.Touch(unit);
            Persist();
            return true;
        }
    }

    // ------------------------------------------------------------------ clean stop

    /// <summary>
    /// Caller holds _lock. Whether the unit's newest save is its state for the stop that began: an offline unit's parked
    /// save; a save its owner wrote at the row's epoch after the stop began (the final save); or the save the last clean
    /// stop named, at the same epoch, which no owner has replaced since (nothing simulated the unit since that stop).
    /// </summary>
    private bool UnitStopsClean(UnitRow row, UnitSave? save, Dictionary<long, UnitRef>? standing)
    {
        if (save == null)
            return false;
        if (row.Offline)
            return true;
        if (
            _state.ShutdownStarted is { } started
            && save.Received > started
            && save.Epoch == row.Epoch
        )
            return true;
        return standing != null
            && standing.TryGetValue(row.Unit, out UnitRef? named)
            && named.Stamp == save.Stamp
            && named.Epoch == row.Epoch;
    }

    private Dictionary<long, UnitRef>? StandingUnits() =>
        _state.LastShutdown?.Units?.ToDictionary(x => x.Unit);

    /// <summary>Caller holds _lock. "unit:N" for every unit without its stop's save; with <paramref name="waitable"/>
    /// only those whose owner is live and can still write it.</summary>
    private IEnumerable<string> UnitShutdownDirty(bool waitable)
    {
        Dictionary<long, UnitRef>? standing = StandingUnits();
        foreach (UnitRow row in _state.Units.Values)
        {
            _state.UnitSaves.TryGetValue(row.Unit, out UnitSave? save);
            if (UnitStopsClean(row, save, standing))
                continue;
            if (waitable && (row.Offline || UnitNodeLost(row.Owner)))
                continue;
            yield return "unit:" + row.Unit;
        }
    }

    /// <summary>Caller holds _lock. The manifest's units: each unit whose save stands for the stop.</summary>
    private UnitRef[] UnitManifest()
    {
        Dictionary<long, UnitRef>? standing = StandingUnits();
        var refs = new List<UnitRef>();
        foreach (UnitRow row in _state.Units.Values.OrderBy(x => x.Unit))
            if (
                _state.UnitSaves.TryGetValue(row.Unit, out UnitSave? save)
                && UnitStopsClean(row, save, standing)
            )
                refs.Add(new UnitRef(row.Unit, row.Epoch, save.Stamp));
        return refs.ToArray();
    }

    /// <summary>Caller holds _lock. The warm-start check's unit part: every unit's save is the one the manifest names.
    /// A marker from before SE-2942 names no units and says nothing about them. SE-3005: a named unit that has ended
    /// since (no row, recorded in UnitsEnded) has no save left to compare and nothing to load: it does not make the
    /// stop dirty. Only the start's own cleanup ends a unit while the cluster is down; a registry in which a build
    /// ran that cleanup before this check starts warm again by this rule.</summary>
    private bool UnitsMatchManifest(ShutdownMarker marker)
    {
        if (marker.Units == null)
            return true;
        int ended = 0;
        foreach (UnitRef named in marker.Units)
            if (!_state.Units.ContainsKey(named.Unit) && _state.UnitsEnded.ContainsKey(named.Unit))
                ended++;
            else if (
                !_state.Units.ContainsKey(named.Unit)
                || !_state.UnitSaves.TryGetValue(named.Unit, out UnitSave? save)
                || save.Stamp != named.Stamp
            )
                return false;
        return marker.Units.Length - ended == _state.Units.Count;
    }

    /// <summary>Caller holds _lock. An online snapshot's units: every unit's newest save; "unit:N" for one without.</summary>
    private UnitRef[] UnitSnapshotRefs(List<string> dirty)
    {
        var refs = new List<UnitRef>();
        foreach (UnitRow row in _state.Units.Values.OrderBy(x => x.Unit))
            if (_state.UnitSaves.TryGetValue(row.Unit, out UnitSave? save))
                refs.Add(new UnitRef(row.Unit, row.Epoch, save.Stamp));
            else
                dirty.Add("unit:" + row.Unit);
        return refs.ToArray();
    }

    /// <summary>Caller holds _lock. The readiness report's unit part: a unit without a save is missing; one whose save
    /// lacks a counted copy on a host that runs regular nodes is at risk (risk <c>unitCopiesBehind</c>).</summary>
    private (int Units, int Saved, int Copied) UnitReadiness(
        List<Admin.MissingArtifact> missing,
        List<string> risks
    )
    {
        HashSet<string> hosts = UnitCopyHosts();
        int saved = 0,
            copied = 0;
        foreach (UnitRow row in _state.Units.Values.OrderBy(x => x.Unit))
        {
            if (!_state.UnitSaves.TryGetValue(row.Unit, out UnitSave? save))
            {
                missing.Add(new Admin.MissingArtifact("unit", row.Unit.ToString()));
                continue;
            }
            saved++;
            if (hosts.Count > 0 && hosts.All(host => UnitCopiedOn(save, host)))
                copied++;
        }
        if (copied < saved)
            risks.Add("unitCopiesBehind");
        return (_state.Units.Count, saved, copied);
    }

    internal SnapshotRegistration[] SnapshotsForSelfTest()
    {
        lock (_lock)
            return _state.Snapshots.ToArray();
    }

    /// <summary>Self-test: the unit's save replaced by another at <paramref name="stamp"/>, committed.</summary>
    internal void ReplaceUnitSaveForSelfTest(long unit, long stamp)
    {
        lock (_lock)
        {
            UnitSave save = CopyOf(_state.UnitSaves[unit]);
            save.Stamp = stamp;
            _state.UnitSaves[unit] = save;
            PersistOwnership();
        }
    }

    // ------------------------------------------------------------------ import after a lost Registry host

    /// <summary>
    /// <c>--import-unit-copies REGISTRY_DIR COPY_DIR...</c>, on a stopped cluster: rebuilds the units and the characters
    /// from the host copies after the loss of the Registry, into a restored registry backup or into an empty directory.
    /// <list type="bullet">
    /// <item>The newest unit index (<c>I-&lt;revision&gt;.json</c>, UnitIndex.cs) newer than the registry replaces its
    /// unit rows, ended units, ledgers, far riders, respawn points and character rows with the bodies alone.</item>
    /// <item>Every unit copy (<c>U-&lt;unit&gt;-&lt;stamp&gt;.json</c>) newer than the save the registry holds of that
    /// unit replaces it, after its body's SHA-256 is checked.</item>
    /// <item>The merges and splits since then are followed through the lineage on the saves: a unit merged into another
    /// ends, a unit split off gets a row owned like its source's, and a unit split off from a source whose save still
    /// holds its grids is left out. A unit made since then gets a row owned by the node that saved it, so a live node
    /// takes it over at the start. A copy of a unit that ended is skipped.</item>
    /// </list>
    /// Rows owned by a node keep that owner: its incarnation is gone at the start, so live nodes take the units over
    /// and resume them from these saves. Exit code 1 when anything was left out or unreadable, or a row has no save.
    /// </summary>
    internal static int ImportUnitCopies(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: --import-unit-copies REGISTRY_DIR COPY_DIR...");
            return 2;
        }
        if (!Directory.Exists(args[0]))
            throw new DirectoryNotFoundException("No registry directory " + args[0]);
        string[] dirs = args[1..];
        using var store = new RegistryStore(args[0], typeof(RegistryState));
        RegistryState state;
        if (store.HasState())
            state = store.Load<RegistryState>();
        else
        {
            state = new RegistryState();
            Console.WriteLine("no registry in " + args[0] + ": rebuilding from the copies alone");
        }
        store.Attach(state);
        int imported = 0,
            older = 0,
            ended = 0,
            made = 0,
            created = 0,
            refused = 0,
            corrupt = 0,
            missing = 0;
        var newest = new Dictionary<long, UnitSave>();
        foreach (string dir in dirs)
        foreach (
            string file in Directory.EnumerateFiles(dir, "U-*.json", SearchOption.AllDirectories)
        )
        {
            UnitSave? copy;
            try
            {
                copy = JsonSerializer.Deserialize<UnitSave>(File.ReadAllText(file));
            }
            catch (JsonException)
            {
                copy = null;
            }
            if (copy == null || !UnitCopyIntact(copy))
            {
                corrupt++;
                Console.Error.WriteLine("problem: " + file + ": not a whole unit save");
                continue;
            }
            if (!newest.TryGetValue(copy.Unit, out UnitSave? seen) || seen.Stamp < copy.Stamp)
                newest[copy.Unit] = copy;
        }
        UnitIndex? index = NewestUnitIndex(dirs);
        if (index != null && index.Revision > state.StateSequence)
        {
            ApplyUnitIndex(state, index);
            Console.WriteLine(
                $"unit index {index.Revision} of {new DateTime(index.WallTicks, DateTimeKind.Utc):u}: {index.Units.Length} units, {index.Ended.Count} ended, {index.Characters.Length} characters"
            );
        }
        else
            Console.WriteLine(
                index == null
                    ? "no unit index in the copies: the registry's rows stand"
                    : $"unit index {index.Revision} is not newer than the registry ({state.StateSequence}): the registry's rows stand"
            );
        // Each unit's pick: the registry's save, or a newer copy. Copies of units without a row wait in `newcomers`.
        var pick = new Dictionary<long, UnitSave>();
        var newcomers = new Dictionary<long, UnitSave>();
        foreach (long unit in state.Units.Keys)
            if (state.UnitSaves.TryGetValue(unit, out UnitSave? stored))
                pick[unit] = stored;
        foreach (UnitSave copy in newest.Values)
        {
            if (!state.Units.ContainsKey(copy.Unit))
            {
                // A copy left behind by a unit whose row ended later than it was saved.
                if (state.UnitsEnded.TryGetValue(copy.Unit, out long next) && copy.Epoch < next)
                    ended++;
                else
                    newcomers[copy.Unit] = copy;
            }
            else if (
                pick.TryGetValue(copy.Unit, out UnitSave? stored)
                && stored.Stamp >= copy.Stamp
            )
                older++;
            else
                pick[copy.Unit] = copy;
        }
        // Follow the merges and splits since then (SE-2939's lineage on the saves). A save's lineage says its grids are
        // what each source held in its save at the source's stamp. A pick no newer than that stamp holds grids that
        // moved on: a merged source ended (its grids are in the survivor), and a unit split off from a source whose pick
        // still holds its grids would count them twice, so it is left out.
        var merged = new Dictionary<long, long>();
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (UnitSave save in pick.Values.Concat(newcomers.Values).ToArray())
            {
                if (save.Lineage is not { } lineage)
                    continue;
                bool continues = lineage.From.Any(source => source.Unit == save.Unit);
                foreach (UnitLineageSource source in lineage.From)
                {
                    if (source.Unit == save.Unit)
                        continue;
                    UnitSave? held =
                        pick.GetValueOrDefault(source.Unit)
                        ?? newcomers.GetValueOrDefault(source.Unit);
                    if (held == null || held.Stamp > source.Stamp)
                        continue;
                    if (continues)
                    {
                        pick.Remove(source.Unit);
                        newcomers.Remove(source.Unit);
                        merged[source.Unit] = save.Unit;
                    }
                    else if (newcomers.Remove(save.Unit))
                    {
                        refused++;
                        Console.Error.WriteLine(
                            $"problem: unit {save.Unit}: split off unit {source.Unit} after a save of it no copy is newer than, left out"
                        );
                    }
                    else
                        continue;
                    changed = true;
                    break;
                }
            }
        }
        foreach ((long unit, long into) in merged)
            if (state.Units.TryGetValue(unit, out UnitRow? row))
            {
                state.Units.Remove(unit);
                state.UnitsEnded[unit] = row.Next;
                state.UnitSaves.Remove(unit);
                state.UnitRiders.Remove(unit);
                state.UnitLedgers.Remove(unit);
                Console.WriteLine($"unit {unit}: merged into unit {into}, its row ends");
            }
        // A unit split off gets a row like its source's: the same owner, so it is taken over with it. A unit made since
        // (built, pasted, spawned) gets a row owned by the node that saved it.
        foreach (UnitSave copy in newcomers.Values)
        {
            UnitRow? source = (copy.Lineage?.From ?? [])
                .Select(from => state.Units.GetValueOrDefault(from.Unit))
                .FirstOrDefault(row => row != null);
            UnitNode owner = source?.Owner ?? new UnitNode(copy.Node, 0);
            long epoch = Math.Max(
                copy.Epoch + 1,
                state.UnitsEnded.TryGetValue(copy.Unit, out long next) ? next : 1
            );
            state.UnitsEnded.Remove(copy.Unit);
            state.Units[copy.Unit] = new UnitRow
            {
                Unit = copy.Unit,
                Owner = owner,
                Previous = owner,
                Epoch = epoch,
                Next = epoch + 1,
            };
            pick[copy.Unit] = copy;
            if (source != null)
            {
                created++;
                Console.WriteLine($"unit {copy.Unit}: split off, a row owned like its source's");
            }
            else
            {
                made++;
                Console.WriteLine($"unit {copy.Unit}: made since, a row owned by {copy.Node}");
            }
        }
        foreach ((long unit, UnitSave save) in pick)
            if (!ReferenceEquals(state.UnitSaves.GetValueOrDefault(unit), save))
            {
                save.Copies = [];
                state.UnitSaves[unit] = save;
                imported++;
            }
        foreach (UnitRow row in state.Units.Values)
            if (!state.UnitSaves.ContainsKey(row.Unit))
            {
                missing++;
                Console.Error.WriteLine($"problem: unit {row.Unit}: no save and no copy of one");
            }
        // A body aboard a unit merged away rides the survivor.
        foreach (CharacterUnitRow character in state.CharacterUnits.Values)
            while (merged.TryGetValue(character.Carrier, out long into))
                character.Carrier = into;
        if (state.Units.Count > 0 && state.UnitFormat < UnitFormatKnown)
            state.UnitFormat = UnitFormatKnown;
        store.Write(state);
        store.Checkpoint();
        Console.WriteLine(
            $"unit copies: {imported} imported, {older} not newer than the registry's, {merged.Count} merged away, {created} split off, {made} made since, {refused} left out, {ended} of ended units, {corrupt} unreadable, {missing} units without a save"
        );
        return refused + corrupt + missing == 0 ? 0 : 1;
    }

    /// <summary>The index's unit and character state replaces the registry's. A save the registry holds stays, for the
    /// copies to beat; the rows' grants, probes and pending messages are gone with the Registry that made them.</summary>
    private static void ApplyUnitIndex(RegistryState state, UnitIndex index)
    {
        Dictionary<long, UnitSave> saves = state.UnitSaves.ToDictionary(x => x.Key, x => x.Value);
        state.Units.Clear();
        state.UnitSaves.Clear();
        state.UnitLedgers.Clear();
        state.UnitRiders.Clear();
        state.UnitsEnded.Clear();
        foreach (UnitIndexRow row in index.Units)
        {
            state.Units[row.Unit] = row.ToRow();
            if (saves.TryGetValue(row.Unit, out UnitSave? save))
                state.UnitSaves[row.Unit] = save;
            if (row.Ledger != null)
                state.UnitLedgers[row.Unit] = row.Ledger;
            if (row.Riders != null)
                state.UnitRiders[row.Unit] = row.Riders;
        }
        foreach ((long unit, long next) in index.Ended)
            state.UnitsEnded[unit] = next;
        state.CharacterUnits.Clear();
        state.CharacterSaves.Clear();
        foreach (UnitIndexCharacter character in index.Characters)
        {
            state.CharacterUnits[character.Client] = new CharacterUnitRow
            {
                Identity = character.Identity,
                Character = character.Character,
                Carrier = character.Carrier,
                Dead = character.Dead,
            };
            if (character.Save != null)
                state.CharacterSaves[character.Client] = character.Save;
        }
        if (index.NextEntityIdRange > state.NextEntityIdRange)
            state.NextEntityIdRange = index.NextEntityIdRange;
        // The clock the offline credit runs on: without it the World Authority starts a new clock epoch, and the
        // profiles of the offline units, frozen on the old one, cannot be credited.
        if (
            index.AccountingClock is { } clock
            && (
                state.AccountingClock == null
                || state.AccountingClock.Epoch == clock.Epoch
                    && state.AccountingClock.Frame < clock.Frame
            )
        )
        {
            state.AccountingClock = clock;
            state.AccountingSun.Clear();
            state.AccountingSun.AddRange(index.AccountingSun);
        }
    }

    /// <summary>The copy's body is the bytes its hash names.</summary>
    internal static bool UnitCopyIntact(UnitSave copy)
    {
        try
        {
            return copy.Unit != 0
                && string.Equals(
                    Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(copy.Body))),
                    copy.Sha256,
                    StringComparison.OrdinalIgnoreCase
                );
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>SE-2942: a copy of a unit save in a node's store: the node, its host, whether that is another host than the
/// Registry's, the stamp of the save it copied and the file.</summary>
internal sealed record UnitCopy(string Node, string Host, long Stamp, string Location);

/// <summary>SE-2942: a unit's save in a shutdown manifest or a snapshot: the unit's epoch and the save's stamp.</summary>
internal sealed record UnitRef(long Unit, long Epoch, long Stamp);
