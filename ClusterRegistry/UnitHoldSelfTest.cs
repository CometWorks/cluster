namespace ClusterRegistry;

/// <summary>
/// SE-3366: a shipyard's queue stood still with nobody on the server, because its station had unloaded. The grids that
/// the World Authority says are in use (<c>UnitHold.cs</c>) stay loaded and load, in the placement pass the Gateway runs,
/// with no player anywhere and an idle time of 0.
/// </summary>
internal static partial class SelfTest
{
    private static void TestUnitHold()
    {
        const long station = StayHomeBed.Station,
            yard = StayHomeBed.Yard,
            other = StayHomeBed.Ship;
        // A grid's id is not its unit's.
        long Grid(long unit) => unit + 100000;
        string run = "";
        StayHomeBed Bed(string name, bool on = true, string yardOn = "two")
        {
            run = name + ": ";
            var bed = new StayHomeBed();
            bed.Bed.Registry.SetHandoverConfig(
                new Dictionary<string, string?>
                {
                    ["unit.idleSeconds"] = "0",
                    ["unit.keepLoaded"] = on ? null : "false",
                }
            );
            bed.Bodies.Clear();
            foreach ((long unit, double x) in new[] { (station, 0.0), (yard, 108), (other, 50000) })
            {
                bed.Place(unit, unit == yard ? yardOn : "two", x, 50, true);
                bed.Places[unit] = bed.Places[unit] with { ViewGrids = [Grid(unit)] };
            }
            return bed;
        }
        void Check(bool value, StayHomeBed bed, string what)
        {
            if (!value)
                throw new InvalidOperationException($"unit-hold: {run}{what}: {bed.Where()}");
        }
        void Hold(StayHomeBed bed, params long[] units) => HoldAt(bed, DateTime.UtcNow, units);
        void HoldAt(StayHomeBed bed, DateTime at, params long[] units) =>
            bed.Logged(() =>
                bed.Gateway.HoldGrids(
                    new(
                        units.Length == 0
                            ? []
                            :
                            [
                                [.. units.Select(Grid)],
                            ]
                    ),
                    at
                )
            );
        // The placement pass asks for the unload, the owner's answer is not played here.
        bool Unloads(StayHomeBed bed, long unit) =>
            bed.Bed.Registry.UnitOwner(unit) is { Offline: false, Unload: not 0 };
        void Park(StayHomeBed bed, long unit)
        {
            bed.Offline(unit);
            bed.Bed.Registry.SetUnitGrids(
                new(unit, 9, [new OfflineGrid(Grid(unit), "g", true, true, 1, 0, 0, 0, [])])
            );
        }

        using (StayHomeBed bed = Bed("in use"))
        {
            Hold(bed, station, yard);
            bed.Pass(3);
            Check(!Unloads(bed, station) && !Unloads(bed, yard), bed, "both stay loaded");
            Check(Unloads(bed, other), bed, "a grid nobody holds unloads");
            // Right after a load a report has no grids for a moment.
            UnitPlace whole = bed.Places[yard];
            bed.Places[yard] = whole with { ViewGrids = null };
            bed.Pass(2);
            Check(!Unloads(bed, yard), bed, "it stays while its report names no grid");
            bed.Places[yard] = whole;
            Hold(bed);
            bed.Pass(2);
            Check(Unloads(bed, station) && Unloads(bed, yard), bed, "both unload once free");
        }

        using (StayHomeBed bed = Bed("back in use before the unload"))
        {
            bed.Pass(2);
            Check(Unloads(bed, station), bed, "asked to unload");
            Hold(bed, station, yard);
            bed.Pass();
            Check(!Unloads(bed, station), bed, "the unload is withdrawn");
        }

        using (StayHomeBed bed = Bed("offline"))
        {
            Park(bed, station);
            Park(bed, yard);
            bed.Pass(2);
            Check(bed.At(yard) == "offline", bed, "nothing loads by itself");
            Hold(bed, station, yard);
            bed.Pass(2);
            Check(
                bed.At(yard) is "two" or "three" && bed.At(yard) == bed.At(station),
                bed,
                "both load on one node of the home region"
            );
        }

        using (StayHomeBed bed = Bed("one of the two offline"))
        {
            Park(bed, yard);
            Hold(bed, station, yard);
            bed.Pass(2);
            Check(bed.At(yard) == "two", bed, "it loads beside the other");
        }

        foreach (bool builds in new[] { false, true })
            using (
                StayHomeBed bed = Bed(
                    builds ? "apart, a build runs" : "apart, no build runs",
                    yardOn: "three"
                )
            )
            {
                if (builds)
                    bed.Places[yard] = bed.Places[yard] with { BlockedBy = "a build" };
                Hold(bed, station, yard);
                bed.Pass(4);
                string node = builds ? "three" : "two";
                Check(
                    bed.At(station) == node && bed.At(yard) == node,
                    bed,
                    $"both come onto {node}"
                );
            }

        using (StayHomeBed bed = Bed("its node retires"))
        {
            Hold(bed, station, yard);
            bed.Pass();
            bed.Bed.Registry.BeginRetiring(["two"], "test");
            bed.Pass(4);
            Check(
                bed.At(station) == "three" && bed.At(yard) == "three",
                bed,
                "both go to the home node that stays, without an unload"
            );
        }

        using (StayHomeBed bed = Bed("its node dies"))
        {
            Hold(bed, station, yard);
            bed.Pass();
            bed.Down.Add("two");
            bed.Bed.Lose("two");
            bed.Pass(4);
            Check(
                bed.At(station) == "three" && bed.At(yard) == "three",
                bed,
                "both come back on the other home node"
            );
        }

        using (StayHomeBed bed = Bed("no word from the World Authority"))
        {
            HoldAt(
                bed,
                DateTime.UtcNow - DirectGateway.HoldLife - TimeSpan.FromSeconds(1),
                station
            );
            bed.Pass(2);
            Check(Unloads(bed, station), bed, "the hold lapses");
        }

        using (StayHomeBed bed = Bed("switched off", on: false))
        {
            Hold(bed, station, yard);
            bed.Pass(2);
            Check(Unloads(bed, station) && Unloads(bed, yard), bed, "the normal rule applies");
        }

        using (StayHomeBed bed = Bed("a grid that is gone"))
        {
            Hold(bed, 12345);
            bed.Pass(2);
            Check(Unloads(bed, station), bed, "it holds nothing else");
        }
    }
}
