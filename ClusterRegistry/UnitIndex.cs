using System.Text.Json;

namespace ClusterRegistry;

/// <summary>
/// The unit index: what the Registry keeps of the units and the characters beside the unit save bodies. Each host that
/// runs regular nodes keeps a copy of it next to its unit save copies (UnitSaveDurability.cs), made at most once a
/// <see cref="UnitIndexInterval"/> and only when the state changed since the host's last one. With the index and the
/// newest save copies, <c>--import-unit-copies</c> rebuilds every unit row, ledger, rider list, respawn point list,
/// ended unit and character row, and the accounting clock the offline credit runs on, after the loss of the Registry,
/// with or without a registry backup.
/// </summary>
internal sealed partial class GatewayRegistry
{
    /// <summary>The shortest time between two index copies to one host: the one-minute rollback target.</summary>
    internal static TimeSpan UnitIndexInterval = TimeSpan.FromSeconds(
        EnvInt("CLUSTER_UNIT_INDEX_SECONDS", 60)
    );

    /// <summary>Per host: the state sequence of its last index copy and when it was handed out. In memory: after a
    /// Gateway restart every host copies the index once more.</summary>
    private readonly Dictionary<string, (long Revision, DateTimeOffset At)> _unitIndexCopied = new(
        StringComparer.OrdinalIgnoreCase
    );

    /// <summary>What the last index took over the link, the byte budget's estimate of the next.</summary>
    private long _unitIndexBytes = 64 * 1024;

    /// <summary>Caller holds _lock. Whether <paramref name="host"/> is due an index copy.</summary>
    private bool UnitIndexDue(string host, DateTimeOffset now) =>
        _state.Units.Count + _state.CharacterUnits.Count > 0
        && (
            !_unitIndexCopied.TryGetValue(host, out var last)
            || last.Revision != _state.StateSequence && now - last.At >= UnitIndexInterval
        );

    /// <summary>GET /registry/unit-copies/index: the index as it stands.</summary>
    internal UnitIndex BuildUnitIndex()
    {
        lock (_lock)
        {
            var index = new UnitIndex
            {
                Revision = _state.StateSequence,
                WallTicks = _clock().UtcTicks,
                NextEntityIdRange = _state.NextEntityIdRange,
                AccountingClock = _state.AccountingClock,
                AccountingSun = [.. _state.AccountingSun],
                Units =
                [
                    .. _state
                        .Units.Values.OrderBy(x => x.Unit)
                        .Select(row => new UnitIndexRow
                        {
                            Unit = row.Unit,
                            Owner = row.Owner,
                            Previous = row.Previous,
                            Epoch = row.Epoch,
                            Next = row.Next,
                            Offline = row.Offline,
                            Stamp = _state.UnitSaves.GetValueOrDefault(row.Unit)?.Stamp ?? 0,
                            Sphere = row.Sphere,
                            Box = row.Box,
                            GridBoxes = row.GridBoxes,
                            AtRest = row.AtRest,
                            Static = row.Static,
                            RespawnPoints = row.RespawnPoints,
                            Ledger = _state.UnitLedgers.GetValueOrDefault(row.Unit),
                            Riders = _state.UnitRiders.GetValueOrDefault(row.Unit),
                        }),
                ],
                Ended = _state.UnitsEnded.ToDictionary(x => x.Key, x => x.Value),
                Characters =
                [
                    .. _state
                        .CharacterUnits.OrderBy(x => x.Key)
                        .Select(x => new UnitIndexCharacter
                        {
                            Client = x.Key,
                            Identity = x.Value.Identity,
                            Character = x.Value.Character,
                            Carrier = x.Value.Carrier,
                            Dead = x.Value.Dead,
                            Save = _state.CharacterSaves.GetValueOrDefault(x.Key),
                        }),
                ],
            };
            return index;
        }
    }

