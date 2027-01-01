namespace ClusterRegistry;

/// <summary>
/// SE-2850: which node simulates a unit, a connected grid group (SE-2837). The Registry's part of the GhostFlip model
/// (Models/GhostFlip): an owner row per unit with its unit epoch and the owner before the last flip, a single-use grant
/// to a target, the probe of that target while a frozen group waits, and the reassignment of a lost owner's unit.
///
/// Everything travels in the node heartbeat. A node reports the units it holds anything of (<see cref="UnitReport"/>);
/// the answer carries the messages for it (<see cref="UnitMessage"/>): the decisions the Registry owes it, the pending
/// grant to its owner and the probe to the grant's target. Each is repeated on every heartbeat until the node has
/// handled it or the row has moved, which is the model's resend of a lost message.
/// </summary>
internal sealed partial class GatewayRegistry
{
    /// <summary>Creates the owner row of a unit that has none (the model's Init): <paramref name="node"/> owns it at epoch 1.</summary>
    internal UnitRow CreateUnit(long unit, string node)
    {
        lock (_lock)
        {
            if (_state.Units.ContainsKey(unit))
                throw new RegistryConflictException($"unit {unit} already has an owner row");
            UnitNode owner =
                LiveUnitNode(node)
                ?? throw new RegistryConflictException($"node {node} is not live");
            UnitRow row = NewUnitRow(unit, owner);
            _state.Units[unit] = row;
            PersistOwnership();
            return row.Copy();
        }
    }

    /// <summary>A new owner row. SE-2939: an id whose row ended starts above the epochs it had, so no node takes a
    /// decision of the new row for an old one it has seen.</summary>
    private UnitRow NewUnitRow(long unit, UnitNode owner)
    {
        long epoch = _state.UnitsEnded.TryGetValue(unit, out long next) ? Math.Max(1, next) : 1;
        return new UnitRow
        {
            Unit = unit,
            Owner = owner,
            Epoch = epoch,
            Next = epoch + 1,
            Previous = owner,
        };
    }

