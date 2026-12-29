using System.Globalization;
using System.Net;

namespace ClusterRegistry;

/// <summary>SE-2130: what a node read from a unit's save (Shared/Cluster/MesUnits.cs). Stay = why the unit has to stay,
/// empty when nothing in it speaks against its removal. Spawns = the MES spawn of each grid that has MES's record.
/// Faction = the tag of the faction that owns most of its blocks.</summary>
internal sealed record UnitNpcFacts(
    string Stay,
    Dictionary<long, string>? Spawns,
    string? Faction = null
);

/// <summary>A node asks for a place for one more encounter in <paramref name="Box"/> [minX, minY, minZ, maxX, maxY,
/// maxZ], its upper sides left out.</summary>
internal sealed record NpcEncounterReserve(double[]? Box, int Limit);

/// <summary>
/// SE-2130: MES encounters over all nodes and the offline units. One encounter is one MES spawn, whatever number of grids
/// it made. A node sends the spawn of a grid as <c>milliseconds:N:group</c>, where N goes up with every prefab MES
/// spawns. MES makes the prefabs of a spawn in one game update, so they have the same time and consecutive numbers.
/// </summary>
internal static class NpcEncounters
{
    /// <summary>In place of a spawn: MES's record is there but names none (MesUnits.Emptied in Shared/Cluster).</summary>
    internal const string Emptied = "emptied";

    internal static bool IsSpawn(string? spawn) => !string.IsNullOrEmpty(spawn) && spawn != Emptied;

    /// <summary>A number per encounter for each of <paramref name="spawns"/>, -1 for a grid that is none (""). A null
    /// comes from a node or a save that predates the field, and counts as an encounter of its own.</summary>
    internal static int[] Number(IReadOnlyList<string?> spawns)
    {
        var numbers = new int[spawns.Count];
        var read = new List<(string Group, int Number, long At, int Index)>();
        int next = 0;
        for (int i = 0; i < spawns.Count; i++)
        {
            string[] parts = spawns[i]?.Split(':', 3) ?? [];
            if (
                parts.Length == 3
                && long.TryParse(parts[0], CultureInfo.InvariantCulture, out long at)
                && int.TryParse(parts[1], CultureInfo.InvariantCulture, out int number)
            )
                read.Add((parts[2], number, at, i));
            else
                numbers[i] = spawns[i] == "" ? -1 : next++;
        }
        (string Group, int Number, long At, int Index)? last = null;
        foreach (
            var spawn in read.OrderBy(x => x.Group, StringComparer.Ordinal)
                .ThenBy(x => x.At)
                .ThenBy(x => x.Number)
        )
        {
            if (
                last is not { } before
                || before.Group != spawn.Group
                || spawn.At != before.At
                || spawn.Number - before.Number is not (0 or 1)
            )
                next++;
            numbers[spawn.Index] = next - 1;
            last = spawn;
        }
        return numbers;
    }

    internal static bool Inside(double[] box, double x, double y, double z) =>
        x >= box[0] && y >= box[1] && z >= box[2] && x < box[3] && y < box[4] && z < box[5];
}

internal sealed partial class GatewayRegistry
{
    /// <summary>How long a granted place counts: by then the spawned grids are in their node's report.</summary>
    internal static readonly TimeSpan EncounterReservation = TimeSpan.FromSeconds(60);

    // In memory: after a restart a spawn granted just before it isn't counted until its node reports the grids.
    private readonly List<(double[] Box, DateTimeOffset Until)> _encounterReservations = [];

    /// <summary>The grid's spawn from its census row, else from its save (a unit parked by an older build).</summary>
    private string? SpawnOf(long unit, NpcGrid grid)
    {
        if (grid.Spawn != null)
            return grid.Spawn;
        if (CurrentGridRows(unit)?.Npc is not { } facts)
            return null;
        if (grid.Kind == "unowned")
            return "";
        // Its own spawn, else that of a subgrid, else an emptied record of either.
        return facts
                .Spawns?.OrderBy(x => !NpcEncounters.IsSpawn(x.Value))
                .ThenBy(x => x.Key != grid.Id)
                .ThenBy(x => x.Key)
                .Select(x => x.Value)
                .FirstOrDefault()
            ?? "";
    }

    /// <summary>
    /// A place in the box for one more encounter: granted while fewer than <see cref="NpcEncounterReserve.Limit"/>
    /// encounters have a grid in it, the places granted in the last minute included. For that minute a new encounter can
    /// count twice, once by its place and once by its grids, so the next one comes a little later at worst.
    /// </summary>
    internal (bool Granted, int Count) ReserveEncounter(NpcEncounterReserve request)
    {
        if (request.Box is not { Length: 6 } box || !box.All(double.IsFinite))
            throw new ArgumentException("a box is [minX, minY, minZ, maxX, maxY, maxZ]");
        lock (_lock)
        {
            DateTimeOffset now = _clock();
            _encounterReservations.RemoveAll(x => x.Until <= now);
            NpcGrid[] grids = UnitNpcCensus().Grids;
            int count =
                grids
                    .Where(x => x.Encounter is >= 0 && NpcEncounters.Inside(box, x.X, x.Y, x.Z))
                    .Select(x => x.Encounter)
                    .Distinct()
                    .Count() + _encounterReservations.Count(x => x.Box.SequenceEqual(box));
            if (count >= request.Limit)
                return (false, count);
            _encounterReservations.Add((box, now + EncounterReservation));
            return (true, count + 1);
        }
    }
}

internal sealed partial class DirectGateway
{
    /// <summary>SE-2130: POST /registry/npc-encounters/reserve (NpcEncounterReserve JSON).</summary>
    private void HandleNpcEncounterReserve(HttpListenerContext context)
    {
        (bool granted, int count) = _registry!.ReserveEncounter(
            ReadJson<NpcEncounterReserve>(context)
        );
        WriteJson(context, 200, new { granted, count });
    }
}
