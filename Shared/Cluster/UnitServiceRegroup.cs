using System;
using System.Collections.Generic;
using System.Linq;

namespace ClusterPlugin;

/// <summary>
/// SE-2939: the decision of the node's unit pass, without the game: the UnitLifecycle model's <c>Regroup</c>
/// (Models/GhostFlip/UnitLifecycle.tla). It takes the node's grids as connected components (physical groups), the unit
/// each grid counts in (0 for a new grid), and the units the node holds: owns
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

    /// <summary>The grids a unit's last state here is made of: those found through its root grid, or, when the root is
    /// gone and no unit pass gave the others a unit yet, what is left of the grids it counts (SE-2947, SE-2968). They
    /// are saved under this unit, and the first pass after the next load gives them a unit of their own.</summary>
    internal static List<T> LastGrids<T>(
        List<T> throughRoot,
        IEnumerable<long> counted,
        Func<long, T> live
    )
        where T : class =>
        throughRoot.Count > 0
            ? throughRoot
            : counted.Select(live).Where(grid => grid != null).ToList();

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

    /// <summary>SE-2994: the game closed every grid the node counted in <paramref name="unit"/> (ground down,
    /// deleted, stored, merged away), so the unit's end is real: <paramref name="closedIn"/> gives the unit a grid
    /// counted in when the game closed it, 0 for a grid it never saw close. A grid gone any other way (a close the
    /// cluster made, or one nobody saw) leaves the end to the Registry's end guard.</summary>
    internal static bool ClosedByGame(
        long unit,
        IReadOnlyCollection<long> counted,
        Func<long, long> closedIn
    ) => counted.Count > 0 && counted.All(grid => closedIn(grid) == unit);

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

    /// <summary>
    /// SE-2939 (Viktor): a grid resting on another one is in the same unit, lock or no lock, so a ship on a pad loads
    /// with the pad (UnitLifecycle's RestGroups and Hysteresis). Two grids of different components are linked when
    /// both are at rest within <paramref name="joinMeters"/> of each other (their boxes' gap), or when they are already
    /// in one unit and within <paramref name="leaveMeters"/>: a ship lifting off, or a rover rolling across a pad that
    /// stopped on it once, stays with the unit until it is that far away, and a unit loaded from its save stays whole.
    /// A grid passing by without stopping never joins, unless it is loose (<see cref="Loose"/>), which counts as at rest.
    /// </summary>
    internal static bool RestLinked(
        double gap,
        bool aAtRest,
        bool bAtRest,
        long aUnit,
        long bUnit,
        double joinMeters,
        double leaveMeters
    ) =>
        (aAtRest && bAtRest && gap <= joinMeters)
        || (aUnit != 0 && aUnit == bUnit && gap <= leaveMeters);

    /// <summary>DIS-0296: whether a moving grid counts as at rest for <see cref="RestLinked"/>: gravity pulls it, it is
    /// slower than <paramref name="looseMps"/> (0: none counts) and neither thrusters, wheels nor a pilot move it
    /// (<paramref name="driven"/>, asked last, since it looks through the grid's blocks).</summary>
    internal static bool Loose(double speed, double looseMps, double gravity, Func<bool> driven) =>
        speed < looseMps && gravity > 0.1 && !driven();

    /// <summary>DIS-0296: how long loose grids wait to join after a regroup that took <paramref name="captureMs"/> of the
    /// game thread: pieces that keep coming cost about 2% of it, and none waits longer than 10 s.</summary>
    internal static long LooseJoinPauseMs(double captureMs) =>
        (long)Math.Min(10_000, 50 * captureMs);

    /// <summary>The gap between two axis-aligned boxes given as min and max corners; 0 when they touch or
    /// overlap.</summary>
    internal static double BoxGap(
        (double X, double Y, double Z) aMin,
        (double X, double Y, double Z) aMax,
        (double X, double Y, double Z) bMin,
        (double X, double Y, double Z) bMax
    )
    {
        double dx = Math.Max(0, Math.Max(aMin.X - bMax.X, bMin.X - aMax.X));
        double dy = Math.Max(0, Math.Max(aMin.Y - bMax.Y, bMin.Y - aMax.Y));
        double dz = Math.Max(0, Math.Max(aMin.Z - bMax.Z, bMin.Z - aMax.Z));
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>The components joined along <paramref name="links"/> (pairs of grids), each grid once.</summary>
    internal static List<IReadOnlyCollection<long>> Join(
        IEnumerable<IReadOnlyCollection<long>> components,
        IEnumerable<(long A, long B)> links
    )
    {
        Dictionary<long, long> parent = new Dictionary<long, long>();
        long Find(long x)
        {
            while (parent[x] != x)
                x = parent[x] = parent[parent[x]];
            return x;
        }
        foreach (IReadOnlyCollection<long> component in components)
        {
            long first = 0;
            foreach (long grid in component)
            {
                parent.TryAdd(grid, grid);
                if (first == 0)
                    first = grid;
                else
                    parent[Find(grid)] = Find(first);
            }
        }
        foreach ((long a, long b) in links)
            if (parent.ContainsKey(a) && parent.ContainsKey(b))
                parent[Find(a)] = Find(b);
        return
        [
            .. parent
                .Keys.GroupBy(Find)
                .Select(group => (IReadOnlyCollection<long>)group.OrderBy(x => x).ToArray()),
        ];
    }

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

        /// <summary>Rides the nearest unit and is saved with it.</summary>
        Near,

        /// <summary>Rides the nearest unit at any distance, saved with it.</summary>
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

    /// <summary>
    /// SE-3072: whether a floating object or bag goes along when a unit leaves for another node. What lies in the unit's
    /// own boxes does. Elsewhere it goes when the unit is the nearest one here, unless a player who stays is nearer to it
    /// than every player who goes, within <paramref name="reach"/>. Distances are to the boxes; infinity: there is none.
    /// </summary>
    internal static bool GoesAlong(
        double toUnit,
        double toOtherUnits,
        double toPlayersGoing,
        double toPlayersStaying,
        double reach
    ) =>
        toUnit <= 0
        || toUnit < toOtherUnits
            && (toPlayersStaying > reach || toPlayersGoing <= toPlayersStaying);

    /// <summary>SE-3227: whether the Registry needs the entity's own position (the unit's riders), so that the voxel reset
    /// keeps its distance from it: a bag outside the unit's sphere. Loose ore holds no reset back (SE-2728).</summary>
    internal static bool IsRider(LooseKind kind, double distance, double radius) =>
        kind == LooseKind.Bag && distance > radius;

    /// <summary>A unit's riders as the Registry keeps them: positions rounded to a decimeter, sorted, so the node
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
