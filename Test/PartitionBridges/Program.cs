using System.Diagnostics;
using System.Globalization;
using ClusterPlugin;
using Member = ClusterPlugin.PartitionMembership.Member;

// SE-2483: checks of PartitionBridges.Find, offline. Prints one line per check and the timings.
// With a file argument it reads partition reports instead (one report, or an object of them by node, as the
// "post-commit partitions" log lines carry) and prints the bridge of every partition over 150 members or
// 300k sim-us/s, cut at 4000 m (members) or 12000 m (load). The reports have no atomic groups or per-member
// cost, so the cores are the densest members.

// The same flow network serves multiple sinks and eligibility passes. Compare
// all result fields against the original solver on tied and mixed-cost graphs.
if (args.Length == 1 && args[0] == "--replay")
{
    var rng = new Random(2777);
    for (int i = 0; i < 2500; i++)
    {
        int n = i % 23 == 0 ? 224 : rng.Next(2, 60);
        var points = Enumerable
            .Range(1, n)
            .Select(j => new Member(
                j,
                j * 100 + rng.Next(60),
                rng.Next(110),
                0,
                10,
                0,
                j % 9 == 0 ? j - 1
                    : j % 9 == 8 ? j
                    : 0
            ))
            .ToList();
        var kindsById = Enumerable
            .Range(0, n + 1)
            .Select(_ => (PartitionBridges.CutKind)rng.Next(4))
            .ToArray();
        var r = PartitionBridges.Find(
            points,
            id => i % 3 == 0 ? 0 : id % 5,
            rng.Next(90, 600),
            i % 2 == 0,
            i % 4 == 0 ? null : id => kindsById[id]
        );
        Console.WriteLine(
            $"{string.Join(",", r.Members)};{string.Join(",", r.Cores)};{r.Keep};{r.Shed};{string.Join(",", r.Move)};{string.Join(",", r.Unpowered)}"
        );
    }
    return 0;
}
if (args.Length == 1)
{
    using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(
        File.ReadAllText(args[0])
    );
    System.Text.Json.JsonElement root = document.RootElement;
    IEnumerable<System.Text.Json.JsonElement> reports = root.TryGetProperty("partitions", out _)
        ? new[] { root }
        : root.EnumerateObject().Select(x => x.Value);
    foreach (
        System.Text.Json.JsonElement partition in reports.SelectMany(x =>
            x.GetProperty("partitions").EnumerateArray()
        )
    )
    {
        int memberCount = partition.GetProperty("memberCount").GetInt32();
        long load = partition.GetProperty("simLoadUs").GetInt64();
        if (memberCount <= 150 && load <= 300000)
            continue;
        long[] ids = partition
            .GetProperty("members")
            .EnumerateArray()
            .Select(x => x.GetProperty("id").GetInt64())
            .ToArray();
        double[][] spheres = partition
            .GetProperty("memberSpheres")
            .EnumerateArray()
            .Select(x => x.EnumerateArray().Select(v => v.GetDouble()).ToArray())
            .ToArray();
        List<Member> rows = ids.Zip(spheres, (id, s) => new Member(id, s[0], s[1], s[2], s[3], 0))
            .ToList();
        double cut = memberCount > 150 ? 4000 : 12000;
        Stopwatch timer = Stopwatch.StartNew();
        PartitionBridges.Result found = PartitionBridges.Find(rows, _ => 0, cut, memberCount > 150);
        Console.WriteLine(
            $"partition {partition.GetProperty("id")} members={memberCount} simLoadUs={load} cut={cut} bridge=[{string.Join(",", found.Members)}] keep={found.Keep.Members} shed={found.Shed.Members} ms={timer.Elapsed.TotalMilliseconds:F1}"
        );
    }
    return 0;
}
int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
    if (!ok)
        failures++;
}
string Ids(long[] ids) => string.Join(",", ids);

