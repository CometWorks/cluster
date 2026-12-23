namespace ClusterRegistry;

/// <summary>
/// <c>POST /registry/rebuild</c>: a lost registry gets its global saves and voxel catalog back from the headers scanned
/// off the surviving node roots (<c>MagnetarWorld catalog-scan</c>). The units come back before it, from the hosts'
/// copies (<c>--import-unit-copies</c>, SE-2942); P2-UNIT-REBUILD runs both. Partition saves and partition rows are not
/// rebuilt (SE-2946).
/// </summary>
internal sealed partial class GatewayRegistry
{
    public RebuildSummary RebuildCatalog(RebuildRequest request)
    {
        lock (_lock)
        {
            // Only a registry without nodes, global saves or a voxel catalog may be rebuilt: a populated one is
            // authoritative. Its units are allowed, since --import-unit-copies puts them in first.
            if (
                _state.Nodes.Count != 0
                || _state.GlobalSaves.Count != 0
                || _state.VoxelBases.Count != 0
                || _state.VoxelJournals.Count != 0
            )
                throw new RegistryConflictException("Catalog rebuild requires an empty registry");
            // SE-2946: there are no partition saves. A scan of node roots that still holds old ones (a converted world
            // leaves their files) names them here; they are not catalogued.
            if (request.Saves is { Length: > 0 } partitionSaves)
                Console.WriteLine(
                    $"Registry rebuild: {partitionSaves.Length} partition save header(s) ignored"
                );
            foreach (RebuildGlobalSaveReport report in request.GlobalSaves ?? [])
            {
                var id = new GlobalSaveId(report.Generation, report.Sequence);
                if (
                    report.Generation < 1
                    || report.Sequence < 1
                    || report.SizeBytes < 0
                    || string.IsNullOrWhiteSpace(report.Checksum)
                    || string.IsNullOrWhiteSpace(report.Location)
                    || string.IsNullOrWhiteSpace(report.Node)
                )
                    throw new ArgumentException($"Rebuild global save report {id} is incomplete");
                if (
                    _state.GlobalSaves.TryGetValue(
                        GlobalKey(id),
                        out GlobalSaveRegistration? existing
                    )
                )
                {
                    if (
                        existing.Kind != report.Kind
                        || existing.SizeBytes != report.SizeBytes
                        || existing.ClusterTime != report.ClusterTime
                        || !existing.Checksum.Equals(
                            report.Checksum,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                        throw new RegistryConflictException(
                            $"Rebuild global save {id} conflicts across scanned roots"
                        );
                    existing.Locations.Add(report.Location);
                    existing.LocationHolders[report.Location] = report.Node;
                    Touch(existing);
                    continue;
                }
                var save = new GlobalSaveRegistration(
                    id,
                    report.Node,
                    0,
                    report.Kind,
                    report.SizeBytes,
                    report.Checksum,
                    report.ClusterTime,
                    [report.Location],
                    _clock()
                );
                save.LocationHolders[report.Location] = report.Node;
                _state.GlobalSaves[GlobalKey(id)] = save;
            }
            // Voxel bases and journal tails scanned off the node roots; without them every node would fall
            // back to the pristine world-template storage on its next load and the journal lineage would
            // silently restart. Epoch and generation are 0 — the rebuilt records predate every live claim,
            // and the monotonic checks on later registrations only require never going backwards.
            foreach (RebuildVoxelBaseReport report in request.VoxelBases ?? [])
            {
                if (
                    string.IsNullOrWhiteSpace(report.StorageName)
                    || report.BaseVersion < 0
                    || report.TailSequence < report.BaseVersion
                    || report.SizeBytes < 0
                    || string.IsNullOrWhiteSpace(report.Checksum)
                    || string.IsNullOrWhiteSpace(report.Location)
                    || string.IsNullOrWhiteSpace(report.Node)
                )
                    throw new ArgumentException(
                        $"Rebuild voxel base report {report.StorageName}/{report.BaseVersion} is incomplete"
                    );
                string key = VoxelBaseKey(report.StorageName, report.BaseVersion);
                if (_state.VoxelBases.TryGetValue(key, out VoxelBaseRegistration? existing))
                {
                    if (
                        existing.SizeBytes != report.SizeBytes
                        || !existing.Checksum.Equals(
                            report.Checksum,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                        throw new RegistryConflictException(
                            $"Rebuild voxel base {report.StorageName}/{report.BaseVersion} conflicts across scanned roots"
                        );
                    continue;
                }
                _state.VoxelBases[key] = new VoxelBaseRegistration(
                    report.StorageName,
                    report.BaseVersion,
                    report.TailSequence,
                    report.Node,
                    0,
                    0,
                    report.SizeBytes,
                    report.Checksum,
                    report.Location,
                    _clock()
                );
            }
            foreach (RebuildVoxelJournalReport report in request.VoxelJournals ?? [])
            {
                if (
                    string.IsNullOrWhiteSpace(report.StorageName)
                    || string.IsNullOrWhiteSpace(report.Node)
                )
                    throw new ArgumentException(
                        $"Rebuild voxel journal report {report.StorageName} is incomplete"
                    );
                if (
                    !_state.VoxelBases.TryGetValue(
                        VoxelBaseKey(report.StorageName, report.BaseVersion),
                        out VoxelBaseRegistration? basis
                    )
                    || report.TailSeq < basis.TailSequence
                )
                    throw new ArgumentException(
                        $"Rebuild voxel journal {report.StorageName} does not sit on a scanned base"
                    );
                if (
                    _state.VoxelJournals.TryGetValue(
                        report.StorageName,
                        out VoxelJournalRegistration? old
                    ) && (old.BaseVersion != report.BaseVersion || old.TailSeq != report.TailSeq)
                )
                    throw new RegistryConflictException(
                        $"Rebuild voxel journal {report.StorageName} conflicts across scanned roots"
                    );
                _state.VoxelJournals[report.StorageName] = new VoxelJournalRegistration(
                    report.StorageName,
                    report.BaseVersion,
                    report.TailSeq,
                    report.Node,
                    0,
                    0,
                    _clock()
                );
            }
            _state.WorldAuthority.Generation = _state
                .GlobalSaves.Values.Select(x => x.SaveId.Generation)
                .DefaultIfEmpty(0L)
                .Max();
            // Ranges already issued before the wipe are unknown to a rebuilt registry; the operator
            // floor keeps the counter above every range that may still be alive in a save.
            if (request.NextEntityIdRange > _state.NextEntityIdRange)
                _state.NextEntityIdRange = request.NextEntityIdRange.Value;
            Persist();
            return new RebuildSummary(
                _state.GlobalSaves.Count,
                _state.WorldAuthority.Generation,
                _state.NextEntityIdRange,
                _state.VoxelBases.Count,
                _state.VoxelJournals.Count
            );
        }
    }
}

/// <summary>A partition save header of a scan (MagnetarWorld catalog-scan). SE-2946: ignored, there are no partition saves;
/// kept so a scan that still finds old ones is accepted.</summary>
internal sealed record RebuildSaveReport(
    ulong Partition,
    long Generation,
    long Sequence,
    SaveKind Kind,
    long SizeBytes,
    string Checksum,
    long ClusterTime,
    string Location,
    string Node
);

internal sealed record RebuildGlobalSaveReport(
    long Generation,
    long Sequence,
    SaveKind Kind,
    long SizeBytes,
    string Checksum,
    long ClusterTime,
    string Location,
    string Node
);

internal sealed record RebuildVoxelBaseReport(
    string StorageName,
    long BaseVersion,
    long TailSequence,
    long SizeBytes,
    string Checksum,
    string Location,
    string Node
);

internal sealed record RebuildVoxelJournalReport(
    string StorageName,
    long BaseVersion,
    long TailSeq,
    string Node
);

internal sealed record RebuildRequest(
    RebuildSaveReport[]? Saves,
    RebuildGlobalSaveReport[]? GlobalSaves,
    uint? NextEntityIdRange = null,
    RebuildVoxelBaseReport[]? VoxelBases = null,
    RebuildVoxelJournalReport[]? VoxelJournals = null
);

internal sealed record RebuildSummary(
    int GlobalSaves,
    long WorldAuthorityGeneration,
    uint NextEntityIdRange,
    int VoxelBases = 0,
    int VoxelJournals = 0
);
