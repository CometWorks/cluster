using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Sandbox;

namespace ClusterPlugin;

/// <summary>
/// SE-2499: a settlement the World Authority admitted is paid even when the node that asked dies and never comes back
/// on its data root.
/// <para>
/// SE-2334 journals the settlement on the node, and only a process started on the same data root replays it. Under node
/// control a failed node id never comes back: a new id starts on a new data root. So the World Authority keeps each
/// settlement it admits from a regular node (operation, request, the contract's builder, the node's epoch) until that
/// node reports its transition ended. When the epoch that asked is gone (Dead, removed or replaced by a newer epoch of
/// the same id), the World Authority names one live regular node in its published ledger. That node journals the
/// settlement as its own and replays it through <see cref="RestoreSettlement"/>, under the same operation: the World
/// Authority's command ledger answers the admission it stored, and the transition's legs carry the same derived ids,
/// so legs the dead node already applied are answered from the ledger instead of paying twice.
/// </para>
/// <para>
/// The World Authority decides who replays because it is the only party that saw every admission: it records the
/// settlement in the same handler that admits it, so none can be missing, and one arbiter names at most one replayer at
/// a time. A replacement node does not know the old data root, and the Gateway can't run the transition.
/// </para>
/// </summary>
internal static partial class ContractLedger
{
    /// <summary>World Authority: an admitted settlement whose transition no node reported ended yet.</summary>
    internal sealed record Admitted(
        long ContractId,
        Guid Operation,
        string Payload,
        string Origin,
        long Epoch,
        DateTime AdmittedUtc,
        string Replayer = null,
        DateTime AssignedUtc = default
    );

    /// <summary>A settlement the World Authority hands to <see cref="Replayer"/>, in the published ledger.</summary>
    internal sealed record Orphan(Guid Operation, string Payload, string Replayer);

    /// <summary>A row of the Registry's /registry/nodes, as far as the orphan rule needs it.</summary>
    internal sealed record NodeRow(string Node, bool Regular, bool Live, long Epoch);

    private const int AwaitingKept = 4096;
    private const double OrphanCheckMilliseconds = 15_000;

    // How long an admitted settlement whose epoch is gone waits before another node replays it.
    private static TimeSpan OrphanGrace =>
        TimeSpan.FromSeconds(ClusterConfig.GetInt("contracts.orphanGraceSeconds"));
    private static readonly TimeSpan ReplayerPatience = TimeSpan.FromMinutes(2);

    // World Authority, by operation.
    private static readonly Dictionary<Guid, Admitted> AwaitingEnd = new();
    private static double m_nextOrphanCheck;
    private static bool m_orphanCheckRunning;
    private static HttpClient m_registryClient;

    // Regular node: orphans adopted here, until the World Authority stops publishing them.
    private static readonly HashSet<Guid> Adopted = new();

    /// <summary>Game thread of the World Authority, in Settle: a regular node's settlement was admitted.</summary>
    private static void AwaitEnd(Request request, string origin)
    {
        // A node before SE-2499 names no operation and never reports the end; its journal is its own business.
        if (request.Operation == Guid.Empty || request.Contract == null)
            return;
        lock (Sync)
        {
            AwaitingEnd[request.Operation] = new Admitted(
                request.ContractId,
                request.Operation,
                JsonSerializer.Serialize(request),
                origin,
                request.Epoch,
                DateTime.UtcNow
            );
            if (AwaitingEnd.Count > AwaitingKept)
            {
                // Thousands of settlements nobody replays: something else is broken. The oldest goes, loudly.
                Admitted dropped = AwaitingEnd.Values.MinBy(entry => entry.AdmittedUtc);
                AwaitingEnd.Remove(dropped.Operation);
                Console.WriteLine(
                    "[ClusterPlugin] ERROR: contract_settle_awaiting_full dropped id="
                        + dropped.ContractId
                        + " operation="
                        + dropped.Operation
                        + " origin="
                        + dropped.Origin
                );
            }
            RefreshPins();
        }
    }

    // Settlement operations awaiting their end, as the command ledger's pin test sees them: the first four bytes,
    // where LegOperation mixes in the leg's index, cleared.
    private static volatile HashSet<Guid> m_pins = new();

    // Under Sync, after AwaitingEnd changed.
    private static void RefreshPins() =>
        m_pins = AwaitingEnd.Keys.Select(operation => PinKey(operation, leg: false)).ToHashSet();

    private static Guid PinKey(Guid operation, bool leg)
    {
        byte[] bytes = operation.ToByteArray();
        bytes[0] = bytes[1] = bytes[2] = bytes[3] = 0;
        if (leg)
            bytes[15] ^= 0x5A; // LegOperation's mark, undone
        return new Guid(bytes);
    }

