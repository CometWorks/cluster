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
/// </summary>
internal static class UnitContactCourse
{
    /// <summary>A unit for the contact rule: its sphere [x, y, z, r], whether it moves (at the rest speed or faster),
    /// its velocity [x, y, z] in m/s (zero at rest, null while it moves and its heading is not known yet), its
    /// node's region and how many seconds old its place may be.</summary>
    internal readonly record struct Craft(
        UnitRestPlacement.Body Body,
        double[] Sphere,
        double[]? Velocity,
        bool Moving,
        string Region,
        double Age = 0
    );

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

    /// <summary>
    /// Whether <paramref name="a"/> and <paramref name="b"/> are on a contact course, with the gap between their
    /// spheres and their closing speed (negative when they part). One of them has to move, and a moving one needs a
    /// heading: a unit seen for the first time is judged a pass later, since nothing says whether it flies at the
    /// other one. Within
    /// <paramref name="meters"/> they are, whatever their headings. Farther apart they are when the gap is at most the
    /// closing speed times <paramref name="seconds"/> and the spheres come within <paramref name="meters"/> at the
    /// closest point of approach, so a ship flying past at a distance is left alone. A pilot can still turn in: the
    /// miss distance may be larger by what a sideways acceleration of <paramref name="steer"/> m/s2 covers until the
    /// closest approach (t * t * steer / 2), so a ship that can reach the other one that way is a pair as early as
    /// one flying straight at it. The closing speed counts up to <paramref name="top"/>, twice the world's top
    /// speed, which bounds the distance a wrong report can pair units at.
    /// </summary>
    internal static (double Gap, double Closing)? Course(
        Craft a,
        Craft b,
        double meters,
        double seconds,
        double steer = 0,
        double top = double.MaxValue
    )
    {
        if (!a.Moving && !b.Moving || a.Velocity == null || b.Velocity == null)
            return null;
        double x = b.Sphere[0] - a.Sphere[0],
            y = b.Sphere[1] - a.Sphere[1],
            z = b.Sphere[2] - a.Sphere[2];
        double reach = a.Sphere[3] + b.Sphere[3];
        double distance = Math.Sqrt(x * x + y * y + z * z);
        double gap = distance - reach;
        // The velocity of b as a sees it.
        double vx = b.Velocity[0] - a.Velocity[0],
            vy = b.Velocity[1] - a.Velocity[1],
            vz = b.Velocity[2] - a.Velocity[2];
        double approach = -(x * vx + y * vy + z * vz);
        double closing = Math.Min(distance > 0 ? approach / distance : 0, top);
        if (gap <= meters)
            return (Math.Max(0, gap), closing);
        if (closing <= 0 || gap > closing * seconds)
            return null;
        double time = approach / (vx * vx + vy * vy + vz * vz);
        double nx = x + vx * time,
            ny = y + vy * time,
            nz = z + vz * time;
        double turn = Math.Min(time, seconds);
        return Math.Sqrt(nx * nx + ny * ny + nz * nz) - reach <= meters + steer * turn * turn / 2
            ? (gap, closing)
            : null;
    }

    /// <summary>Every pair of <paramref name="crafts"/> of one region on a contact course, on one node or two, the
    /// soonest contact first. The keeper is the one of the rest rule (<see cref="UnitRestPlacement.Keeps"/>): the
    /// static one, else the bigger one, else the lower id. Each pair carries the seconds until its spheres touch at
    /// the closing speed and the seconds a takeover ordered now may need: <paramref name="takeover"/> plus the age
    /// of the older place, since the units have come that much closer than their places say
    /// (<see cref="UnitRestPlacement.Pair.Late"/>).</summary>
    internal static List<UnitRestPlacement.Pair> Pairs(
        IReadOnlyList<Craft> crafts,
        double meters,
        double seconds,
        double steer = 0,
        double top = double.MaxValue,
        double takeover = 0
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
            if (i == j || b.Moving && j < i || a.Region != b.Region)
                continue;
            if (Course(a, b, meters, seconds, steer, top) is not var (gap, closing))
                continue;
            (Craft keeper, Craft mover) = UnitRestPlacement.Keeps(a.Body, b.Body) ? (a, b) : (b, a);
            pairs.Add(
                (
                    new UnitRestPlacement.Pair(
                        mover.Body,
                        keeper.Body,
                        gap,
                        Course: (
                            closing,
                            seconds,
                            closing > 0 ? Math.Max(0, gap) / closing : double.PositiveInfinity,
                            takeover + Math.Max(a.Age, b.Age)
                        )
                    ),
                    gap <= meters ? 0 : gap / closing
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
        ];
    }
}
