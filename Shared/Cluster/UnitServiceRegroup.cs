using System;
using System.Collections.Generic;
using System.Linq;

namespace ClusterPlugin;

/// <summary>
/// SE-2939: the decision of the node's unit pass, without the game: the UnitLifecycle model's <c>Regroup</c>
/// (Models/GhostFlip/UnitLifecycle.tla). It takes the node's grids as connected components (physical groups), the unit
/// each grid counts in (0 for a new grid, or a partition grid docked to a unit), and the units the node holds: owns
/// and held the grids of at this epoch. A component belongs to the unit whose root grid (the grid with the unit's id)
/// is in it, the lowest one when several are (a merge), else to a new unit named after its lowest grid (a new grid, a
/// split-off part, the rest of a unit whose root grid is gone). A unit the node holds that keeps no grid ends.
///
/// Only units the node holds change: a component with a grid of a unit the node doesn't hold (a flip or a resume is
/// on its way) is left as it is until a later pass. A unit the node owns but hasn't resumed yet doesn't end
/// (UnitLifecycle's HoldToEnd: ending it lost the unit's saved grids).
/// </summary>
internal static class UnitRegroupPlanner
{
    /// <summary>What a pass changes: the grids of every unit it creates or changes, the units it ends, and the unit
    /// each of those grids counts in afterwards.</summary>
    internal sealed record Plan(
        IReadOnlyDictionary<long, long[]> Units,
        long[] Created,
        long[] Changed,
        long[] Ended
    )
    {
        /// <summary>Units created or changed or ended: the ones the Registry must find as the node holds them.</summary>
        public IEnumerable<long> Touched => Changed.Concat(Ended);
    }

    /// <param name="label">The unit of each grid in <paramref name="components"/>; a grid missing or 0 has none.</param>
    internal static Plan Make(
        IEnumerable<IReadOnlyCollection<long>> components,
        IReadOnlyDictionary<long, long> label,
        IReadOnlySet<long> holding
    )
    {
        long LabelOf(long grid) => label.TryGetValue(grid, out long unit) ? unit : 0;
        List<(IReadOnlyCollection<long> Grids, HashSet<long> Units)> parts = components
            .Where(component => component.Count > 0)
            .Select(component =>
                (component, component.Select(LabelOf).Where(unit => unit != 0).ToHashSet())
            )
            .ToList();
        // A unit in a flip or a resume is decided once it is held here again, and so is every unit that shares a
        // component with it, and theirs in turn: none of them changes in this pass.
        HashSet<long> frozen = parts
            .Where(part => part.Units.Any(unit => !holding.Contains(unit)))
            .SelectMany(part => part.Units)
            .ToHashSet();
        for (bool grew = frozen.Count > 0; grew; )
        {
            grew = false;
            foreach (var part in parts)
                if (part.Units.Overlaps(frozen) && !part.Units.IsSubsetOf(frozen))
                {
                    frozen.UnionWith(part.Units);
                    grew = true;
                }
        }
        var keepers = new HashSet<long>(frozen);
        var grids = new Dictionary<long, List<long>>();
        foreach ((IReadOnlyCollection<long> component, HashSet<long> units) in parts)
        {
            if (units.Overlaps(frozen))
                continue;
            long[] roots = units
                .Where(unit => component.Contains(unit) && LabelOf(unit) == unit)
                .ToArray();
            long keeper = roots.Length > 0 ? roots.Min() : component.Min();
            keepers.Add(keeper);
            if (!grids.TryGetValue(keeper, out List<long> list))
                grids[keeper] = list = new List<long>();
            list.AddRange(component);
        }
        var created = new List<long>();
        var changed = new List<long>();
        var units2 = new Dictionary<long, long[]>();
        foreach ((long unit, List<long> now) in grids)
        {
            HashSet<long> before = label
                .Where(pair => pair.Value == unit)
                .Select(pair => pair.Key)
                .ToHashSet();
            bool isNew = !holding.Contains(unit);
            if (isNew)
                created.Add(unit);
            else if (!before.SetEquals(now))
                changed.Add(unit);
            else
                continue;
            units2[unit] = now.OrderBy(id => id).ToArray();
        }
        long[] ended = holding.Where(unit => !keepers.Contains(unit)).OrderBy(x => x).ToArray();
        if (created.Count == 0 && changed.Count == 0 && ended.Length == 0)
            return null;
        return new Plan(
            units2,
            created.OrderBy(x => x).ToArray(),
            changed.OrderBy(x => x).ToArray(),
            ended
        );
    }

    /// <summary>Review finding 5: the units whose grids a part of the plan holds now, the grids' labels before the pass
    /// (the lineage the Registry records). New grids have none.</summary>
    internal static long[] SourcesOf(
        IEnumerable<long> grids,
        IReadOnlyDictionary<long, long> label
    ) =>
        [
            .. grids
                .Select(grid => label.TryGetValue(grid, out long unit) ? unit : 0)
                .Where(unit => unit != 0)
                .Distinct()
                .OrderBy(unit => unit),
        ];

    /// <summary>How far outside a unit's sphere a logged-off body still counts as near it (SE-2940).</summary>
    internal const double BodyReachMeters = 50;

    /// <summary>Review finding 8: a loose entity rides the nearest unit only this close to the unit's sphere: a body
    /// within <see cref="BodyReachMeters"/>, a floating object or bag within <paramref name="looseMeters"/>
    /// (<c>unit.looseMeters</c>). Further out it stays in its partition.</summary>
    internal static bool Adopts(double distance, double radius, bool body, double looseMeters) =>
        distance <= radius + (body ? BodyReachMeters : looseMeters);

    private sealed record Answer(Row[] Created);

    private sealed record Row(long Unit, long Epoch);

    private static readonly System.Text.Json.JsonSerializerOptions AnswerJson = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>The units a regroup created, with their epochs, from the Registry's answer
    /// (<c>{"Created":[{"Unit":..,"Epoch":..}],..}</c>, its property names as the Registry writes them).</summary>
    internal static Dictionary<long, long> CreatedOf(string answer) =>
        (
            System.Text.Json.JsonSerializer.Deserialize<Answer>(answer, AnswerJson)?.Created
            ?? Array.Empty<Row>()
        ).ToDictionary(row => row.Unit, row => row.Epoch);
}
