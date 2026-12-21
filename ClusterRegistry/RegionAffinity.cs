using System.Text.Json;

namespace ClusterRegistry;

/// <summary>
/// SE-2195 (clustering-plan Plan/MultiRegion.md §6): what the balancer needs to know about regions in one pass.
/// <c>NodeRegions</c> is parallel to the pass's nodes; <c>ClientRegion</c> is the ingress region of a connected
/// client (null when it has no session); <c>PlayerHome</c> the home region of a grid owner.
/// </summary>
internal sealed record RegionInputs(
    string[] NodeRegions,
    Func<ulong, string?> ClientRegion,
    Func<ulong, string> PlayerHome,
    string HomeRegion
)
{
    /// <summary>The regions of the pass, in a fixed order (index = region index of <see cref="RegionIndex"/>).</summary>
    public string[] Regions { get; } = [.. NodeRegions.Distinct().Order(StringComparer.Ordinal)];

    public int RegionIndex(string region) => Array.IndexOf(Regions, region);

    /// <summary>A region term applies only with nodes in two regions or more.</summary>
    public bool Active => Regions.Length > 1;
}

/// <summary>
/// SE-2195: the balancer's region memory, held by the caller so the planners stay pure. Per partition: the region the
/// unit holding it prefers and since when, and its last region move. Plus the counters of §6.4.
/// </summary>
internal sealed class RegionAffinityState
{
    public readonly Dictionary<ulong, (string Region, DateTime Since)> Preferred = [];
    public readonly Dictionary<ulong, DateTime> LastMove = [];

    /// <summary>Region moves of the last hour: when, from, to, whether players were in the unit.</summary>
    public readonly List<(DateTime At, string From, string To, bool WithPlayers)> Moves = [];
    public long RegionMoves;
    public long RegionMovesWithPlayers;

    public void Moved(
        IEnumerable<ulong> members,
        string from,
        string to,
        bool withPlayers,
        DateTime now
    )
    {
        foreach (ulong id in members)
        {
            LastMove[id] = now;
            Preferred.Remove(id);
        }
        Moves.Add((now, from, to, withPlayers));
        Moves.RemoveAll(x => (now - x.At).TotalHours > 1);
        RegionMoves++;
        if (withPlayers)
            RegionMovesWithPlayers++;
    }

    /// <summary>Forget partitions no report names any more, so the maps stay the size of the world.</summary>
    public void Retain(IReadOnlySet<ulong> live)
    {
        foreach (ulong id in Preferred.Keys.Where(id => !live.Contains(id)).ToArray())
            Preferred.Remove(id);
        foreach (ulong id in LastMove.Keys.Where(id => !live.Contains(id)).ToArray())
            LastMove.Remove(id);
    }
}

/// <summary>
/// SE-2195 §6.1: where each player plays from. Session minutes per ingress region with a 14-day half-life; the home
/// region is the one with most minutes. Kept in <c>player-regions.json</c> beside the registry.
/// </summary>
internal sealed class PlayerRegions
{
    public const double HalfLifeDays = 14;
    private readonly Dictionary<ulong, Dictionary<string, double>> _minutes = [];
    private readonly object _lock = new();
    private readonly string? _path;
    private DateTime _decayedAt;

    public PlayerRegions(string? path, DateTime now)
    {
        _path = path;
        _decayedAt = now;
        if (path == null || !File.Exists(path))
            return;
        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, double>>>(
                File.ReadAllText(path)
            );
            foreach ((string id, Dictionary<string, double> regions) in saved ?? [])
                if (ulong.TryParse(id, out ulong steamId))
                    _minutes[steamId] = regions;
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            Console.WriteLine($"WARNING: player regions not read from {path}: {e.Message}");
        }
    }

    /// <summary>Adds <paramref name="minutes"/> for each online player at its ingress region, after decaying everything.</summary>
    public void Observe(
        IEnumerable<(ulong SteamId, string Region)> online,
        double minutes,
        DateTime now
    )
    {
        lock (_lock)
        {
            double factor = Math.Pow(0.5, (now - _decayedAt).TotalDays / HalfLifeDays);
            _decayedAt = now;
            if (factor < 1)
                foreach (ulong id in _minutes.Keys.ToArray())
                {
                    Dictionary<string, double> regions = _minutes[id];
                    foreach (string region in regions.Keys.ToArray())
                        regions[region] *= factor;
                    if (regions.Values.Sum() < 0.01)
                        _minutes.Remove(id);
                }
            foreach ((ulong id, string region) in online)
            {
                if (!_minutes.TryGetValue(id, out Dictionary<string, double>? regions))
                    _minutes[id] = regions = [];
                regions[region] = regions.GetValueOrDefault(region) + minutes;
            }
        }
    }

    /// <summary>The region with most minutes; <paramref name="fallback"/> for a player never seen.</summary>
    public string HomeOf(ulong steamId, string fallback)
    {
        lock (_lock)
            return
                _minutes.TryGetValue(steamId, out Dictionary<string, double>? regions)
                && regions.Count != 0
                ? regions
                    .OrderByDescending(x => x.Value)
                    .ThenBy(x => x.Key, StringComparer.Ordinal)
                    .First()
                    .Key
                : fallback;
    }

    public void Save()
    {
        if (_path == null)
            return;
        string json;
        lock (_lock)
            json = JsonSerializer.Serialize(
                _minutes.ToDictionary(x => x.Key.ToString(), x => x.Value)
            );
        string temporary = _path + ".tmp";
        File.WriteAllText(temporary, json);
        File.Move(temporary, _path, true);
    }
}

internal sealed partial class DirectGateway
{
    private static bool IgnoredForRegion(ulong steamId, CostModel model) =>
        steamId >= model.RegionIgnoreClientIdsFrom && steamId <= model.RegionIgnoreClientIdsTo;
}
