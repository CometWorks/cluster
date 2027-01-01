namespace ClusterRegistry;

/// <summary>
/// SE-3026: two units simulated by different nodes are ghosts to each other: they pass through each other and can't
/// dock, grind or weld. Placement brings two units on a contact course onto one node before they touch
/// (Docs/GhostGrids.md, "Placement"). Two units are on a contact course when at least one of them moves and either
/// the gap between their bounding spheres is within the contact range, or they close in, reach each other within the
/// horizon at their closing speed and pass within the contact range at their closest approach, or near enough to
/// it for a pilot to turn in.
/// The owners report a unit's sphere and speed once a second, without a heading. Placement takes the heading from the
/// unit's last two places (<see cref="Heading"/>), which changes no report.
///
/// Units at rest come together too when a ship among them may fly off at any moment (<see cref="Parked"/>): from
/// 12 m away a ship reaches a connector sooner than a takeover ordered at its first movement is over.
/// </summary>
internal static class UnitContactCourse
{
    /// <summary>A unit for the contact rule: its sphere [x, y, z, r], whether it moves (at the rest speed or faster),
    /// its velocity [x, y, z] in m/s (zero at rest, null while it moves and its heading is not known yet), its
    /// node's region, how many seconds old its place may be, its reported speed in m/s and how many connected
    /// players are aboard. Its body holds its boxes: each grid's while it rests, their union while it moves, none
    /// when the owner sent none. <see cref="Crewed"/>: a ship (no static grid) that a player of its node is aboard
    /// or beside, on foot within the contact range, so it may fly off at any moment. <see cref="StaysHome"/>: a unit at
    /// home that stays there (SE-3063), so the other one of a pair of two regions comes to it.
    /// <see cref="Manned"/>: a player is aboard, bots included. <see cref="Held"/>: a pin or a summons keeps it on its
    /// node.</summary>
    internal readonly record struct Craft(
        UnitRestPlacement.Body Body,
        double[] Sphere,
        double[]? Velocity,
        bool Moving,
        string Region,
        double Age = 0,
        double Speed = 0,
        int Players = 0,
        bool Crewed = false,
        bool StaysHome = false,
        bool Manned = false,
        bool Held = false
    );

    /// <summary>The keeper of a pair of two regions. The mover's players play across the region link from then on,
    /// so after the static one (a station never moves) the unit with more players aboard keeps, then the rest
    /// rule's keeper (<see cref="UnitRestPlacement.Keeps"/>): the bigger one, else the lower id. Like the rest rule
    /// it ranks units one by one, whatever the pair, so three units near each other end on the node of the same
    /// one. The region tier uses it too (<c>DirectGateway.RegionMoveWaitsFor</c>).</summary>
    internal static bool KeepsAcross(
        UnitRestPlacement.Body a,
        int playersA,
        UnitRestPlacement.Body b,
        int playersB
    ) =>
        a.Static == b.Static && playersA != playersB
            ? playersA > playersB
            : UnitRestPlacement.Keeps(a, b);

    /// <summary>Whether <paramref name="a"/> keeps its node and <paramref name="b"/> comes to it: the rest rule's
    /// keeper in a region; between two regions the one that stays home, else <see cref="KeepsAcross"/>. A player's ship
    /// at <paramref name="pass"/> m/s or more takes no slower unit along (SE-3055), however small that one is: the ship
    /// goes to its node, unless the ship is held on its own. 0: size alone counts.</summary>
    internal static bool Keeps(Craft a, Craft b, double pass = 0) =>
        a.Region != b.Region && a.StaysHome != b.StaysHome ? a.StaysHome
        : Passes(b, a, pass) && !b.Held ? true
        : Passes(a, b, pass) && !a.Held ? false
        : a.Region == b.Region ? UnitRestPlacement.Keeps(a.Body, b.Body)
        : KeepsAcross(a.Body, a.Players, b.Body, b.Players);

    private static bool Passes(Craft ship, Craft other, double pass) =>
        pass > 0 && ship.Manned && ship.Speed >= pass && other.Speed < pass;

    /// <summary>The direction a unit moves in, from its place at the last pass (<paramref name="seen"/>, with the
    /// heading known then) to <paramref name="at"/>; null on first sight. A place that did not change is the same
    /// measurement read again (the passes and the heartbeats both run once a second), so the heading stays.</summary>
    internal static double[]? Heading((double[] At, double[]? Heading)? seen, double[] at)
    {
        if (seen is not { } last)
            return null;
        double[] step = [at[0] - last.At[0], at[1] - last.At[1], at[2] - last.At[2]];
        double moved = Math.Sqrt(step[0] * step[0] + step[1] * step[1] + step[2] * step[2]);
        return moved < 0.01 ? last.Heading : [step[0] / moved, step[1] / moved, step[2] / moved];
    }

