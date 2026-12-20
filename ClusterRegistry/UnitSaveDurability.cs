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
/// <item>A copy on another host. A live node on a host other than the Registry's copies each unit's current save into
/// its store through the replica channel (a third directive kind beside partition and global saves), paced by its own
/// byte budget. <c>--import-unit-copies</c> puts copies newer than a restored registry back after the loss of the
/// Registry host.</item>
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

    /// <summary>Byte budget per second for all unit save copies in the cluster (CLUSTER_UNIT_COPY_BYTES_PER_SECOND,
    /// default 2 MiB/s: the 211 MB of a converted live world's 4,763 unit saves in under two minutes, and one node's
    /// 4 saves a second of 33 KB average with room to spare).</summary>
    internal static int UnitCopyBytesPerSecond = EnvInt(
        "CLUSTER_UNIT_COPY_BYTES_PER_SECOND",
        2 << 20
    );

    private readonly object _unitCommitGate = new();
    private DateTime _unitCommitAt;
    private ByteBudget _unitCopyBudget;
    private readonly Dictionary<long, (string Node, DateTimeOffset Until)> _unitCopyReservations =
    [];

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

    /// <summary>The node is on the Registry's host (the gateway host). Unknown gateway host: every node is.</summary>
    private bool OnRegistryHost(NodeRegistration row) =>
        GatewayHost == null
        || string.Equals(row.Host, GatewayHost, StringComparison.OrdinalIgnoreCase)
        || string.Equals(HostOfRow(row), GatewayHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>Some Active regular node runs on another host than the Registry: copies then go there.</summary>
    private bool UnitCopiesOffHost() =>
        _state.Nodes.Values.Any(x =>
            x.Role == NodeRole.Regular && x.State == NodeState.Active && !OnRegistryHost(x)
        );

    /// <summary>A copy counts while its node's row is there and not Dead: an Empty node (stopped cleanly) keeps its
    /// files, a restarted one too (same id, new epoch). A Dead node's data dir may be wiped or replaced.</summary>
    private bool UnitCopyCounts(UnitCopy copy, bool offHost) =>
        (!offHost || copy.OffHost)
        && _state.Nodes.TryGetValue(copy.Node, out NodeRegistration? row)
        && row.State != NodeState.Dead;

    /// <summary>The save has a counted copy at its stamp: on another host than the Registry's when there is one.</summary>
    private bool UnitSaveCopied(UnitSave save, bool offHost) =>
        save.Copies.Any(x => x.Stamp == save.Stamp && UnitCopyCounts(x, offHost));

    /// <summary>
    /// The unit copy <paramref name="requester"/> should make next, under _lock: the save kept longest ago that has no
    /// counted copy, none reserved by another node, within the byte budget. With nodes on another host only those
    /// copy, so a copy never shares the Registry host's disk. A node copies from the Gateway, which serves the save
    /// from the store (GET /registry/unit-copies/save).
    /// </summary>
    private ReplicaDirective? NextUnitCopy(NodeRegistration requester, DateTimeOffset now)
    {
        if (_state.UnitSaves.Count == 0 || requester.State != NodeState.Active)
            return null;
        bool offHost = UnitCopiesOffHost();
        if (offHost && OnRegistryHost(requester))
            return null;
        if (!_unitCopyBudget.Available(UnitCopyBytesPerSecond, now))
            return null;
        UnitSave? next = null;
        foreach (UnitSave save in _state.UnitSaves.Values)
        {
            if (next != null && save.Received >= next.Received)
                continue;
            if (UnitSaveCopied(save, offHost))
                continue;
            if (
                _unitCopyReservations.TryGetValue(save.Unit, out var reserved)
                && reserved.Node != requester.Node
                && reserved.Until > now
            )
                continue;
            next = save;
        }
        if (next == null)
            return null;
        _unitCopyBudget.Spend(next.Body.Length);
        _unitCopyReservations[next.Unit] = (requester.Node, now + ReplicaReservation);
        if (_unitCopyReservations.Count > 4096)
            foreach (
                long stale in _unitCopyReservations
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
            Received = save.Received,
        };

    /// <summary>POST /registry/unit-copies/holders: <paramref name="node"/> wrote the copy of the unit's save at
    /// <paramref name="stamp"/> to <paramref name="location"/>. False when the save moved on meanwhile (the node keeps
    /// its file until a newer copy replaces it). Not a commit point: a lost copy row is made again.</summary>
    internal bool RegisterUnitCopy(long unit, long stamp, string node, long epoch, string location)
    {
        lock (_lock)
        {
            NodeRegistration row = RequireLiveNode(node, epoch);
            _unitCopyReservations.Remove(unit);
            if (!_state.UnitSaves.TryGetValue(unit, out UnitSave? save) || save.Stamp != stamp)
                return false;
            save.Copies.RemoveAll(x => x.Node == node);
            save.Copies.Add(
                new UnitCopy(
                    node,
                    HostOfRow(row) ?? row.Host ?? "",
                    !OnRegistryHost(row),
                    stamp,
                    location
                )
            );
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
    /// A marker from before SE-2942 names no units and says nothing about them.</summary>
    private bool UnitsMatchManifest(ShutdownMarker marker)
    {
        if (marker.Units == null)
            return true;
        if (marker.Units.Length != _state.Units.Count)
            return false;
        foreach (UnitRef named in marker.Units)
            if (
                !_state.Units.ContainsKey(named.Unit)
                || !_state.UnitSaves.TryGetValue(named.Unit, out UnitSave? save)
                || save.Stamp != named.Stamp
            )
                return false;
        return true;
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
    /// has no counted copy is at risk (its only copy is the Registry's).</summary>
    private (int Units, int Saved, int Copied) UnitReadiness(
        List<Admin.MissingArtifact> missing,
        List<string> risks
    )
    {
        bool offHost = UnitCopiesOffHost();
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
            if (UnitSaveCopied(save, offHost))
                copied++;
        }
        if (copied < saved)
            risks.Add("unitSingleCopy");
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
    /// <c>--import-unit-copies REGISTRY_DIR COPY_DIR...</c>, on a stopped cluster's registry directory: every unit copy
    /// (<c>U-&lt;unit&gt;-&lt;stamp&gt;.json</c>, found under the directories) newer than the registry's save of that
    /// unit replaces it, after its body's SHA-256 is checked. For the loss of the Registry host: restore the newest
    /// registry backup, then import the copies the other hosts' node stores hold. A copy of a unit the registry has no
    /// row for is reported, not imported (its row's place is unknown).
    /// </summary>
    internal static int ImportUnitCopies(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: --import-unit-copies REGISTRY_DIR COPY_DIR...");
            return 2;
        }
        using var store = new RegistryStore(args[0], typeof(RegistryState));
        if (!store.HasState())
            throw new InvalidOperationException("No registry in " + args[0]);
        RegistryState state = store.Load<RegistryState>();
        store.Attach(state);
        int imported = 0,
            older = 0,
            unknown = 0,
            corrupt = 0;
        var newest = new Dictionary<long, UnitSave>();
        foreach (string dir in args[1..])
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
        foreach (UnitSave copy in newest.Values)
        {
            if (!state.Units.ContainsKey(copy.Unit))
            {
                unknown++;
                Console.Error.WriteLine($"problem: unit {copy.Unit}: no row in the registry");
                continue;
            }
            if (
                state.UnitSaves.TryGetValue(copy.Unit, out UnitSave? stored)
                && stored.Stamp >= copy.Stamp
            )
            {
                older++;
                continue;
            }
            copy.Copies = [];
            state.UnitSaves[copy.Unit] = copy;
            imported++;
        }
        store.Write(state);
        store.Checkpoint();
        Console.WriteLine(
            $"unit copies: {imported} imported, {older} not newer than the registry's, {unknown} of unknown units, {corrupt} unreadable"
        );
        return unknown + corrupt == 0 ? 0 : 1;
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
internal sealed record UnitCopy(
    string Node,
    string Host,
    bool OffHost,
    long Stamp,
    string Location
);

/// <summary>SE-2942: a unit's save in a shutdown manifest or a snapshot: the unit's epoch and the save's stamp.</summary>
internal sealed record UnitRef(long Unit, long Epoch, long Stamp);
