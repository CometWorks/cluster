using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace ClusterRegistry;

/// <summary>
/// SE-2940: a player's character is a unit of its own (SE-2837), not a partition member. The Registry keeps a row per
/// client: where the body is (the node holding it, and the unit it sits in or stands on, its carrier), whether the
/// player is dead, and whether the body is in a flip's final state. Nodes report the bodies they hold in their
/// heartbeat (<see cref="ReportCharacters"/>), and the client's route is the row's node, or the carrier's owner for a
/// body aboard a unit (<see cref="ResolveCharacterRoute"/>). The CharacterUnits model (Models/CharacterUnits) holds the
/// rules: a join waits while the body moves with its carrier (HoldMovingJoin) and until the body was reported after the
/// client's last session ended (HoldStaleJoin). Reports apply in the order they were made.
/// A client without a row has no route and joins on the default backend (SE-2946 removed the partition routes).
/// </summary>
internal sealed partial class GatewayRegistry
{
    /// <summary>How long a join waits for the body's report after the client's last session ended (HoldStaleJoin).</summary>
    internal static TimeSpan CharacterLeftHold = TimeSpan.FromSeconds(10);

    /// <summary>How long a join waits for the lost node of a body alone to be replaced before it gives up on the body.</summary>
    internal static TimeSpan CharacterLostNodeHold = TimeSpan.FromSeconds(120);

    /// <summary>SE-2982: how long a join waits for the owner of the body's unit to build it.</summary>
    private static readonly TimeSpan CharacterBuildWait = TimeSpan.FromSeconds(900);

    /// <summary>SE-2849: how long a join with no save of its body waits for that, and one whose body was beside a unit
    /// for the unit's owner to serve (SE-3439). Half of the Gateway's join hold (CLUSTER_JOIN_HOLD), which refuses the
    /// player: the time until the unit has its next owner comes on top.</summary>
    private static readonly TimeSpan CharacterJoinBuildWait = TimeSpan.FromSeconds(60);

    /// <summary>How long a living body's row holds against a dead report from another node.</summary>
    internal static TimeSpan CharacterDeadOverride = TimeSpan.FromSeconds(5);

    /// <summary>SE-3095: how long a node has to go on without reporting a body aboard a unit that left it before the body
    /// counts as gone with the unit. It samples its bodies once a second.</summary>
    internal static TimeSpan CharacterCarrierHold = TimeSpan.FromSeconds(5);

    /// <summary>How close two nodes' reports of one living body come when they are two copies of it, not a move.</summary>
    internal static TimeSpan CharacterDuplicateWindow = TimeSpan.FromSeconds(10);

    /// <summary>How long a close of a copy is retried before the guard lets go (and finds the copy again if it stayed).</summary>
    internal static TimeSpan CharacterDuplicateGiveUp = TimeSpan.FromSeconds(60);

    /// <summary>Applies the character reports of a node's heartbeat. Answers the number of rows that changed. A body save
    /// or the drop of one is on disk when this returns (SE-2942's group commit, <see cref="CommitUnitSave"/>): the
    /// heartbeat's answer acknowledges it, and the node sends the save again until it gets one. A Closed node's living
    /// bodies count while their rows name it: aboard a unit it simulates, or alone with a save (Models/UnitSaves
    /// StopBody). A stop closes the nodes right after the last player left.</summary>
    internal int ReportCharacters(
        string node,
        long epoch,
        IReadOnlyList<CharacterUnitReport>? reports,
        long? asOf = null
    )
    {
        long commit = 0;
        int answer;
        lock (_lock)
        {
            if (
                !_state.Nodes.TryGetValue(node, out NodeRegistration? registration)
                || registration.Epoch != epoch
                || registration.State is not (NodeState.Active or NodeState.Closed)
            )
                return 0;
            if (asOf is { } sampled)
                _bodiesAsOf[node] = (epoch, sampled);
            if (reports == null || reports.Count == 0)
                return 0;
            bool closed = registration.State == NodeState.Closed;
            int changed = 0;
            DateTime now = DateTime.UtcNow;
            foreach (CharacterUnitReport report in reports)
            {
                if (report.Client == 0)
                    continue;
                CharacterUnitRow? row = _state.CharacterUnits.GetValueOrDefault(report.Client);
                // The newer report wins: a heartbeat still on its way can't take the row back.
                if (row != null && report.At < row.At)
                    continue;
                if (
                    closed
                    && (
                        report.Dead
                        || report.Transit
                        || row != null && row.Node != node
                        || report.Carrier == 0 && report.Body == null
                    )
                )
                    continue;
                // An offline player's death names the body: it counts for the one of the row, not for the corpse of an
                // older life. The row may still name the node the body left, when it died before its first living report.
                if (
                    report.Dead
                    && report.Character != 0
                    && (row == null || row.Character != report.Character)
                )
                    continue;
                // A node reports a player dead when it serves the client but holds no body. While another node still
                // reports the living body, that is a session that hasn't followed its body yet, not a death. A body the
                // other node sent away and this one names is not such a session.
                if (
                    report.Dead
                    && row != null
                    && !row.Dead
                    && row.Node != node
                    && !(row.Transit && report.Character != 0)
                    && report.At - row.At < CharacterDeadOverride.TotalMilliseconds
                )
                    continue;
                // SE-2982: a player can be online on its unit's node before the unit is built there with the body in it. The
                // node has no body to report until then, which is no death.
                if (
                    report.Dead
                    && report.Character == 0
                    && row is { Dead: false, Transit: false }
                    && BeingBuilt(report.Client, row.Carrier, registration)
                )
                    continue;
                // A body aboard a unit is where the unit is simulated. A node that reports one aboard a unit it doesn't
                // own, and not as sent away at T, holds a stale copy: a flip it hasn't heard of yet.
                if (!report.Transit && !report.Dead && CarrierOwnedElsewhere(node, report))
                    continue;
                if (!closed && DuplicateIgnored(node, report, _clock().UtcDateTime))
                    continue;
                // The source reports the body as sent until the Gateway drops it there. Another node that reported the
                // body since it was sent has it.
                if (
                    report.Transit
                    && report.SentAt != 0
                    && row is { Transit: false }
                    && row.Node != node
                    && row.At > report.SentAt
                )
                    continue;
                if (report.Transit)
                    _transitHeard[report.Client] = _clock().ToUnixTimeMilliseconds();
                if (!closed && !report.Online && !report.Dead && !report.Transit)
                    NoteOfflineBody(node, report, now);
                // A body in a flip's final state has no place until the target reports it.
                if (!closed && report.Online && !report.Dead && !report.Transit)
                    _characterPlaces[report.Client] = (
                        new CharacterPlace(
                            report.Client,
                            node,
                            report.Carrier,
                            report.X,
                            report.Y,
                            report.Z,
                            report.Speed,
                            report.Fast
                        ),
                        now
                    );
                var updated = new CharacterUnitRow
                {
                    Identity = report.Identity,
                    Character = report.Dead ? 0 : report.Character,
                    Carrier = report.Dead ? 0 : report.Carrier,
                    Node = node,
                    NodeEpoch = epoch,
                    At = report.At,
                    Dead = report.Dead,
                    Transit = report.Transit,
                    LeftAt = row?.LeftAt ?? 0,
                };
                if (
                    _characterLoads.TryGetValue(report.Client, out CharacterLoad? loading)
                    && loading.Node == node
                    && loading.Character == report.Character
                )
                    _characterLoads.TryRemove(report.Client, out _);
                long near =
                    !closed
                    && report.Online
                    && !report.Dead
                    && !report.Transit
                    && report.Carrier == 0
                        ? report.FloorNode != null
                            ? NearestUnitOf(report.FloorNode, report.X, report.Y, report.Z)
                            : NearUnit(node, report.X, report.Y, report.Z)
                        : 0;
                if (near == 0)
                    _characterNear.TryRemove(report.Client, out _);
                else if (
                    _characterNear.GetValueOrDefault(report.Client) is var known
                    && (known.Unit != near || report.FloorNode != null && !known.At)
                )
                    _characterNear[report.Client] = (
                        near,
                        node,
                        report.At,
                        report.FloorNode != null
                            || AtUnit(node, report.X, report.Y, report.Z) == near
                    );
                bool durable = row == null || !row.SameBody(updated);
                _state.CharacterUnits[report.Client] = updated;
                // A body alone comes with its save now and then, one that boards a unit once; a death drops the save of the
                // body that died, and a unit save that holds the body replaces it.
                if (
                    report.Body != null
                    && report.Carrier != 0
                    && _state.UnitSaves.TryGetValue(report.Carrier, out UnitSave? unitSave)
                    && Holds(unitSave, report.Character, report.At)
                )
                {
                    if (_state.CharacterSaves.Remove(report.Client))
                    {
                        changed++;
                        commit = -1;
                    }
                }
                else if (
                    report.Body != null
                    && !report.Dead
                    && !report.Transit
                    && report.Character != 0
                )
                {
                    _state.CharacterSaves[report.Client] = new CharacterSave
                    {
                        Character = report.Character,
                        Body = report.Body,
                        At = report.At,
                        Near = report.Carrier == 0 ? UnitBeside(report.X, report.Y, report.Z) : 0,
                    };
                    changed++;
                    commit = -1;
                }
                else if (report.Dead && _state.CharacterSaves.Remove(report.Client))
                {
                    changed++;
                    commit = -1;
                }
                if (durable)
                {
                    changed++;
                    if (row == null || row.Node != node || row.Dead != updated.Dead)
                        Console.WriteLine(
                            $"Character unit of client {report.Client}: "
                                + (updated.Dead ? "dead, " : "")
                                + (
                                    updated.Transit
                                        ? "sent with unit " + updated.Carrier + " from "
                                        : "on "
                                )
                                + node
                                + (
                                    updated.Carrier != 0 && !updated.Transit
                                        ? " aboard unit " + updated.Carrier
                                        : ""
                                )
                                + (row != null && row.Node != node ? " (was " + row.Node + ")" : "")
                        );
                }
            }
            if (changed > 0)
                Persist();
            if (commit != 0)
                commit = _state.StateSequence;
            answer = changed;
        }
        if (commit != 0)
            CommitUnitSave(commit);
        return answer;
    }