// 1. The live Moon partition of SE-2456 (224 members, one partition at the 4000 m oversize cut). The offline
// analysis (cut.py) found ItzKosher's parked drones CCP LRD 5 and CCP LRD 11 as the 2-grid cut between the
// Kosher base and Mattman's Main Moon Base 16.5 km away. Block counts stand in for the measured cost.
List<Member> moon = new();
Dictionary<long, double> blocks = new();
foreach (string line in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "moon-153666.csv")))
{
    if (line.StartsWith('#'))
        continue;
    string[] f = line.Split(',');
    double D(int i) => double.Parse(f[i], CultureInfo.InvariantCulture);
    long id = long.Parse(f[0], CultureInfo.InvariantCulture);
    moon.Add(new Member(id, D(1), D(2), D(3), D(4), 0));
    blocks[id] = D(5);
}
long[] drones = { 72057619841412894, 72057620109864860 };
const long KosherBase = 72057621233903204;
const long MainMoonBase = 72057618465727988;
Stopwatch watch = Stopwatch.StartNew();
PartitionBridges.Result byMembers = PartitionBridges.Find(moon, id => blocks[id], 4000, true);
double moonMs = watch.Elapsed.TotalMilliseconds;
Check(
    byMembers.Members.SequenceEqual(drones),
    $"moon 153666 at 4000 m, members score: cut = CCP LRD 5 + CCP LRD 11 ({Ids(byMembers.Members)})"
);
Check(
    byMembers.Cores.Length == 2 && byMembers.Cores[0] == KosherBase,
    $"moon: the heaviest core is Kosher Moon Base ({Ids(byMembers.Cores)})"
);
Check(
    byMembers.Keep.Members + byMembers.Shed.Members + byMembers.Members.Length == moon.Count
        && byMembers.Shed.Members == 51,
    $"moon: keep {byMembers.Keep.Members} + shed {byMembers.Shed.Members} + cut {byMembers.Members.Length} = {moon.Count}, Mattman's side 51"
);
PartitionBridges.Result byCost = PartitionBridges.Find(moon, id => blocks[id], 4000, false);
Check(
    byCost.Members.SequenceEqual(drones),
    $"moon at 4000 m, cost score: the same cut ({Ids(byCost.Members)}), shed {byCost.Shed.CostUs:F0} of {blocks.Values.Sum():F0}"
);
PartitionBridges.Result noCost = PartitionBridges.Find(moon, _ => 0, 4000, true);
Check(
    noCost.Members.SequenceEqual(drones),
    $"moon without cost (sampling off): the same cut ({Ids(noCost.Members)})"
);

// Without the two drones the partition is two pieces at 4000 m: nothing to cut, Keep/Shed is that split.
PartitionBridges.Result without = PartitionBridges.Find(
    moon.Where(x => !drones.Contains(x.Id)).ToList(),
    id => blocks[id],
    4000,
    true
);
Check(
    without.Members.Length == 0 && without.Shed.Members == 51,
    $"moon without the drones: not connected, splits {without.Keep.Members}|{without.Shed.Members}"
);

// At 5000 m cut.py found 4 (a bunkhouse, a drone and two scraps): within the cap, so a cut is still reported.
PartitionBridges.Result at5000 = PartitionBridges.Find(moon, id => blocks[id], 5000, true);
Check(
    at5000.Members.Length is > 0 and <= PartitionBridges.MaxCut
        && at5000.Members.Contains(72057619841412894),
    $"moon at 5000 m: cut of {at5000.Members.Length} ({Ids(at5000.Members)})"
);
_ = MainMoonBase;

// 2. Synthetic: two heavy clumps joined by a chain; the chain's middle is an atomic pair (one vertex).
Member At(long id, double x, long group = 0) => new(id, x, 0, 0, 10, 0, group);
List<Member> chain = new();
for (int i = 0; i < 20; i++)
    chain.Add(At(100 + i, i * 100)); // clump A: x 0..1900
for (int i = 0; i < 20; i++)
    chain.Add(At(200 + i, 20000 + i * 100)); // clump B: x 20000..21900
chain.Add(At(300, 5000));
chain.Add(At(301, 8500, 7)); // atomic pair: one vertex, two members
chain.Add(At(302, 8520, 7));
chain.Add(At(303, 12000));
chain.Add(At(304, 16000));
Dictionary<long, double> chainCost = chain.ToDictionary(x => x.Id, x => x.Id < 300 ? 1000.0 : 1.0);
PartitionBridges.Result one = PartitionBridges.Find(chain, id => chainCost[id], 4000, true);
Check(
    one.Members.Length == 1 && one.Shed.Members + one.Keep.Members == chain.Count - 1,
    $"chain: a single-vertex cut ({Ids(one.Members)}), keep {one.Keep.Members} shed {one.Shed.Members}"
);