    /// <summary>Seconds until box <paramref name="b"/>, moving at (vx, vy, vz) m/s as box <paramref name="a"/> sees
    /// it, touches <paramref name="a"/> on a straight course: 0 when they overlap now, infinite when it never does.
    /// Boxes are [minX, minY, minZ, maxX, maxY, maxZ] along the world's axes.</summary>
    internal static double BoxContact(double[] a, double[] b, double vx, double vy, double vz)
    {
        double enter = 0,
            exit = double.PositiveInfinity;
        for (int axis = 0; axis < 3; axis++)
        {
            double v =
                axis == 0 ? vx
                : axis == 1 ? vy
                : vz;
            // They overlap along this axis while b has moved between lo and hi.
            double lo = a[axis] - b[axis + 3],
                hi = a[axis + 3] - b[axis];
            if (v == 0)
            {
                if (lo > 0 || hi < 0)
                    return double.PositiveInfinity;
                continue;
            }
            enter = Math.Max(enter, Math.Min(lo / v, hi / v));
            exit = Math.Min(exit, Math.Max(lo / v, hi / v));
        }
        return enter <= exit ? enter : double.PositiveInfinity;
    }

    /// <summary>
    /// Whether <paramref name="a"/> and <paramref name="b"/> are on a contact course, with the gap between their
    /// spheres, their closing speed (negative when they part) and the seconds until they touch. One of them has to
    /// move. A unit seen for the first time has no heading yet and counts as flying straight at the other one at its
    /// reported speed, the most it can close in at. Within
    /// <paramref name="meters"/> they are, whatever their headings. Farther apart they are when the gap is at most the
    /// closing speed times <paramref name="seconds"/> and the spheres come within <paramref name="meters"/> at the
    /// closest point of approach, so a ship flying past at a distance is left alone. A pilot can still turn in: the
    /// miss distance may be larger by what a sideways acceleration of <paramref name="steer"/> m/s2 covers until the
    /// closest approach (t * t * steer / 2), so a ship that can reach the other one that way is a pair as early as
    /// one flying straight at it. The closing speed counts up to <paramref name="top"/>, twice the world's top
    /// speed, which bounds the distance a wrong report can pair units at.
    ///
    /// A player's ship at <paramref name="pass"/> m/s or more takes no slower unit to its node (SE-3055), so the two are a
    /// pair whatever the ship's heading while it can turn in within <paramref name="seconds"/>: at the gap the contact
    /// range and the steering cover by then, and not beyond what it flies in that time. 0: no such pairs.
    ///
    /// The seconds until they touch come from the best shape the owners report: the boxes on straight courses
    /// (<see cref="BoxContact"/>, 0 when two overlap now). Without boxes it is the spheres' gap over the closing
    /// speed, and 0 when the spheres overlap, since a sphere says nothing about what is inside it.
    /// </summary>
    internal static (double Gap, double Closing, double Contact)? Course(
        Craft a,
        Craft b,
        double meters,
        double seconds,
        double steer = 0,
        double top = double.MaxValue,
        double pass = 0
    )
    {
        if (!a.Moving && !b.Moving)
            return null;
        double x = b.Sphere[0] - a.Sphere[0],
            y = b.Sphere[1] - a.Sphere[1],
            z = b.Sphere[2] - a.Sphere[2];
        double reach = a.Sphere[3] + b.Sphere[3];
        double distance = Math.Sqrt(x * x + y * y + z * z);
        double gap = distance - reach;
        double aim = distance > 0 ? 1 / distance : 0;
        double[] va = a.Velocity ?? [x * aim * a.Speed, y * aim * a.Speed, z * aim * a.Speed],
            vb = b.Velocity ?? [-x * aim * b.Speed, -y * aim * b.Speed, -z * aim * b.Speed];
        // The velocity of b as a sees it.
        double vx = vb[0] - va[0],
            vy = vb[1] - va[1],
            vz = vb[2] - va[2];
        double approach = -(x * vx + y * vy + z * vz);
        double closing = Math.Min(approach * aim, top);
        double Contact()
        {
            if (a.Body.GridBoxes.Length == 0 || b.Body.GridBoxes.Length == 0)
                return gap <= 0 ? 0
                    : closing > 0 ? gap / closing
                    : double.PositiveInfinity;
            double contact = double.PositiveInfinity;
            foreach (double[] boxA in a.Body.GridBoxes)
            foreach (double[] boxB in b.Body.GridBoxes)
                contact = Math.Min(contact, BoxContact(boxA, boxB, vx, vy, vz));
            return contact;
        }
        if (gap <= meters)
            return (Math.Max(0, gap), closing, Contact());
        bool TurnsIn(Craft ship, Craft other) =>
            Passes(ship, other, pass)
            && gap <= Math.Min(meters + steer * seconds * seconds / 2, ship.Speed * seconds);
        if (TurnsIn(a, b) || TurnsIn(b, a))
            return (gap, closing, Contact());
        if (closing <= 0 || gap > closing * seconds)
            return null;
        double time = approach / (vx * vx + vy * vy + vz * vz);
        double nx = x + vx * time,
            ny = y + vy * time,
            nz = z + vz * time;
        double turn = Math.Min(time, seconds);
        return Math.Sqrt(nx * nx + ny * ny + nz * nz) - reach <= meters + steer * turn * turn / 2
            ? (gap, closing, Contact())
            : null;
    }