    /// <summary>
    /// Forget-player of an offline client: its character row and the save of a body alone go, so the next join starts
    /// as a new player's. True when there was a row or a save. A body aboard a unit stays in that unit's save.
    /// </summary>
    internal bool ForgetCharacter(ulong client)
    {
        lock (_lock)
        {
            bool removed =
                _state.CharacterUnits.Remove(client) | _state.CharacterSaves.Remove(client);
            if (!removed)
                return false;
            _characterPlaces.TryRemove(client, out _);
            _characterNear.TryRemove(client, out _);
            _characterLoads.TryRemove(client, out _);
            Persist();
            Flush();
            return true;
        }
    }

    /// <summary>SE-2982: the unit's save has the body as it was at <paramref name="at"/> or later.</summary>
    private static bool Holds(UnitSave unit, long character, long at) =>
        unit.Bodies?.Contains(character) == true
        && new DateTimeOffset(unit.WallTicks, TimeSpan.Zero).ToUnixTimeMilliseconds() >= at;

    /// <summary>SE-2982, under _lock: a body aboard has a save of its own only until the unit has one with the body in it.
    /// From then on its items are the unit's: the older save would bring back what the player stowed aboard since.
    /// Models/CharacterUnits BoardedSave, DropOwn.</summary>
    private void DropSavesIn(UnitSave unit)
    {
        if (unit.Bodies is not { Length: > 0 })
            return;
        foreach ((ulong client, CharacterSave save) in _state.CharacterSaves.ToArray())
            if (
                Holds(unit, save.Character, save.At)
                && _state.CharacterUnits.TryGetValue(client, out CharacterUnitRow? row)
                && row.Carrier == unit.Unit
            )
                _state.CharacterSaves.Remove(client);
    }

    // The last living report of each client's body that is not in transit, per node (under _lock).
    private readonly Dictionary<
        ulong,
        Dictionary<string, CharacterUnitReport>
    > _characterReporters = [];
    private readonly ConcurrentDictionary<ulong, CharacterDuplicate> _characterDuplicates = new();

    /// <summary>
    /// The 0.3.108 flapping: two nodes each held a living copy of one body (a cockpit's close ejected its pilot while the
    /// unit's save kept it seated), and the row followed whichever reported last, once a second for as long as both
    /// lived. A report is a second copy when another node also reported the body since this node's previous report, all
    /// within <see cref="CharacterDuplicateWindow"/>, while no move of the body runs: a move's source reports the body in
    /// transit or stops reporting it. The row stays with the authoritative copy, the other node is told to close its
    /// copy without saving it (<see cref="CharacterDuplicatesDue"/>), and its reports of the body are ignored meanwhile.
    /// True when this report is the one to ignore. Under <c>_lock</c>.
    /// </summary>
    private bool DuplicateIgnored(string node, CharacterUnitReport report, DateTime now)
    {
        if (!_characterReporters.TryGetValue(report.Client, out var reporters))
            _characterReporters[report.Client] = reporters = [];
        if (report.Dead || report.Transit || report.Character == 0)
        {
            reporters.Remove(node);
            return false;
        }
        if (_characterDuplicates.TryGetValue(report.Client, out CharacterDuplicate? pending))
        {
            // A heartbeat sampled before the close still carries the copy: ignored for a while after the close too.
            if (
                pending.Closed is DateTime closed
                    ? now - closed < CharacterDuplicateWindow
                    : now - pending.Found < CharacterDuplicateGiveUp
            )
                return pending.Close == node;
            _characterDuplicates.TryRemove(report.Client, out _);
        }
        reporters.TryGetValue(node, out CharacterUnitReport? previous);
        reporters[node] = report;
        long window = (long)CharacterDuplicateWindow.TotalMilliseconds;
        if (
            previous == null
            || report.At - previous.At > window
            || _characterMoves.TryGetValue(report.Client, out (string? Target, long SinceMs) move)
                && (
                    move.Target == null || _clock().ToUnixTimeMilliseconds() - move.SinceMs < window
                )
        )
            return false;
        foreach ((string other, CharacterUnitReport theirs) in reporters)
        {
            if (
                other == node
                // A fast return flip can beat both transit heartbeats. Recheck the cached owner's report.
                || CarrierOwnedElsewhere(other, theirs)
                || theirs.At <= previous.At
                || report.At - theirs.At > window
                || !_state.Nodes.TryGetValue(other, out NodeRegistration? registration)
                || registration.State != NodeState.Active
            )
                continue;
            string keep = AuthoritativeCopy(node, report, other, theirs);
            string close = keep == node ? other : node;
            CharacterUnitReport closing = keep == node ? theirs : report;
            _characterDuplicates[report.Client] = new CharacterDuplicate(
                report.Client,
                keep,
                close,
                closing.Character,
                (keep == node ? report : theirs).Character,
                now
            );
            reporters.Remove(close);
            Console.WriteLine(
                $"WARNING: two living copies of client {report.Client}'s body: entity {report.Character} on {node} "
                    + $"({CopyPlace(report)}) and entity {theirs.Character} on {other} ({CopyPlace(theirs)}); the row "
                    + $"stays on {keep}, {close} closes its copy"
            );
            return close == node;
        }
        return false;
    }

    // When the last transit report of each client's body came (under _lock).
    private readonly Dictionary<ulong, long> _transitHeard = [];

    /// <summary>
    /// Where a body belongs that <paramref name="source"/> still marks as sent with a unit's flip long after it: the
    /// Gateway's follow failed, or never started (Models/CharacterUnits SentSettles). Null while the flip is open or the
    /// source has the unit. Elsewhere: that node reported the body since it was sent. Else the unit's owner, which the
    /// body has not reached; no node when the unit is offline or gone.
    /// </summary>
    internal SentBodyPlace? PlaceOfSent(
        ulong client,
        string source,
        long unit,
        long grant,
        long sentAt
    )
    {
        lock (_lock)
        {
            if (
                _state.CharacterUnits.TryGetValue(client, out CharacterUnitRow? row)
                && row.Node != source
                && row.At > sentAt
            )
                return new SentBodyPlace(row.Node, 0, Elsewhere: true);
            if (!_state.Units.TryGetValue(unit, out UnitRow? carrier))
                return new SentBodyPlace(null, 0, Elsewhere: false);
            if (carrier.Grant != null || carrier.Epoch < grant)
                return null;
            if (carrier.Offline)
                return new SentBodyPlace(null, 0, Elsewhere: false);
            return carrier.Owner.Node == source
                ? null
                : new SentBodyPlace(carrier.Owner.Node, carrier.Epoch, Elsewhere: false);
        }
    }