    /// <summary>POST /registry/unit-copies/holders?index=: <paramref name="node"/>'s host holds the index at
    /// <paramref name="revision"/>.</summary>
    internal void RegisterUnitIndexCopy(long revision, string node, long epoch, long bytes)
    {
        lock (_lock)
        {
            NodeRegistration row = RequireLiveNode(node, epoch);
            _unitIndexCopied[UnitCopyHost(row)] = (revision, _clock());
            if (bytes > 0)
                _unitIndexBytes = bytes;
        }
    }

    /// <summary>The newest readable index under <paramref name="dirs"/> (files <c>I-&lt;revision&gt;.json</c>), or null.</summary>
    internal static UnitIndex? NewestUnitIndex(IEnumerable<string> dirs)
    {
        UnitIndex? newest = null;
        foreach (string dir in dirs)
        foreach (
            string file in Directory.EnumerateFiles(dir, "I-*.json", SearchOption.AllDirectories)
        )
        {
            UnitIndex? index;
            try
            {
                index = JsonSerializer.Deserialize<UnitIndex>(File.ReadAllText(file));
            }
            catch (JsonException)
            {
                index = null;
            }
            if (index == null || index.Units == null || index.Characters == null)
            {
                Console.Error.WriteLine("problem: " + file + ": not a whole unit index");
                continue;
            }
            if (newest == null || index.Revision > newest.Revision)
                newest = index;
        }
        return newest;
    }
}

/// <summary>The unit index a host keeps (see <see cref="GatewayRegistry.BuildUnitIndex"/>): the Registry's state sequence
/// and wall time when it was built, and its unit and character state beside the save bodies.</summary>
internal sealed class UnitIndex
{
    public long Revision { get; set; }
    public long WallTicks { get; set; }
    public uint NextEntityIdRange { get; set; }

    /// <summary>The World Authority's accounting clock and its sun/work history: an offline unit's credit runs from its
    /// profiles' frozen frame on this clock, so a rebuilt Registry needs it to credit the units it brings back.</summary>
    public AccountingClockSample? AccountingClock { get; set; }
    public AccountingSunRun[] AccountingSun { get; set; } = [];
    public UnitIndexRow[] Units { get; set; } = [];

    /// <summary>Units whose row ended, with the next epoch their id would have had.</summary>
    public Dictionary<long, long> Ended { get; set; } = [];
    public UnitIndexCharacter[] Characters { get; set; } = [];
}

/// <summary>A unit's row in the index, its save's stamp, ledger and far riders.</summary>
internal sealed class UnitIndexRow
{
    public long Unit { get; set; }
    public UnitNode Owner { get; set; } = new("", 0);
    public UnitNode Previous { get; set; } = new("", 0);
    public long Epoch { get; set; }
    public long Next { get; set; }
    public bool Offline { get; set; }
    public long Stamp { get; set; }
    public double[]? Sphere { get; set; }
    public double[]? Box { get; set; }
    public double[][]? GridBoxes { get; set; }
    public bool? AtRest { get; set; }
    public bool Static { get; set; }
    public string? RespawnPoints { get; set; }
    public UnitLedger? Ledger { get; set; }
    public double[][]? Riders { get; set; }

    public UnitRow ToRow() =>
        new()
        {
            Unit = Unit,
            Owner = Owner,
            Previous = Previous,
            Epoch = Epoch,
            Next = Next,
            Offline = Offline,
            Sphere = Sphere,
            Box = Box,
            GridBoxes = GridBoxes,
            AtRest = AtRest,
            Static = Static,
            RespawnPoints = RespawnPoints,
        };
}

/// <summary>A client's character row in the index (its durable part) and the save of its body alone.</summary>
internal sealed class UnitIndexCharacter
{
    public ulong Client { get; set; }
    public long Identity { get; set; }
    public long Character { get; set; }
    public long Carrier { get; set; }
    public bool Dead { get; set; }
    public CharacterSave? Save { get; set; }
}