    /// <summary>Every pair of <paramref name="crafts"/> on a contact course, on one node or two, the soonest contact
    /// first, with its keeper (<see cref="Keeps"/>). A pair of two regions counts only with
    /// <paramref name="regionSeconds"/> above 0, which is its horizon in place of <paramref name="seconds"/>, and
    /// <paramref name="regionTakeover"/> is its takeover time in place of <paramref name="takeover"/>: a takeover
    /// across the region link takes longer, so such a pair has to be seen from farther away.
    ///
    /// A pair is late (<see cref="UnitRestPlacement.Approach.Late"/>, SE-3029) when its boxes show that it touches
    /// before a takeover ordered now can be over, <paramref name="takeover"/> seconds plus the age of the older
    /// place (the units have come that much closer than their places say), and it closes in at
    /// <paramref name="wait"/> m/s or faster. Slower than that a takeover that comes late is an ordinary bump, and
    /// a ship creeping at a pad inside a station's sphere has to get there. Boxes that overlap now are not late
    /// either: only the node can tell whether the blocks inside them touch.</summary>
    internal static List<UnitRestPlacement.Pair> Pairs(
        IReadOnlyList<Craft> crafts,
        double meters,
        double seconds,
        double steer = 0,
        double top = double.MaxValue,
        double takeover = 0,
        double wait = 0,
        double regionSeconds = 0,
        double regionTakeover = 0,
        bool atRest = false,
        Func<Craft, Craft, bool>? anchored = null,
        double pass = 0
    )
    {
        // ponytail: every moving unit is compared with every loaded unit. A sweep along X, like
        // UnitRestPlacement.Pairs, if a world ever has hundreds of units moving at once.
        var pairs = new List<(UnitRestPlacement.Pair Pair, double Seconds)>();
        for (int i = 0; i < crafts.Count; i++)
        for (int j = 0; crafts[i].Moving && j < crafts.Count; j++)
        {
            Craft a = crafts[i],
                b = crafts[j];
            // Two moving units meet twice in this loop: the lower index takes the pair.
            bool regions = a.Region != b.Region;
            if (i == j || b.Moving && j < i || regions && regionSeconds <= 0)
                continue;
            double horizon = regions ? regionSeconds : seconds;
            if (Course(a, b, meters, horizon, steer, top, pass) is not var (gap, closing, contact))
                continue;
            (Craft keeper, Craft mover) = Keeps(a, b, pass) ? (a, b) : (b, a);
            double within = (regions ? regionTakeover : takeover) + Math.Max(a.Age, b.Age);
            pairs.Add(
                (
                    new UnitRestPlacement.Pair(
                        mover.Body,
                        keeper.Body,
                        gap,
                        Course: new(
                            closing,
                            horizon,
                            contact,
                            within,
                            closing >= wait && contact > 0 && contact < within
                        )
                    ),
                    // A ship that isn't closing in may still turn in at its own speed.
                    gap <= meters
                        ? 0
                        : gap / (closing > 0 ? closing : Math.Max(a.Speed, b.Speed))
                )
            );
        }
        return
        [
            .. pairs
                .OrderBy(x => x.Seconds)
                .ThenBy(x => x.Pair.Gap)
                .ThenBy(x => x.Pair.Mover.Unit)
                .Select(x => x.Pair),
            // No contact is due for units at rest: they come after every pair that moves.
            .. atRest ? Parked(crafts, meters, regionSeconds > 0, anchored) : [],
        ];
    }