    /// <summary>Whether <paramref name="id"/> is the settlement under <paramref name="settlement"/> or one of its legs, as the pin test sees it.</summary>
    internal static bool PinMatches(Guid settlement, Guid id, bool leg) =>
        PinKey(id, leg) == PinKey(settlement, leg: false);

    /// <summary>
    /// GlobalCommandLedger.Pinned: the World Authority's stored answer to an admitted settlement whose end no node
    /// reported, or to one of its legs, is kept until the replay asked for it (SE-2499).
    /// </summary>
    private static bool PinnedResult(string subsystem, Guid operation)
    {
        HashSet<Guid> pins = m_pins;
        return pins.Count > 0
            && (
                subsystem == Subsystem && pins.Contains(PinKey(operation, leg: false))
                || pins.Contains(PinKey(operation, leg: true))
            );
    }

    /// <summary>World Authority: a node reports the transition of an admitted settlement ended (or was refused).</summary>
    private static Result Ended(Request request)
    {
        bool known;
        lock (Sync)
        {
            known = AwaitingEnd.Remove(request.Operation);
            RefreshPins();
        }
        if (known)
            m_signature = null;
        return new Result(known);
    }

    /// <summary>
    /// Regular node: the settlement under <paramref name="operation"/> left the journal here. Tells the World
    /// Authority, fire-and-forget: a lost report only means a replay after this epoch is gone, which the command ledger
    /// answers without paying again.
    /// </summary>
    private static void EndSettlement(Guid operation, long contractId)
    {
        StorePaymentJournal.Close(operation);
        if (RegularNode)
            GlobalStateChannel.SendRequest(
                Subsystem,
                JsonSerializer.Serialize(new Request("Ended", contractId, Operation: operation))
            );
    }

    /// <summary>
    /// The replayer of each admitted settlement given the Registry's node rows: null while the epoch that asked is
    /// alive. Otherwise the same node id when a newer epoch of it runs, else the current replayer while it is live and
    /// has not been patient for too long, else the next live regular node after it.
    /// </summary>
    internal static string ChooseReplayer(Admitted entry, IReadOnlyList<NodeRow> rows, DateTime now)
    {
        NodeRow origin = rows.FirstOrDefault(row => row.Node == entry.Origin);
        if (origin is { Live: true } && origin.Epoch == entry.Epoch)
            return null;
        if (now - entry.AdmittedUtc < OrphanGrace)
            return null;
        if (origin is { Live: true, Regular: true })
            return origin.Node;
        string[] live = rows.Where(row => row.Live && row.Regular)
            .Select(row => row.Node)
            .OrderBy(node => node, StringComparer.Ordinal)
            .ToArray();
        if (live.Length == 0)
            return null;
        int current = Array.IndexOf(live, entry.Replayer);
        if (current >= 0 && now - entry.AssignedUtc < ReplayerPatience)
            return entry.Replayer;
        // An older node does not adopt; after a while the next one gets it. Concurrent replays are answered once.
        return live[(current + 1) % live.Length];
    }

    internal static List<NodeRow> ParseNodeRows(JsonElement root)
    {
        var rows = new List<NodeRow>();
        if (
            root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("data", out JsonElement data)
        )
            root = data;
        if (root.ValueKind != JsonValueKind.Array)
            return rows;
        foreach (JsonElement row in root.EnumerateArray())
        {
            if (
                !row.TryGetProperty("Node", out JsonElement node)
                || node.GetString() is not { } name
            )
                continue;
            bool regular = !(
                row.TryGetProperty("Role", out JsonElement role)
                && (
                    role.ValueKind == JsonValueKind.String
                        ? role.GetString() == "WA"
                        : role.ValueKind == JsonValueKind.Number && role.GetInt32() == 1
                )
            );
            // Active (0) or Closed (1, draining); Dead and Empty are gone.
            bool live =
                row.TryGetProperty("State", out JsonElement state)
                && (
                    state.ValueKind == JsonValueKind.String
                        ? state.GetString() is "Active" or "Closed"
                        : state.ValueKind == JsonValueKind.Number && state.GetInt32() is 0 or 1
                );
            long epoch =
                row.TryGetProperty("Epoch", out JsonElement value)
                && value.ValueKind == JsonValueKind.Number
                    ? value.GetInt64()
                    : 0;
            rows.Add(new NodeRow(name, regular, live, epoch));
        }
        return rows;
    }

