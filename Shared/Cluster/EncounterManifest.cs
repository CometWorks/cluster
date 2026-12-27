using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ClusterPlugin;

internal sealed record EncounterRock(
    long Id,
    string Prefab,
    double X,
    double Y,
    double Z,
    long Expires,
    long GridId = 0
)
{
    public long Id { get; } = Id;
    internal string Name { get; } = "ClusterMES-" + Id;
    internal bool Remove => Prefab == null;
}

// A spawn request expires. Keep a removal through that window so a delayed retry
// cannot recreate the rock, including across an authority restart.
internal sealed class EncounterManifest
{
    public const int Lifetime = 120;
    private readonly Dictionary<long, EncounterRock> records;

    internal EncounterManifest(IEnumerable<EncounterRock> rows) =>
        records = rows.ToDictionary(r => r.Id);

    internal static EncounterManifest Load(string path) =>
        new(
            File.Exists(path)
                ? JsonSerializer.Deserialize<EncounterRock[]>(File.ReadAllBytes(path))
                : []
        );

    internal string Snapshot() => JsonSerializer.Serialize(records.Values.Where(r => !r.Remove));

    internal bool Apply(EncounterRock row, long now)
    {
        if (row.Id <= 0)
            return false;
        records.TryGetValue(row.Id, out var current);
        if (row.Remove)
        {
            if (current?.Remove == true)
                return false;
            records[row.Id] = row with
            {
                Expires = Math.Max(now + Lifetime, current?.Expires ?? 0),
            };
            return true;
        }
        if (row.GridId != 0)
        {
            if (current is not { Remove: false, GridId: 0 })
                return false;
            records[row.Id] = current with { GridId = row.GridId };
            return true;
        }
        if (
            current != null
            || row.Expires <= now
            || row.Expires > now + Lifetime * 2
            || !double.IsFinite(row.X)
            || !double.IsFinite(row.Y)
            || !double.IsFinite(row.Z)
            || string.IsNullOrWhiteSpace(row.Prefab)
        )
            return false;
        records.Add(row.Id, row);
        return true;
    }

    internal void Save(string path, long now)
    {
        foreach (var row in records.Values.Where(r => r.Remove && r.Expires <= now).ToArray())
            records.Remove(row.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var temp = path + ".tmp";
        using (var file = File.Create(temp))
        {
            JsonSerializer.Serialize(file, records.Values);
            file.Flush(true);
        }
        File.Move(temp, path, true);
    }
}
