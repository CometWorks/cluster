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

    /// <summary>The kinds of loose entity the unit pass tells apart.</summary>
    internal enum LooseKind
    {
        /// <summary>A meteor or missile: gone in seconds, never saved.</summary>
        Transient,

        /// <summary>A floating object (ore, components, a dropped tool).</summary>
        Floating,

        /// <summary>An inventory bag: a dead player's items.</summary>
        Bag,

        /// <summary>A logged-off player's body standing on a unit's grid (SE-2940's carrier rule).</summary>
        CarriedBody,

        /// <summary>A logged-off player's body no unit carries: a body alone, SE-2940 saves it on its own.</summary>
        LoneBody,
    }

    /// <summary>What becomes of a loose entity this pass.</summary>
    internal enum LooseRide
    {
        /// <summary>Not saved by anyone (a meteor or missile).</summary>
        Never,

        /// <summary>Rides the nearest unit and is saved with it; the unit's sphere plus <c>unit.looseMeters</c> covers
        /// it.</summary>
        Near,

        /// <summary>Rides the nearest unit at any distance, saved with it; its own position is reported to the Registry
        /// (the unit's far riders) so the voxel reset protects it.</summary>
        Far,

        /// <summary>Held by the node that has it and not saved: a restart or node loss drops it, as the game's floating
        /// object cleanup would.</summary>
        Held,
    }

    /// <summary>
    /// Review finding 8: the rule for a loose entity with the nearest unit simulated on its node at
    /// <paramref name="distance"/> (infinity: the node simulates no unit) from the unit's sphere center. Within the
    /// sphere plus <paramref name="looseMeters"/> a floating object or bag rides the unit. Further out a bag still
    /// rides it, as a far rider; a floating object is held unsaved. A body rides only the unit that carries it
    /// (distance doesn't apply). Nothing here needs a partition.
    /// </summary>
    internal static LooseRide Ride(
        LooseKind kind,
        double distance,
        double radius,
        double looseMeters
    )
    {
        // Review finding 3 (SE-2940's rule): a body rides only the unit CarrierOf names, the one it stands on, which a
        // flip takes it along with and the Registry names as its carrier. Any other body is SE-2940's.
        if (kind == LooseKind.CarriedBody)
            return LooseRide.Near;
        if (kind is LooseKind.Transient or LooseKind.LoneBody)
            return LooseRide.Never;
        if (double.IsInfinity(distance))
            return LooseRide.Held;
        if (distance <= radius + looseMeters)
            return LooseRide.Near;
        return kind == LooseKind.Floating ? LooseRide.Held : LooseRide.Far;
    }

    /// <summary>A unit's far riders as the Registry keeps them: positions rounded to a decimeter, sorted, so the node
    /// reports again only when one appeared, went or moved.</summary>
    internal static double[][] FarRiders(IEnumerable<(double X, double Y, double Z)> positions) =>
        [
            .. positions
                .Select(p => new[] { Math.Round(p.X, 1), Math.Round(p.Y, 1), Math.Round(p.Z, 1) })
                .OrderBy(p => p[0])
                .ThenBy(p => p[1])
                .ThenBy(p => p[2]),
        ];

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
