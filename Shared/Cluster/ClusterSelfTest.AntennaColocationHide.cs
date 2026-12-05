using System.Collections.Generic;
using VRageMath;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// SE-2294 (octahedron-test 2026-12-05): the proxy of a drone's antenna kept its HUD marker 116.5 m from Viktor while
    /// the drone stayed on another node, co-location blocked on both sides. A proxy inside the co-location zone of this
    /// node's content closes after the grace and comes back once it leaves; a passing or arriving one never closes.
    /// </summary>
    private static void AntennaColocationHide()
    {
        // This node holds one partition: a sphere of radius 1000 m at the origin. SyncDistance 3000 m.
        static double Distance(Vector3D point) => System.Math.Max(0, point.Length() - 1000);
        var since = new Dictionary<long, double>();
        (long, Vector3D)[] Pass(params (long, double)[] antennas)
        {
            var list = new List<(long, Vector3D)>();
            foreach ((long id, double x) in antennas)
                list.Add((id, new Vector3D(x, 0, 0)));
            return list.ToArray();
        }
        HashSet<long> Hidden(double now, params (long, double)[] antennas) =>
            AntennaGraphService.ColocationHidden(
                Pass(antennas),
                Distance,
                3000,
                30_000,
                now,
                since
            );

        // The drone 1116.5 m from the centre (116.5 m off the sphere) and a ship 20 km away.
        Assert(Hidden(0, (1, 1116.5), (2, 20_000)).Count == 0, "nothing hidden inside the grace");
        Assert(Hidden(29_000, (1, 1116.5), (2, 20_000)).Count == 0, "still inside the grace");
        HashSet<long> hidden = Hidden(30_000, (1, 1116.5), (2, 20_000));
        Assert(
            hidden.Count == 1 && hidden.Contains(1),
            "the drone's proxy hides after 30 s in the zone, the far ship's does not"
        );
        // Still in the zone: stays hidden (a hidden proxy is passed by its entry's position).
        Assert(Hidden(60_000, (1, 1500), (2, 20_000)).Contains(1), "stays hidden in the zone");
        // The drone leaves the zone (4.1 km off the sphere): shown again, and its clock forgotten.
        Assert(Hidden(62_000, (1, 5100), (2, 20_000)).Count == 0, "shown once out of the zone");
        Assert(!since.ContainsKey(1), "leaving the zone forgets when it entered");
        // Back in: a fresh grace, not the old one.
        Assert(Hidden(64_000, (1, 1200)).Count == 0, "re-entering starts a new grace");
        // A ship flying past (in the zone for 10 s) or arriving (its real antenna replaces the proxy within seconds,
        // so the proxy leaves the pass) never hides.
        Assert(Hidden(70_000, (3, 3500)).Count == 0, "a passing ship inside the grace");
        Assert(Hidden(80_000, (3, 4100)).Count == 0, "a passing ship gone out");
        Assert(!since.ContainsKey(1) && !since.ContainsKey(3), "gone proxies are forgotten");
    }
}