    /// <summary>World Authority game thread, from Update: reads the node rows off the game thread when an entry is old enough.</summary>
    private static void CheckOrphans(double now)
    {
        if (now < m_nextOrphanCheck || m_orphanCheckRunning)
            return;
        m_nextOrphanCheck = now + OrphanCheckMilliseconds;
        DateTime utc = DateTime.UtcNow;
        lock (Sync)
        {
            if (
                !AwaitingEnd.Values.Any(entry => utc - entry.AdmittedUtc >= OrphanGrace)
                && !StorePaymentOrphans.Due(utc)
            )
                return;
        }
        string gateway = Environment
            .GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")
            ?.TrimEnd('/');
        if (string.IsNullOrEmpty(gateway))
            return;
        m_orphanCheckRunning = true;
        Task.Run(() =>
        {
            List<NodeRow> rows = null;
            try
            {
                if (m_registryClient == null)
                {
                    HttpClient client = ClusterHttp.Client(TimeSpan.FromSeconds(10));
                    ClusterRuntime.AuthorizeRegistryClient(client);
                    m_registryClient = client;
                }
                using JsonDocument nodes = ClusterRuntime.Get(
                    m_registryClient,
                    gateway + "/registry/nodes"
                );
                rows = ParseNodeRows(nodes.RootElement);
            }
            catch (Exception exception)
            {
                Console.WriteLine(
                    "[ClusterPlugin] contract_settle_orphan_check_failed error="
                        + SecretRedactor.Redact(exception.Message)
                );
            }
            MySandboxGame game = MySandboxGame.Static;
            if (game == null)
            {
                m_orphanCheckRunning = false;
                return;
            }
            game.Invoke(
                () =>
                {
                    m_orphanCheckRunning = false;
                    if (rows != null)
                        AssignOrphans(rows);
                },
                "ClusterPlugin contract orphans"
            );
        });
    }

    private static void AssignOrphans(IReadOnlyList<NodeRow> rows)
    {
        StorePaymentOrphans.Settle(rows); // SE-2499: store payments of a node that is gone
        DateTime now = DateTime.UtcNow;
        bool changed = false;
        lock (Sync)
            foreach (Admitted entry in AwaitingEnd.Values.ToArray())
            {
                string replayer = ChooseReplayer(entry, rows, now);
                if (replayer == entry.Replayer)
                    continue;
                AwaitingEnd[entry.Operation] = entry with
                {
                    Replayer = replayer,
                    AssignedUtc = replayer == null ? default : now,
                };
                changed = true;
                Console.WriteLine(
                    "[ClusterPlugin] contract_settle_orphaned id="
                        + entry.ContractId
                        + " operation="
                        + entry.Operation
                        + " origin="
                        + entry.Origin
                        + " epoch="
                        + entry.Epoch
                        + " replayer="
                        + (replayer ?? "none")
                );
            }
        if (changed)
            m_signature = null;
    }

    /// <summary>World Authority, under Sync: the orphans to publish.</summary>
    private static Orphan[] PublishedOrphans() =>
        AwaitingEnd
            .Values.Where(entry => entry.Replayer != null)
            .OrderBy(entry => entry.Operation)
            .Select(entry => new Orphan(entry.Operation, entry.Payload, entry.Replayer))
            .ToArray();

    /// <summary>Regular node game thread, from Apply: journals and replays the orphans the World Authority named this node for.</summary>
    private static void AdoptOrphans(Orphan[] orphans)
    {
        string self = Environment.GetEnvironmentVariable("CLUSTER_NODE_ID");
        lock (Sync)
            Adopted.IntersectWith(
                (orphans ?? Array.Empty<Orphan>()).Select(orphan => orphan.Operation)
            );
        foreach (Orphan orphan in orphans ?? Array.Empty<Orphan>())
        {
            if (orphan.Replayer != self)
                continue;
            Request request;
            try
            {
                request = JsonSerializer.Deserialize<Request>(orphan.Payload);
            }
            catch (JsonException)
            {
                continue;
            }
            if (request?.Contract == null)
                continue;
            lock (Sync)
                if (
                    !Adopted.Add(orphan.Operation)
                    || UnansweredSettlements.ContainsKey(request.ContractId)
                )
                    continue;
            StorePaymentJournal.OpenSettlement(orphan.Operation, orphan.Payload, request.Contract);
            Console.WriteLine(
                "[ClusterPlugin] contract_settle_adopted id="
                    + request.ContractId
                    + " kind="
                    + request.Kind
                    + " operation="
                    + orphan.Operation
            );
            RestoreSettlement(orphan.Operation, orphan.Payload, request.Contract);
        }
    }
}