// Load score: the same, by cost.
PartitionBridges.Result oneCost = PartitionBridges.Find(chain, id => chainCost[id], 4000, false);
Check(oneCost.Members.Length == 1, $"chain by cost: a single-vertex cut ({Ids(oneCost.Members)})");

// An attached pair as the only link: its two members reach one clump each.
List<Member> pair = chain.Where(x => x.Id < 300).ToList();
pair.Add(At(301, 4500, 7));
pair.Add(At(302, 17500, 7)); // a 13 km long attached pair (a rotor arm in the abstract)
PartitionBridges.Result atomic = PartitionBridges.Find(pair, id => chainCost[id], 4000, true);
Check(
    atomic.Members.SequenceEqual(new long[] { 301, 302 }),
    $"an atomic pair is one vertex: both its members are the cut ({Ids(atomic.Members)})"
);

// 3. Over the cap: clumps joined by MaxCut + 1 parallel links report no cut.
List<Member> wide = chain.Where(x => x.Id < 300).ToList();
for (int i = 0; i <= PartitionBridges.MaxCut; i++)
    wide.Add(new Member(400 + i, 10950, 0, i * 1000, 9000, 0)); // each touches both clumps
PartitionBridges.Result capped = PartitionBridges.Find(wide, id => id < 300 ? 1000 : 1, 4000, true);
Check(
    capped.Members.Length == 0 && capped.Keep.Members == 0,
    $"{PartitionBridges.MaxCut + 1} parallel bridges: over the cap, none reported"
);

// SE-2484: kind-aware cuts. Clumps A and B joined by a chain of a player's drone, an NPC grid and another NPC grid. The
// search takes the cut nearest the heaviest core, the drone, unless it knows the kinds.
const PartitionBridges.CutKind R = PartitionBridges.CutKind.Remove,
    U = PartitionBridges.CutKind.MoveUnpowered,
    M = PartitionBridges.CutKind.Move,
    F = PartitionBridges.CutKind.Fixed;
List<Member> series = chain.Where(x => x.Id < 300).ToList();
series.Add(new Member(501, 5000, 0, 0, 1000, 0)); // touches every member of clump A
series.Add(new Member(500, 10500, 0, 0, 2000, 0));
series.Add(new Member(502, 16000, 0, 0, 1000, 0)); // and of clump B
PartitionBridges.CutKind KindIn(Dictionary<long, PartitionBridges.CutKind> map, long id) =>
    map.TryGetValue(id, out PartitionBridges.CutKind k) ? k : R;
double Cost(long id) => chainCost.GetValueOrDefault(id, 1);
PartitionBridges.Result plain = PartitionBridges.Find(series, Cost, 4000, true);
Dictionary<long, PartitionBridges.CutKind> kinds = new() { [501] = M };
PartitionBridges.Result removable = PartitionBridges.Find(
    series,
    Cost,
    4000,
    true,
    id => KindIn(kinds, id)
);
Check(
    plain.Members.SequenceEqual(new long[] { 501 })
        && removable.Members.Length == 1
        && removable.Members[0] != 501
        && removable.Move.Length == 0,
    $"kinds: without kinds the drone is the cut ({Ids(plain.Members)}), with them an NPC grid ({Ids(removable.Members)}, move {Ids(removable.Move)})"
);

// A single powered ship is a smaller cut than two parallel unpowered wrecks. Both
// wrecks still belong to players, so both belong on the Hangar list.
List<Member> wrecks = new(series) { new Member(503, 10500, 50, 0, 2000, 0) };
PartitionBridges.Result WreckCut() =>
    PartitionBridges.Find(wrecks, Cost, 4000, true, id => KindIn(kinds, id));
