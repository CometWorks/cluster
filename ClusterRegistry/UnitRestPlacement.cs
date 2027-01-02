namespace ClusterRegistry;

/// <summary>
/// SE-2943 (Viktor's rule): units that rest on each other end up on one node, lock or no lock, so a ship landed on a
/// pad never loads before the pad and falls through it. A node joins grids at rest within <c>unit.restJoinMeters</c>
/// into one unit (SE-2939, <c>GhostGrids.RestJoin</c>), but only grids it simulates: a ship resting on a pad another
/// node simulates stays a unit of its own. Placement closes that gap here, on the boxes and rest flags the owners
/// report (<see cref="UnitPlace"/>) and the parked saves keep (<see cref="UnitRow.GridBoxes"/>). Two units rest on
/// each other by RestJoin's test: a grid box of one within the join gap of a grid box of the other, both at rest. The
/// union of a unit's boxes is only the first filter: ships parked inside a big base's union box but clear of its grids
/// pulled in up to 49 units on one load of a converted live world (SE-2944), the sim speed problem of SE-2913 again.
/// A unit without grid boxes (an older node or row) pairs with none: the union alone would pull in those ships again.
/// </summary>
internal static class UnitRestPlacement
{
    /// <summary>A unit for the rest rule: its node ("" offline), its world box [minX, minY, minZ, maxX, maxY, maxZ] (the
    /// union), each grid's box, whether it is at rest (to a node a loose grid
    /// is, <c>unit.looseMps</c>) and whether it holds a static grid.</summary>
    internal readonly record struct Body(
        long Unit,
        string Node,
        double[] Box,
        double[][] GridBoxes,
        bool AtRest,
        bool Static
    );

    /// <summary>Two units at rest whose boxes are within the join gap: <see cref="Mover"/> goes to
    /// <see cref="Keeper"/>'s node.</summary>
    /// <see cref="Meet"/>: a pair of <see cref="MeetPairs"/>, which rests on nothing.
    /// <see cref="Course"/>: a pair of <see cref="UnitContactCourse.Pairs"/> (SE-3026).
    /// <see cref="Swarm"/>: the mover goes to the node of its swarm of so many units (SE-3476,
    /// <see cref="UnitSwarms"/>); the course is the one with <c>Partner</c>, which may be on a third node.
    internal readonly record struct Pair(
        Body Mover,
        Body Keeper,
        double Gap,
        bool Meet = false,
        Approach? Course = null,
        (int Units, Body Partner)? Swarm = null
    )
    {
        internal bool Split => Mover.Node != Keeper.Node;
    }

    /// <summary>SE-3026: how a pair on a contact course comes together: its closing speed in m/s, the horizon it was
    /// found with, the seconds until the units touch (0 when they may touch already, infinite when they never do)
    /// and the seconds a takeover ordered now may need. <see cref="Late"/> (SE-3029): the units touch before that
    /// takeover is over and fast enough to break, so the mover would start on the keeper's node inside the keeper.
    /// Such a pair waits until the units have passed or stopped. <see cref="AtRest"/>: neither unit moves; they are
    /// parked in contact range of a ship that a player may fly off with (<see cref="UnitContactCourse.Parked"/>).</summary>
    internal readonly record struct Approach(
        double Closing,
        double Seconds,
        double Contact,
        double Takeover,
        bool Late,
        bool AtRest = false
    );

