using System.Text.Json;

namespace ClusterRegistry;

/// <summary>One legacy save file a host agent found in a stopped node's data dir (T-0340 step 7): whose dir, which save,
/// and what the file says it is (its size, and the body checksum in its trailer; null when the file is unreadable).</summary>
internal sealed record HostStoreAdoptFile(
    string Node,
    ulong Partition,
    long Generation,
    long Sequence,
    bool Global,
    long SizeBytes,
    string? Checksum
);

/// <summary><see cref="GatewayRegistry.HostStoreAdopt"/>: <c>Commit</c> false only answers what the registry would do.</summary>
internal sealed record HostStoreAdoptRequest(string Host, bool Commit, HostStoreAdoptFile[] Files);

/// <summary>Per file: <c>Status</c> (see <see cref="GatewayRegistry.HostStoreAdopt"/>) and the catalogue's size and checksum.
/// <c>Archived</c> and <c>ArchiveFilesDue</c> were about archived partition saves; SE-2946 catalogues none, so both are
/// false (wire: host agents before SE-2946 read them).</summary>
internal sealed record HostStoreAdoptResult(
    string Status,
    long? SizeBytes = null,
    string? Checksum = null,
    bool Archived = false,
    bool ArchiveFilesDue = false
);

/// <summary>
/// T-0340 step 7: the host agent's file move, registry side. A world from before store mode keeps its saves in node data
/// dirs, node-held. The load-time re-key (<see cref="RekeyCatalogueToHostStore"/>) needs the registry to SEE the store
/// file, which it can only on its own host. This route is the per-file evidence the host agent brings instead, for any
/// host:
/// <list type="number">
/// <item>the agent asks (Commit false) what each legacy file of a stopped dir is to the catalogue;</item>
/// <item>it links the files the catalogue names into its host's store (link(2): same file system, no copy, never
/// replacing a file) and verifies them;</item>
/// <item>it commits: the registry re-keys exactly that node's location of that save to the host holder and writes it
/// durably before it answers;</item>
/// <item>only a file answered <c>rekeyed</c> or <c>hostHeld</c> may then be deleted from the node dir.</item>
/// </list>
/// Statuses: <c>adopt</c> (would re-key), <c>rekeyed</c>, <c>hostHeld</c> (the node's copy is no longer catalogued and
/// this host's store holds the save), <c>unnamed</c> (the save is catalogued but names neither the node's copy nor this
/// host), <c>uncatalogued</c> (no such global save; every partition save, SE-2946), <c>live</c> (the node is not gone),
/// <c>mismatch</c> (size or checksum differ from the catalogue), <c>wrongHost</c> (the node ran on another host),
/// <c>pendingDelete</c>, <c>invalid</c>. A file answered anything but the first four is left where it is.
/// </summary>
internal sealed partial class GatewayRegistry
{
    /// <summary>The most files one adopt call may name: the commit writes durably under the lock.</summary>
    internal const int HostStoreAdoptBatch = 2000;

    internal object HostStoreAdopt(HostStoreAdoptRequest request)
    {
        if (request.Files is not { } files || files.Length > HostStoreAdoptBatch)
            throw new ArgumentException($"host-store adopt takes 1..{HostStoreAdoptBatch} files");
        lock (_lock)
        {
            if (!NodeControlActive)
                throw new RegistryConflictException("host-store adopt needs node control");
            string host = HostsFileSpelling(request.Host ?? "");
            if (!Control.Hosts.ContainsKey(host))
                throw new ArgumentException($"host '{request.Host}' is not in the hosts file");
            HostStoreRoot(RunRoot, host);
            if (request.Commit && !_hostStore)
                throw new RegistryConflictException(
                    "the catalogue is not in host-store mode; nothing is re-keyed"
                );
            var results = new HostStoreAdoptResult[files.Length];
            int rekeyed = 0;
            for (int i = 0; i < files.Length; i++)
            {
                results[i] = AdoptOne(files[i], host, request.Commit);
                if (results[i].Status == "rekeyed")
                    rekeyed++;
            }
            if (rekeyed != 0)
            {
                // Durable before the answer: the agent deletes the node-dir file on it.
                Persist();
                FlushState();
                HostStoreAdopted += rekeyed;
                Console.WriteLine(
                    $"registry: host store: re-keyed {rekeyed} legacy location(s) to host:{host} on the host agent's evidence"
                );
            }
            return new
            {
                storeMode = _hostStore,
                host,
                files = results,
            };
        }
    }