kinds = new()
{
    [501] = M,
    [500] = U,
    [503] = U,
    [502] = F,
};
var spared = WreckCut();
Check(
    spared.Members.SequenceEqual(new long[] { 500, 503 })
        && spared.Move.SequenceEqual(spared.Members)
        && spared.Shed.Members > 0,
    $"power: move both wrecks and spare the powered ship (move {Ids(spared.Move)})"
);
kinds[503] = F;
Check(
    WreckCut().Move.SequenceEqual(new long[] { 501 }),
    "power: a protected wreck forces the powered fallback"
);
kinds[503] = R;
kinds[501] = R;
var noMoves = WreckCut();
Check(
    noMoves.Move.Length == 0 && noMoves.Members.SequenceEqual(new long[] { 501 }),
    "power: removal still beats a Hangar move"
);

// Each end has two links to the center. The left end is tried first, but the
// equally useful split on the right spares a powered ship.
var tied = PartitionBridges.Find(
    new[]
    {
        At(1, 0),
        At(2, -7000),
        At(3, 7000),
        At(4, -3500),
        At(5, -3510),
        At(6, 3500),
        At(7, 3510),
    },
    id => id == 1 ? 100 : 1,
    4000,
    true,
    id =>
        id <= 3 ? F
        : id == 7 ? U
        : M
);
Check(
    tied.Move.SequenceEqual(new long[] { 6, 7 }),
    "power: fewer powered moves break a tie across core pairs"
);

// An attached powered grid makes the pair a powered move, even if its other member is dark.
var attached = PartitionBridges.Find(
    chain,
    Cost,
    4000,
    false,
    id =>
        id switch
        {
            301 or 304 => U,
            302 => M,
            _ => F,
        }
);
Check(attached.Move.SequenceEqual(new long[] { 304 }), "power: spare the partly powered group");

// A powered link across both cores has to go. The second move can still spare another ship.
var forced = new List<Member>(series) { new Member(504, 11000, 0, 0, 7000, 0) };
var partial = PartitionBridges.Find(
    forced,
    Cost,
    4000,
    true,
    id =>
        id switch
        {
            501 or 504 => M,
            500 => U,
            _ => F,
        }
);
Check(
    partial.Move.SequenceEqual(new long[] { 500, 504 })
        && partial.Unpowered.SequenceEqual(new long[] { 500 }),
    $"power: only one powered move is needed (move {Ids(partial.Move)})"
);

kinds = new()
{
    [500] = F,
    [501] = M,
    [502] = F,
};
PartitionBridges.Result moved = PartitionBridges.Find(
    series,
    Cost,
    4000,
    true,
    id => KindIn(kinds, id)
);
Check(
    moved.Members.SequenceEqual(new long[] { 501 }) && moved.Move.SequenceEqual(new long[] { 501 }),
    $"kinds: the NPC grids kept, the drone is the cut, as a move ({Ids(moved.Members)}, move {Ids(moved.Move)})"
);
kinds = new()
{
    [500] = F,
    [501] = F,
    [502] = F,
};
PartitionBridges.Result kept = PartitionBridges.Find(
    series,
    Cost,
    4000,
    true,
    id => KindIn(kinds, id)
);
Check(
    kept.Members.Length == 0 && kept.Move.Length == 0,
    $"kinds: a chain of kept grids is never cut ({Ids(kept.Members)})"
);

// Parallel: the drone and three big scraps each touch both clumps. Every cut takes all four: Remove only is not
// possible, so the drone goes as a move with the scraps; with a kept scrap there is no cut at all.
List<Member> parallel = chain.Where(x => x.Id < 300).ToList();
parallel.Add(new Member(600, 11000, 0, 0, 7000, 0));
for (int i = 0; i < 3; i++)
    parallel.Add(new Member(610 + i, 11000, 2000 * (i + 1), 0, 7000, 0));
kinds = new() { [600] = M };
PartitionBridges.Result mixed = PartitionBridges.Find(
    parallel,
    Cost,
    4000,
    true,
    id => KindIn(kinds, id)
);
Check(
    mixed.Members.SequenceEqual(new long[] { 600, 610, 611, 612 })
        && mixed.Move.SequenceEqual(new long[] { 600 }),
    $"kinds: four parallel links, the drone and three scraps: all go, the drone as a move ({Ids(mixed.Members)}, move {Ids(mixed.Move)})"
);
kinds = new() { [600] = M, [611] = F };
PartitionBridges.Result blocked = PartitionBridges.Find(
    parallel,
    Cost,
    4000,
    true,
    id => KindIn(kinds, id)
);
Check(
    blocked.Members.Length == 0,
    $"kinds: one of the parallel links kept: no cut ({Ids(blocked.Members)})"
);