    /// <summary>
    /// SE-2939: a node brings its units in line with its grids in one request (the UnitLifecycle model's Regroup):
    /// new units for grid groups without one (built, pasted, spawned, split off), a new save for each unit whose grids
    /// changed (a merge, a split, a grid joined or left) and the end of each unit that has no grid left or was merged
    /// into another. Every unit it changes or ends must be the node's at the row's epoch, simulated, with no grant
    /// pending, no probe out and not offline; a new id must have no row. Either all of it is written, durable on return,
    /// or nothing (the model: rows changed without their saves lose a grid or put it in two saves).
    ///
    /// A request repeated after a lost answer finds its parts already done and is answered as before: a new unit owned
    /// by the node with this save's stamp, a kept unit whose save has this stamp, an end with no row.
    ///
    /// SE-2943, the end guard: an end that is no merge (the unit is in no part's <c>From</c>) is refused while the unit's
    /// newest save comes from another node or an older epoch: the node never held a confirmed state of the unit, so a
    /// unit it lost its grids of by a defect is not deleted with the state its owner before the flip saved. The whole
    /// request is refused, as for any other refused part, and the unit goes offline from that save
    /// (<see cref="OfflineFromSave"/>); the node forgets it, plans again without it, and placement loads it where a
    /// player needs it. SE-2994: an end the node marks <see cref="UnitRegroupEnd.Closed"/> is taken: it saw the game
    /// close every grid of the unit (a delete, a grinder, a Hangar store right after a load), so nothing was lost by a
    /// defect, and refusing it brought the removed ship back from the old save.
    /// </summary>
    internal UnitRegroupResult RegroupUnits(string node, long nodeEpoch, UnitRegroup regroup)
    {
        var bodies = (regroup.Units ?? [])
            .Select(part =>
            {
                byte[] body = Convert.FromBase64String(part.Body);
                return (
                    Part: part,
                    Body: part.Body,
                    Sha256: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body))
                );
            })
            .ToArray();
        lock (_lock)
        {
            var from = new UnitNode(node, nodeEpoch);
            // A Closed owner still accounts for what changed right before its final pass: a last grid deleted, or a grid
            // pasted or split off that has no unit yet (SE-2968). An Empty node doesn't.
            if (LiveUnitNode(node, allowClosed: true) != from)
                throw new RegistryConflictException(
                    $"node {node} at epoch {nodeEpoch} is not live"
                );
            if (
                bodies
                    .Select(x => x.Part.Unit)
                    .Concat((regroup.Ends ?? []).Select(x => x.Unit))
                    .GroupBy(x => x)
                    .Any(x => x.Count() > 1)
            )
                throw new ArgumentException("a unit is named twice");
            var created = new List<UnitRegroupRow>();
            var kept = new List<UnitRegroupRow>();
            var ended = new List<long>();
            var todo = new List<Action>();
            // Lineage (review finding 5): the stamp of each source unit's newest save before this regroup replaces it.
            long SourceStamp(long unit) =>
                _state.UnitSaves.TryGetValue(unit, out UnitSave? source) ? source.Stamp : 0;
            Dictionary<long, long> sourceStamps = bodies
                .SelectMany(x => x.Part.From ?? [])
                .Distinct()
                .ToDictionary(unit => unit, SourceStamp);
            long regroupStamp = bodies.Length > 0 ? bodies.Max(x => x.Part.Stamp) : 0;
            long regroupWall = bodies.Length > 0 ? bodies.Max(x => x.Part.WallTicks) : 0;
            foreach (var (part, body, sha256) in bodies)
            {
                if (part.Grids <= 0 || body.Length == 0)
                    throw new ArgumentException($"unit {part.Unit} has no grids");
                _state.Units.TryGetValue(part.Unit, out UnitRow? row);
                if (part.Epoch == 0)
                {
                    if (row != null)
                    {
                        if (
                            row.Owner == from
                            && _state.UnitSaves.TryGetValue(part.Unit, out UnitSave? done)
                            && done.Stamp == part.Stamp
                        )
                        {
                            created.Add(new UnitRegroupRow(part.Unit, row.Epoch));
                            continue;
                        }
                        throw new RegistryConflictException($"unit {part.Unit} already has a row");
                    }
                    todo.Add(() =>
                    {
                        UnitRow made = NewUnitRow(part.Unit, from);
                        _state.Units[part.Unit] = made;
                        _state.UnitsEnded.Remove(part.Unit);
                        StoreRegroupSave(
                            made,
                            part,
                            body,
                            sha256,
                            AddLineage(
                                part.Unit,
                                part.Stamp,
                                part.WallTicks,
                                part.From,
                                sourceStamps,
                                false
                            )
                        );
                        created.Add(new UnitRegroupRow(part.Unit, made.Epoch));
                        Console.WriteLine(
                            $"Unit {part.Unit}: created on {node} at epoch {made.Epoch} ({part.Grids} grids)"
                        );
                    });
                    continue;
                }
                _state.UnitSaves.TryGetValue(part.Unit, out UnitSave? same);
                // SE-3102: already done, also when the unit got a grant, or a new epoch from a withdrawn one, since: a
                // refusal would tell the node that nothing of the request was written.
                if (row?.Owner == from && same?.Stamp == part.Stamp)
                {
                    kept.Add(new UnitRegroupRow(part.Unit, row.Epoch));
                    continue;
                }
                RequireRegroupable(row, part.Unit, part.Epoch, from);
                // Review finding 2: a save newer than the pass (a final save of the old grouping) wins; the node
                // plans again from what it holds now. Overwriting it lost or duplicated grids.
                if (same?.Stamp > part.Stamp)
                    throw new RegistryConflictException(
                        $"unit {part.Unit} has a newer save ({same.Stamp}) than the regroup ({part.Stamp})"
                    );
                todo.Add(() =>
                {
                    StoreRegroupSave(
                        row!,
                        part,
                        body,
                        sha256,
                        AddLineage(
                            part.Unit,
                            part.Stamp,
                            part.WallTicks,
                            part.From,
                            sourceStamps,
                            false
                        )
                    );
                    TouchUnit(row!);
                    kept.Add(new UnitRegroupRow(part.Unit, row!.Epoch));
                });
            }
            var guarded = new List<(UnitRow Row, UnitSave Save)>();
            foreach (UnitRegroupEnd end in regroup.Ends ?? [])
            {
                if (!_state.Units.TryGetValue(end.Unit, out UnitRow? row))
                {
                    if (!_state.UnitsEnded.ContainsKey(end.Unit))
                        throw new RegistryConflictException($"unit {end.Unit} has no owner row");
                    ended.Add(end.Unit);
                    continue;
                }
                RequireRegroupable(row, end.Unit, end.Epoch, from);
                if (
                    !end.Closed
                    && !sourceStamps.ContainsKey(end.Unit)
                    && _state.UnitSaves.TryGetValue(end.Unit, out UnitSave? last)
                    && (last.Node != node || last.Epoch != row.Epoch)
                )
                {
                    guarded.Add((row, last));
                    continue;
                }
                todo.Add(() =>
                {
                    AddLineage(end.Unit, regroupStamp, regroupWall, null, sourceStamps, true);
                    if (end.Closed && !sourceStamps.ContainsKey(end.Unit))
                        KeepEndedSave(row, node);
                    // SE-2997: no merge, so the unit's grids are gone with it: the nodes that show them drop them.
                    if (
                        !sourceStamps.ContainsKey(end.Unit)
                        && _unitPlaces.TryGetValue(end.Unit, out var last)
                        && last.Place.ViewGrids is { Length: > 0 } grids
                    )
                        _gridsGone.Add((DateTime.UtcNow, grids));
                    else
                        MoveViewGrids(end.Unit, regroup);
                    EndUnit(row, $"ended by {node} ({regroup.Why ?? "regroup"})");
                    ended.Add(end.Unit);
                });
            }
            if (guarded.Count > 0)
            {
                foreach ((UnitRow row, UnitSave last) in guarded)
                    OfflineFromSave(
                        row,
                        last,
                        from,
                        $"{node} reported it ended at epoch {row.Epoch} but never saved it; its newest save is from {last.Node} at epoch {last.Epoch}"
                    );
                PersistOwnership();
                throw new RegistryConflictException(
                    "end refused: "
                        + string.Join(", ", guarded.Select(x => x.Row.Unit))
                        + $" never saved by {node} at its epoch; offline from the newest save"
                );
            }
            foreach (Action action in todo)
                action();
            if (todo.Count > 0)
                PersistOwnership();
            return new UnitRegroupResult([.. created], [.. kept], [.. ended]);
        }
    }

    private void RequireRegroupable(UnitRow? row, long unit, long epoch, UnitNode from)
    {
        if (row == null)
            throw new RegistryConflictException($"unit {unit} has no owner row");
        if (row.Offline)
            throw new RegistryConflictException($"unit {unit} is offline");
        if (row.Owner != from || row.Epoch != epoch)
            throw new RegistryConflictException(
                $"unit {unit} is owned by {row.Owner.Node} at epoch {row.Epoch}, not {from.Node} at {epoch}"
            );
        if (row.Grant != null)
            throw new RegistryConflictException(
                $"unit {unit} has a pending grant at {row.Grant.Epoch}"
            );
        if (row.Probing)
            throw new RegistryConflictException($"unit {unit} has a probe out");
    }

    /// <summary>SE-2939: a regroup's save of one unit, with the regroup's lineage entry on it (SE-2942's import of
    /// host copies reads it from the copies, since a restored registry.db misses every regroup after its backup).</summary>
    private void StoreRegroupSave(
        UnitRow row,
        UnitRegroupPart part,
        string body,
        string sha256,
        UnitLineage lineage
    ) =>
        _state.UnitSaves[row.Unit] = new UnitSave
        {
            Lineage = lineage,
            Unit = row.Unit,
            Node = row.Owner.Node,
            Epoch = row.Epoch,
            Stamp = part.Stamp,
            WallTicks = part.WallTicks,
            Grids = part.Grids,
            Body = body,
            Sha256 = sha256,
            Received = _clock(),
            // SE-3439: a part that is new is beside the unit it came from.
            Place =
                LastPlace(row.Unit)
                ?? part.From?.Select(LastPlace).FirstOrDefault(place => place != null),
            LoadUs = LastLoad(row.Unit),
        };

    /// <summary>SE-3439: the unit's sphere [x, y, z, r] as its owner last reported it, else as its save has it.</summary>
    private double[]? LastPlace(long unit) =>
        _unitPlaces.TryGetValue(unit, out var seen)
            ? [seen.Place.X, seen.Place.Y, seen.Place.Z, seen.Place.Radius]
            : _state.UnitSaves.GetValueOrDefault(unit)?.Place;

    private double LastLoad(long unit) =>
        _unitPlaces.TryGetValue(unit, out var seen) && seen.Place.LoadUs is > 0 and var load
            ? load
            : _state.UnitSaves.GetValueOrDefault(unit)?.LoadUs ?? 0;

    /// <summary>Review finding 5: lineage is kept this long (by the node's wall time) and at most this many entries.</summary>
    private static readonly long LineageKeepTicks = TimeSpan.FromDays(30).Ticks;
    private const int LineageMax = 100_000;

    /// <summary>SE-2939: one lineage entry (<see cref="UnitLineage"/>), returned for the unit's save. The caller
    /// persists.</summary>
    private UnitLineage AddLineage(
        long unit,
        long stamp,
        long wallTicks,
        long[]? from,
        IReadOnlyDictionary<long, long> sourceStamps,
        bool ended
    )
    {
        long seq = _state.UnitLineage.Count == 0 ? 1 : _state.UnitLineage.Keys.Max() + 1;
        UnitLineage entry = _state.UnitLineage[seq] = new UnitLineage
        {
            Seq = seq,
            Unit = unit,
            Stamp = stamp,
            WallTicks = wallTicks,
            From =
            [
                .. (from ?? []).Select(source => new UnitLineageSource(
                    source,
                    sourceStamps.TryGetValue(source, out long sourceStamp) ? sourceStamp : 0
                )),
            ],
            Ended = ended,
        };
        long horizon = wallTicks - LineageKeepTicks;
        foreach (
            long old in _state
                .UnitLineage.Values.Where(entry => entry.WallTicks < horizon)
                .Select(entry => entry.Seq)
                .Concat(
                    _state
                        .UnitLineage.Keys.OrderBy(key => key)
                        .Take(Math.Max(0, _state.UnitLineage.Count - LineageMax))
                )
                .Distinct()
                .ToArray()
        )
            _state.UnitLineage.Remove(old);
        return entry;
    }

    /// <summary>
    /// Review finding 8: the positions [x, y, z] of a unit's riders, the bags it saves outside its sphere (SE-3227; an
    /// older build's: beyond <c>unit.looseMeters</c>), as its owner reported them last (an empty list clears them). They stay
    /// while the unit is offline and go with its row.
    /// </summary>
    internal void SetUnitRiders(long unit, string node, long nodeEpoch, double[][] riders)
    {
        if (riders.Any(rider => rider is not { Length: 3 } || rider.Any(double.IsNaN)))
            throw new ArgumentException("a rider is [x, y, z]");
        lock (_lock)
        {
            UnitRow row = UnitRowOf(unit);
            if (row.Owner != new UnitNode(node, nodeEpoch))
                throw new RegistryConflictException(
                    $"node {node} at epoch {nodeEpoch} doesn't own unit {unit}"
                );
            if (riders.Length == 0)
            {
                if (!_state.UnitRiders.Remove(unit))
                    return;
            }
            else
                _state.UnitRiders[unit] = riders;
            Persist();
        }
    }

    /// <summary>Review finding 8: every unit's far riders, for the voxel reset's occupancy and the converter.</summary>
    internal Dictionary<long, double[][]> UnitRiders()
    {
        lock (_lock)
            return _state.UnitRiders.ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    /// <summary>Review finding 5: the lineage entries after <paramref name="since"/>, oldest first.</summary>
    internal UnitLineage[] UnitLineageSince(long since)
    {
        lock (_lock)
            return
            [
                .. _state
                    .UnitLineage.Values.Where(entry => entry.Seq > since)
                    .OrderBy(entry => entry.Seq),
            ];
    }

    /// <summary>SE-2939: the unit's row and its auto-save go; the id remembers its next epoch (<see cref="NewUnitRow"/>).
    /// The caller persists.</summary>
    /// <summary>SE-2997: the grids of the units that ended lately with their grids gone (no merge), under the lock.
    /// Not persisted: after a Gateway restart a ghost of such a grid goes when its lease runs out.</summary>
    private readonly List<(DateTime At, long[] Grids)> _gridsGone = [];

    /// <summary>How long every node hears of an ended unit's grids: many heartbeats, so a slow one still gets it, and
    /// short, so a grid restored under the same id is not dropped as a ghost for long.</summary>
    internal static readonly TimeSpan GridsGoneFor = TimeSpan.FromSeconds(15);

    /// <summary>
    /// SE-2997: the grids of the units that ended in the last <see cref="GridsGoneFor"/> with no grid left (deleted,
    /// ground down, stored, destroyed), for every node's heartbeat answer. A node that shows a ghost of one drops it:
    /// the node that owned the unit before a flip, and any node whose players were near. Nothing else tells them:
    /// the owner's ghost feed just stops answering for the grid. <paramref name="silent"/>: the grids whose ghosts get
    /// no feed on the asking node; those in no loaded unit are named too (<see cref="MissingGrids"/>).
    /// </summary>
    internal long[] GridsGone(IReadOnlyList<long>? silent = null)
    {
        lock (_lock)
        {
            DateTime oldest = DateTime.UtcNow - GridsGoneFor;
            _gridsGone.RemoveAll(x => x.At < oldest);
            return [.. _gridsGone.SelectMany(x => x.Grids).Union(MissingGrids(silent ?? []))];
        }
    }

    /// <summary>SE-3336: which node has the grids of <paramref name="silent"/> now, for the nodes other than
    /// <paramref name="asker"/>. A unit's owner before a flip keeps ghosts that follow the flip's target, also with no player
    /// near. Nothing else tells it that the unit went on to a third node.</summary>
    internal GridSource[]? SourcesOf(IReadOnlyList<long>? silent, string asker)
    {
        if (silent is not { Count: > 0 })
            return null;
        HashSet<long> asked = [.. silent];
        lock (_lock)
        {
            GridSource[] sources =
            [
                .. _state
                    .Units.Values.Where(row => !row.Offline && row.Owner.Node != asker)
                    .Select(row =>
                        (
                            row.Owner.Node,
                            Grids: _unitPlaces.TryGetValue(row.Unit, out var last)
                                ? (last.Place.ViewGrids ?? []).Where(asked.Contains).ToArray()
                                : []
                        )
                    )
                    .Where(x => x.Grids.Length > 0)
                    .GroupBy(x => x.Node, x => x.Grids)
                    .Select(x => new GridSource(x.Key, [.. x.SelectMany(grids => grids)])),
            ];
            return sources.Length == 0 ? null : sources;
        }
    }

    /// <summary>SE-2849: the grids asked about that no unit has, since when.</summary>
    private readonly Dictionary<long, DateTimeOffset> _gridsMissing = [];
    private DateTimeOffset _gridsMissingChecked;
    private DateTimeOffset _gridsMissingLogged;

    /// <summary>SE-2849: the grids of units a node simulates and the Registry has no row of, as of the node's last
    /// heartbeat: they are not missing. A crash lost the row, or the node has not taken the answer to its regroup yet
    /// (its game thread stalls) and still reports the unit that ended.</summary>
    private readonly Dictionary<UnitNode, long[]> _gridsWithoutRow = [];

    /// <summary>SE-3169: a unit is also offline for a moment after its node crashed, at a catch-up and before a slow load.
    /// Its ghosts stay that long, so a player near doesn't see the ship vanish and come back.</summary>
    internal static readonly TimeSpan OfflineGhostsFor = TimeSpan.FromSeconds(60);

    /// <summary>The epoch each unit went offline at, and when <see cref="MissingGrids"/> first saw it so.</summary>
    private readonly Dictionary<long, (long Epoch, DateTimeOffset Since)> _unitOffline = [];

    private DateTimeOffset OfflineSince(UnitRow row, DateTimeOffset now)
    {
        // Each time a unit goes offline it gets a new epoch.
        if (!_unitOffline.TryGetValue(row.Unit, out var offline) || offline.Epoch != row.Epoch)
            _unitOffline[row.Unit] = offline = (row.Epoch, now);
        return offline.Since;
    }

    /// <summary>
    /// SE-2849: the grids of <paramref name="asked"/> that no loaded unit has, under the lock: deleted from a unit that
    /// lives on, or ended with it unseen. None until every loaded unit has told its grids, so not right after a Gateway
    /// restart or a split. A grid is named once every node's heartbeat in 2 s found it missing: a node's report may be
    /// taken in the middle of a regroup. A grid of a unit that is offline for <see cref="OfflineGhostsFor"/> counts as
    /// missing (SE-3169), and so does one of a unit its owner has no copy of: no node simulates it, and its ghost comes
    /// back when the unit loads. The grid of an offline unit whose list a Gateway restart lost doesn't wait for that.
    /// </summary>
    private IEnumerable<long> MissingGrids(IReadOnlyList<long> asked)
    {
        DateTimeOffset now = _clock();
        // Nobody looked in between: what was missing then says nothing about since then.
        if (now - _gridsMissingChecked > TimeSpan.FromSeconds(6))
            _gridsMissing.Clear();
        if (asked.Count == 0 && _gridsMissing.Count == 0)
            return [];
        _gridsMissingChecked = now;
        HashSet<long> known =
        [
            .. _gridsWithoutRow.Where(x => !UnitNodeLost(x.Key)).SelectMany(x => x.Value),
        ];
        foreach (UnitRow row in _state.Units.Values)
            if (row.Offline && OfflineSince(row, now) <= now - OfflineGhostsFor)
                continue;
            else if (
                _unitPlaces.TryGetValue(row.Unit, out var last)
                && last.Place.ViewGrids is { Length: > 0 } grids
            )
                known.UnionWith(grids);
            else if (row.Offline || _unitNoCopy.GetValueOrDefault(row.Unit, -1) == row.Epoch)
                known.Add(row.Unit);
            else
            {
                _gridsMissing.Clear();
                if (now - _gridsMissingLogged >= TimeSpan.FromMinutes(1))
                {
                    _gridsMissingLogged = now;
                    Console.WriteLine(
                        $"Unit {row.Unit}: {row.Owner.Node} has not reported its grids at epoch {row.Epoch}; no ghost of a missing grid is dropped until it does"
                    );
                }
                return [];
            }
        foreach (long grid in asked)
            _gridsMissing.TryAdd(grid, now);
        foreach ((long grid, DateTimeOffset since) in _gridsMissing)
            if (known.Contains(grid) || now - since > GridsGoneFor)
                _gridsMissing.Remove(grid);
        return _gridsMissing
            .Where(x => now - x.Value >= TimeSpan.FromSeconds(2))
            .Select(x => x.Key)
            .ToArray();
    }

    /// <summary>SE-2849: the grids of a unit that ends in a merge are in the units made from it. Their owner tells so in
    /// its next heartbeat; until then the grids are not missing, also when the owner hangs. An owner whose game thread alone
    /// stalls still reports the ended unit (<see cref="_gridsWithoutRow"/>).</summary>
    private void MoveViewGrids(long ended, UnitRegroup regroup)
    {
        if (!_unitPlaces.TryGetValue(ended, out var from) || from.Place.ViewGrids is not { } grids)
            return;
        foreach (UnitRegroupPart part in regroup.Units ?? [])
            if (
                part.From?.Contains(ended) == true
                && _unitPlaces.TryGetValue(part.Unit, out var to)
            )
                _unitPlaces[part.Unit] = (
                    to.Place with
                    {
                        ViewGrids = [.. (to.Place.ViewGrids ?? []).Union(grids)],
                    },
                    to.At
                );
    }

    /// <summary>SE-3007: the node and epoch each unit ended at since the Gateway started.</summary>
    private readonly Dictionary<long, (string Node, long Epoch)> _unitEndedAt = [];

    /// <summary>The unit ended on <paramref name="node"/> after it had come there with <paramref name="grant"/>: it docked
    /// in the first moments, and whoever is aboard is aboard the unit it became part of.</summary>
    internal bool EndedAfterMove(long unit, string node, long grant)
    {
        lock (_lock)
            return !_state.Units.ContainsKey(unit)
                && _unitEndedAt.TryGetValue(unit, out var end)
                && end.Node == node
                && end.Epoch >= grant;
    }

    private void EndUnit(UnitRow row, string why)
    {
        _unitEndedAt[row.Unit] = (row.Owner.Node, row.Epoch);
        _state.UnitsEnded[row.Unit] = row.Next;
        _state.Units.Remove(row.Unit);
        _state.UnitSaves.Remove(row.Unit);
        _state.UnitRiders.Remove(row.Unit);
        _unitPlaces.TryRemove(row.Unit, out _);
        _unitSimSince.Remove(row.Unit);
        _unitNoCopy.Remove(row.Unit);
        _unitOffline.Remove(row.Unit);
        _unitGrantedAt.TryRemove(row.Unit, out _);
        Console.WriteLine($"Unit {row.Unit}: {why} at epoch {row.Epoch}");
    }

    /// <summary>Self-test: the cleanup as the build before the fix ran it, whatever marker stands, persisted.</summary>
    internal void EndEmptyOfflineUnitsBeforeMarkerForSelfTest()
    {
        lock (_lock)
            if (EndEmptyOfflineUnits())
            {
                Persist();
                FlushState();
            }
    }

    /// <summary>
    /// SE-3005, at the start, after the clean shutdown marker was read: an offline unit whose save holds no entity ends. Until that fix an owner whose last grid
    /// the game closed between the unload and the park saved the unit with nothing in it. No node holds such a unit, a
    /// load builds nothing and the end guard then sends it offline again, so it never ended, and its ledger kept
    /// charging the owner's block limit and the NPC census for a ship that is gone. True when a unit ended; the
    /// caller persists.
    /// </summary>
    private bool EndEmptyOfflineUnits()
    {
        UnitRow[] empty =
        [
            .. _state.Units.Values.Where(row =>
                row.Offline
                && _state.UnitSaves.TryGetValue(row.Unit, out UnitSave? save)
                && save.Grids <= 0
            ),
        ];
        foreach (UnitRow row in empty)
        {
            EndUnit(row, "ended at the start: offline with a save that holds no grid (SE-3005)");
            _state.UnitLedgers.Remove(row.Unit);
        }
        return empty.Length > 0;
    }

    /// <summary>
    /// SE-2994: a unit ends whose owner never saved it at its epoch, so the end guard was passed on the node's word
    /// that the game closed every grid. That word is also given for a grid the game threw out after a bad load (out of
    /// the physics world), so the save the guard would have taken the unit offline from is kept aside for
    /// <c>unit.endedSaveKeepHours</c> (24; 0 keeps none). <see cref="RestoreEndedUnit"/> brings the unit back from it.
    /// Under the lock, before <see cref="EndUnit"/>; the caller persists.
    /// </summary>
    private void KeepEndedSave(UnitRow row, string node)
    {
        if (
            _state.UnitSaves.TryGetValue(row.Unit, out UnitSave? last)
            && last.Node == node
            && last.Epoch == row.Epoch
        )
        {
            DropOldKeptSaves();
            return;
        }
        long[] grids = _unitPlaces.TryGetValue(row.Unit, out var seen)
            ? seen.Place.ViewGrids ?? []
            : [];
        if (KeepSave(row, node) is not { } hours)
            return;
        Console.WriteLine(
            $"Unit {row.Unit}: ended by {node} at epoch {row.Epoch} as closed by the game without a save of its own "
                + $"(grids {string.Join(",", grids)}); its save stamp {last!.Stamp} from {last.Node} at epoch "
                + $"{last.Epoch} ({last.Grids} grids) is kept {hours:0.#} h: "
                + $"POST /registry/units/restore?unit={row.Unit} brings it back offline"
        );
    }

    /// <summary>The save of a unit that is about to end goes aside for <c>unit.endedSaveKeepHours</c>, which it returns;
    /// null when nothing is kept. Under the lock; the caller persists.</summary>
    private double? KeepSave(UnitRow row, string node)
    {
        double hours = DropOldKeptSaves();
        if (hours <= 0 || !_state.UnitSaves.TryGetValue(row.Unit, out UnitSave? last))
            return null;
        _state.UnitSavesKept[row.Unit] = new UnitSaveKept
        {
            Save = last,
            EndedTicks = DateTime.UtcNow.Ticks,
            Node = node,
            Epoch = row.Epoch,
        };
        return hours;
    }

    /// <summary>Drops the kept saves past their time and returns that time in hours.</summary>
    private double DropOldKeptSaves()
    {
        double hours =
            HandoverConfig().Values.TryGetValue("unit.endedSaveKeepHours", out string? text)
            && double.TryParse(
                text,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out double parsed
            )
                ? parsed
                : 24;
        long now = DateTime.UtcNow.Ticks;
        foreach (
            long old in _state
                .UnitSavesKept.Where(kept =>
                    now - kept.Value.EndedTicks > TimeSpan.FromHours(hours).Ticks
                )
                .Select(kept => kept.Key)
                .ToArray()
        )
            _state.UnitSavesKept.Remove(old);
        return hours;
    }

    /// <summary>
    /// SE-2994, for an operator: the unit that ended as closed by the game comes back from the save kept at its end
    /// (<see cref="KeepEndedSave"/>), as an offline row above its old epochs, so placement loads it where a player is
    /// near. Refused when the id has a row again, no save is kept or the cluster is stopped. Only for a ship that was lost: a ship a player
    /// deleted or stored would exist twice.
    /// </summary>
    internal UnitRow RestoreEndedUnit(long unit)
    {
        lock (_lock)
        {
            // SE-3005: the clean shutdown marker names every unit; a row added behind it made the stop look dirty to
            // the next start, which a managed generation refuses.
            if (_state.CleanShutdown != null)
                throw new RegistryConflictException(
                    $"the cluster is stopped: restore unit {unit} after it has started"
                );
            if (_state.Units.ContainsKey(unit))
                throw new RegistryConflictException($"unit {unit} has an owner row");
            if (!_state.UnitSavesKept.TryGetValue(unit, out UnitSaveKept? kept))
                throw new RegistryConflictException($"no save of an ended unit {unit} is kept");
            UnitSave save = kept.Save;
            if (!save.Readable())
                throw new RegistryConflictException(
                    $"the kept save of unit {unit} can't be read from the registry store"
                );
            UnitRow row = NewUnitRow(unit, OfflineOwner);
            row.Offline = true;
            row.Sphere = save.Sphere;
            row.Box = save.Box;
            row.GridBoxes = save.GridBoxes;
            row.AtRest = save.AtRest;
            row.Static = save.Static;
            _state.UnitsEnded.Remove(unit);
            _state.Units[unit] = row;
            _state.UnitSaves[unit] = save;
            _state.UnitSavesKept.Remove(unit);
            TouchUnit(row);
            PersistOwnership();
            Console.WriteLine(
                $"Unit {unit}: restored offline at epoch {row.Epoch} from the save stamp {save.Stamp} kept at its end by {kept.Node}"
            );
            return row.Copy();
        }
    }

    /// <summary>SE-2939: the unit's row ended (merged into another unit, or its last grid gone).</summary>
    internal bool UnitEnded(long unit)
    {
        lock (_lock)
            return !_state.Units.ContainsKey(unit) && _state.UnitsEnded.ContainsKey(unit);
    }

    /// <summary>
    /// RegGrant: placement grants the unit's next epoch to <paramref name="target"/>. The grant is only a permission; the
    /// owner takes it once (its heartbeat answer repeats it until it does or gives it back). Returns the grant's epoch.
    /// </summary>
    internal long GrantUnit(long unit, string target)
    {
        lock (_lock)
        {
            UnitRow row = UnitRowOf(unit);
            if (row.Offline)
                throw new RegistryConflictException($"unit {unit} is offline");
            if (row.Grant != null)
                throw new RegistryConflictException(
                    $"unit {unit} has a pending grant at {row.Grant.Epoch}"
                );
            UnitNode to = RequireUnitTarget(target);
            if (to.Node == row.Owner.Node)
                throw new RegistryConflictException($"node {target} already owns unit {unit}");
            if (UnitNodeLost(row.Owner))
                throw new RegistryConflictException($"the owner of unit {unit} is lost");
            RefuseLinkHeld(unit, row.Owner.Node, to.Node);
            row.Grant = new UnitGrant(to, row.Next);
            _unitGrantedAt[unit] = DateTime.UtcNow;
            row.Next++;
            // Placement changed its mind: an unload not acted on yet is dropped (the owner refuses to park in a flip).
            row.Unload = 0;
            TouchUnit(row);
            PersistOwnership();
            return row.Grant.Epoch;
        }
    }

    /// <summary>
    /// RegWithdraw (SE-2851): placement no longer wants the handover. The Registry probes the grant's target as for a
    /// frozen unit: "started" commits the flip all the same, "not started" returns the unit to its owner at a new epoch,
    /// which ends the target's shadow. False when no grant is pending or a probe is already out.
    /// </summary>
    internal bool WithdrawUnit(long unit)
    {
        lock (_lock)
        {
            UnitRow row = UnitRowOf(unit);
            if (row.Grant == null || row.Probing)
                return false;
            row.Probing = true;
            TouchUnit(row);
            PersistOwnership();
            return true;
        }
    }

    /// <summary>
    /// SE-2851: the unit's auto-save, written by its owner (or by the owner before the last flip, which saves its final
    /// state after the flip). Kept when its stamp is newer than the stored one. The write is durable on return. A
    /// periodic save (<paramref name="durable"/> false) is committed by a group commit outside the lock (SE-2942,
    /// <see cref="CommitUnitSave"/>): a commit per save held the lock for most of each heartbeat's wait once hundreds of
    /// units were owned (SE-2893), and an answer before the commit let a Registry crash lose a save its owner then never
    /// wrote again.
    /// SE-3243: a final save names the epoch its state was taken at (<paramref name="unitEpoch"/>). One that arrives
    /// before the flip to that epoch is committed is refused, and the node sends it again. It was taken as one of the
    /// owner before the last flip and got the old epoch, so the node could never report itself Empty.
    /// </summary>
    internal bool SaveUnit(
        long unit,
        string node,
        long nodeEpoch,
        long stamp,
        long wallTicks,
        int grids,
        byte[] body,
        byte[]? profiles = null,
        double[]? sphere = null,
        bool durable = true,
        UnitRestFacts? rest = null,
        long[]? bodies = null,
        long unitEpoch = 0
    )
    {
        // SE-2893: the encoding stays out of the lock.
        string encoded = Convert.ToBase64String(body);
        string sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body));
        string? encodedProfiles = profiles is { Length: > 0 }
            ? Convert.ToBase64String(profiles)
            : null;
        long sequence;
        lock (_lock)
        {
            // SE-2939: a save of a unit whose row ended (merged, or its last grid gone) has nothing to keep; the owner
            // before the last flip drops its final state on this answer.
            if (!_state.Units.ContainsKey(unit) && _state.UnitsEnded.ContainsKey(unit))
                throw new UnitEndedException(unit);
            UnitRow row = UnitRowOf(unit);
            var from = new UnitNode(node, nodeEpoch);
            if (UnitNodeLost(from) || (from != row.Owner && from != row.Previous))
                throw new RegistryConflictException(
                    $"node {node} at epoch {nodeEpoch} neither owns unit {unit} nor owned it before the last flip"
                );
            if (unitEpoch > row.Epoch)
                throw new RegistryConflictException(
                    $"the flip of unit {unit} to epoch {unitEpoch} is not committed yet, it is at {row.Epoch}"
                );
            if (_state.UnitSaves.TryGetValue(unit, out UnitSave? stored) && stored.Stamp >= stamp)
                return false;
            _state.UnitSaves[unit] = new UnitSave
            {
                Unit = unit,
                Node = node,
                Epoch = row.Epoch,
                Stamp = stamp,
                WallTicks = wallTicks,
                Grids = grids,
                Body = encoded,
                Sha256 = sha256,
                Profiles = encodedProfiles,
                Sphere = sphere,
                Box = rest?.Box,
                GridBoxes = rest?.GridBoxes,
                AtRest = rest?.AtRest,
                Static = rest?.Static ?? false,
                Received = _clock(),
                Bodies = bodies,
                // SE-2939: every later save carries the unit's newest regroup lineage on (SE-2942's import).
                Lineage = stored?.Lineage,
                Place = LastPlace(unit),
                LoadUs = LastLoad(unit),
            };
            DropSavesIn(_state.UnitSaves[unit]);
            if (durable)
            {
                PersistOwnership();
                return true;
            }
            Persist();
            sequence = _state.StateSequence;
        }
        CommitUnitSave(sequence);
        return true;
    }

    /// <summary>SE-2851: the unit's newest auto-save, or null. SE-3427: a stored body is read outside the lock. Throws
    /// <see cref="InvalidDataException"/> when the store lost it.</summary>
    internal UnitSave? UnitSaveOf(long unit)
    {
        UnitSave? save;
        lock (_lock)
            save = _state.UnitSaves.GetValueOrDefault(unit);
        if (save?.TryLoaded() is { } loaded)
            return loaded;
        // It was replaced or its row moved meanwhile, or the row is lost. Nothing moves under the lock.
        lock (_lock)
            return _state.UnitSaves.GetValueOrDefault(unit)?.Loaded();
    }

    /// <summary>
    /// SE-3427: the store committed a row. The texts of an ended unit's kept save and of an offline unit's save leave
    /// memory; a node reads them when it loads the unit. A save that moved between the two tables is found in its new row
    /// from here on. A loaded unit's save stays, its owner replaces it within minutes and every host copies it.
    /// </summary>
    private void LeaveStoredTexts(string table, object key)
    {
        if (table == nameof(RegistryState.UnitSavesKept))
        {
            if (_state.UnitSavesKept.TryGetValue((long)key, out UnitSaveKept? kept))
                kept.Save.LeaveTexts(_store.Saves, table, (long)key);
        }
        else if (
            table is nameof(RegistryState.UnitSaves) or nameof(RegistryState.Units)
            && _state.UnitSaves.TryGetValue((long)key, out UnitSave? save)
            && (
                save.TextsStored()
                || _state.Units.TryGetValue((long)key, out UnitRow? row) && row.Offline
            )
        )
            save.LeaveTexts(_store.Saves, nameof(RegistryState.UnitSaves), (long)key);
    }

    internal UnitRow? UnitOwner(long unit)
    {
        lock (_lock)
            return _state.Units.TryGetValue(unit, out UnitRow? row) ? row.Copy() : null;
    }

    internal UnitRow[] Units()
    {
        lock (_lock)
            return _state.Units.Values.Select(x => x.Copy()).ToArray();
    }

    /// <summary>
    /// The heartbeat's unit part: applies the node's reports (RegOnAbandon, RegOnStarted, RegOnAnswer, RegOnQuery and the
    /// acknowledgement of decisions it handled) and returns the messages for it (RegResend, RegResendGrant, RegReprobe and
    /// the decisions owed to it).
    /// </summary>
    internal UnitMessage[] UnitHeartbeat(
        string node,
        long epoch,
        IReadOnlyList<UnitReport>? reports
    )
    {
        lock (_lock)
        {
            if (_state.Units.Count == 0 && reports is not { Count: > 0 })
                return [];
            var from = new UnitNode(node, epoch);
            bool changed = false;
            var replies = new List<UnitMessage>();
            _gridsWithoutRow.Remove(from);
            foreach (UnitReport report in reports ?? [])
            {
                if (_state.Units.TryGetValue(report.Unit, out UnitRow? row))
                    changed |= OnUnitReport(row, from, report, replies);
                else if (report.Place?.ViewGrids is { Length: > 0 } alive)
                    _gridsWithoutRow[from] =
                    [
                        .. _gridsWithoutRow.GetValueOrDefault(from, []),
                        .. alive,
                    ];
                // RegGrantOver (SE-2849): the grant was given back or decided, or the unit ended. A target that has seen
                // the row's epoch ignores a decision at it, and an ended unit has nobody to name.
                if (
                    report.Role == UnitReport.Shadow
                    && row?.Grant?.Epoch != report.Epoch
                    && row?.Owner != from
                )
                    replies.Add(new UnitMessage(report.Unit, UnitMessage.Over, report.Epoch));
            }
            if (changed)
                PersistOwnership();
            return [.. UnitMessagesFor(from), .. replies];
        }
    }

    private bool OnUnitReport(
        UnitRow row,
        UnitNode from,
        UnitReport report,
        List<UnitMessage> replies
    )
    {
        bool changed = false;
        // A decision the node handled (acted on, or ignored as outdated) is not repeated.
        if (
            report.Handled > 0
            && row.Tell.RemoveAll(x => x.To == from && x.Epoch <= report.Handled) > 0
        )
            changed = true;
        // RegOnAbandon: out of announcements, the owner keeps the unit and gives the grant back.
        if (report.Abandoned != 0 && row.Grant?.Epoch == report.Abandoned)
        {
            NoteRefusedGrant(row);
            row.Grant = null;
            row.Probing = false;
            changed = true;
        }
        // RegOnStarted: the target simulates at the grant's epoch; its report repeats that until the row has moved.
        if (
            report.Role == UnitReport.Sim
            && row.Grant is { } started
            && started.Target == from
            && report.Epoch == started.Epoch
        )
        {
            Commit(row, [row.Owner]);
            changed = true;
        }
        // RegOnAnswer: the target's answer to the probe binds it.
        if (
            report.Answer is { } answer
            && row.Grant is { } probed
            && probed.Target == from
            && answer.Grant == probed.Epoch
        )
        {
            if (answer.Started)
                Commit(row, [row.Owner]);
            else if (!UnitNodeLost(row.Owner))
            {
                NoteFailedFlip(row);
                // A promise never to start at this grant: the owner resumes at a new epoch, which outdates the grant.
                SetUnitOwner(row, row.Owner, row.Next, [probed.Target]);
            }
            else if (answer.Shadow)
                // Without the owner, the target takes the unit from its shadow (finding 6: only with one).
                SetUnitOwner(row, probed.Target, row.Next, []);
            else
            {
                // No shadow to resume from: the grant ends and the lost-owner rule decides (ReconcileUnits).
                row.Grant = null;
                row.Probing = false;
            }
            changed = true;
        }
        // RegOnQuery: a stopped source or a shadow without an end marker asks who owns the unit.
        if (report.Query)
        {
            if (row.Grant != null)
            {
                // Decision 1: while a grant is pending, the target is asked first. Not for a shadow of an older grant
                // (SE-3446): it hears that its grant is over, and the pending one goes on.
                bool outdated = report.Role == UnitReport.Shadow && report.Epoch < row.Grant.Epoch;
                if (!row.Probing && !outdated)
                {
                    row.Probing = true;
                    _unitAskedGrant[row.Unit] = row.Grant.Epoch;
                    changed = true;
                }
            }
            else if (
                !row.Tell.Any(x =>
                    x.To == from && x.Owner == row.Owner.Node && x.Epoch == row.Epoch
                )
            )
            {
                row.Tell.Add(new UnitTell(from, row.Owner.Node, row.Epoch));
                changed = true;
            }
        }
        if (report.NoCopy && row.Owner == from && row.Epoch == report.Epoch)
            _unitNoCopy[row.Unit] = row.Epoch;
        if (
            report.Place != null
            && row.Owner == from
            && row.Epoch == report.Epoch
            && _unitSimSince.GetValueOrDefault(row.Unit).Epoch != row.Epoch
        )
            _unitSimSince[row.Unit] = (row.Epoch, _clock().ToUnixTimeMilliseconds());
        // SE-2881: placement's view of the unit, from its owner only; kept in memory, not in the store.
        if (report.Place is { } place && row.Owner == from && row.Epoch == report.Epoch)
        {
            _unitPlaces[row.Unit] = (place, DateTime.UtcNow);
            if (place.StayHome is { } stays && stays != row.StayHome)
            {
                row.StayHome = stays;
                changed = true;
            }
        }
        // RegOnOffer (SE-2880): a parked owner whose final state is saved offers the unit.
        if (report.Offer is { } offer)
            changed |= OnOffer(row, from, report, offer, replies);
        if (changed)
            TouchUnit(row);
        return changed;
    }

    /// <summary>
    /// RegOnOffer (SE-2880): the unit goes offline only from its owner at the row's epoch, for the pending unload, with no
    /// grant pending and its newest auto-save at least as new as the offered state. The owner is refused otherwise (it simulates on); any other
    /// node hears who owns the unit now.
    /// </summary>
    private bool OnOffer(
        UnitRow row,
        UnitNode from,
        UnitReport report,
        UnitOffer offer,
        List<UnitMessage> replies
    )
    {
        if (row.Offline || row.Owner != from || row.Epoch != report.Epoch || UnitNodeLost(from))
        {
            string owner = row.Offline ? UnitMessage.NoOwner : row.Owner.Node;
            if (!row.Tell.Any(x => x.To == from && x.Owner == owner && x.Epoch == row.Epoch))
            {
                row.Tell.Add(new UnitTell(from, owner, row.Epoch));
                return true;
            }
            return false;
        }
        // Only for the pending unload: an offer of one that was refused may arrive late, from an owner simulating again.
        if (
            row.Grant == null
            && row.Unload != 0
            && row.Unload == offer.Unload
            && _state.UnitSaves.TryGetValue(row.Unit, out UnitSave? save)
            && save.Stamp >= offer.Stamp
        )
        {
            OfflineFromSave(row, save, from, $"unload {offer.Unload} from {from.Node}");
            return true;
        }
        replies.Add(
            new UnitMessage(row.Unit, UnitMessage.Refuse, report.Epoch, Number: offer.Unload)
        );
        if (row.Unload == offer.Unload)
        {
            row.Unload = 0;
            return true;
        }
        return false;
    }

    /// <summary>
    /// SE-2880: the unit goes offline at a new epoch, to be loaded from <paramref name="save"/>; where it is comes from the
    /// save (a parked one has its sphere and box), else from its last reported place, so placement's wake pass finds it.
    /// <paramref name="tell"/> hears that no node owns it. The caller persists.
    /// </summary>
    private void OfflineFromSave(UnitRow row, UnitSave save, UnitNode tell, string why)
    {
        UnitPlace? place = _unitPlaces.TryGetValue(row.Unit, out var seen) ? seen.Place : null;
        row.Offline = true;
        row.Owner = OfflineOwner;
        row.Epoch = row.Next;
        row.Next++;
        row.Grant = null;
        row.Unload = 0;
        row.Probing = false;
        row.Sphere =
            save.Sphere ?? (place == null ? null : [place.X, place.Y, place.Z, place.Radius]);
        row.Box = save.Box ?? place?.Box;
        row.GridBoxes = save.GridBoxes ?? place?.GridBoxes;
        row.AtRest = save.AtRest ?? place?.AtRest;
        row.Static = save.Static || place?.Static == true;
        row.Tell.Add(new UnitTell(tell, UnitMessage.NoOwner, row.Epoch));
        TouchUnit(row);
        Console.WriteLine(
            $"Unit {row.Unit}: offline at epoch {row.Epoch} from save stamp {save.Stamp} ({why})"
        );
    }

    /// <summary>
    /// RegUnload (SE-2880): placement unloads the unit, as nobody is near it. The owner hears it in every heartbeat until
    /// it offers the unit or the row moves; it parks the unit unless it is in a flip. Returns the unload's number.
    /// </summary>
    internal long UnloadUnit(long unit)
    {
        lock (_lock)
        {
            UnitRow row = UnitRowOf(unit);
            if (row.Offline)
                throw new RegistryConflictException($"unit {unit} is offline");
            if (row.Grant != null)
                throw new RegistryConflictException(
                    $"unit {unit} has a pending grant at {row.Grant.Epoch}"
                );
            if (UnitNodeLost(row.Owner))
                throw new RegistryConflictException($"the owner of unit {unit} is lost");
            if (row.Unload == 0)
                row.Unload = ++row.Unloads;
            TouchUnit(row);
            PersistOwnership();
            return row.Unload;
        }
    }

    /// <summary>
    /// RegKeep (SE-2969): placement keeps the unit loaded, as a player is back near it, and withdraws the pending unload
    /// <paramref name="unload"/>. The owner no longer hears it, so it stops preparing the park and simulates on. An
    /// owner that has parked by then offers an unload that is not pending, which <see cref="OnOffer"/> refuses, and
    /// thaws. False when that unload is not the pending one.
    /// </summary>
    internal bool KeepUnit(long unit, long unload)
    {
        lock (_lock)
        {
            UnitRow row = UnitRowOf(unit);
            if (unload == 0 || row.Unload != unload)
                return false;
            row.Unload = 0;
            TouchUnit(row);
            PersistOwnership();
            return true;
        }
    }

    /// <summary>
    /// RegLoad (SE-2880): demand loads an offline unit on <paramref name="node"/> at a new epoch; the node resumes it from
    /// its auto-save and credits the offline interval.
    /// </summary>
    internal UnitRow LoadUnit(long unit, string node)
    {
        lock (_lock)
        {
            UnitRow row = UnitRowOf(unit);
            if (!row.Offline)
                throw new RegistryConflictException($"unit {unit} is not offline");
            UnitNode owner = RequireUnitTarget(node);
            RefuseLinkHeld(unit, node);
            row.Offline = false;
            SetUnitOwner(row, owner, row.Next, []);
            TouchUnit(row);
            PersistOwnership();
            Console.WriteLine($"Unit {unit}: loaded on {node} at epoch {row.Epoch}");
            return row.Copy();
        }
    }

    private UnitMessage[] UnitMessagesFor(UnitNode node)
    {
        var messages = new List<UnitMessage>();
        foreach (UnitRow row in _state.Units.Values)
        {
            bool owner = row.Owner == node;
            foreach (UnitTell tell in row.Tell)
                if (
                    tell.To == node
                    && !(owner && tell.Owner == node.Node && tell.Epoch == row.Epoch)
                )
                    messages.Add(
                        new UnitMessage(row.Unit, UnitMessage.Decision, tell.Epoch, tell.Owner)
                    );
            if (owner)
            {
                // RegResend: the owner hears its row again on every heartbeat.
                messages.Add(
                    new UnitMessage(row.Unit, UnitMessage.Decision, row.Epoch, row.Owner.Node)
                );
                // SE-2880: the pending unload until the owner offers the unit or the row moves.
                if (row.Unload > 0 && row.Grant == null)
                    messages.Add(
                        new UnitMessage(
                            row.Unit,
                            UnitMessage.UnloadType,
                            row.Epoch,
                            Number: row.Unload
                        )
                    );
                // RegResendGrant: the pending grant until the owner takes it or gives it back.
                if (row.Grant != null && !row.Probing)
                    messages.Add(
                        new UnitMessage(
                            row.Unit,
                            UnitMessage.GrantType,
                            row.Grant.Epoch,
                            row.Grant.Target.Node
                        )
                    );
            }
            // RegReprobe: the target is asked until it answers.
            if (row.Probing && row.Grant?.Target == node)
                messages.Add(new UnitMessage(row.Unit, UnitMessage.Probe, row.Grant.Epoch));
        }
        return messages.ToArray();
    }

    /// <summary>
    /// RegLost and RegReassign, from the lease sweep: a lost grant target returns the unit to its owner at a new epoch; a
    /// lost owner with a pending grant has its target probed; a lost owner without one gives the unit to the owner before
    /// the last flip if that node is live (decision 2), otherwise to the live regular node that owns the fewest units.
    /// SE-3439: at a start the units loaded at the stop are divided over their region's nodes (<see cref="StartTargets"/>).
    /// </summary>
    private bool ReconcileUnits()
    {
        bool changed = false;
        foreach (UnitRow row in _state.Units.Values)
        {
            // SE-2880: an offline unit has no owner to lose; only a load gives it one.
            if (row.Offline)
                continue;
            bool rowChanged = false;
            if (row.Grant is { } grant && UnitNodeLost(grant.Target))
            {
                if (!UnitNodeLost(row.Owner))
                    SetUnitOwner(row, row.Owner, row.Next, []);
                else
                {
                    row.Grant = null;
                    row.Probing = false;
                }
                rowChanged = true;
            }
            else if (row.Grant != null && !row.Probing && UnitNodeLost(row.Owner))
            {
                row.Probing = true;
                rowChanged = true;
            }
            if (rowChanged)
                TouchUnit(row);
            changed |= rowChanged;
        }
        // SE-3439: a start divides its units as a whole, so after every grant of a lost target is over.
        Dictionary<long, UnitNode?> start = StartTargets();
        foreach (UnitRow row in _state.Units.Values)
        {
            if (row.Offline || row.Grant != null || !UnitNodeLost(row.Owner))
                continue;
            if (!start.TryGetValue(row.Unit, out UnitNode? next))
                next = ReassignTarget(row);
            if (next == null)
                continue;
            SetUnitOwner(row, next, row.Next, []);
            TouchUnit(row);
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// SE-2943: the node a lost owner's unit goes to. The owner before the last flip first, whatever its region
    /// (decision 2): it may still hold the stopped copy of the flip's final state, while the auto-save can be older
    /// than the flip (GhostFlip's AnyNodeOnLoss: a cross-region flip whose target is lost before the final save is
    /// written rolled back to it). It qualifies only as a regular Active node at the same epoch that is not retiring
    /// (NodeLifecycle U-F2: a Closed one is draining, and may have reported Empty already). Then the unit stays in its
    /// region while the region has a live node, so its players stay near it. Among those, one that serves before one that
    /// still loads its world, such as a spare just promoted (SE-3066), then a node on a host that holds a
    /// copy of the unit's current save (it loads from a local file), then one on the lost owner's host, then the fewest
    /// units. A region with no live node left (its host was lost) hands its units to the rest of the cluster by the
    /// same order. Skip retiring nodes. Use hot spares only as a fallback. During a maintenance pause
    /// no node takes one (SE-2943, Models/Maintenance <c>Reassign</c>): the unit rows stay as the held nodes simulate
    /// them, so the swap hands over, and a backup takes, rows that match the world. A node the pause does not wait for
    /// could also start simulating behind the barrier, or hold the pause for its world load. The unit waits for the
    /// first sweep after the pause, as placement does (UnitControlPass). SE-3008: at a start the unit waits for a
    /// regular node of its region (<see cref="StartWaitHolds"/>). Caller holds _lock.
    /// </summary>
    private UnitNode? ReassignTarget(UnitRow row)
    {
        if (_maintenanceId != null)
            return null;
        if (PreviousTakesBack(row))
            return row.Previous;
        string? region = UnitNodeRegion(row.Owner.Node);
        bool waits = !_registeredHere.Contains(row.Owner) && StartWaitHolds();
        UnitSave? save = _state.UnitSaves.GetValueOrDefault(row.Unit);
        string? ownerHost = HostOfNode(row.Owner.Node);
        var counts = _state
            .Units.Values.GroupBy(u => u.Owner.Node)
            .ToDictionary(g => g.Key, g => g.Count());
        return _state
            .Nodes.Values.Where(x =>
                x.Role == NodeRole.Regular
                && x.State == NodeState.Active
                && !_state.Scale.Retiring.Contains(x.Node)
            )
            .OrderBy(x => UnitNodeRegion(x.Node) == region ? 0 : 1)
            .ThenBy(x => _state.SpareNodes.Contains(x.Node) ? 1 : 0)
            .ThenBy(x => x.Serving ? 0 : 1)
            .ThenBy(x =>
                save != null
                && HostOfNode(x.Node) is { } host
                && save.Copies.Any(c =>
                    c.Stamp == save.Stamp
                    && string.Equals(c.Host, host, StringComparison.OrdinalIgnoreCase)
                )
                    ? 0
                    : 1
            )
            .ThenBy(x =>
                string.Equals(HostOfNode(x.Node), ownerHost, StringComparison.OrdinalIgnoreCase)
                    ? 0
                    : 1
            )
            .ThenBy(x => counts.GetValueOrDefault(x.Node))
            .ThenBy(x => x.Node, StringComparer.Ordinal)
            .Select(x => new UnitNode(x.Node, x.Epoch))
            .FirstOrDefault(x =>
                !waits || !_state.SpareNodes.Contains(x.Node) && UnitNodeRegion(x.Node) == region
            );
    }

    /// <summary>The owner before the unit's last flip is live and may take it (decision 2, <see cref="ReassignTarget"/>).
    /// Caller holds _lock.</summary>
    private bool PreviousTakesBack(UnitRow row) =>
        LiveUnitNode(row.Previous.Node) == row.Previous
        && !_state.Scale.Retiring.Contains(row.Previous.Node);

    /// <summary>SE-3008: the regular node epochs registered with this Registry process, and when the first one did.
    /// Not persisted: a unit whose owner is not among them was loaded when the cluster stopped, or its node kept
    /// running through a Gateway restart.</summary>
    private readonly HashSet<UnitNode> _registeredHere = [];
    private DateTimeOffset? _firstRegisteredHere;

    private void NoteRegisteredHere(NodeRegistration registration)
    {
        if (registration.Role != NodeRole.Regular)
            return;
        _registeredHere.Add(new UnitNode(registration.Node, registration.Epoch));
        _firstRegisteredHere ??= registration.Registered;
    }

    /// <summary>
    /// SE-3008: the start wait. A restart's nodes register one after the other, and the units that were loaded at the
    /// stop went to whichever registered first: the hot spare on a test cluster, where placement brought nothing else
    /// to the player who joined aboard one of them until the next rotation; by the same rule a node of another region.
    /// For <c>unit.startWaitSeconds</c> (60) after the first node registered with this process (after the load when
    /// none has yet), neither such a unit nor a join that has to load something goes to a hot spare, and such a unit
    /// goes to no node of another region. After that the old order decides, spares last. Caller holds _lock.
    /// </summary>
    private bool StartWaitHolds() =>
        (_clock() - (_firstRegisteredHere ?? _loadedAt)).TotalMilliseconds
        < HoldMs("unit.startWaitSeconds", TimeSpan.FromSeconds(60));

    /// <summary>SE-2943: a node's region for the unit rules: the Gateway's (<see cref="NodeRegion"/>), else its host when
    /// that is a region host, else the home region (null). Caller holds _lock.</summary>
    private string? UnitNodeRegion(string node)
    {
        if (NodeRegion?.Invoke(node) is { } region)
            return region;
        string? host = HostOfNode(node);
        return IsRegionHost(host) ? host : null;
    }

    /// <summary>
    /// SE-2943: no grant or load into or out of a node whose lapsed lease a link-loss window (or a network window) holds:
    /// its host is cut off, so a flip could not finish and a load could not start. The unit waits for the window's end:
    /// the link is back, or the node is declared Dead and its units are reassigned. Caller holds _lock.
    /// </summary>
    private void RefuseLinkHeld(long unit, params string[] nodes)
    {
        DateTimeOffset now = _clock();
        foreach (string node in nodes)
            if (_state.Nodes.TryGetValue(node, out NodeRegistration? row) && LapsedHeld(row, now))
                throw new RegistryConflictException(
                    $"unit {unit}: node {node} is cut off inside a link-loss or network window"
                );
    }

    /// <summary>SE-2943: no grant or load to a node the maintenance pause does not wait for, until it has acknowledged
    /// (Models/Maintenance <c>Claim</c>, as ReassignTarget). Caller holds _lock.</summary>
    private UnitNode RequireUnitTarget(string node)
    {
        UnitNode target =
            LiveUnitNode(node) ?? throw new RegistryConflictException($"node {node} is not live");
        if (_state.Scale.Retiring.Contains(node))
            throw new RegistryConflictException($"node {node} is retiring");
        if (UncountedDuringPause(_state.Nodes[node]))
            throw new RegistryConflictException(
                $"node {node} has not acknowledged the maintenance pause"
            );
        return target;
    }

    /// <summary>The grant's target becomes the owner at the grant's epoch (the model's Commit).</summary>
    private void Commit(UnitRow row, IEnumerable<UnitNode> tell)
    {
        UnitGrant grant = row.Grant!;
        UnitNode previous = row.Owner;
        SetUnitOwner(row, grant.Target, grant.Epoch, tell);
        row.Previous = previous;
    }

    /// <summary>The model's SetOwner: writes the row and owes the decision to the nodes in tell and the new owner.</summary>
    private static void SetUnitOwner(
        UnitRow row,
        UnitNode owner,
        long epoch,
        IEnumerable<UnitNode> tell
    )
    {
        row.Owner = owner;
        row.Epoch = epoch;
        row.Grant = null;
        row.Probing = false;
        row.Unload = 0;
        row.Next = Math.Max(row.Next, epoch + 1);
        foreach (UnitNode to in tell.Append(owner).Distinct())
            if (!row.Tell.Any(x => x.To == to && x.Owner == owner.Node && x.Epoch == epoch))
                row.Tell.Add(new UnitTell(to, owner.Node, epoch));
    }

    /// <summary>A node the Registry has declared lost: Dead, retired (Empty: the launcher stops it), gone, or
    /// registered again under a new epoch (a restarted process knows nothing of the unit). SE-2913: a node retired with
    /// units still on it (the drain's patience ran out) left them owned by an Empty node, and nobody simulated them.</summary>
    private bool UnitNodeLost(UnitNode node) =>
        !_state.Nodes.TryGetValue(node.Node, out NodeRegistration? row)
        || row.Epoch != node.Epoch
        || row.State is NodeState.Dead or NodeState.Empty;

    private UnitNode? LiveUnitNode(string node, bool allowClosed = false) =>
        _state.Nodes.TryGetValue(node, out NodeRegistration? row)
        && row.Role == NodeRole.Regular
        && (row.State == NodeState.Active || allowClosed && row.State == NodeState.Closed)
            ? new UnitNode(row.Node, row.Epoch)
            : null;

    private UnitRow UnitRowOf(long unit) =>
        _state.Units.TryGetValue(unit, out UnitRow? row)
            ? row
            : throw new RegistryConflictException($"unit {unit} has no owner row");

    private void TouchUnit(UnitRow row) => _state.Units.Touch(row.Unit);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<
        long,
        (UnitPlace Place, DateTime At)
    > _unitPlaces = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<
        long,
        DateTime
    > _unitGrantedAt = new();

    /// <summary>SE-2881: the unit's place as its current owner last reported it, if within 10 s
    /// (<paramref name="asOf"/>, SE-3007: before that time).</summary>
    internal UnitPlace? UnitPlaceOf(long unit, DateTime? asOf = null)
    {
        lock (_lock)
            return
                _unitPlaces.TryGetValue(unit, out var place)
                && (asOf ?? DateTime.UtcNow) - place.At < TimeSpan.FromSeconds(10)
                && _state.Units.TryGetValue(unit, out UnitRow? row)
                && !row.Offline
                ? place.Place
                : null;
    }

    /// <summary>SE-3026: the seconds since the report that carried the unit's place; 0 without one.</summary>
    internal double UnitPlaceAge(long unit) =>
        _unitPlaces.TryGetValue(unit, out var place)
            ? (DateTime.UtcNow - place.At).TotalSeconds
            : 0;

    /// <summary>SE-2881: how long the unit's pending grant has been pending (since this Gateway process granted it).</summary>
    internal TimeSpan? UnitGrantAge(long unit)
    {
        lock (_lock)
        {
            if (!_state.Units.TryGetValue(unit, out UnitRow? row) || row.Grant == null)
                return null;
            DateTime at = _unitGrantedAt.GetOrAdd(unit, DateTime.UtcNow);
            return DateTime.UtcNow - at;
        }
    }

    /// <summary>SE-3230: a grant given back after this long was refused by its target, for a grid in the way as a rule
    /// (<c>flip.overlapWaitSeconds</c>, 30 s). The owner gives a grant back sooner when the unit is about to be merged,
    /// which says nothing about the target.</summary>
    internal static readonly TimeSpan UnitGrantRefusedAfter = TimeSpan.FromSeconds(20);

    /// <summary>SE-3230: each unit's last refused grant: the target, when it was given back and where the unit was.
    /// </summary>
    private readonly Dictionary<long, (string Node, DateTime At, UnitPlace? Place)> _unitRefused =
    [];

    private void NoteRefusedGrant(UnitRow row)
    {
        if (
            row.Grant is { } grant
            && _unitGrantedAt.TryGetValue(row.Unit, out DateTime since)
            && DateTime.UtcNow - since >= UnitGrantRefusedAfter
        )
        {
            _unitRefused[row.Unit] = (
                grant.Target.Node,
                DateTime.UtcNow,
                _unitPlaces.TryGetValue(row.Unit, out var place) ? place.Place : null
            );
            Console.WriteLine(
                $"Unit {row.Unit}: grant {grant.Epoch} given back, {grant.Target.Node} did not take it over"
            );
        }
    }

    /// <summary>
    /// SE-3230: the units whose last grant was refused within <paramref name="wait"/> and that have not moved since,
    /// with the node that refused: the same grant would be refused again.
    /// </summary>
    internal HashSet<(long Unit, string Node)> RefusedGrants(TimeSpan wait)
    {
        lock (_lock)
        {
            DateTime now = DateTime.UtcNow;
            foreach ((long unit, var refused) in _unitRefused)
                if (
                    now - refused.At >= wait
                    || !_state.Units.TryGetValue(unit, out UnitRow? row)
                    || row.Offline
                    || row.Owner.Node == refused.Node
                    || _unitPlaces.TryGetValue(unit, out var at)
                        && (
                            refused.Place is not { } was
                            || Math.Abs(at.Place.X - was.X) > 0.5
                            || Math.Abs(at.Place.Y - was.Y) > 0.5
                            || Math.Abs(at.Place.Z - was.Z) > 0.5
                        )
                )
                    _unitRefused.Remove(unit);
            return [.. _unitRefused.Select(x => (x.Key, x.Value.Node))];
        }
    }

    /// <summary>SE-3377: the first wait after a failed flip, doubled with each one until placement's longest, and how long
    /// the failures of a unit are remembered after the last wait.</summary>
    internal static readonly TimeSpan FailedFlipWait = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan FailedFlipMemory = TimeSpan.FromMinutes(10);

    /// <summary>SE-3377: the grant one of its two nodes asked about. A probe for a withdrawal is no failure.</summary>
    private readonly Dictionary<long, long> _unitAskedGrant = [];

    private readonly Dictionary<long, (string Node, int Count, DateTime At)> _unitFailed = [];

    /// <summary>The unit stood still, or its shadow went silent, and the target did not start it.</summary>
    private void NoteFailedFlip(UnitRow row)
    {
        if (
            !_unitAskedGrant.Remove(row.Unit, out long asked)
            || row.Grant is not { } grant
            || grant.Epoch != asked
        )
            return;
        int count =
            _unitFailed.TryGetValue(row.Unit, out var last) && last.Node == grant.Target.Node
                ? last.Count + 1
                : 1;
        _unitFailed[row.Unit] = (grant.Target.Node, count, DateTime.UtcNow);
        Console.WriteLine(
            $"Unit {row.Unit}: grant {grant.Epoch} failed, {grant.Target.Node} did not start it ({count} in a row)"
        );
    }

    internal static TimeSpan FailedFlipWaitOf(int count, TimeSpan longest)
    {
        TimeSpan wait = FailedFlipWait * Math.Pow(2, Math.Min(count - 1, 20));
        return wait < longest ? wait : longest;
    }

    /// <summary>
    /// SE-3377: the units whose last flips failed, with the node that did not start them, for as long as the next one
    /// waits. A base with a player aboard was granted again within seconds, 11 times, and stood still each time.
    /// </summary>
    internal HashSet<(long Unit, string Node)> FailedFlips(TimeSpan longest)
    {
        lock (_lock)
        {
            DateTime now = DateTime.UtcNow;
            HashSet<(long, string)> waiting = [];
            foreach ((long unit, var failed) in _unitFailed)
            {
                DateTime until = failed.At + FailedFlipWaitOf(failed.Count, longest);
                if (
                    now - until >= FailedFlipMemory
                    || !_state.Units.TryGetValue(unit, out UnitRow? row)
                    || row.Offline
                    || row.Owner.Node == failed.Node
                )
                    _unitFailed.Remove(unit);
                else if (now < until)
                    waiting.Add((unit, failed.Node));
            }
            return waiting;
        }
    }

    /// <summary>SE-2880: the owner of an offline unit: no node.</summary>
    internal static readonly UnitNode OfflineOwner = new("", 0);
}

/// <summary>SE-2939: a unit's row ended; its saves are answered 410.</summary>
internal sealed class UnitEndedException(long unit) : Exception($"unit {unit} has ended")
{
    public long Unit { get; } = unit;
}

/// <summary>SE-2939: one unit of a regroup: an existing one at <paramref name="Epoch"/>, or a new one (0), with its
/// grids' save (base64 of the gzip'd body, as <c>/registry/units/save</c> takes it).</summary>
internal sealed record UnitRegroupPart(
    long Unit,
    long Epoch,
    long Stamp,
    long WallTicks,
    int Grids,
    string Body,
    // Review finding 5: the units whose grids this part holds now (their labels before the pass); empty for new grids.
    long[]? From = null
);

/// <summary>A source of a <see cref="UnitLineage"/> entry: a unit and the stamp of its newest Registry save then
/// (0: it had none).</summary>
internal sealed record UnitLineageSource(long Unit, long Stamp);

/// <summary>
/// SE-2939, review finding 5: what one regroup did to one unit, for an import of host copies that has to follow merges
/// and splits. The save of <see cref="Unit"/> at <see cref="Stamp"/> holds the grids each <see cref="From"/> unit held
/// in its save at that source's stamp (a unit that keeps grids names itself). <see cref="Ended"/>: the regroup ended
/// the row (its grids went into another unit's entry, or were all closed).
/// </summary>
internal sealed class UnitLineage
{
    public long Seq { get; set; }
    public long Unit { get; set; }
    public long Stamp { get; set; }
    public long WallTicks { get; set; }
    public UnitLineageSource[] From { get; set; } = [];
    public bool Ended { get; set; }
}

/// <summary>SE-2939: a unit a regroup ends, at the epoch the node owns it at. <paramref name="Closed"/> (SE-2994):
/// the node saw the game close every grid it counted in the unit (ground down, deleted, stored, merged away), so
/// the end is real and the end guard takes it. Without it the node only found the unit's grids gone.</summary>
internal sealed record UnitRegroupEnd(long Unit, long Epoch, bool Closed = false);

/// <summary>SE-2939: the body of <c>POST /registry/units/regroup</c>; <paramref name="Why"/> is for the log.</summary>
internal sealed record UnitRegroup(
    UnitRegroupPart[]? Units,
    UnitRegroupEnd[]? Ends,
    string? Why = null
);

internal sealed record UnitRegroupRow(long Unit, long Epoch);

/// <summary>SE-2939: the answer: the new units with their epochs, the kept ones, the ended ones.</summary>
internal sealed record UnitRegroupResult(
    UnitRegroupRow[] Created,
    UnitRegroupRow[] Kept,
    long[] Ended
);

/// <summary>A node process: a restarted one comes back under a new epoch.</summary>
internal sealed record UnitNode(string Node, long Epoch);

/// <summary>SE-2851: a unit's auto-save: its grids' builders (a partition-save entity body, gzip) with the stamp of the
/// state, so a node the Registry names can resume from the newest of its own copy, its shadow and this.</summary>
/// <summary>SE-2994: the save of a unit that ended as closed by the game before its owner saved it, with who ended it
/// and when (GatewayRegistry.KeepEndedSave).</summary>
internal sealed class UnitSaveKept
{
    public UnitSave Save { get; set; } = new();
    public long EndedTicks { get; set; }
    public string Node { get; set; } = "";
    public long Epoch { get; set; }

    /// <summary>With the save's texts in memory (<see cref="UnitSave.Loaded"/>).</summary>
    internal UnitSaveKept Loaded() =>
        new()
        {
            Save = Save.Loaded(),
            EndedTicks = EndedTicks,
            Node = Node,
            Epoch = Epoch,
        };
}

internal sealed partial class UnitSave
{
    public long Unit { get; set; }
    public string Node { get; set; } = "";

    /// <summary>The unit's epoch when it was written.</summary>
    public long Epoch { get; set; }
    public long Stamp { get; set; }
    public long WallTicks { get; set; }
    public int Grids { get; set; }

    /// <summary>Base64 of the body.</summary>
    [System.Text.Json.Serialization.JsonConverter(typeof(LongTextConverter))]
    public string Body
    {
        get => _texts.Body ?? Loaded().Body;
        init => _texts = _texts with { Body = value, BodyLength = value.Length };
    }
    public string Sha256 { get; set; } = "";

    /// <summary>SE-2880: base64 of the offline profiles of a parked unit's final state; null on any other save.</summary>
    [System.Text.Json.Serialization.JsonConverter(typeof(LongTextConverter))]
    public string? Profiles
    {
        get =>
            _texts is { Stored: not null, ProfilesLength: not null }
                ? Loaded().Profiles
                : _texts.Profiles;
        init => _texts = _texts with { Profiles = value, ProfilesLength = value?.Length };
    }

    /// <summary>SE-2880: the unit's bounding sphere [x, y, z, r] when it was parked; null on any other save.</summary>
    public double[]? Sphere { get; set; }

    /// <summary>SE-2943: the parked unit's world box [minX, minY, minZ, maxX, maxY, maxZ], whether it was at rest and
    /// whether it holds a static grid; null and false on any other save.</summary>
    public double[]? Box { get; set; }
    public double[][]? GridBoxes { get; set; }
    public bool? AtRest { get; set; }
    public bool Static { get; set; }

    /// <summary>SE-2942: when the Registry kept it; a save kept after a clean stop began is the unit's final save.</summary>
    public DateTimeOffset Received { get; set; }

    /// <summary>SE-2942: the copies of this save in the nodes' host stores (UnitSaveCopies.cs), one per node.</summary>
    public List<UnitCopy> Copies { get; set; } = [];

    /// <summary>SE-2939: the newest regroup that made or changed this unit, carried on by every later save, so an
    /// import of host copies can follow merges and splits; null for a unit no regroup has touched.</summary>
    public UnitLineage? Lineage { get; set; }

    /// <summary>SE-2982: the entity ids of the characters in it, when its node named them.</summary>
    public long[]? Bodies { get; set; }

    /// <summary>SE-3439: the unit's sphere [x, y, z, r] and its load in us/s as its owner last reported them before this
    /// save; a start divides the loaded units by them. Null and 0 on a save of an older version.</summary>
    public double[]? Place { get; set; }
    public double LoadUs { get; set; }
}

/// <summary>A pending grant: the target and the unit epoch it will own the unit at.</summary>
internal sealed record UnitGrant(UnitNode Target, long Epoch);

/// <summary>A decision the Registry owes a node: <paramref name="Owner"/> owns the unit at <paramref name="Epoch"/>.</summary>
internal sealed record UnitTell(UnitNode To, string Owner, long Epoch);

/// <summary>The owner row of a unit (GhostFlip's <c>reg</c>, one per unit; durable in the Registry store).</summary>
internal sealed class UnitRow
{
    public long Unit { get; set; }
    public UnitNode Owner { get; set; } = new("", 0);

    /// <summary>The unit epoch the owner holds the unit at.</summary>
    public long Epoch { get; set; }

    /// <summary>The owner before the last flip: the first choice when the owner is lost (decision 2).</summary>
    public UnitNode Previous { get; set; } = new("", 0);

    public UnitGrant? Grant { get; set; }

    /// <summary>The next unit epoch; epochs are never reused.</summary>
    public long Next { get; set; }

    /// <summary>A recovery of the pending grant is in progress: its target is probed (the model's <c>rec</c>).</summary>
    public bool Probing { get; set; }

    /// <summary>Decisions owed to nodes, repeated in their heartbeat answers until they report them handled.</summary>
    public List<UnitTell> Tell { get; set; } = [];

    /// <summary>SE-2880: offline, simulated by no node (<see cref="Owner"/> is <see cref="GatewayRegistry.OfflineOwner"/>).</summary>
    public bool Offline { get; set; }

    /// <summary>SE-2880: the pending unload's number, 0 without one, and the numbers handed out so far.</summary>
    public long Unload { get; set; }
    public long Unloads { get; set; }

    /// <summary>SE-2880: where an offline unit is, [x, y, z, r], from its parked save; for placement's wake pass.</summary>
    public double[]? Sphere { get; set; }

    /// <summary>SE-2943: where an offline unit is, its world box [minX, minY, minZ, maxX, maxY, maxZ] from its parked save
    /// (or the converter); placement loads the offline units it rests on, and those resting on it, with it. Null on an
    /// older row: it pulls in nothing and nothing pulls it in.</summary>
    public double[]? Box { get; set; }

    /// <summary>SE-2943: each grid's world box, the same way. Two units rest on each other when a grid box of one is
    /// within unit.restJoinMeters of a grid box of the other; <see cref="Box"/> only filters first. A row without them
    /// pulls in nothing.</summary>
    public double[][]? GridBoxes { get; set; }

    /// <summary>SE-2943: whether every grid was at rest when parked; null when unknown (then the box alone counts).</summary>
    public bool? AtRest { get; set; }

    /// <summary>SE-2943: whether the unit holds a static grid: a static unit is the support of a pair.</summary>
    public bool Static { get; set; }

    /// <summary>SE-2911: the unit's respawn points, ClusterRespawnPoint[] JSON as its owner last reported them (or the
    /// converter seeded them); null when none were reported.</summary>
    public string? RespawnPoints { get; set; }

    /// <summary>SE-3063: the unit stays in the Gateway's region (UnitStayHome.cs), as its owner last reported.</summary>
    public bool StayHome { get; set; }

    public UnitRow Copy() =>
        new()
        {
            Unit = Unit,
            Owner = Owner,
            Epoch = Epoch,
            Previous = Previous,
            Grant = Grant,
            Next = Next,
            Probing = Probing,
            Tell = [.. Tell],
            Offline = Offline,
            Unload = Unload,
            Unloads = Unloads,
            Sphere = Sphere,
            Box = Box,
            GridBoxes = GridBoxes,
            AtRest = AtRest,
            Static = Static,
            RespawnPoints = RespawnPoints,
            StayHome = StayHome,
        };
}

/// <summary>
/// A node's report of one unit in its heartbeat. <paramref name="Role"/> is what it holds: <see cref="Sim"/>,
/// <see cref="Shadow"/> or <see cref="Stopped"/>, at unit epoch <paramref name="Epoch"/>. <paramref name="Handled"/> is the
/// newest decision epoch it has acted on or ignored as outdated; <paramref name="Query"/> asks who owns the unit (a
/// stopped source or a shadow without an end marker); <paramref name="Abandoned"/> gives a grant back;
/// <paramref name="Answer"/> answers the probe. <paramref name="NoCopy"/>: an owner that found no copy of the unit and will
/// not build it at this epoch.
/// </summary>
internal sealed record UnitReport(
    long Unit,
    string Role,
    long Epoch,
    long Handled = 0,
    bool Query = false,
    long Abandoned = 0,
    UnitAnswer? Answer = null,
    UnitOffer? Offer = null,
    UnitPlace? Place = null,
    bool NoCopy = false
)
{
    public const string Sim = "sim";
    public const string Shadow = "shadow";
    public const string Stopped = "stopped";

    /// <summary>SE-2880: an owner unloading the unit.</summary>
    public const string Parked = "parked";
}

/// <summary>The owner's placement report for a simulated unit. BlockedBy names a plugin's reason to prevent
/// idle unload, spread and region balancing. A nearby player can still pull the unit to their node.
/// StayHome (SE-3063): whether a plugin declares it to stay in the home region, null when no plugin says.</summary>
internal sealed record UnitPlace(
    double X,
    double Y,
    double Z,
    double Radius,
    bool Aboard,
    bool Fast = false,
    double Speed = 0,
    double LoadUs = 0,
    double[]? Box = null,
    bool AtRest = false,
    bool Static = false,
    double[][]? GridBoxes = null,
    string? BlockedBy = null,
    long[]? ViewGrids = null,
    bool? StayHome = null,
    bool BagsTold = false,
    UnitKeep? Keep = null
);

/// <summary>SE-2943: a parked unit's box [minX, minY, minZ, maxX, maxY, maxZ], rest flags and grid boxes, sent with its
/// save.</summary>
internal sealed record UnitRestFacts(
    double[] Box,
    bool AtRest,
    bool Static,
    double[][]? GridBoxes = null
);

/// <summary>SE-2880: a parked owner's offer: the unload it parked for and the stamp of its saved final state.</summary>
internal sealed record UnitOffer(long Unload, long Stamp);

/// <summary>The target's answer to a probe at grant epoch <paramref name="Grant"/>: started, or a promise never to start at
/// it; and whether it holds a shadow of that grant (finding 6).</summary>
internal sealed record UnitAnswer(long Grant, bool Started, bool Shadow);

/// <summary>
/// A message for a node in its heartbeat answer: <see cref="Decision"/> (<paramref name="Node"/> owns the unit at
/// <paramref name="Epoch"/>), <see cref="GrantType"/> (to the owner: hand the unit to <paramref name="Node"/> at
/// <paramref name="Epoch"/>) or <see cref="Probe"/> (to a grant's target: started at <paramref name="Epoch"/>?).
/// </summary>
internal sealed record UnitMessage(
    long Unit,
    string Type,
    long Epoch,
    string? Node = null,
    long Number = 0
)
{
    public const string Decision = "decision";
    public const string GrantType = "grant";
    public const string Probe = "probe";

    /// <summary>SE-2880: to the owner: park the unit for unload <see cref="Number"/>.</summary>
    public const string UnloadType = "unload";

    /// <summary>SE-2880: to a parked owner: the offer of unload <see cref="Number"/> is refused, simulate on.</summary>
    public const string Refuse = "refuse";

    /// <summary>SE-2849: to a node with a shadow: the grant at <see cref="Epoch"/> is over, or its unit is.</summary>
    public const string Over = "over";

    /// <summary>SE-2880: the owner a decision names for an offline unit.</summary>
    public const string NoOwner = "";
}

/// <summary>SE-3336: the grids whose units <paramref name="Source"/> has.</summary>
internal sealed record GridSource(string Source, long[] Grids);