    private bool CarrierOwnedElsewhere(string node, CharacterUnitReport report) =>
        report.Carrier != 0
        && _state.Units.TryGetValue(report.Carrier, out UnitRow? carrier)
        && !carrier.Offline
        && carrier.Owner.Node != node;

    /// <summary>Which of two living copies of a body is the body: the one the client's session is on (the node refuses
    /// to close it), else one aboard a unit its node simulates, else one aboard a unit (the unit's save holds it), else
    /// the one reported first.</summary>
    private string AuthoritativeCopy(
        string node,
        CharacterUnitReport mine,
        string other,
        CharacterUnitReport theirs
    )
    {
        if (mine.Online != theirs.Online)
            return mine.Online ? node : other;
        bool Owns(string at, CharacterUnitReport report) =>
            report.Carrier != 0
            && _state.Units.TryGetValue(report.Carrier, out UnitRow? unit)
            && !unit.Offline
            && unit.Owner.Node == at;
        if (Owns(node, mine) != Owns(other, theirs))
            return Owns(node, mine) ? node : other;
        if ((mine.Carrier != 0) != (theirs.Carrier != 0))
            return mine.Carrier != 0 ? node : other;
        return other;
    }

    private static string CopyPlace(CharacterUnitReport report) =>
        (report.Carrier != 0 ? "aboard unit " + report.Carrier : "alone")
        + (report.Online ? ", online" : ", offline");

    /// <summary>The closes of second copies the Gateway is to post now: new ones, and the others every 10 s until the
    /// node answers. The Gateway's loop is the only caller.</summary>
    internal CharacterDuplicate[] CharacterDuplicatesDue()
    {
        DateTime now = _clock().UtcDateTime;
        CharacterDuplicate[] due = _characterDuplicates
            .Values.Where(duplicate =>
                duplicate.Closed == null && now - duplicate.Posted >= TimeSpan.FromSeconds(10)
            )
            .ToArray();
        foreach (CharacterDuplicate duplicate in due)
            duplicate.Posted = now;
        return due;
    }

    /// <summary>The node closed its copy (or it was gone already): the guard lets go.</summary>
    internal void CharacterDuplicateClosed(ulong client)
    {
        lock (_lock)
        {
            if (
                !_characterDuplicates.TryGetValue(client, out CharacterDuplicate? duplicate)
                || duplicate.Closed != null
            )
                return;
            duplicate.Closed = _clock().UtcDateTime;
            if (_characterReporters.TryGetValue(client, out var reporters))
                reporters.Remove(duplicate.Close);
            Console.WriteLine(
                $"Character of client {client}: {duplicate.Close} closed its copy (entity {duplicate.Character})"
            );
        }
    }

    /// <summary>The second copies not closed yet.</summary>
    internal CharacterDuplicate[] CharacterDuplicates() =>
        _characterDuplicates.Values.Where(duplicate => duplicate.Closed == null).ToArray();

    /// <summary>The source dropped the body but the target refused adoption. If the pilot vanished there,
    /// no heartbeat will clear the last transit report. Route the join to this grant's owner.</summary>
    internal void SettleCarrierFollow(
        ulong client,
        long unit,
        long grant,
        string source,
        string target
    )
    {
        lock (_lock)
        {
            if (
                !_state.CharacterUnits.TryGetValue(client, out CharacterUnitRow? row)
                || row.Node != (row.Transit ? source : target)
                || row.Carrier != unit
                || !_state.Units.TryGetValue(unit, out UnitRow? carrier)
                || carrier.Offline
                || carrier.Grant != null
                || carrier.Epoch != grant
                || carrier.Owner.Node != target
            )
                return;
            row.Node = target;
            row.NodeEpoch = carrier.Owner.Epoch;
            row.Transit = false;
            // Fence a transit heartbeat sampled before the drop, even if the target already reported.
            row.At = Math.Max(row.At, _clock().ToUnixTimeMilliseconds()) + 1;
            Persist();
        }
    }

    /// <summary>The Gateway ended the client's session (HoldStaleJoin): its next join waits for a newer body report.</summary>
    internal void CharacterSessionEnded(ulong client)
    {
        lock (_lock)
        {
            if (!_state.CharacterUnits.TryGetValue(client, out CharacterUnitRow? row))
                return;
            row.LeftAt = _clock().ToUnixTimeMilliseconds();
            _characterPlaces.TryRemove(client, out _);
        }
    }

    /// <summary>
    /// SE-2943 (CharacterUnits HoldSendJoin): the Gateway moves the client's body alone (a send or a hop). The row names
    /// the source until the source's heartbeat reports the body in transit, and after the move until the target reports
    /// it, so a join in between went to a node without the body: the respawn screen there, the body on the target. A
    /// join waits while the move runs and, once the body arrived, for a report from the target newer than the move.
    /// </summary>
    internal void CharacterMoveStarted(ulong client) =>
        _characterMoves[client] = (null, _clock().ToUnixTimeMilliseconds());