// A heaviest grid next to every other one (a scrap that just appeared between two clumps, its first cost sample high):
// it is no core, but the cut between the next heaviest.
List<Member> hub = chain.Where(x => x.Id < 300).ToList();
hub.Add(new Member(700, 11000, 0, 0, 9000, 0));
PartitionBridges.Result hubCut = PartitionBridges.Find(
    hub,
    id => id == 700 ? 1e6 : chainCost[id],
    4000,
    true,
    _ => R
);
Check(
    hubCut.Members.SequenceEqual(new long[] { 700 }),
    $"kinds: the heaviest grid touches every other one: it is the cut between the next heaviest ({Ids(hubCut.Members)})"
);

// The Moon partition with its owners' kinds: Kosher's and Mattman's grids Move, the Abandoned Settlements' NPC grids
// and the ownerless ones Remove, the rest kept. The two drones were the cut (SE-2483); with kinds, a cut of removable
// grids comes first if there is one of at most MaxCut.
Dictionary<long, PartitionBridges.CutKind> moonKinds = new();
foreach (
    string line in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "moon-153666-kinds.csv"))
)
    if (!line.StartsWith('#'))
    {
        string[] f = line.Split(',');
        moonKinds[long.Parse(f[0], CultureInfo.InvariantCulture)] = f[1] switch
        {
            "player" => M,
            "npc" or "unowned" => R,
            _ => F,
        };
    }
watch.Restart();
PartitionBridges.Result moonKind = PartitionBridges.Find(
    moon,
    id => blocks[id],
    4000,
    true,
    id => moonKinds.GetValueOrDefault(id, F)
);
double moonKindMs = watch.Elapsed.TotalMilliseconds;
Check(
    moonKind.Members.Length is > 0 and <= PartitionBridges.MaxCut
        && moonKind.Members.All(id => moonKinds.GetValueOrDefault(id, F) != F)
        && moonKind.Move.All(id => moonKinds[id] == M),
    $"moon with kinds at 4000 m: cut {Ids(moonKind.Members)}, move {Ids(moonKind.Move)}, remove {moonKind.Members.Length - moonKind.Move.Length}, keep {moonKind.Keep.Members} shed {moonKind.Shed.Members}, {moonKindMs:F1} ms"
);
foreach (int distance in new[] { 5000, 6000 })
{
    PartitionBridges.Result wider = PartitionBridges.Find(
        moon,
        id => blocks[id],
        distance,
        true,
        id => moonKinds.GetValueOrDefault(id, F)
    );
    Console.WriteLine(
        $"INFO moon with kinds at {distance} m: cut {Ids(wider.Members)}, move {Ids(wider.Move)}, keep {wider.Keep.Members} shed {wider.Shed.Members}"
    );
}

// 4. Cost: a 1000-member partition (a lane of parked grids), the worst case the oversize rule has seen (578).
Random random = new(2483);
List<Member> big = new();
for (int i = 0; i < 1000; i++)
    big.Add(new Member(i + 1, random.NextDouble() * 60000, random.NextDouble() * 3000, 0, 50, 0));
watch.Restart();
PartitionBridges.Result bigResult = PartitionBridges.Find(big, id => id % 7, 4000, true);
double bigMs = watch.Elapsed.TotalMilliseconds;
watch.Restart();
PartitionBridges.Find(big, id => id % 7, 4000, true);
double bigWarmMs = watch.Elapsed.TotalMilliseconds;
watch.Restart();
for (int i = 0; i < 20; i++)
    PartitionBridges.Find(moon, id => blocks[id], 4000, true);
double moonWarmMs = watch.Elapsed.TotalMilliseconds / 20;
Console.WriteLine(
    $"TIME moon 224 members: first {moonMs:F2} ms, warm {moonWarmMs:F2} ms; 1000 members: first {bigMs:F2} ms, again {bigWarmMs:F2} ms (cut {bigResult.Members.Length})"
);