    /// <summary>The gap between two units at rest: between their nearest grid boxes where both report them, as the
    /// rest rule measures it (a sphere around a long station holds far more than the station), else between their
    /// spheres. Beyond <paramref name="meters"/> the answer is only that it is beyond.</summary>
    internal static double RestGap(Craft a, Craft b, double meters)
    {
        if (
            a.Body is { Box.Length: 6, GridBoxes.Length: > 0 }
            && b.Body is { Box.Length: 6, GridBoxes.Length: > 0 }
        )
            return UnitRestPlacement.Gap(a.Body, b.Body, meters);
        double x = b.Sphere[0] - a.Sphere[0],
            y = b.Sphere[1] - a.Sphere[1],
            z = b.Sphere[2] - a.Sphere[2];
        return Math.Sqrt(x * x + y * y + z * z) - a.Sphere[3] - b.Sphere[3];
    }

    /// <summary>
    /// The pairs of units at rest to bring together, on one node or two. A crewed ship (<see cref="Craft.Crewed"/>)
    /// may fly off at any moment, and a takeover ordered at its first movement comes too late for what is within a
    /// few seconds of it: the test flight that found this started 12 m from a connector at 3 m/s and went through
    /// the station. So a crewed ship at rest and every unit at rest within <paramref name="meters"/> of it
    /// (<see cref="RestGap"/>) belong on one node before anything moves.
    ///
    /// In a region such links chain: a ship between two stations of two nodes has to be able to dock at either, so
    /// all units linked to each other form a group, and each of them comes to the node of the group's keeper, the
    /// first by the rest rule's rank (<see cref="UnitRestPlacement.Keeps"/>). The rank orders units one by one, so
    /// a group has one keeper whoever joins it, and no unit goes back and forth.
    ///
    /// Between two regions (<paramref name="regions"/>: such pairs are on) a link is a pair of its own, with the
    /// keeper of a pair of two regions (<see cref="KeepsAcross"/>), and only where <paramref name="anchored"/> says
    /// that a player who stays is at that keeper. The region tier would take the mover home from any other unit
    /// (<c>DirectGateway.RegionMoveWaitsFor</c>), and the pair would bring it back. Such a pair stays on two nodes
    /// until the ship moves, unless the nearest-player rule brings the unit over.
    /// </summary>
    internal static List<UnitRestPlacement.Pair> Parked(
        IReadOnlyList<Craft> crafts,
        double meters,
        bool regions = false,
        Func<Craft, Craft, bool>? anchored = null
    )
    {
        static UnitRestPlacement.Pair Pair(Craft mover, Craft keeper) =>
            new(
                mover.Body,
                keeper.Body,
                Math.Max(0, RestGap(mover, keeper, double.MaxValue)),
                Course: new(0, 0, double.PositiveInfinity, 0, false, AtRest: true)
            );
        // ponytail: every crewed ship at rest is compared with every unit at rest; a sweep along X if a world
        // ever has hundreds of crewed ships parked at once.
        int[] group = [.. Enumerable.Range(0, crafts.Count)];
        int Find(int i)
        {
            while (group[i] != i)
                i = group[i] = group[group[i]];
            return i;
        }
        var pairs = new List<UnitRestPlacement.Pair>();
        for (int i = 0; i < crafts.Count; i++)
        for (int j = 0; crafts[i] is { Crewed: true, Moving: false } && j < crafts.Count; j++)
        {
            Craft a = crafts[i],
                b = crafts[j];
            // Two crewed ships meet twice in this loop: the lower index takes the link.
            if (i == j || b.Moving || b.Crewed && j < i || RestGap(a, b, meters) > meters)
                continue;
            if (a.Region == b.Region)
                group[Find(i)] = Find(j);
            else if (regions)
            {
                (Craft keeper, Craft mover) = Keeps(a, b) ? (a, b) : (b, a);
                if (anchored?.Invoke(keeper, mover) != false)
                    pairs.Add(Pair(mover, keeper));
            }
        }
        foreach (
            int[] members in Enumerable
                .Range(0, crafts.Count)
                .GroupBy(Find)
                .Where(x => x.Count() > 1)
                .Select(x => x.ToArray())
        )
        {
            Craft keeper = members
                .Select(i => crafts[i])
                .Aggregate(
                    (best, next) => UnitRestPlacement.Keeps(best.Body, next.Body) ? best : next
                );
            pairs.AddRange(
                members
                    .Where(i => crafts[i].Body.Unit != keeper.Body.Unit)
                    .Select(i => Pair(crafts[i], keeper))
            );
        }
        return [.. pairs.OrderBy(pair => pair.Gap).ThenBy(pair => pair.Mover.Unit)];
    }
}