    /// <summary>The move of <see cref="CharacterMoveStarted"/> ended: the body is on <paramref name="target"/>, or (null)
    /// it stayed on the source, whose row stands.</summary>
    internal void CharacterMoveEnded(ulong client, string? target)
    {
        if (target == null)
            _characterMoves.TryRemove(client, out _);
        else
            _characterMoves[client] = (target, _clock().ToUnixTimeMilliseconds());
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<
        ulong,
        (string? Target, long SinceMs)
    > _characterMoves = new();

    /// <summary>The body arrived on the move's target, and <paramref name="row"/> is still from before the target's
    /// report of it. At most <see cref="CharacterLeftHold"/>.</summary>
    private static bool AwaitsMoveReport(
        CharacterUnitRow row,
        (string? Target, long SinceMs) move,
        long nowMs
    ) =>
        move.Target != null
        && (row.Node != move.Target || row.At < move.SinceMs)
        && nowMs - move.SinceMs < CharacterLeftHold.TotalMilliseconds;

    internal CharacterUnitRow? CharacterUnitOf(ulong client)
    {
        lock (_lock)
            return _state.CharacterUnits.TryGetValue(client, out CharacterUnitRow? row)
                ? row.Copy()
                : null;
    }

    /// <summary>The saves of bodies alone, without their builders: body, time, size.</summary>
    internal object[] CharacterSaveSizes()
    {
        lock (_lock)
            return _state
                .CharacterSaves.Select(x =>
                    (object)
                        new
                        {
                            Client = x.Key,
                            x.Value.Character,
                            x.Value.At,
                            Bytes = x.Value.Body.Length,
                        }
                )
                .ToArray();
    }

    internal CharacterSave? CharacterSaveOf(ulong client)
    {
        lock (_lock)
            return _state.CharacterSaves.GetValueOrDefault(client);
    }

    internal IReadOnlyDictionary<ulong, CharacterUnitRow> CharacterUnits()
    {
        lock (_lock)
            return _state.CharacterUnits.ToDictionary(x => x.Key, x => x.Value.Copy());
    }

    /// <summary>
    /// The players for unit placement: every online, living character reported in the last 10 s. A rider goes with its
    /// unit: once the unit has flipped to another node, the rider counts there, at the unit's place, until the new
    /// owner reports the body. SE-2943: counted on the old node, the rider pulled the unit straight back, and
    /// placement undid every region move of a ship with its pilot aboard within 3 s. SE-3026: counted nowhere, the
    /// ship had no player in those seconds, and any player of another node within <c>unit.wakeMeters</c> won it.
    /// </summary>
    /// <param name="asOf">SE-3007: the time to count the 10 s back from, by node; now without it.</param>
    internal CharacterPlace[] CharacterPlaces(Func<string, DateTime>? asOf = null)
    {
        DateTime now = DateTime.UtcNow;
        lock (_lock)
            return _characterPlaces
                .Values.Where(x =>
                    (asOf?.Invoke(x.Place.Node) ?? now) - x.At < TimeSpan.FromSeconds(10)
                )
                .Select(x => WithItsUnit(x.Place))
                .OfType<CharacterPlace>()
                .ToArray();
    }

    /// <summary>SE-3026: a unit that was moved with its player aboard stays moved (<c>unit.keepMoved</c>, on unless
    /// false): the rider counts on the new owner until that node reports it, and the region tier leaves a pinned or
    /// summoned unit alone. Under _lock.</summary>
    private bool KeepMovedOn =>
        !_state.HandoverConfig.TryGetValue("unit.keepMoved", out string? value)
        || !bool.TryParse(value, out bool on)
        || on;

    /// <summary>SE-3026, under _lock: <paramref name="place"/>, on the owner of the unit it is aboard; null with
    /// <c>unit.keepMoved</c> false. See <see cref="CharacterPlaces"/>.</summary>
    private CharacterPlace? WithItsUnit(CharacterPlace place)
    {
        if (
            place.Carrier == 0
            || !_state.Units.TryGetValue(place.Carrier, out UnitRow? carrier)
            || carrier.Offline
            || carrier.Owner.Node == place.Node
        )
            return place;
        if (!KeepMovedOn)
            return null;
        CharacterPlace moved = place with { Node = carrier.Owner.Node };
        return UnitPlaceOf(place.Carrier) is { } at
            ? moved with
            {
                X = at.X,
                Y = at.Y,
                Z = at.Z,
            }
            : moved;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<
        ulong,
        (CharacterPlace Place, DateTime At)
    > _characterPlaces = new();

    /// <summary>
    /// The route of a client by its character unit row. False when the client has none.
    /// A null route sends the client to the default backend (a dead player, or a body that is gone); a busy exception
    /// holds the join. A client that is <paramref name="connected"/> doesn't wait for its unit to be built.
    /// </summary>
    internal bool ResolveCharacterRoute(
        ulong client,
        out ClientRoute? route,
        bool connected = false
    )
    {
        route = null;
        if (!_state.CharacterUnits.TryGetValue(client, out CharacterUnitRow? row))
            return false;
        long nowMs = _clock().ToUnixTimeMilliseconds();
        if (row.LeftAt > row.At && nowMs - row.LeftAt < CharacterLeftHold.TotalMilliseconds)
            throw new RegistryBusyException(
                $"Client {client} character: waiting for its body's report since its last session ended"
            );
        if (_characterMoves.TryGetValue(client, out (string? Target, long SinceMs) move))
        {
            if (move.Target == null)
                throw new RegistryBusyException(
                    $"Client {client} character: its body is being moved alone"
                );
            if (AwaitsMoveReport(row, move, nowMs))
                throw new RegistryBusyException(
                    $"Client {client} character: waiting for {move.Target}'s report of the body it was sent"
                );
            _characterMoves.TryRemove(client, out _);
        }
        if (row.Dead)
        {
            // A dead player has no body to fork: its last node if it serves, else anywhere. SE-2967: a hot spare only
            // when no other node serves. No unit comes to a spare for a respawn (placement runs over the serving
            // nodes), and each rotation restarts the retired slot as the spare under the name the row holds.
            route = RoutableNode(client, row.Node);
            if (route != null && IsSpare(row.Node))
            {
                if (_state.Nodes.Keys.Any(node => !IsSpare(node) && RoutableNode(0, node) != null))
                    route = null;
                // SE-3008: at a start the spare may be the first node to serve.
                else if (StartWaitHolds())
                    throw new RegistryBusyException(
                        $"Client {client} character: waiting for a regular node to serve after the start"
                    );
            }
            return true;
        }
        if (row.Transit)
            throw new RegistryBusyException(
                $"Client {client} character is moving with unit {row.Carrier} from {row.Node}"
            );
        string node = row.Node;
        // SE-2943: the body is on the node at the epoch that reported it. A node recycled under the same name (a rotation
        // restarts its slot as the hot spare) is a new process without the body: the old epoch is a lost node.
        long epoch = row.NodeEpoch;
        if (row.Carrier != 0 && _state.Units.TryGetValue(row.Carrier, out UnitRow? carrier))
        {
            if (carrier.Offline)
            {
                string load = CharacterLoadNode(row.Node, client);
                load = HomeFor?.Invoke(carrier, load) ?? load;
                LoadUnit(row.Carrier, load);
                throw new RegistryBusyException(
                    $"Client {client} character is aboard offline unit {row.Carrier}: loading it on {load}"
                );
            }
            // A body aboard a unit went wherever the unit went, also while its player was away.
            (node, epoch) = (carrier.Owner.Node, carrier.Owner.Epoch);
        }
        route = RoutableNode(client, node, epoch);
        if (route != null)
        {
            // SE-2982: the unit went on from a save or a ghost, which may be from before the body boarded.
            if (
                row.Carrier != 0
                && (row.Node, row.NodeEpoch) != (node, epoch)
                && EpochGone(row.Node, row.NodeEpoch)
                && _state.CharacterSaves.TryGetValue(client, out CharacterSave? boarded)
                && boarded.Character == row.Character
                && _state.Units.GetValueOrDefault(row.Carrier) is { } unit
                && NotAboard(row, node) is var busy
                && (busy == null || StillAwaited(client, unit))
            )
                LoadSavedBody(client, row, boarded, busy, node);
            // SE-2849: the unit has its owner long before that node has built it, up to minutes with hundreds of units of
            // a lost node. The player got the respawn screen there, before the body came with the ship.
            if (
                !connected
                && row.Carrier != 0
                && BeingBuilt(client, row.Carrier, _state.Nodes[node])
                && nowMs - _characterAwaits[client].SinceMs
                    < HoldMs("character.joinBuildSeconds", CharacterJoinBuildWait)
            )
                throw new RegistryBusyException(
                    $"Client {client} character is aboard unit {row.Carrier}: waiting for {node} to build it"
                );
            return true;
        }
        // SE-2943: a body aboard a unit whose owner is lost waits for the unit's next owner: the Registry gives a lost
        // owner's units to a live node, or takes them offline, which loads them for the join. Falling back after
        // character.lostNodeSeconds put the client on a node that held only the ghost of its ship, before the ship was
        // reassigned (units-only region rig r8, node kill).
        if (row.Carrier != 0 && _state.Units.ContainsKey(row.Carrier))
            throw new RegistryBusyException(
                $"Client {client} character is aboard unit {row.Carrier} on {node}, which is not serving: waiting for the unit's next owner"
            );
        double lostHoldMs = LostNodeHoldMs();
        if (nowMs - row.At < lostHoldMs)
            throw new RegistryBusyException(
                $"Client {client} character is on {node}, which is not serving"
            );
        if (
            row.Carrier == 0
            && _state.CharacterSaves.TryGetValue(client, out CharacterSave? save)
            && save.Character == row.Character
        )
        {
            // SE-3439: a start may give the ship the body stood beside to another node than before.
            UnitRow? near = _state.Units.GetValueOrDefault(save.Near) is { Offline: false } unit
                ? unit
                : null;
            LoadSavedBody(
                client,
                row,
                save,
                BodyUnheard(client, UnresumedUnit(row), nowMs)
                    ?? (near == null ? null : UnitBesideNotReady(client, near, nowMs)),
                CharacterLoadNode(
                    near != null && LiveUnitNode(near.Owner.Node) == near.Owner
                        ? near.Owner.Node
                        : row.Node,
                    client
                )
            );
        }
        Console.WriteLine(
            $"Client {client} character on {node} was not reported for {lostHoldMs / 1000:F0} s and its node is gone; the join falls back to the default backend"
        );
        return true;
    }

    /// <summary>
    /// A join whose body alone was on a node that is gone: the body is loaded from its save on a serving node, which
    /// then reports it, and the join goes there. The model's JoinFromSave with WaitResumed: the body may have been
    /// aboard a unit of the lost node after all (stepped on it after its last report), so this waits until no unit
    /// is in a flip, none is left on the lost node, and every serving node has sent a heartbeat (the list of all the
    /// bodies it holds) since the units last changed owner (<paramref name="busy"/> says what is missing). Throws busy
    /// until the node reports the body.
    /// </summary>
    private void LoadSavedBody(
        ulong client,
        CharacterUnitRow row,
        CharacterSave save,
        string? busy,
        string load
    )
    {
        if (
            _characterLoads.TryGetValue(client, out CharacterLoad? pending)
            && !EpochGone(pending.Node, pending.Epoch)
        )
            throw new RegistryBusyException(
                $"Client {client} character: loading its saved body on {pending.Node}"
            );
        if (busy != null)
            throw new RegistryBusyException(
                $"Client {client} character on lost node {row.Node}: {busy}"
            );
        _characterLoads[client] = new CharacterLoad(
            client,
            load,
            _state.Nodes[load].Epoch,
            save.Character,
            save.Body,
            save.At
        );
        _characterLoadMarks.Remove(client);
        Console.WriteLine(
            $"Client {client} character {save.Character} was {(row.Carrier == 0 ? "alone" : $"aboard unit {row.Carrier}, which went on without it,")} on lost node {row.Node}: loading its save of {DateTimeOffset.FromUnixTimeMilliseconds(save.At):u} on {load}"
        );
        throw new RegistryBusyException(
            $"Client {client} character: loading its saved body on {load}"
        );
    }

    /// <summary>SE-3439: why a body alone can't be loaded beside its unit yet, or null. The nodes of a start begin to serve
    /// at different times: loaded on the first that serves, the body was away from its ship. It waits while the start
    /// has no owner for the unit, then for the owner to serve, for <c>character.joinBuildSeconds</c> from the join's
    /// first ask.</summary>
    private string? UnitBesideNotReady(ulong client, UnitRow unit, long nowMs)
    {
        string what = $"the body was beside unit {unit.Unit}: waiting for ";
        if (LiveUnitNode(unit.Owner.Node) != unit.Owner)
            return StartWaitHolds() ? what + "its next owner" : null;
        return
            RoutableNode(0, unit.Owner.Node) == null
            && nowMs - AwaitedSince(client, unit)
                < HoldMs("character.joinBuildSeconds", CharacterJoinBuildWait)
            ? what + $"{unit.Owner.Node} to serve"
            : null;
    }

    /// <summary>A unit the row's lost node still owns, or null: the body may have been aboard it.</summary>
    private string? UnresumedUnit(CharacterUnitRow row) =>
        _state.Units.Values.FirstOrDefault(x =>
            !x.Offline
            && x.Owner.Node == row.Node
            && (row.NodeEpoch == 0 || x.Owner.Epoch == row.NodeEpoch)
        )
            is UnitRow left
            ? $"unit {left.Unit} of {row.Node} has not resumed elsewhere"
            : null;

    /// <summary>Under _lock: this node owns the unit and has not sampled its bodies since it built it.</summary>
    private bool BeingBuilt(ulong client, long unit, NodeRegistration node) =>
        _state.Units.TryGetValue(unit, out UnitRow? row)
        && !row.Offline
        && row.Owner == new UnitNode(node.Node, node.Epoch)
        && (
            !_unitSimSince.TryGetValue(unit, out (long Epoch, long SinceMs) sim)
            || sim.Epoch != row.Epoch
            || BodiesAsOf(node) <= sim.SinceMs
        )
        && StillAwaited(client, row);

    /// <summary>Under _lock: false once the client has waited too long for the unit's owner at this epoch: for one that may
    /// still be building the unit <c>character.buildWaitSeconds</c> (a node builds hundreds of units after a start, and
    /// the body can come with this one), for the rest <c>character.lostNodeSeconds</c>: an owner that is gone or found no
    /// copy of the unit, and the samples of the bodies once the unit is built.</summary>
    private bool StillAwaited(ulong client, UnitRow unit)
    {
        long since = AwaitedSince(client, unit);
        if (
            _unitSimSince.TryGetValue(unit.Unit, out (long Epoch, long SinceMs) built)
            && built.Epoch == unit.Epoch
        )
            return NowMs - Math.Max(since, built.SinceMs) < LostNodeHoldMs();
        bool building =
            !EpochGone(unit.Owner.Node, unit.Owner.Epoch)
            && _unitNoCopy.GetValueOrDefault(unit.Unit, -1) != unit.Epoch;
        return NowMs - since
            < (
                building
                    ? HoldMs("character.buildWaitSeconds", CharacterBuildWait)
                    : LostNodeHoldMs()
            );
    }

    /// <summary>Under _lock: when the client first waited for the unit at this epoch of its owner.</summary>
    private long AwaitedSince(ulong client, UnitRow unit)
    {
        (long, long) awaited = (unit.Unit, unit.Epoch);
        if (!_characterAwaits.TryGetValue(client, out var wait) || wait.Unit != awaited)
            _characterAwaits[client] = wait = (awaited, NowMs);
        return wait.SinceMs;
    }

    // The epoch at which each unit's owner said it has no copy of it (under _lock).
    private readonly Dictionary<long, long> _unitNoCopy = [];

    private readonly Dictionary<ulong, ((long, long) Unit, long SinceMs)> _characterAwaits = [];

    // When each unit's owner first reported a place of it at its epoch, which it has once the grids are built (under
    // _lock). The role alone comes with the grant, before the unit is built.
    private readonly Dictionary<long, (long Epoch, long SinceMs)> _unitSimSince = [];

    /// <summary>SE-2982: null once the row's body is known to be missing from its unit: the unit's owner has built it, and
    /// every serving node has sent a sample of its bodies since. One that has the body takes the row with that report.
    /// Else what is missing. Other units' flips don't restart the wait.</summary>
    private string? NotAboard(CharacterUnitRow row, string owner)
    {
        if (UnresumedUnit(row) is { } left)
            return left;
        if (
            !_unitSimSince.TryGetValue(row.Carrier, out (long Epoch, long SinceMs) sim)
            || sim.Epoch != _state.Units[row.Carrier].Epoch
        )
            return $"{owner} has not built unit {row.Carrier}";
        return UnheardSince(sim.SinceMs);
    }

    internal long NowMs => _clock().ToUnixTimeMilliseconds();

    /// <summary>A node samples its bodies once a second and sends the last sample.</summary>
    private const long BodySampleMs = 2000;

    /// <summary>Under _lock: the Registry's time the node's last sample of its bodies was taken after. Its heartbeats go
    /// on with an old sample while its game thread is busy. A node that doesn't say gets the usual age.</summary>
    private long BodiesAsOf(NodeRegistration node) =>
        _bodiesAsOf.TryGetValue(node.Node, out (long Epoch, long AsOf) last)
        && last.Epoch == node.Epoch
            ? last.AsOf
            : node.Heard.ToUnixTimeMilliseconds() - BodySampleMs;

    private readonly Dictionary<string, (long Epoch, long AsOf)> _bodiesAsOf = [];

    /// <summary>Whether a node may still hold a body its row's node does not: null once no unit is in a flip and every
    /// serving node sent a heartbeat since the units last changed owner (or since <paramref name="busy"/> last held),
    /// else what is missing. Under <c>_lock</c>.</summary>
    private string? BodyUnheard(ulong client, string? busy, long nowMs, long sinceMs = 0)
    {
        if (_state.Units.Values.FirstOrDefault(x => x.Grant != null) is UnitRow moving)
            busy = $"unit {moving.Unit} is in a flip";
        long owners = 17;
        foreach (UnitRow unit in _state.Units.Values.OrderBy(x => x.Unit))
            owners = HashCode.Combine(owners, unit.Unit, unit.Owner.Node, unit.Epoch);
        (long Owners, long Since) mark = _characterLoadMarks.GetValueOrDefault(client);
        if (busy != null || mark.Since <= sinceMs || mark.Owners != owners)
        {
            _characterLoadMarks[client] = (owners, nowMs);
            return busy ?? "waiting for the heartbeats of every node";
        }
        // Nothing else ends this wait when a node's game thread hangs.
        return nowMs - mark.Since < LostNodeHoldMs() ? UnheardSince(mark.Since) : null;
    }

    private string? UnheardSince(long sinceMs) =>
        _state.Nodes.Values.FirstOrDefault(x =>
            RoutableNode(0, x.Node) != null && BodiesAsOf(x) <= sinceMs
        )
            is NodeRegistration silent
            ? $"waiting for a sample of the bodies on {silent.Node}"
            : null;

    /// <summary>
    /// The save of the client's body alone when the row's node does not hold the body, which it answered at
    /// <paramref name="answeredMs"/>, and no other node does (<see cref="BodyUnheard"/>). Null while one may, or when the
    /// row or the save says otherwise. Models/CharacterUnits OfflineSend.
    /// </summary>
    internal CharacterSave? LostBodySave(ulong client, string node, long answeredMs)
    {
        lock (_lock)
        {
            if (
                !_state.CharacterUnits.TryGetValue(client, out CharacterUnitRow? row)
                || row.Node != node
                || row.Dead
                || row.Transit
                || row.Carrier != 0
                || !_state.CharacterSaves.TryGetValue(client, out CharacterSave? save)
                || save.Character != row.Character
                || BodyUnheard(client, null, NowMs, answeredMs) != null
            )
                return null;
            return save;
        }
    }

    private readonly Dictionary<ulong, (long Owners, long Since)> _characterLoadMarks = [];
    private readonly ConcurrentDictionary<
        ulong,
        (long Unit, string Node, long Since, bool At)
    > _characterNear = new();

    /// <summary>SE-3439: the nearest loaded unit within <c>unit.nearMeters</c> of the point on any node, or 0.</summary>
    private long UnitBeside(double x, double y, double z)
    {
        double near = HandoverNumber("unit.nearMeters", 500);
        return _unitPlaces
            .Where(p => _state.Units.GetValueOrDefault(p.Key) is { Offline: false })
            .Select(p =>
                (
                    Unit: p.Key,
                    Gap: Math.Sqrt(
                        Math.Pow(p.Value.Place.X - x, 2)
                            + Math.Pow(p.Value.Place.Y - y, 2)
                            + Math.Pow(p.Value.Place.Z - z, 2)
                    ) - p.Value.Place.Radius
                )
            )
            .Where(p => p.Gap <= near)
            .OrderBy(p => p.Gap)
            .FirstOrDefault()
            .Unit;
    }

    /// <summary>
    /// The online bodies alone to move to another node: near a unit (<c>NearUnit</c>) that node simulates
    /// for <c>character.hopSeconds</c>, with no flip of it under way. Placement brings a unit to its nearest player's
    /// node, so the body moves only when the unit stays where it is (pinned, or other players nearer). SE-2974: not
    /// from a row older than the body's last move, which still names the node it left. The model's <c>Hop</c>.
    /// </summary>
    /// <summary>The nearest unit another node simulates within <c>character.hopMeters</c> of the point (by the units'
    /// places, as their owners measure them), or 0. A unit <paramref name="node"/> simulates within that distance keeps
    /// the body there (no hopping back and forth between two near units).</summary>
    private long NearUnit(string node, double x, double y, double z)
    {
        if (AtUnit(node, x, y, z) is var reached and not 0)
            return reached;
        double hop = HandoverNumber("character.hopMeters", 50);
        if (hop <= 0)
            return 0;
        long nearest = 0;
        double best = double.MaxValue;
        DateTime now = DateTime.UtcNow;
        foreach ((long unit, (UnitPlace place, DateTime at)) in _unitPlaces)
        {
            if (
                now - at > TimeSpan.FromSeconds(10)
                || !_state.Units.TryGetValue(unit, out UnitRow? owner)
                || owner.Offline
            )
                continue;
            double gap =
                Math.Sqrt(
                    (place.X - x) * (place.X - x)
                        + (place.Y - y) * (place.Y - y)
                        + (place.Z - z) * (place.Z - z)
                ) - place.Radius;
            if (gap > hop)
                continue;
            if (owner.Owner.Node == node)
                return 0;
            if (gap < best)
                (best, nearest) = (gap, unit);
        }
        return nearest;
    }

    /// <summary>SE-3020: a body counts as at another node's unit only when it is this much nearer to it than to every
    /// unit of its own node. From a place between two structures the body hops one way only, so it never goes back
    /// and forth.</summary>
    internal const double HopAtLeadMeters = 1;

    /// <summary>
    /// SE-3020: the unit another node simulates that the body at the point is at, or 0: the nearest one whose grid boxes
    /// are within <c>character.hopAtMeters</c> (10 m, 0: none), when every unit <paramref name="node"/> simulates is
    /// more than <see cref="HopAtLeadMeters"/> further from the point. Such a body hops whatever else its node
    /// simulates within <c>character.hopMeters</c>, and after <c>character.hopAtSeconds</c> (0) instead of
    /// <c>character.hopSeconds</c>. When both are within reach and neither is 1 m nearer, the body hops only if the
    /// other node's unit is the keeper of the two (<see cref="UnitRestPlacement.Keeps"/>). Nothing stands on a ghost's floor, so a player who walks from a structure of its
    /// node onto one of another node has no floor there of its own (see GhostFloors on the node). A unit without grid boxes counts by its sphere.
    /// </summary>
    private long AtUnit(string node, double x, double y, double z)
    {
        double reach = HandoverNumber("character.hopAtMeters", 10);
        if (reach <= 0)
            return 0;
        double[] point = [x, y, z, x, y, z];
        (long Unit, UnitPlace? Place) nearest = default,
            mine = default;
        double best = double.MaxValue,
            own = double.MaxValue;
        DateTime now = DateTime.UtcNow;
        foreach ((long unit, (UnitPlace place, DateTime at)) in _unitPlaces)
        {
            if (
                now - at > TimeSpan.FromSeconds(10)
                || !_state.Units.TryGetValue(unit, out UnitRow? owner)
                || owner.Offline
            )
                continue;
            double gap = place.GridBoxes is { Length: > 0 } boxes
                ? boxes.Min(box => UnitRestPlacement.BoxGap(point, box))
                : Math.Max(
                    0,
                    Math.Sqrt(
                        (place.X - x) * (place.X - x)
                            + (place.Y - y) * (place.Y - y)
                            + (place.Z - z) * (place.Z - z)
                    ) - place.Radius
                );
            if (owner.Owner.Node == node)
            {
                if (gap < own)
                    (own, mine) = (gap, (unit, place));
            }
            else if (gap <= reach && gap < best)
                (best, nearest) = (gap, (unit, place));
        }
        if (nearest.Place == null || own + HopAtLeadMeters < best)
            return 0;
        if (best + HopAtLeadMeters < own)
            return nearest.Unit;
        // A tie: both are within reach and neither is 1 m nearer. The body belongs to the node of the pair's keeper
        // by the resting pairs' order (static, then volume, then the lower id). After a hop the keeper is a unit of
        // the body's own node, so the same test keeps it there.
        static UnitRestPlacement.Body Of((long Unit, UnitPlace? Place) x) =>
            new(x.Unit, "", [], x.Place!.GridBoxes ?? [], x.Place.AtRest, x.Place.Static);
        return own <= reach && UnitRestPlacement.Keeps(Of(nearest), Of(mine)) ? nearest.Unit : 0;
    }

    /// <summary>SE-3189: the unit of <paramref name="node"/> nearest to the point, or 0. The body there stands on one of
    /// that node's ships. Which one doesn't matter for the hop, and a fast ship may be far from its last reported place.</summary>
    private long NearestUnitOf(string node, double x, double y, double z) =>
        _unitPlaces
            .Where(entry =>
                DateTime.UtcNow - entry.Value.At <= TimeSpan.FromSeconds(10)
                && _state.Units.TryGetValue(entry.Key, out UnitRow? row)
                && !row.Offline
                && row.Owner.Node == node
            )
            .OrderBy(entry =>
                Math.Sqrt(
                    (entry.Value.Place.X - x) * (entry.Value.Place.X - x)
                        + (entry.Value.Place.Y - y) * (entry.Value.Place.Y - y)
                        + (entry.Value.Place.Z - z) * (entry.Value.Place.Z - z)
                ) - entry.Value.Place.Radius
            )
            .Select(entry => entry.Key)
            .FirstOrDefault();

    private double HandoverNumber(string key, double fallback) =>
        HandoverConfig().Values.TryGetValue(key, out string? text)
        && double.TryParse(
            text,
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out double value
        )
            ? value
            : fallback;

    internal (ulong Client, string Source, string Target, long Unit)[] CharacterHopsDue()
    {
        lock (_lock)
        {
            double nearMs = HandoverNumber("character.hopSeconds", 3) * 1000;
            double atMs = HandoverNumber("character.hopAtSeconds", 0) * 1000;
            long nowMs = _clock().ToUnixTimeMilliseconds();
            List<(ulong, string, string, long)> due = [];
            foreach (
                (ulong client, (long unit, string node, long since, bool at)) in _characterNear
            )
            {
                double hopMs = at ? atMs : nearMs;
                if (
                    !_state.CharacterUnits.TryGetValue(client, out CharacterUnitRow? row)
                    || row.Dead
                    || row.Transit
                    || row.Carrier != 0
                    || row.Node != node
                    || row.At - since < hopMs
                    || _characterMoves.TryGetValue(client, out var move)
                        && AwaitsMoveReport(row, move, nowMs)
                    || !_state.Units.TryGetValue(unit, out UnitRow? owner)
                    || owner.Offline
                    || owner.Grant != null
                    || owner.Owner.Node == node
                    || RoutableNode(client, owner.Owner.Node) == null
                )
                    continue;
                due.Add((client, node, owner.Owner.Node, unit));
            }
            return [.. due];
        }
    }

    private readonly ConcurrentDictionary<ulong, CharacterLoad> _characterLoads = new();

    /// <summary>The saved bodies the Gateway is to post to their nodes (/cluster/character-arrive), each once.</summary>
    internal CharacterLoad[] CharacterLoadsDue()
    {
        List<CharacterLoad> due = [];
        foreach (CharacterLoad load in _characterLoads.Values)
            if (Interlocked.Exchange(ref load.Posted, 1) == 0)
                due.Add(load);
        return [.. due];
    }

    /// <summary>A load that failed: the next join tries again.</summary>
    internal void CharacterLoadFailed(ulong client) => _characterLoads.TryRemove(client, out _);

    /// <summary>The route to a node that serves, at <paramref name="epoch"/> when one is given, or null.</summary>
    private ClientRoute? RoutableNode(ulong client, string node, long epoch = 0)
    {
        DateTimeOffset now = _clock();
        if (
            string.IsNullOrEmpty(node)
            || !_state.Nodes.TryGetValue(node, out NodeRegistration? registration)
            || epoch != 0 && registration.Epoch != epoch
            || registration.Role != NodeRole.Regular
            || registration.State != NodeState.Active
            || registration.LeaseExpires <= now
            || !registration.Serving
            || !ManagedNodeReady(registration)
        )
            return null;
        return new ClientRoute(
            client,
            registration.Node,
            registration.Epoch,
            registration.Endpoint
        );
    }

    /// <summary>SE-2967: a hot spare. Unit placement runs over the serving nodes (<c>DirectGateway.ServedNodes</c>): it
    /// brings no unit to a spare and sees no player there.</summary>
    private bool IsSpare(string node) =>
        _state.Nodes.TryGetValue(node, out NodeRegistration? registration) && registration.Spare;

    /// <summary>SE-2943: the region of a client for the load of its body: where it connects, else its home region.
    /// Set by the Gateway; null leaves the region out.</summary>
    internal Func<ulong, string?>? ClientRegion { get; set; }

    /// <summary>SE-3063: the node a unit goes to in place of the given one (<see cref="DirectGateway.HomeFor"/>). Set by
    /// the Gateway.</summary>
    internal Func<UnitRow, string, string>? HomeFor { get; set; }

    /// <summary>Where a join loads the offline unit its body is aboard, or its saved body alone: the node it was on,
    /// else a serving node in the client's region (SE-2943: a body alone of a lost node loaded on whichever node had the
    /// fewest units, so a player of one region could wake up in another), else any serving node; the fewest units
    /// first. SE-2943: never a retiring node; a body of one loads on its drain's receiver when that one serves.
    /// SE-2967: a hot spare only when no other node can take the load: placement loads nothing else around a player
    /// on a spare. SE-3008: and never during the start wait (<see cref="StartWaitHolds"/>).</summary>
    private string CharacterLoadNode(string preferred, ulong client)
    {
        bool Loadable(string node, bool spare = false) =>
            LiveUnitNode(node) != null
            && RoutableNode(0, node) != null
            && !_state.Scale.Retiring.Contains(node)
            && (spare || !IsSpare(node));
        if (Loadable(preferred))
            return preferred;
        if (PreferredDrainReceiver(preferred) is { } receiver && Loadable(receiver))
            return receiver;
        string? region = ClientRegion?.Invoke(client);
        // SE-3008: at a start the spare may be the first node to serve; the join waits for a regular one.
        bool spares = !StartWaitHolds();
        return _state
                .Nodes.Values.Where(x => Loadable(x.Node, spare: spares))
                .OrderBy(x => x.Spare ? 1 : 0)
                .ThenBy(x => region != null && UnitNodeRegion(x.Node) == region ? 0 : 1)
                .ThenBy(x => _state.Units.Values.Count(u => u.Owner.Node == x.Node))
                .ThenBy(x => x.Node, StringComparer.Ordinal)
                .Select(x => x.Node)
                .FirstOrDefault()
            ?? throw new RegistryBusyException("no serving node to load the unit on");
    }

    private double LostNodeHoldMs() => HoldMs("character.lostNodeSeconds", CharacterLostNodeHold);

    private double HoldMs(string key, TimeSpan fallback) =>
        (
            HandoverConfig().Values.TryGetValue(key, out string? held)
            && double.TryParse(
                held,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out double seconds
            )
                ? seconds
                : fallback.TotalSeconds
        ) * 1000;

    /// <summary>The node no longer runs at that epoch: missing, Empty, Dead, or registered again under the same name.</summary>
    private bool EpochGone(string node, long epoch) =>
        !_state.Nodes.TryGetValue(node, out NodeRegistration? registration)
        || registration.Epoch != epoch
        || registration.State is NodeState.Empty or NodeState.Dead;

    /// <summary>
    /// SE-2947 (single region, node kill on 0.3.108): a row whose node epoch is gone must not outlive it. The killed
    /// node's slot came back at a new epoch and loaded the player's carrier unit, but the row still named the old
    /// epoch, so <see cref="CharacterSessionNode"/> answered "gone" for every session while the join routed the client
    /// to the carrier's new owner: each session was force-reconnected 30 s in, before its world loaded and the node
    /// could report it, for good (also across a stop, a start and an update). Run by the Gateway's loop, so the first
    /// pass after a start sweeps too:
    /// - a body aboard a unit goes back to the unit: the row names the unit's owner once it serves the unit and no flip
    ///   of it runs (an offline unit loads at the join; the owner's report, or its report of a player without a body,
    ///   takes the row on from there);
    /// - a body with a save of its own, alone or aboard, stays for the join, which waits for a node's report of the body
    ///   and else loads the save (<see cref="LoadSavedBody"/>, SE-2982);
    /// - a body alone without one is gone with its node: past <c>character.lostNodeSeconds</c> the row says dead and the
    ///   player respawns.
    /// The same goes for a row in transit that neither its source nor any other node has reported for that long.
    /// Answers the number of rows changed.
    /// </summary>
    internal int SweepLostCharacterRows()
    {
        lock (_lock)
        {
            long nowMs = _clock().ToUnixTimeMilliseconds();
            double lostHoldMs = LostNodeHoldMs();
            int changed = 0;
            foreach ((ulong client, CharacterUnitRow row) in _state.CharacterUnits.ToArray())
            {
                // Sent, then no word from either side: the source dropped it and it never lived on the target.
                bool silent = false;
                if (row.Transit)
                {
                    _transitHeard.TryAdd(client, nowMs);
                    silent = nowMs - _transitHeard[client] > lostHoldMs;
                }
                if (
                    row.Dead
                    || row.NodeEpoch == 0
                    || !silent && !EpochGone(row.Node, row.NodeEpoch)
                    || _characterMoves.ContainsKey(client)
                    || _characterLoads.ContainsKey(client)
                )
                    continue;
                CharacterUnitRow updated;
                string why;
                bool saved =
                    _state.CharacterSaves.TryGetValue(client, out CharacterSave? save)
                    && save.Character == row.Character;
                if (saved && !silent)
                    continue;
                if (saved)
                {
                    // No epoch of a node: the join takes the lost node path, which loads the save when it must.
                    updated = row.Copy();
                    (updated.NodeEpoch, updated.Transit) = (-1, false);
                    why = "a join finds the body or loads its save";
                }
                else if (
                    row.Carrier != 0
                    && _state.Units.TryGetValue(row.Carrier, out UnitRow? carrier)
                )
                {
                    if (
                        carrier.Offline && !silent
                        || carrier.Grant != null
                        || !carrier.Offline
                            && RoutableNode(client, carrier.Owner.Node, carrier.Owner.Epoch) == null
                    )
                        continue;
                    updated = row.Copy();
                    (updated.Node, updated.NodeEpoch, updated.Transit) = (
                        carrier.Owner.Node,
                        carrier.Owner.Epoch,
                        false
                    );
                    why =
                        $"back aboard unit {carrier.Unit} on {carrier.Owner.Node} epoch {carrier.Owner.Epoch}";
                }
                else
                {
                    if (nowMs - row.At < lostHoldMs)
                        continue;
                    updated = row.Copy();
                    (updated.Character, updated.Carrier, updated.Dead, updated.Transit) = (
                        0,
                        0,
                        true,
                        false
                    );
                    why = "the body went with it (no save of it), the player respawns";
                }
                _state.CharacterUnits[client] = updated;
                changed++;
                Console.WriteLine(
                    $"Character unit of client {client}: "
                        + (
                            silent
                                ? $"sent from {row.Node}, and no node reported it for {lostHoldMs / 1000:F0} s"
                                : $"its node {row.Node} epoch {row.NodeEpoch} is gone"
                        )
                        + $"; {why}"
                );
            }
            if (changed > 0)
                Persist();
            return changed;
        }
    }

    /// <summary>
    /// The last resort for a client its row locks out: drops the row, the Registry's save of its body alone and any
    /// move, load or duplicate close of it under way. The next join takes the path of a client without a row, and the
    /// node that still holds a living body of it reports it again. Admin route
    /// <c>POST /registry/character-units/reset?client=</c>. Answers the dropped row, or null.
    /// </summary>
    internal CharacterUnitRow? ResetCharacterRow(ulong client)
    {
        lock (_lock)
        {
            _state.CharacterUnits.Remove(client, out CharacterUnitRow? row);
            bool save = _state.CharacterSaves.Remove(client);
            _characterMoves.TryRemove(client, out _);
            _characterLoads.TryRemove(client, out _);
            _characterLoadMarks.Remove(client);
            _characterAwaits.Remove(client);
            _characterDuplicates.TryRemove(client, out _);
            _characterReporters.Remove(client);
            _characterNear.TryRemove(client, out _);
            _characterPlaces.TryRemove(client, out _);
            if (row != null || save)
            {
                Persist();
                Console.WriteLine(
                    $"WARNING: character unit of client {client} reset by an admin: dropped "
                        + (row == null ? "no row" : $"its row on {row.Node} epoch {row.NodeEpoch}")
                        + (save ? " and the save of its body alone" : "")
                );
            }
            return row;
        }
    }

    /// <summary>The node a connected client's session belongs on by its row, or null to leave it where it is: no row,
    /// a dead player, a body in a flip's final state or aboard a unit with a flip under way (the Gateway skips a client
    /// with a follow or a send under way), or a node that doesn't serve or is Closed (its drain moves the body). SE-2943: a node gone at the row's
    /// epoch (Empty, Dead, or recycled under the same name) answers "{node} epoch {epoch}, gone", which no session is
    /// on: the session reconnects and the join takes the lost node path. The row named a Closed epoch of a rotated node
    /// and its recycled slot as the session's node: the session was reconnected to a node without its body.
    /// SE-3095: a body aboard a unit belongs on the unit's owner, where the join routes it, whatever node the row still
    /// names. The owner reports a player whose body is not aboard any more only once the client has loaded the world, and a
    /// client that needed longer than the grace was reconnected each time.</summary>
    internal string? CharacterSessionNode(ulong client)
    {
        lock (_lock)
        {
            if (
                !_state.CharacterUnits.TryGetValue(client, out CharacterUnitRow? row)
                || row.Dead
                || row.Transit
            )
                return null;
            UnitRow? carrier =
                row.Carrier == 0 ? null : _state.Units.GetValueOrDefault(row.Carrier);
            if (carrier?.Grant != null)
                return null;
            if (
                carrier is { Offline: false }
                && RoutableNode(client, carrier.Owner.Node, carrier.Owner.Epoch) is { } aboard
            )
                return aboard.Node;
            if (
                row.NodeEpoch != 0
                && (
                    !_state.Nodes.TryGetValue(row.Node, out NodeRegistration? registration)
                    || registration.Epoch != row.NodeEpoch
                    || registration.State is NodeState.Empty or NodeState.Dead
                )
            )
                return $"{row.Node} epoch {row.NodeEpoch}, gone";
            return carrier is { Offline: false }
                ? null
                : RoutableNode(client, row.Node, row.NodeEpoch)?.Node;
        }
    }
}

/// <summary>SE-2940: what a node reports of a body it holds, or of an online player without one (dead).</summary>
internal sealed record CharacterUnitReport(
    ulong Client,
    long Identity,
    long Character,
    // The unit the body sits in or stands on, 0 alone.
    long Carrier,
    bool Online,
    bool Dead,
    // The body went with its carrier's final state at T and this node still holds the session.
    bool Transit,
    // The node's wall time of the measurement, ms: reports apply in this order.
    long At,
    double X,
    double Y,
    double Z,
    double Speed,
    bool Fast,
    // A body alone: base64 of its MyObjectBuilder_Character XML, now and then (CharacterSave); else null.
    string? Body = null,
    // Transit: when the body was sent, by the node's wall time, ms.
    long SentAt = 0,
    // SE-3189: the body is held on the floor of a ship that this node simulates, a ghost where the body is.
    string? FloorNode = null
);

/// <summary>Where a body marked as sent belongs (<see cref="GatewayRegistry.PlaceOfSent"/>).</summary>
internal sealed record SentBodyPlace(string? Node, long Epoch, bool Elsewhere);

/// <summary>SE-2940: a client's character unit, durable (a Gateway restart still routes joins by it).</summary>
internal sealed class CharacterUnitRow
{
    public long Identity { get; set; }

    /// <summary>The body's entity, 0 when dead.</summary>
    public long Character { get; set; }

    /// <summary>The unit the body sits in or stands on, 0 alone.</summary>
    public long Carrier { get; set; }

    /// <summary>The node that reported the body last, and its epoch.</summary>
    public string Node { get; set; } = "";
    public long NodeEpoch { get; set; }

    /// <summary>The node's wall time of that report, ms.</summary>
    public long At { get; set; }
    public bool Dead { get; set; }
    public bool Transit { get; set; }

    /// <summary>The Gateway's wall time when the client's last session ended, ms; not durable on purpose (a Gateway
    /// restart ends every session and the nodes report again within a second).</summary>
    [JsonIgnore]
    public long LeftAt { get; set; }

    public bool SameBody(CharacterUnitRow other) =>
        Identity == other.Identity
        && Character == other.Character
        && Carrier == other.Carrier
        && Node == other.Node
        && NodeEpoch == other.NodeEpoch
        && Dead == other.Dead
        && Transit == other.Transit;

    public CharacterUnitRow Copy() => (CharacterUnitRow)MemberwiseClone();
}

/// <summary>SE-2940: a saved body the Gateway brings to <paramref name="Node"/>; done once the node reports it.</summary>
/// <summary>A second living copy of a client's body: the row stays on <paramref name="Keep"/>, and
/// <paramref name="Close"/> closes its copy, entity <paramref name="Character"/>. <paramref name="Kept"/> is the entity
/// that stays: another one when the player respawned, and the closed body then leaves its items in a bag.</summary>
internal sealed record CharacterDuplicate(
    ulong Client,
    string Keep,
    string Close,
    long Character,
    long Kept,
    DateTime Found
)
{
    public DateTime Posted;
    public DateTime? Closed;
}

internal sealed record CharacterLoad(
    ulong Client,
    string Node,
    long Epoch,
    long Character,
    string Body,
    long At // when the body was saved, Unix ms
)
{
    public int Posted;
}

/// <summary>SE-2940: the durable save of a client's body alone (its row's carrier 0). A join whose body no serving node
/// holds loads it from here.</summary>
internal sealed class CharacterSave
{
    /// <summary>The body's entity id.</summary>
    public long Character { get; set; }

    /// <summary>Base64 of the body's <c>MyObjectBuilder_Character</c> XML, as
    /// <c>MyObjectBuilderSerializerKeen.SerializeXML</c> writes it.</summary>
    public string Body { get; set; } = "";

    /// <summary>The node's wall time of the save, ms.</summary>
    public long At { get; set; }

    /// <summary>SE-3439: the unit a body alone was beside, 0 for none.</summary>
    public long Near { get; set; }
}

/// <summary>SE-2940: an online player as unit placement sees it.</summary>
internal sealed record CharacterPlace(
    ulong Client,
    string Node,
    long Carrier,
    double X,
    double Y,
    double Z,
    double Speed,
    bool Fast
);