// The same eight candidates used to allocate a fresh split graph for each sink.
void MeasureGraph(string shape, List<Member> rows, int gap)
{
    PartitionBridges.Result Solve() => PartitionBridges.Find(rows, id => id % 7, gap, true);
    for (int i = 0; i < 10; i++)
        Solve();
    const int iterations = 40;
    long startBytes = GC.GetAllocatedBytesForCurrentThread();
    watch.Restart();
    for (int i = 0; i < iterations; i++)
        Solve();
    watch.Stop();
    long perCall = (GC.GetAllocatedBytesForCurrentThread() - startBytes) / iterations;
    Console.WriteLine(
        $"FLOW {shape} {perCall} bytes/find {watch.Elapsed.TotalMilliseconds / iterations:F3} ms/find"
    );
    if (shape == "moon")
        Check(perCall < 2000000, "Moon flow searches allocate less than 2 MB per Find");
}
MeasureGraph("moon", moon, 4000);
var lane = Enumerable.Range(1, 224).Select(i => At(i, i * 100)).ToList();
MeasureGraph("sparse", lane, 100);
MeasureGraph("dense", lane, 8000);
MeasureGraph("disconnected", lane, 50);

// 5. Per-member cost (MemberCosts): physics shares go to active bodies only, the EMA moves by alpha, a member that left
// is dropped, and the report rows are the costliest first, at 1 us/s or more, at most top.
Dictionary<long, double> previous = new()
{
    [1] = 100,
    [2] = 50,
    [9] = 7,
};
Dictionary<long, double> next = MemberCosts.Smooth(
    previous,
    new List<(long, double, bool)> { (1, 300, false), (2, 0, true), (3, 10, true) },
    physDeltaTicks: 40,
    totalActiveBodies: 2,
    ticksToUsPerSecond: 1,
    alpha: 0.5
);
Check(
    next.Count == 3 && next[1] == 200 && next[2] == 35 && next[3] == 30 && !next.ContainsKey(9),
    $"smooth: EMA 100->200, physics share 20 to each active body, new member at its sample, departed dropped ({string.Join(",", next.Select(x => x.Key + "=" + x.Value))})"
);
string top = MemberCosts.TopJson(
    new long[] { 5, 6, 7, 8 },
    new()
    {
        [5] = 0.4,
        [6] = 10,
        [7] = 2000.6,
        [8] = 10,
    },
    2
);
Check(top == "{\"id\":7,\"us\":2001},{\"id\":6,\"us\":10}", $"top rows: {top}");
Check(MemberCosts.TopJson(new long[] { 7 }, new() { [7] = 5 }, 0) == "", "costTop 0: no rows");

// The game-thread share at the Octahedron's scale: ~1500 members a node over ~70 partitions, one of 224 (2026-12-07).
List<(long, double, bool)> census = Enumerable
    .Range(1, 1500)
    .Select(i => ((long)i, (double)(i % 97) * 1000, i % 3 == 0))
    .ToList();
Dictionary<long, double> smoothed = MemberCosts.Smooth(new(), census, 1e6, 500, 1e-3, 0.05);
long[][] partitions = Enumerable
    .Range(0, 70)
    .Select(p =>
        Enumerable
            .Range(1, 1500)
            .Where(i => p == 0 ? i <= 224 : i > 224 && i % 69 == p - 1)
            .Select(i => (long)i)
            .ToArray()
    )
    .ToArray();
watch.Restart();
for (int i = 0; i < 100; i++)
    smoothed = MemberCosts.Smooth(smoothed, census, 1e6, 500, 1e-3, 0.05);
double smoothUs = watch.Elapsed.TotalMilliseconds * 10;
watch.Restart();
int bytes = 0;
for (int i = 0; i < 100; i++)
    bytes = partitions.Sum(p => MemberCosts.TopJson(p, smoothed, 10).Length);
double topUs = watch.Elapsed.TotalMilliseconds * 10;
Console.WriteLine(
    $"TIME per report, 1500 members in 70 partitions: smooth {smoothUs:F0} us (at most 2 a second), cost rows {topUs:F0} us, {bytes} bytes"
);

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;