    /// <summary>Locations the host agents' evidence re-keyed since this registry started (status hostStore.adopted).</summary>
    internal long HostStoreAdopted;

    private HostStoreAdoptResult AdoptOne(HostStoreAdoptFile file, string host, bool commit)
    {
        string node = file.Node ?? "";
        if (node.Length == 0 || IsHostHolder(node))
            return new("invalid");
        if (
            Control.Live.ContainsKey(node)
            || _state.Nodes.TryGetValue(node, out NodeRegistration? row)
                && row.State is NodeState.Active or NodeState.Closed
        )
            return new("live");
        // SE-2946: only global saves are catalogued; a partition save's file is left where it is.
        if (!file.Global)
            return new("uncatalogued");
        {
            var id = new GlobalSaveId(file.Generation, file.Sequence);
            if (!_state.GlobalSaves.TryGetValue(GlobalKey(id), out GlobalSaveRegistration? global))
                return new("uncatalogued");
            return AdoptLocation(
                global.Locations,
                global.LocationHolders,
                global.HolderEndpoints,
                global.Node,
                global.SizeBytes,
                global.Checksum,
                global.PendingDelete,
                HostStorePath(RunRoot, host, id),
                file,
                host,
                commit,
                () => Touch(global)
            );
        }
    }

    /// <summary>The re-key of one node's copy of one save to <paramref name="host"/>'s store, on the host agent's evidence
    /// (the file is in that store, with the catalogue's size and checksum). Only that node's location changes; a copy the
    /// host already holds merges with it, exactly as the load-time re-key merges copies on one host. <paramref name="busy"/>:
    /// a recovery claim may still fetch the save; <paramref name="granted"/>: the locations unexpired grants bind.</summary>
    private HostStoreAdoptResult AdoptLocation(
        HashSet<string> locations,
        Dictionary<string, string> holders,
        Dictionary<string, string> endpoints,
        string writer,
        long size,
        string checksum,
        bool pendingDelete,
        string store,
        HostStoreAdoptFile file,
        string host,
        bool commit,
        Action touch
    )
    {
        string hostKey = HostHolder(host);
        string[] mine = locations
            .Where(location => holders.GetValueOrDefault(location, writer) == file.Node)
            .ToArray();
        if (mine.Length == 0)
            return new(
                locations.Contains(store) && holders.GetValueOrDefault(store) == hostKey
                    ? "hostHeld"
                    : "unnamed",
                size,
                checksum
            );
        if (pendingDelete)
            return new("pendingDelete", size, checksum);
        string? known = KnownHostOfLegacyHolder(file.Node);
        if (known != null && !string.Equals(known, host, StringComparison.OrdinalIgnoreCase))
            return new("wrongHost", size, checksum);
        if (
            file.SizeBytes != size
            || !string.Equals(file.Checksum, checksum, StringComparison.OrdinalIgnoreCase)
        )
            return new("mismatch", size, checksum);
        if (!commit)
            return new("adopt", size, checksum);
        // The file is on this host's disk: that is where the node's files are, whatever a guess would have said. A known
        // host is frozen as it is (it equals this one); an unknown one is frozen to this host.
        if (known == null)
            _state.HostStoreAliases[file.Node] = host;
        else
            HostOfLegacyHolder(file.Node);
        foreach (string location in mine)
        {
            locations.Remove(location);
            holders.Remove(location);
        }
        if (!holders.ContainsValue(file.Node))
            endpoints.Remove(file.Node);
        locations.Add(store);
        holders[store] = hostKey;
        EnsureHostRow(host);
        touch();
        return new("rekeyed", size, checksum);
    }

    /// <summary><see cref="HostOfLegacyHolder"/> without its last resort (the gateway host) and without freezing anything:
    /// null when nothing the registry keeps says where the node ran.</summary>
    private string? KnownHostOfLegacyHolder(string node)
    {
        if (_state.HostStoreAliases.TryGetValue(node, out string? known))
            return known;
        string? host =
            Control.Live.GetValueOrDefault(node)?.Host
            ?? _state.NodeHistory.LastOrDefault(x => x.Node == node)?.Host
            ?? _state.Nodes.GetValueOrDefault(node)?.Host;
        return host == null ? null : HostsFileSpelling(host);
    }
}
