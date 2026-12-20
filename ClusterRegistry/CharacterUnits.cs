using System;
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
/// A client without a row still goes by its partition (ClientPartitions, CharacterHomes) until SE-2946 removes them.
/// </summary>
internal sealed partial class GatewayRegistry
{
    /// <summary>How long a join waits for the body's report after the client's last session ended (HoldStaleJoin).</summary>
    internal static TimeSpan CharacterLeftHold = TimeSpan.FromSeconds(10);

    /// <summary>How long a join waits for the lost node of a body alone to be replaced before it gives up on the body.</summary>
    internal static TimeSpan CharacterLostNodeHold = TimeSpan.FromSeconds(120);

    /// <summary>How long a living body's row holds against a dead report from another node.</summary>
    internal static TimeSpan CharacterDeadOverride = TimeSpan.FromSeconds(5);

    /// <summary>Applies the character reports of a node's heartbeat. Answers the number of rows that changed.</summary>
    internal int ReportCharacters(
        string node,
        long epoch,
        IReadOnlyList<CharacterUnitReport>? reports
    )
    {
        if (reports == null || reports.Count == 0)
            return 0;
        lock (_lock)
        {
            if (
                !_state.Nodes.TryGetValue(node, out NodeRegistration? registration)
                || registration.Epoch != epoch
                || registration.State != NodeState.Active
            )
                return 0;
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
                // A node reports a player dead when it serves the client but holds no body. While another node still
                // reports the living body, that is a session that hasn't followed its body yet, not a death.
                if (
                    report.Dead
                    && row != null
                    && !row.Dead
                    && row.Node != node
                    && report.At - row.At < CharacterDeadOverride.TotalMilliseconds
                )
                    continue;
                // A body aboard a unit is where the unit is simulated. A node that reports one aboard a unit it doesn't
                // own, and not as sent away at T, holds a stale copy: a flip it hasn't heard of yet.
                if (
                    report.Carrier != 0
                    && !report.Transit
                    && !report.Dead
                    && _state.Units.TryGetValue(report.Carrier, out UnitRow? carrier)
                    && !carrier.Offline
                    && carrier.Owner.Node != node
                )
                    continue;
                // A body in a flip's final state has no place until the target reports it.
                if (report.Online && !report.Dead && !report.Transit)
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
                bool durable = row == null || !row.SameBody(updated);
                _state.CharacterUnits[report.Client] = updated;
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
            return changed;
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

    internal CharacterUnitRow? CharacterUnitOf(ulong client)
    {
        lock (_lock)
            return _state.CharacterUnits.TryGetValue(client, out CharacterUnitRow? row)
                ? row.Copy()
                : null;
    }

    internal IReadOnlyDictionary<ulong, CharacterUnitRow> CharacterUnits()
    {
        lock (_lock)
            return _state.CharacterUnits.ToDictionary(x => x.Key, x => x.Value.Copy());
    }

    /// <summary>The players for unit placement: every online, living character reported in the last 10 s.</summary>
    internal CharacterPlace[] CharacterPlaces()
    {
        DateTime now = DateTime.UtcNow;
        return _characterPlaces
            .Values.Where(x => now - x.At < TimeSpan.FromSeconds(10))
            .Select(x => x.Place)
            .ToArray();
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<
        ulong,
        (CharacterPlace Place, DateTime At)
    > _characterPlaces = new();

    /// <summary>
    /// The route of a client by its character unit row. False when the client has none: the partition path decides.
    /// A null route sends the client to the default backend (a dead player, or a body that is gone); a busy exception
    /// holds the join.
    /// </summary>
    internal bool ResolveCharacterRoute(ulong client, out ClientRoute? route)
    {
        route = null;
        if (!_state.CharacterUnits.TryGetValue(client, out CharacterUnitRow? row))
            return false;
        long nowMs = _clock().ToUnixTimeMilliseconds();
        if (row.LeftAt > row.At && nowMs - row.LeftAt < CharacterLeftHold.TotalMilliseconds)
            throw new RegistryBusyException(
                $"Client {client} character: waiting for its body's report since its last session ended"
            );
        if (row.Dead)
        {
            // A dead player has no body to fork: its last node if it serves, else anywhere.
            route = RoutableNode(client, row.Node);
            return true;
        }
        if (row.Transit)
            throw new RegistryBusyException(
                $"Client {client} character is moving with unit {row.Carrier} from {row.Node}"
            );
        string node = row.Node;
        if (row.Carrier != 0 && _state.Units.TryGetValue(row.Carrier, out UnitRow? carrier))
        {
            if (carrier.Offline)
            {
                string load = CharacterLoadNode(row.Node);
                LoadUnit(row.Carrier, load);
                throw new RegistryBusyException(
                    $"Client {client} character is aboard offline unit {row.Carrier}: loading it on {load}"
                );
            }
            // A body aboard a unit went wherever the unit went, also while its player was away.
            node = carrier.Owner.Node;
        }
        route = RoutableNode(client, node);
        if (route != null)
            return true;
        if (nowMs - row.At < CharacterLostNodeHold.TotalMilliseconds)
            throw new RegistryBusyException(
                $"Client {client} character is on {node}, which is not serving"
            );
        Console.WriteLine(
            $"Client {client} character on {node} was not reported for {CharacterLostNodeHold.TotalSeconds:F0} s and its node is gone; the join falls back to the default backend"
        );
        return true;
    }

    /// <summary>The route to a node that serves, or null.</summary>
    private ClientRoute? RoutableNode(ulong client, string node)
    {
        DateTimeOffset now = _clock();
        if (
            string.IsNullOrEmpty(node)
            || !_state.Nodes.TryGetValue(node, out NodeRegistration? registration)
            || registration.Role != NodeRole.Regular
            || registration.State != NodeState.Active
            || registration.LeaseExpires <= now
            || !registration.Serving
            || !ManagedNodeReady(registration)
        )
            return null;
        return new ClientRoute(
            client,
            0,
            registration.Node,
            registration.Epoch,
            0,
            registration.Endpoint
        );
    }

    /// <summary>Where a join loads the offline unit its body is aboard: the node it was on, else the serving node with
    /// the fewest units.</summary>
    private string CharacterLoadNode(string preferred)
    {
        if (LiveUnitNode(preferred) != null && RoutableNode(0, preferred) != null)
            return preferred;
        return _state
                .Nodes.Values.Where(x =>
                    LiveUnitNode(x.Node) != null && RoutableNode(0, x.Node) != null
                )
                .OrderBy(x => _state.Units.Values.Count(u => u.Owner.Node == x.Node))
                .ThenBy(x => x.Node, StringComparer.Ordinal)
                .Select(x => x.Node)
                .FirstOrDefault()
            ?? throw new RegistryBusyException("no serving node to load the unit on");
    }

    /// <summary>The node a connected client's session belongs on by its row, or null to leave it where it is: no row,
    /// a dead player, a body in a flip's final state, or a node that doesn't serve.</summary>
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
            return RoutableNode(client, row.Node)?.Node;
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
    bool Fast
);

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