    /// <summary>The gap between two boxes [minX, minY, minZ, maxX, maxY, maxZ]; 0 when they touch or overlap. The same
    /// as the node's <c>UnitRegroupPlanner.BoxGap</c>, which ClusterRegistry does not compile.</summary>
    internal static double BoxGap(double[] a, double[] b)
    {
        double dx = Math.Max(0, Math.Max(a[0] - b[3], b[0] - a[3]));
        double dy = Math.Max(0, Math.Max(a[1] - b[4], b[1] - a[4]));
        double dz = Math.Max(0, Math.Max(a[2] - b[5], b[2] - a[5]));
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>The volume of a unit's grid boxes.</summary>
    private static double Volume(Body body) =>
        body.GridBoxes.Sum(box => (box[3] - box[0]) * (box[4] - box[1]) * (box[5] - box[2]));

    /// <summary>The gap between two units: their nearest grid boxes'. Past the join gap without the pairs once the
    /// unions are.</summary>
    internal static double Gap(Body a, Body b, double join)
    {
        double gap = BoxGap(a.Box, b.Box);
        if (gap > join)
            return gap;
        gap = double.PositiveInfinity;
        foreach (double[] x in a.GridBoxes)
            if (BoxGap(x, b.Box) <= join)
                foreach (double[] y in b.GridBoxes)
                    gap = Math.Min(gap, BoxGap(x, y));
        return gap;
    }

    /// <summary>The keeper of two units resting on each other, the support the other one stays with: the static one if
    /// exactly one holds a static grid, else the one whose grid boxes hold more volume, else the lower unit id.</summary>
    internal static bool Keeps(Body a, Body b) =>
        a.Static != b.Static ? a.Static
        : Volume(a) != Volume(b) ? Volume(a) > Volume(b)
        : a.Unit < b.Unit;

    private static bool Valid(double[]? box, double[][]? grids) =>
        box is { Length: 6 } && grids is { Length: > 0 } && grids.All(x => x is { Length: 6 });

    /// <summary>The grid boxes a node sends after a parked save's profiles (JSON <c>[[minX, ..., maxZ], ...]</c>); null
    /// when they don't parse or a box is not six numbers.</summary>
    internal static double[][]? ParseGridBoxes(byte[] json)
    {
        try
        {
            double[][]? boxes = System.Text.Json.JsonSerializer.Deserialize<double[][]>(json);
            return boxes is { Length: > 0 } && boxes.All(x => x is { Length: 6 }) ? boxes : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Every pair of <paramref name="bodies"/> both at rest with grid boxes within <paramref name="join"/>
    /// meters, nearest first, the keeper of each by <see cref="Keeps"/>. A sweep along X over the unions, so a pass over
    /// many units stays cheap.</summary>
    internal static List<Pair> Pairs(IEnumerable<Body> bodies, double join)
    {
        Body[] sorted =
        [
            .. bodies
                .Where(body => body.AtRest && Valid(body.Box, body.GridBoxes))
                .OrderBy(body => body.Box[0]),
        ];
        var pairs = new List<Pair>();
        for (int i = 0; i < sorted.Length; i++)
        for (int j = i + 1; j < sorted.Length && sorted[j].Box[0] <= sorted[i].Box[3] + join; j++)
        {
            double gap = Gap(sorted[i], sorted[j], join);
            if (gap > join)
                continue;
            (Body keeper, Body mover) = Keeps(sorted[i], sorted[j])
                ? (sorted[i], sorted[j])
                : (sorted[j], sorted[i]);
            pairs.Add(new Pair(mover, keeper, gap));
        }
        return [.. pairs.OrderBy(pair => pair.Gap).ThenBy(pair => pair.Mover.Unit)];
    }

    /// <summary>
    /// SE-3020: players aboard two units of different nodes don't see each other, however the units came to be split
    /// (a rotation, a region move, two players arriving one by one). The pairs to bring together for that:
    /// <paramref name="manned"/> are the loaded units that aren't fast and have a living online body aboard, each with
    /// its sphere [x, y, z, r] and its node's region. Two of them on different nodes of one region whose spheres are
    /// within <paramref name="meters"/> are a pair, the keeper by <see cref="Keeps"/>, so a ship comes to the station's
    /// node. A pinned unit stays and the other one comes to it; two pinned units are the pins' business. A unit that
    /// has such a partner on its own node already stays there: between two stations of two nodes a ship would go back
    /// and forth otherwise. Units join only and nothing here parts them, so a player walking at the edge of the range
    /// moves a unit once.
    /// </summary>
    internal static List<Pair> MeetPairs(
        IReadOnlyList<(Body Body, double[] Sphere, string Region)> manned,
        double meters,
        Func<long, bool> pinned
    )
    {
        // ponytail: every pair is compared; only units with a connected player aboard come here. Sweep along X like
        // Pairs if a base ever has hundreds of them.
        var near = new List<(Body A, Body B, double Gap)>();
        for (int i = 0; i < manned.Count; i++)
        for (int j = i + 1; j < manned.Count; j++)
        {
            (Body a, double[] p, string region) = manned[i];
            (Body b, double[] q, string other) = manned[j];
            double gap =
                Math.Sqrt(
                    (p[0] - q[0]) * (p[0] - q[0])
                        + (p[1] - q[1]) * (p[1] - q[1])
                        + (p[2] - q[2]) * (p[2] - q[2])
                )
                - p[3]
                - q[3];
            if (region == other && gap <= meters)
                near.Add((a, b, Math.Max(0, gap)));
        }
        HashSet<long> met =
        [
            .. near.Where(x => x.A.Node == x.B.Node).SelectMany(x => new[] { x.A.Unit, x.B.Unit }),
        ];
        var pairs = new List<Pair>();
        foreach ((Body a, Body b, double gap) in near.Where(x => x.A.Node != x.B.Node))
        {
            (Body keeper, Body mover) = Keeps(a, b) ? (a, b) : (b, a);
            if (pinned(mover.Unit))
                (keeper, mover) = (mover, keeper);
            if (!pinned(mover.Unit) && !met.Contains(mover.Unit))
                pairs.Add(new Pair(mover, keeper, gap, true));
        }
        return [.. pairs.OrderBy(pair => pair.Gap).ThenBy(pair => pair.Mover.Unit)];
    }

    /// <summary>The pairs on different nodes to bring together this pass, nearest first: each unit moves once, and a
    /// unit that moves keeps none (a pair whose keeper moves waits for the next pass, which sees it on its new
    /// node).</summary>
    internal static List<Pair> Moves(IEnumerable<Pair> pairs)
    {
        var moving = new HashSet<long>();
        var kept = new HashSet<long>();
        var moves = new List<Pair>();
        foreach (Pair pair in pairs.Where(pair => pair.Split))
        {
            if (moving.Contains(pair.Mover.Unit) || kept.Contains(pair.Mover.Unit))
                continue;
            if (moving.Contains(pair.Keeper.Unit))
                continue;
            moving.Add(pair.Mover.Unit);
            kept.Add(pair.Keeper.Unit);
            moves.Add(pair);
        }
        return moves;
    }

    /// <summary>
    /// The grant that brings <paramref name="pair"/> together, or a wait (<see cref="DirectGateway.UnitMove.None"/>
    /// with the reason): while a grant, unload or probe of either unit is in flight (<paramref name="busy"/>), while the
    /// keeper's node retires (its drain moves the keeper first), or while either node is cut off in a link-loss window
    /// (<paramref name="held"/>). The pacer still limits the grants per node.
    /// </summary>
    internal static DirectGateway.UnitDecision Decide(
        Pair pair,
        Func<long, bool> busy,
        ISet<string> retiring,
        IReadOnlySet<string> held
    )
    {
        Body partner = pair.Swarm?.Partner ?? pair.Keeper;
        string why =
            pair.Course is { AtRest: true }
                ? $"parked {pair.Gap:F0} m from unit {pair.Keeper.Unit} on {pair.Keeper.Node}: a ship in their contact "
                    + "range has a player aboard or beside it"
            : pair.Course is var (closing, seconds, contact, takeover, _, _)
                ? $"on a contact course with unit {partner.Unit} on {partner.Node} (gap {pair.Gap:F0} m, "
                    + $"closing {closing:F0} m/s, horizon {seconds:0.#} s"
                    + (
                        !double.IsFinite(contact) ? ")"
                        : contact <= 0
                            ? ", may touch already: the node holds the takeover while blocks touch)"
                        : $", contact in {contact:F1} s, takeover within {takeover:F1} s"
                            + (contact < takeover ? ", slow enough to bump)" : ")")
                    )
                    + (
                        pair.Swarm is var (units, _)
                            ? $"; a swarm of {units} units comes together on {pair.Keeper.Node}"
                            : ""
                    )
            : pair.Meet
                ? $"its player meets the player aboard unit {pair.Keeper.Unit} on {pair.Keeper.Node} ({pair.Gap:F0} m)"
            : $"rests on unit {pair.Keeper.Unit} on {pair.Keeper.Node} ({pair.Gap:F1} m)";
        if (busy(pair.Mover.Unit) || busy(pair.Keeper.Unit))
            return new DirectGateway.UnitDecision(
                DirectGateway.UnitMove.None,
                Why: why + ", waits for a move in flight"
            );
        if (retiring.Contains(pair.Keeper.Node))
            return new DirectGateway.UnitDecision(
                DirectGateway.UnitMove.None,
                Why: why + ", waits: that node retires"
            );
        if (held.Contains(pair.Keeper.Node) || held.Contains(pair.Mover.Node))
            return new DirectGateway.UnitDecision(
                DirectGateway.UnitMove.None,
                Why: why + ", waits: a node is cut off"
            );
        return new DirectGateway.UnitDecision(DirectGateway.UnitMove.Grant, pair.Keeper.Node, why);
    }

    /// <summary>
    /// The offline units to load with <paramref name="loaded"/> in the same pass, onto the same node: its direct
    /// supports (the units it rests on, the keepers by <see cref="Keeps"/>) before it, static and bigger first, and the
    /// units resting directly on it after it. Only direct neighbors: a unit resting on a support is not pulled in, so a
    /// station touching many small grids loads with those alone, never with their neighbors (SE-2913 saw 173 units around
    /// one Moon station). Grid boxes only: a sphere or the union box of a big base overlaps far too many units. At most
    /// <paramref name="max"/> come along (<c>unit.restPullMax</c>), the nearest; <c>Dropped</c> counts the rest. A row
    /// without grid boxes pulls in nothing. An unknown rest flag (<see cref="UnitRow.AtRest"/> null) counts as at rest.
    /// </summary>
    internal static (long[] Supports, long[] Riders, int Dropped) Neighbors(
        Body loaded,
        IEnumerable<Body> offline,
        double join,
        int max
    )
    {
        if (!loaded.AtRest || !Valid(loaded.Box, loaded.GridBoxes))
            return ([], [], 0);
        var all = offline
            .Where(body =>
                body.Unit != loaded.Unit && body.AtRest && Valid(body.Box, body.GridBoxes)
            )
            .Select(body => (Body: body, Gap: Gap(body, loaded, join)))
            .Where(x => x.Gap <= join)
            .OrderBy(x => x.Gap)
            .ThenBy(x => x.Body.Unit)
            .ToList();
        var near = all.Take(Math.Max(0, max)).Select(x => x.Body).ToList();
        return (
            [
                .. near.Where(body => Keeps(body, loaded))
                    .OrderByDescending(body => body.Static)
                    .ThenByDescending(Volume)
                    .ThenBy(body => body.Unit)
                    .Select(body => body.Unit),
            ],
            [
                .. near.Where(body => !Keeps(body, loaded))
                    .OrderBy(body => body.Unit)
                    .Select(body => body.Unit),
            ],
            all.Count - near.Count
        );
    }

    /// <summary>An offline row as a <see cref="Body"/>; null without its boxes.</summary>
    internal static Body? OfflineBody(UnitRow row) =>
        row.Offline && Valid(row.Box, row.GridBoxes)
            ? new Body(row.Unit, "", row.Box!, row.GridBoxes!, row.AtRest ?? true, row.Static)
            : null;

    /// <summary>A simulated unit as a <see cref="Body"/> from its owner's report; null without its boxes.</summary>
    internal static Body? PlacedBody(UnitRow row, UnitPlace? place) =>
        !row.Offline && place is { } at && Valid(at.Box, at.GridBoxes)
            ? new Body(row.Unit, row.Owner.Node, at.Box!, at.GridBoxes!, at.AtRest, at.Static)
            : null;
}
