// SE-2849: checks of the ghost movement record and the shell filter; SE-2850: the node side of unit ownership;
// SE-2939: the unit pass (UnitRegroupPlanner).
// Prints a line per check and PASS or FAIL.
using System.Net;
using System.Text.Json;
using ClusterPlugin;
using VRageMath;

int failed = 0;
void Check(string name, bool ok, string detail = "")
{
    Console.WriteLine($"{(ok ? "ok    " : "FAILED")} {name} {detail}");
    if (!ok)
        failed++;
}

GhostPose Pose(
    Vector3 v = default,
    Vector3 w = default,
    Vector3 a = default,
    Vector3 alpha = default,
    Quaternion? q = null,
    Vector3 comLocal = default
) => new(42, 1000, new Vector3D(100, 200, 300), q ?? Quaternion.Identity, comLocal, v, w, a, alpha);

// Codec
{
    GhostPose pose = Pose(
        new Vector3(1, 2, 3),
        new Vector3(0.1f, 0.2f, 0.3f),
        new Vector3(4, 5, 6),
        new Vector3(0.4f, 0.5f, 0.6f),
        Quaternion.CreateFromYawPitchRoll(0.3f, 0.2f, 0.1f),
        new Vector3(7, 8, 9)
    );
    var stream = new MemoryStream();
    using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
        pose.Write(writer);
    stream.Position = 0;
    GhostPose back = GhostPose.Read(new BinaryReader(stream));
    Check("codec size", stream.Length == GhostPose.Size, $"{stream.Length} bytes");
    Check("codec round trip", back == pose);
}

// SE-3032: the characters' feed between nodes of two versions
{
    byte[] batch = GhostFeedFrames.Write(
        250,
        new[] { ((byte)1, new byte[] { 1, 2 }), ((byte)99, new byte[300]), ((byte)1, new byte[0]) }
    );
    (byte version, List<(byte Kind, byte[] Body)> records) = GhostFeedFrames.Read(batch);
    Check(
        "feed frames: a newer sender's kinds and lengths",
        version == 250
            && records.Select(x => (int)x.Kind).SequenceEqual(new[] { 1, 99, 1 })
            && records.Select(x => x.Body.Length).SequenceEqual(new[] { 2, 300, 0 })
    );
    Check(
        "feed frames: a batch cut short gives what is whole",
        GhostFeedFrames.Read(batch[..100]).Records.Count == 1
            && GhostFeedFrames.Read(batch[..2]).Records.Count == 0
            && GhostFeedFrames.Read(Array.Empty<byte>()) is (0, { Count: 0 })
    );
}

// Constant velocity and acceleration
{
    MatrixD m = Pose(v: new Vector3(10, 0, 0)).Predict(2, 100, out Vector3 v, out _);
    Check(
        "coast",
        Vector3D.Distance(m.Translation, new Vector3D(120, 200, 300)) < 1e-6
            && v == new Vector3(10, 0, 0)
    );
    m = Pose(v: new Vector3(0, 0, 0), a: new Vector3(0, 0, -2)).Predict(3, 100, out v, out _);
    Check(
        "thrust",
        Vector3D.Distance(m.Translation, new Vector3D(100, 200, 291)) < 1e-4
            && Math.Abs(v.Z + 6) < 1e-5,
        $"{m.Translation} {v}"
    );
    // From 90 m/s at 5 m/s^2 the cap of 100 is reached after 2 s (190 m), then 1 s at 100: 290 m.
    m = Pose(v: new Vector3(90, 0, 0), a: new Vector3(5, 0, 0)).Predict(3, 100, out v, out _);
    Check(
        "speed cap",
        Math.Abs(m.Translation.X - 390) < 1e-3 && Math.Abs(v.X - 100) < 1e-4,
        $"{m.Translation.X} {v.X}"
    );
    m = Pose(v: new Vector3(100, 0, 0), a: new Vector3(5, 0, 0)).Predict(1, 100, out v, out _);
    Check("at the cap", Math.Abs(m.Translation.X - 200) < 1e-3, $"{m.Translation.X}");
    m = Pose(v: new Vector3(100, 0, 0), a: new Vector3(-10, 0, 0)).Predict(2, 100, out v, out _);
    Check(
        "braking at the cap",
        Math.Abs(m.Translation.X - 280) < 1e-3 && Math.Abs(v.X - 80) < 1e-4,
        $"{m.Translation.X} {v.X}"
    );
}

// SE-3033: what counts as accelerating for the replication priority, as a simulated grid's body would.
{
    Vector3 push = new Vector3(6, 0, 0);
    Check("speeds up from rest", Pose(a: push).SpeedsUp(100));
    Check("5 m/s^2 is not enough", !Pose(a: new Vector3(5, 0, 0)).SpeedsUp(100));
    Check("pushing on at the cap", !Pose(v: new Vector3(100, 0, 0), a: push).SpeedsUp(100));
    Check("braking at the cap", Pose(v: new Vector3(100, 0, 0), a: -push).SpeedsUp(100));
    Check("no cap", Pose(v: new Vector3(100, 0, 0), a: push).SpeedsUp(0));

    // Against the record before, 0.2 s earlier: a rover in gravity drives on at its speed, a falling grid does not.
    GhostPose After(Vector3 v, Vector3 a) =>
        Pose(v: v, a: a) with
        {
            WallTicks = 1000 + TimeSpan.TicksPerSecond / 5,
        };
    Vector3 drive = new Vector3(20, 0, 0),
        gravity = new Vector3(0, -9.81f, 0);
    Check("a push that begins", After(drive, push).SpeedsUp(100, Pose(v: drive)));
    Check("a rover in gravity", !After(drive, gravity).SpeedsUp(100, Pose(v: drive, a: gravity)));
    Check(
        "falling",
        After(drive + gravity * 0.2f, gravity).SpeedsUp(100, Pose(v: drive, a: gravity))
    );
    Check("the first record", After(drive, push).SpeedsUp(100, default));
}

// Rotation: the world-frame angular velocity, integrated in small steps, against one prediction step. Without angular
// acceleration the closed form is exact, so this checks the multiplication order; with it, the turn is taken about one
// axis, which is off by a second-order term (about 10 mrad for these values over 1.5 s).
foreach (
    (Vector3 alpha, double tolerance) in new[]
    {
        (Vector3.Zero, 1e-4),
        (new Vector3(0.05f, 0.02f, -0.04f), 0.02),
    }
)
{
    Quaternion q0 = Quaternion.CreateFromYawPitchRoll(0.7f, -0.4f, 0.2f);
    Vector3 w = new Vector3(0.3f, -0.5f, 0.2f);
    MatrixD predicted = Pose(w: w, alpha: alpha, q: q0).Predict(1.5, 100, out _, out Vector3 wEnd);
    MatrixD r = MatrixD.CreateFromQuaternion(q0);
    int steps = 15000;
    double dt = 1.5 / steps;
    for (int i = 0; i < steps; i++)
    {
        Vector3 wi = w + alpha * (float)((i + 0.5) * dt);
        r = r * MatrixD.CreateFromAxisAngle(Vector3D.Normalize(wi), wi.Length() * dt);
    }
    double angle = GhostPose
        .Difference(predicted, new MatrixD(r) { Translation = predicted.Translation })
        .Radians;
    Check($"rotation, alpha {alpha.Length():F2}", angle < tolerance, $"{angle * 1000:F2} mrad");
    Check("angular velocity", (wEnd - (w + alpha * 1.5f)).Length() < 1e-5);
}

// The center of mass stays put while the grid turns about it; the origin swings around it.
{
    Vector3 comLocal = new Vector3(0, 0, -10);
    MatrixD m = Pose(w: new Vector3(0, MathHelper.Pi / 2, 0), comLocal: comLocal)
        .Predict(1, 100, out _, out _);
    Vector3D com = Vector3D.Transform((Vector3D)comLocal, m);
    Check(
        "turn about the center of mass",
        Vector3D.Distance(com, new Vector3D(100, 200, 300)) < 1e-3,
        $"{com}"
    );
    Check("origin swings", Vector3D.Distance(m.Translation, new Vector3D(100, 200, 300)) > 9.99);
}

// SE-3004: the record of a grid at rest comes from its world matrix, and the viewer puts the grid back where it is.
// With the position of a rigid body that is out of the Havok world (the identity: its center of mass in its own frame)
// the same grid lands within twice that offset of the world's center.
{
    Vector3D origin = new Vector3D(112070, -120, -83896);
    MatrixD world = MatrixD.CreateFromYawPitchRoll(1.1, -0.4, 2.3);
    world.Translation = origin;
    Vector3 comLocal = new Vector3(0.6f, -1.2f, 3.5f);
    GhostPose pose = GhostPose.Resting(7, 1000, world, comLocal);
    MatrixD shown = pose.Predict(30, 100, out Vector3 v, out Vector3 w);
    double off = Vector3D.Distance(shown.Translation, origin);
    Check("resting grid shown where it is", off < 0.01, $"{off:F4} m off");
    Check(
        "resting grid keeps its orientation",
        GhostPose.Difference(shown, world).Radians < 2e-3,
        $"{GhostPose.Difference(shown, world).Radians * 1000:F2} mrad"
    );
    Check("resting record is at rest", pose.AtRest && v == Vector3.Zero && w == Vector3.Zero);
    GhostPose outOfWorld = pose with { Com = (Vector3D)comLocal };
    double wrong = outOfWorld.Predict(30, 100, out _, out _).Translation.Length();
    Check(
        "the body's own position puts it at the world's center",
        wrong < 2 * comLocal.Length() + 0.01,
        $"{wrong:F2} m from the center"
    );
}

// Shell
{
    List<(Vector3I, Vector3I)> cells = new();
    for (int x = 0; x < 5; x++)
    for (int y = 0; y < 5; y++)
    for (int z = 0; z < 5; z++)
        cells.Add((new Vector3I(x, y, z), new Vector3I(x, y, z)));
    List<int> ids = Enumerable.Range(0, cells.Count).ToList();
    Check(
        "solid cube shell",
        GhostShell.Filter(ids, cells).Count == 98,
        $"{GhostShell.Filter(ids, cells).Count} of 125"
    );

    // A closed 7x7x7 hull of 1-thick walls around a 5x5x5 room with a pillar in it: only the hull is shell.
    cells.Clear();
    for (int x = 0; x < 7; x++)
    for (int y = 0; y < 7; y++)
    for (int z = 0; z < 7; z++)
        if (x == 0 || y == 0 || z == 0 || x == 6 || y == 6 || z == 6)
            cells.Add((new Vector3I(x, y, z), new Vector3I(x, y, z)));
    int hull = cells.Count;
    cells.Add((new Vector3I(3, 1, 3), new Vector3I(3, 5, 3))); // a 5-cell pillar block inside
    ids = Enumerable.Range(0, cells.Count).ToList();
    List<int> shell = GhostShell.Filter(ids, cells);
    Check(
        "closed room is inside",
        shell.Count == hull && !shell.Contains(hull),
        $"{shell.Count} of {cells.Count}"
    );

    // A hole in the hull opens the room: the pillar is reached from outside.
    cells.RemoveAll(c => c.Item1 == new Vector3I(3, 3, 0));
    ids = Enumerable.Range(0, cells.Count).ToList();
    shell = GhostShell.Filter(ids, cells);
    Check(
        "open room is outside",
        shell.Contains(cells.Count - 1),
        $"{shell.Count} of {cells.Count}"
    );
}

// Unit ownership, the node side (SE-2850, Models/GhostFlip OnDecision, OnGrant, OnProbe, OnDelta and OnEnd guards)
{
    var unit = new UnitNodeState(7);
    Check("ghost reports nothing", unit.Report() == null);
    Check("named owner", unit.OnDecision(1, "one", "one", true) == UnitNodeState.Decision.Owner);
    Check("owner role", unit.Role == UnitNodeState.Sim && unit.Epoch == 1 && unit.Seen == 1);
    Check(
        "started repeated",
        unit.Report() is { Role: UnitNodeState.Sim, Epoch: 1 } && unit.Report() != null
    );
    Check(
        "same decision again is ignored",
        unit.OnDecision(1, "one", "one", true) == UnitNodeState.Decision.Ignored
    );
    Check("grant taken", unit.OnGrant(2, "two") && unit.FlipGrant == 2 && unit.FlipTarget == "two");
    Check("grant taken once", !unit.OnGrant(2, "two"));
    // Finding 5: a decision naming this node from before the grant it has taken is outdated by it, and reported handled.
    unit.Role = UnitNodeState.Stopped;
    Check(
        "stale decision naming me",
        unit.OnDecision(2, "one", "one", true) == UnitNodeState.Decision.Ignored
    );
    Check("stale decision handled", unit.Handled == 2 && unit.Role == UnitNodeState.Stopped);
    // Decision 2: a stopped source drops its copy only once its final state is saved.
    Check(
        "wait for the save",
        unit.OnDecision(3, "two", "one", mayDrop: false) == UnitNodeState.Decision.Wait
    );
    Check("not handled while waiting", unit.Handled == 2);
    Check(
        "drop once saved",
        unit.OnDecision(3, "two", "one", mayDrop: true) == UnitNodeState.Decision.Dropped
    );
    Check(
        "dropped to a ghost",
        unit.Role == UnitNodeState.Ghost && unit.FlipGrant == 0 && unit.Seen == 3
    );
    Check(
        "older decision ignored",
        unit.OnDecision(2, "one", "one", true) == UnitNodeState.Decision.Ignored
    );

    // The target: a shadow, probed. Not started is a promise (finding 1); the answer carries the shadow (finding 6).
    var target = new UnitNodeState(7);
    Check("may shadow grant 4", target.MayShadow(4));
    target.Role = UnitNodeState.Shadow;
    target.Epoch = 4;
    var answer = target.OnProbe(4);
    Check("answer not started, shadow", answer == (4, false, true) && target.Refused == 4);
    Check("no start after the promise", !target.MayStart(4));
    Check("no shadow of that grant", !target.MayShadow(4) && target.MayShadow(5));
    target.Apply([("probe", 4, null, 0)], "two", true);
    Check("answer repeated while probed", target.Report()?.Answer == (4, false, true));
    target.Apply([], "two", true);
    Check("answer ends with the probe", target.Report()?.Answer == null);
    var started = new UnitNodeState(7) { Role = UnitNodeState.Shadow, Epoch = 6 };
    Check("may start on the end marker", started.MayStart(6));
    started.Role = UnitNodeState.Sim;
    Check("answer started", started.OnProbe(6) == (6, true, false) && started.Refused == 0);

    // SE-2849: the grant was given back and the unit's epoch is one this node has seen, so no decision ends the shadow.
    var over = new UnitNodeState(7);
    over.OnDecision(3, "one", "two", true);
    Check("over: shadows grant 5", over.OnDelta(5, 100, 0));
    over.Apply([("over", 4, null, 0)], "two", true);
    Check("over: an answer about an older grant is ignored", over.Role == UnitNodeState.Shadow);
    over.Apply([("over", 5, null, 0)], "two", true);
    Check(
        "over: a plain ghost, and no late state of that grant makes a shadow again",
        over.Role == UnitNodeState.Ghost
            && !over.MayShadow(5)
            && over.MayShadow(6)
            && over.Report()?.Role == UnitNodeState.Ghost
    );

    // SE-2943: a flip target queues a reconcile as the shadow; the end marker starts the unit before the game thread
    // runs it. The reconcile reads the role when it runs: the node is the owner and keeps the grids it just started.
    var racing = new UnitNodeState(7);
    Check("race: the target shadows grant 8", racing.OnDelta(8, 100, 0));
    (string Role, long Epoch) ran = default;
    Action queued = UnitNodeState.ReconcileLater(
        7,
        _ => (racing.Role, racing.Epoch),
        (_, role, epoch) => ran = (role, epoch)
    );
    Check("race: the end marker starts it before the reconcile runs", racing.OnEnd(8));
    queued();
    Check(
        "race: the reconcile sees sim and keeps the grids",
        ran == (UnitNodeState.Sim, 8) && !UnitNodeState.ClosesGrids(ran.Role),
        ran.ToString()
    );
    Check(
        "a shadow or ghost closes the unit's grids, the owner and a stopped or parked one keep them",
        UnitNodeState.ClosesGrids(UnitNodeState.Shadow)
            && UnitNodeState.ClosesGrids(UnitNodeState.Ghost)
            && !UnitNodeState.ClosesGrids(UnitNodeState.Stopped)
            && !UnitNodeState.ClosesGrids(UnitNodeState.Parked)
    );

    // SE-2965: ship 7 docks to station 3. A reconcile of the ship's unit is queued, then the unit pass merges the two:
    // unit 7 ends, the node forgets it and counts grid 7 in unit 3. The queued reconcile finds no state of unit 7,
    // which reads as a ghost, and grid 7 still here. The grid is the station unit's now and stays.
    var states = new Dictionary<long, UnitNodeState> { [3] = new(3), [7] = new(7) };
    var countedIn = new Dictionary<long, long> { [3] = 3, [7] = 7 };
    foreach (UnitNodeState state in states.Values)
        state.OnDecision(1, "one", "one", true);
    var closed = new List<long>();
    Action Queue(long id) =>
        UnitNodeState.ReconcileLater(
            id,
            x =>
                states.TryGetValue(x, out UnitNodeState state)
                    ? (state.Role, state.Epoch)
                    : (UnitNodeState.Ghost, 0),
            (x, role, _) =>
            {
                if (UnitNodeState.ClosesGrids(role, x, countedIn.GetValueOrDefault(x)))
                    closed.Add(x);
            }
        );
    Action early = Queue(7);
    UnitRegroupPlanner.Plan merge = UnitRegroupPlanner.Make(
        [
            [3, 7],
        ],
        countedIn,
        new HashSet<long> { 3, 7 }
    );
    Check(
        "merge: the pass ends the ship's unit",
        merge is { Ended: [7] } && merge.Units[3] is [3, 7]
    );
    foreach (long grid in merge.Units[3])
        countedIn[grid] = 3;
    states.Remove(7);
    early();
    Check(
        "merge: the reconcile queued before it keeps the ship, a grid of the station's unit",
        closed.Count == 0,
        string.Join(",", closed)
    );
    // The same reconcile still closes a unit another node took: its root grid counts in that unit, or in none.
    states[3].OnDecision(2, "two", "one", true);
    Queue(3)();
    Check(
        "merge: a unit that went to another node closes here",
        closed is [3],
        string.Join(",", closed)
    );
    Check(
        "a ghost closes a root grid counted in its unit or in none, the owner closes none",
        UnitNodeState.ClosesGrids(UnitNodeState.Ghost, 7, 7)
            && UnitNodeState.ClosesGrids(UnitNodeState.Shadow, 7, 0)
            && !UnitNodeState.ClosesGrids(UnitNodeState.Ghost, 7, 3)
            && !UnitNodeState.ClosesGrids(UnitNodeState.Sim, 7, 7)
    );

    // Abandon: the grant is given back and the source keeps the unit.
    var source = new UnitNodeState(7);
    source.OnDecision(1, "one", "one", true);
    source.OnGrant(2, "two");
    source.Abandon();
    Check(
        "abandoned",
        source.Abandoned == 2
            && source.FlipGrant == 0
            && source.Seen == 2
            && source.Role == UnitNodeState.Sim
    );
    Check("abandoned grant not taken again", !source.OnGrant(2, "two"));
    string took = null;
    source.Apply([("decision", 1, "one", 0), ("grant", 3, "three", 0)], "one", true, x => took = x);
    Check(
        "apply takes a newer grant",
        took == "three" && source.FlipGrant == 3 && source.Abandoned == 0
    );
}

// SE-3005: a unit taken for an unload with no grid left to park (Models/GhostFlip Unpark).
{
    var unit = new UnitNodeState(9);
    unit.OnDecision(1, "one", "one", true);
    unit.Park(1, 1);
    unit.OnRefuse(1, 1);
    Check("parked for the next unload", unit.Park(1, 2) && unit.UnloadSeen == 2);
    Check("no unpark for another unload", !unit.Unpark(1) && unit.Role == UnitNodeState.Parked);
    Check(
        "a park with no grid simulates on, nothing offered",
        unit.Unpark(2)
            && unit.Role == UnitNodeState.Sim
            && unit.Epoch == 1
            && unit.Unload == 0
            && unit.Report()?.Offer == null
    );
    Check("unparked once", !unit.Unpark(2));
    Check(
        "the same unload is not acted on again",
        !unit.Park(1, 2) && unit.Role == UnitNodeState.Sim && unit.UnloadSeen == 2
    );
    Check(
        "the next unload parks it",
        unit.Park(1, 3) && unit.Role == UnitNodeState.Parked && unit.Unload == 3
    );
    Check(
        "a saved park is offered, never unparked",
        unit.OnParkSaved(3, 70) && !unit.Unpark(3) && unit.Report()?.Offer == (3, 70)
    );
}

// SE-2880: offline units, the owner's side (Models/GhostFlip OnUnload, ParkSave, Offer, OnRefuse, OnDecision).
{
    var unit = new UnitNodeState(7);
    unit.OnDecision(3, "one", "one", true);
    Check(
        "an unload of another epoch is ignored",
        !unit.Park(2, 1) && unit.Role == UnitNodeState.Sim
    );
    long parked = 0;
    unit.Apply(
        [("unload", 3, null, 1)],
        "one",
        true,
        onUnload: n => parked = n,
        mayPark: _ => true,
        finalPassStarted: true
    );
    Check(
        "a late unload cannot park the grids closed by the final pass",
        parked == 0 && unit.Role == UnitNodeState.Sim && unit.UnloadSeen == 0
    );
    unit.Apply(
        [("unload", 3, null, 1)],
        "one",
        true,
        onUnload: n => parked = n,
        mayPark: _ => false
    );
    Check(
        "an owner still profiling holds the park back",
        parked == 0 && unit.Role == UnitNodeState.Sim && unit.UnloadSeen == 0
    );
    unit.Apply([("unload", 3, null, 1)], "one", true, onUnload: n => parked = n);
    Check("parked", parked == 1 && unit.Role == UnitNodeState.Parked && unit.Unload == 1);
    Check("no offer before the save", unit.Report() is { Role: UnitNodeState.Parked, Offer: null });
    Check("a parked owner takes no grant", !unit.OnGrant(4, "two"));
    Check("save of another unload ignored", !unit.OnParkSaved(2, 50));
    Check("saved", unit.OnParkSaved(1, 50));
    Check("offer repeated", unit.Report()?.Offer == (1, 50) && unit.Report()?.Offer == (1, 50));
    Check(
        "refusal of another unload ignored",
        !unit.OnRefuse(3, 2) && unit.Role == UnitNodeState.Parked
    );
    bool thawed = false;
    unit.Apply([("refuse", 3, null, 1)], "one", true, onRefuse: () => thawed = true);
    Check(
        "refusal thaws",
        thawed && unit.Role == UnitNodeState.Sim && unit.Unload == 0 && unit.Report()?.Offer == null
    );
    Check("a late refusal changes nothing", !unit.OnRefuse(3, 1));
    // The model's ValidatedOfflineLive: the refused unload's message arrives again; parking for it would loop.
    Check(
        "a refused unload is not acted on again",
        !unit.Park(3, 1) && unit.Role == UnitNodeState.Sim && unit.UnloadSeen == 1
    );
    Check("parked again", unit.Park(3, 2) && unit.OnParkSaved(2, 60));
    Check(
        "a parked copy not saved waits",
        new Func<bool>(() =>
        {
            var other = new UnitNodeState(8);
            other.OnDecision(1, "one", "one", true);
            other.Park(1, 1);
            return other.OnDecision(2, "", "one", false) == UnitNodeState.Decision.Wait
                && other.Role == UnitNodeState.Parked;
        })()
    );
    Check(
        "offline drops the parked copy",
        unit.OnDecision(4, "", "one", true) == UnitNodeState.Decision.Dropped
            && unit.Role == UnitNodeState.Ghost
            && unit.Unload == 0
            && unit.Report()?.Offer == null
    );
    Check(
        "a load names it owner again",
        unit.OnDecision(5, "one", "one", true) == UnitNodeState.Decision.Owner
            && unit.Role == UnitNodeState.Sim
            && unit.Epoch == 5
    );
    Check("an unload in a flip is ignored", unit.OnGrant(6, "two") && !unit.Park(5, 3));
}

// SE-2969: placement withdrew the unload (the model's RegKeep), so the Registry refuses the offer of an owner that
// parked all the same. A probe of the grant that owner started at arrives late, while it is parked.
{
    var unit = new UnitNodeState(9);
    unit.OnDecision(3, "one", "one", true);
    unit.Park(3, 1);
    Check(
        "a parked owner answers a late probe of its own epoch started",
        unit.OnProbe(3) == (3, true, false) && unit.Refused == 0
    );
    Check(
        "refused, it thaws at an epoch it never promised to give up",
        unit.OnRefuse(3, 1) && unit.Role == UnitNodeState.Sim && unit.Epoch != unit.Refused
    );
}

// SE-2851: the shadow states (Models/GhostFlip OnDelta).
{
    var shadow = new UnitNodeState(7);
    Check(
        "ghost takes a snapshot",
        shadow.OnDelta(4, 100, 0) && shadow.Role == UnitNodeState.Shadow && shadow.Epoch == 4
    );
    Check("newer state of the grant", shadow.OnDelta(4, 101, 100));
    Check(
        "older or same state refused",
        !shadow.OnDelta(4, 101, 101) && !shadow.OnDelta(4, 99, 101)
    );
    shadow.Query = true;
    Check(
        "its question stays with a state of its grant",
        shadow.OnDelta(4, 102, 101) && shadow.Query
    );
    Check("a later grant replaces it", shadow.OnDelta(5, 50, 102) && shadow.Epoch == 5);
    Check("the question about the older grant is gone (SE-3446)", !shadow.Query);
    Check("an earlier grant is refused", !shadow.OnDelta(4, 200, 50));
    shadow.OnProbe(5);
    Check("refused grant takes no state", !shadow.OnDelta(5, 300, 50));
    var owner = new UnitNodeState(7);
    owner.OnDecision(1, "one", "one", true);
    Check(
        "a simulating node takes no shadow",
        !owner.OnDelta(2, 100, 0) && owner.Role == UnitNodeState.Sim
    );
    var seen = new UnitNodeState(7);
    seen.OnDecision(6, "one", "two", true);
    Check(
        "a grant not newer than a decision is refused",
        !seen.OnDelta(6, 100, 0) && seen.OnDelta(7, 100, 0)
    );
}

// SE-2852: the flip (Models/GhostFlip AtT, OnEnd, OnStarted).
{
    var source = new UnitNodeState(9);
    source.OnDecision(1, "one", "one", true);
    Check("no stop without a grant", !source.Stop(2) && source.Role == UnitNodeState.Sim);
    source.OnGrant(2, "two");
    Check("stop with the grant", source.Stop(2) && source.Role == UnitNodeState.Stopped);
    Check("an unsaved copy stays", !source.OnStarted(2, saved: false));
    Check(
        "a stopped source waits for its save before a drop",
        source.OnDecision(3, "two", "one", mayDrop: false) == UnitNodeState.Decision.Wait
    );
    Check(
        "the saved copy goes",
        source.OnStarted(2, saved: true) && source.Role == UnitNodeState.Ghost && source.Seen == 2
    );
    Check(
        "finding 5: an old decision naming it does not restart it",
        source.OnDecision(2, "one", "one", true) == UnitNodeState.Decision.Ignored
    );

    var target = new UnitNodeState(9);
    Check("no ack without a shadow", !target.MayAck(2));
    target.OnDelta(2, 100, 0);
    Check("the shadow acks its grant", target.MayAck(2) && !target.MayAck(3));
    Check("no start at another grant", !target.OnEnd(3));
    Check(
        "the end marker starts it",
        target.OnEnd(2) && target.Role == UnitNodeState.Sim && target.Epoch == 2 && target.Seen == 2
    );
    Check("a repeated end marker starts nothing", !target.OnEnd(2));

    var refused = new UnitNodeState(9);
    refused.OnDelta(4, 100, 0);
    refused.OnProbe(4);
    Check("decision 1: a late end marker is dropped", !refused.MayAck(4) && !refused.OnEnd(4));
}

// SE-2939: the unit pass, UnitLifecycle's Regroup.
{
    UnitRegroupPlanner.Plan Plan(
        long[][] components,
        (long Grid, long Unit)[] labels,
        params long[] holding
    ) =>
        UnitRegroupPlanner.Make(
            components,
            labels.ToDictionary(x => x.Grid, x => x.Unit),
            holding.ToHashSet()
        );
    string Show(UnitRegroupPlanner.Plan plan) =>
        plan == null
            ? "none"
            : $"created [{string.Join(",", plan.Created)}] changed [{string.Join(",", plan.Changed)}] ended [{string.Join(",", plan.Ended)}] "
                + string.Join(" ", plan.Units.Select(x => x.Key + ":" + string.Join(",", x.Value)));

    var built = Plan(
        [
            [12],
        ],
        []
    );
    Check(
        "create: a new grid gets a unit",
        Show(built) == "created [12] changed [] ended [] 12:12",
        Show(built)
    );
    var group = Plan(
        [
            [15, 13, 14],
        ],
        []
    );
    Check(
        "create: a new group is named after its lowest grid",
        Show(group) == "created [13] changed [] ended [] 13:13,14,15",
        Show(group)
    );
    var quiet = Plan(
        [
            [10, 11],
        ],
        [(10, 10), (11, 10)],
        10
    );
    Check("nothing changed, nothing to do", quiet == null, Show(quiet));
    var merge = Plan(
        [
            [10, 11, 20],
        ],
        [(10, 10), (11, 10), (20, 20)],
        10,
        20
    );
    Check(
        "merge: docked units become the lowest",
        Show(merge) == "created [] changed [10] ended [20] 10:10,11,20",
        Show(merge)
    );
    var split = Plan(
        [
            [10],
            [11, 12],
        ],
        [(10, 10), (11, 10), (12, 10)],
        10
    );
    Check(
        "split: the part without the root is a new unit",
        Show(split) == "created [11] changed [10] ended [] 10:10 11:11,12",
        Show(split)
    );
    var rootGone = Plan(
        [
            [11, 12],
        ],
        [(11, 10), (12, 10)],
        10
    );
    Check(
        "root gone: the rest is a new unit, the old one ends",
        Show(rootGone) == "created [11] changed [] ended [10] 11:11,12",
        Show(rootGone)
    );
    // SE-2968: the root goes and the unit parks, or its node closes, before the next pass: the save holds the rest.
    string Last(string[] throughRoot, params string[] live) =>
        string.Join(
            ",",
            UnitRegroupPlanner.LastGrids(
                throughRoot.ToList(),
                [10, 11, 12],
                id => live.FirstOrDefault(grid => grid == "g" + id)
            )
        );
    Check(
        "park: a unit with its root is saved through it",
        Last(["g10", "g11"], "g11") == "g10,g11"
    );
    Check(
        "park: with the root gone the remaining grids are saved",
        Last([], "g11", "g12") == "g11,g12",
        Last([], "g11", "g12")
    );
    Check("park: with every grid gone there is nothing to save", Last([]) == "");
    var lastGone = Plan([], [], 10);
    Check(
        "last grid gone: the unit ends",
        Show(lastGone) == "created [] changed [] ended [10] ",
        Show(lastGone)
    );
    var notHeld = Plan([], []);
    Check("HoldToEnd: an owned unit not held yet doesn't end", notHeld == null, Show(notHeld));
    var welded = Plan(
        [
            [10, 30],
        ],
        [(10, 10)],
        10
    );
    Check(
        "a new grid docked to a unit joins it",
        Show(welded) == "created [] changed [10] ended [] 10:10,30",
        Show(welded)
    );
    var frozen = Plan(
        [
            [10, 40],
            [11],
        ],
        [(10, 10), (40, 40), (11, 10)],
        10
    );
    Check("a unit docked to one in a flip waits", frozen == null, Show(frozen));
    // The Registry writes its answer with the default (PascalCase) names; the node read camelCase ones and threw on
    // every answer, after the Registry had committed the pass (unit_lifecycle_scenario, SE-2939).
    var answer = UnitRegroupPlanner.CreatedOf(
        System.Text.Json.JsonSerializer.Serialize(
            new
            {
                Created = new[] { new { Unit = 12L, Epoch = 3L } },
                Kept = new[] { new { Unit = 10L, Epoch = 2L } },
                Ended = new[] { 11L },
            }
        )
    );
    Check(
        "the node reads the Registry's regroup answer",
        answer.Count == 1 && answer[12] == 3,
        string.Join(",", answer)
    );
}

// SE-2994: an ended unit is closed by the game only when the node saw the game close every grid it counted in it.
{
    var closedIn = new Dictionary<long, long>
    {
        [10] = 10,
        [11] = 10,
        [20] = 21,
    };
    bool Closed(long unit, params long[] counted) =>
        UnitRegroupPlanner.ClosedByGame(unit, counted, grid => closedIn.GetValueOrDefault(grid));
    Check("end: every grid closed by the game is a real end", Closed(10, 10, 11));
    Check(
        "end: one grid closed by the cluster, or gone unseen, leaves it to the end guard",
        !Closed(10, 10, 11, 12)
    );
    Check("end: a grid closed while it counted in another unit doesn't count", !Closed(20, 20));
    Check("end: a unit that counted no grid proves nothing", !Closed(30));
}

// Review finding 5: a part's sources are its grids' labels before the pass, once each; a new grid adds none.
{
    long[] sources = UnitRegroupPlanner.SourcesOf(
        [1, 2, 3, 4],
        new Dictionary<long, long>
        {
            [1] = 7,
            [2] = 5,
            [3] = 7,
        }
    );
    Check(
        "a merged part names each unit it took grids from",
        sources.SequenceEqual(new long[] { 5, 7 }),
        string.Join(",", sources)
    );
}

// SE-3072: which floating objects and bags go along when a unit leaves.
{
    const double none = double.PositiveInfinity;
    bool Goes(double unit, double others = none, double going = none, double staying = none) =>
        UnitRegroupPlanner.GoesAlong(unit, others, going, staying, 1000);
    Check("what lies in the unit goes, whoever is near", Goes(0, 0, 900, 1));
    Check("beside it, with nobody else there", Goes(50));
    Check("a unit that stays is nearer, or as near", !Goes(50, 20) && !Goes(50, 50));
    Check("a player who stays is nearer than those who go", !Goes(50, 500, 30, 5));
    Check("a player who goes is nearer, or nobody who stays is in reach", Goes(50, 500, 5, 30));
    Check("a player who stays far away doesn't hold it", Goes(50, 500, none, 5000));
}

// Review finding 8: what becomes of a loose entity; no partition takes part in it.
{
    UnitRegroupPlanner.LooseRide R(UnitRegroupPlanner.LooseKind kind, double distance) =>
        UnitRegroupPlanner.Ride(kind, distance, 10, 1000);
    var floating = UnitRegroupPlanner.LooseKind.Floating;
    var bag = UnitRegroupPlanner.LooseKind.Bag;
    var carried = UnitRegroupPlanner.LooseKind.CarriedBody;
    var lone = UnitRegroupPlanner.LooseKind.LoneBody;
    Check(
        "within unit.looseMeters a floating object or bag rides the unit",
        R(floating, 900) == UnitRegroupPlanner.LooseRide.Near
            && R(bag, 900) == UnitRegroupPlanner.LooseRide.Near,
        ""
    );
    Check(
        "beyond it a bag rides at any distance, reported far; a floating object is held unsaved",
        R(bag, 50_000) == UnitRegroupPlanner.LooseRide.Far
            && R(floating, 1500) == UnitRegroupPlanner.LooseRide.Held,
        ""
    );
    Check(
        "a node with no unit holds everything unsaved; meteors and missiles are never saved",
        R(bag, double.PositiveInfinity) == UnitRegroupPlanner.LooseRide.Held
            && R(UnitRegroupPlanner.LooseKind.Transient, 1) == UnitRegroupPlanner.LooseRide.Never,
        ""
    );
    Check(
        "a body rides only the unit that carries it; a lone body is SE-2940's, near or far",
        R(carried, 0) == UnitRegroupPlanner.LooseRide.Near
            && R(lone, 20) == UnitRegroupPlanner.LooseRide.Never
            && R(lone, 5000) == UnitRegroupPlanner.LooseRide.Never,
        ""
    );
    Check(
        "the voxel reset needs the place of every bag outside the unit's sphere, not of loose ore (SE-3227)",
        UnitRegroupPlanner.IsRider(bag, 11, 10)
            && UnitRegroupPlanner.IsRider(bag, 50_000, 10)
            && !UnitRegroupPlanner.IsRider(bag, 9, 10)
            && !UnitRegroupPlanner.IsRider(floating, 11, 10)
            && !UnitRegroupPlanner.IsRider(carried, 11, 10),
        ""
    );
    double[][] far = UnitRegroupPlanner.FarRiders([(5000.04, 0, 1), (-3000, 10.06, 2.5)]);
    Check(
        "far riders are reported rounded and sorted",
        far.Length == 2 && far[0].SequenceEqual(new[] { -3000, 10.1, 2.5 }) && far[1][0] == 5000,
        string.Join(" ", far.Select(p => string.Join(",", p)))
    );
}

// SE-2939 (Viktor): a ship resting on a pad is in the pad's unit, lock or no lock.
{
    bool L(double gap, bool aRest, bool bRest, long aUnit, long bUnit) =>
        UnitRegroupPlanner.RestLinked(gap, aRest, bRest, aUnit, bUnit, 1, 5);
    Check(
        "a ship at rest on a pad joins it; one moving past doesn't",
        L(0, true, true, 0, 7) && L(0.8, true, true, 3, 7) && !L(0, false, true, 3, 7),
        ""
    );
    Check(
        "a ship of the pad's unit stays with it within the leave gap, moving or not, and leaves beyond it",
        L(4, false, true, 7, 7) && !L(6, true, true, 7, 7) && !L(2, true, true, 3, 7),
        ""
    );
    Check(
        "box gap: touching is 0, apart along x is the distance",
        UnitRegroupPlanner.BoxGap((0, 0, 0), (2, 2, 2), (2, 0, 0), (3, 1, 1)) == 0
            && UnitRegroupPlanner.BoxGap((0, 0, 0), (2, 2, 2), (5, 0, 0), (6, 1, 1)) == 3,
        ""
    );
    List<IReadOnlyCollection<long>> joined = UnitRegroupPlanner.Join(
        new IReadOnlyCollection<long>[] { new long[] { 1, 2 }, new long[] { 3 }, new long[] { 4 } },
        new[] { (2L, 3L) }
    );
    var plan = UnitRegroupPlanner.Make(
        joined,
        new Dictionary<long, long>
        {
            [1] = 1,
            [2] = 1,
            [3] = 3,
        },
        new HashSet<long> { 1, 3 }
    );
    Check(
        "a ship unit resting on a pad unit merges into it; a grid nearby on its own stays apart",
        joined.Count == 2
            && plan.Units.TryGetValue(1, out long[] pad)
            && pad.SequenceEqual(new long[] { 1, 2, 3 })
            && plan.Ended.SequenceEqual(new long[] { 3 })
            && plan.Created.SequenceEqual(new long[] { 4 }),
        string.Join(" ", joined.Select(c => string.Join(",", c)))
    );
}

// SE-2939 gap 12: a unit keeps its node out of dormancy; a node left with ghosts only may sleep again.
{
    var unit = new UnitNodeState(8);
    bool ghost = !unit.KeepsNodeAwake;
    unit.OnDecision(1, "one", "one", true);
    bool owner = unit.KeepsNodeAwake;
    unit.OnDecision(2, "two", "one", true);
    bool dropped = !unit.KeepsNodeAwake;
    var shadow = new UnitNodeState(9) { Role = UnitNodeState.Shadow };
    var parked = new UnitNodeState(10) { Role = UnitNodeState.Parked };
    Check(
        "a ghost lets the node sleep; an owned, shadowed or parked unit keeps it awake; dropped, it may sleep again",
        ghost && owner && dropped && shadow.KeepsNodeAwake && parked.KeepsNodeAwake,
        $"{ghost} {owner} {dropped}"
    );
}

// SE-2995: what LocateEntity tells a plugin about an entity that is no grid of a unit.
{
    var body = LooseResidence.Kind.Body;
    var loose = LooseResidence.Kind.Loose;
    var other = LooseResidence.Kind.Other;
    var local = LooseResidence.Held.Local;
    var frozen = LooseResidence.Held.Frozen;
    var unowned = LooseResidence.Held.Unowned;
    Check(
        "a body alone and a floating object no unit adopted are local on the node that has them, in no scope",
        LooseResidence.Of(body, false, 0, null) == (local, 0)
            && LooseResidence.Of(loose, false, 0, null) == (local, 0)
    );
    Check(
        "a standing body and a loose entity of a unit simulated here are local in the unit's scope",
        LooseResidence.Of(body, false, 7, UnitNodeState.Sim) == (local, 7)
            && LooseResidence.Of(loose, false, 7, UnitNodeState.Sim) == (local, 7)
    );
    Check(
        "a body that went with a unit at T or was released is frozen, alone or aboard",
        LooseResidence.Of(body, true, 0, null) == (frozen, 0)
            && LooseResidence.Of(body, true, 7, UnitNodeState.Sim) == (frozen, 7)
            && LooseResidence.Of(body, true, 7, UnitNodeState.Stopped) == (frozen, 7)
    );
    Check(
        "everything aboard a stopped unit is frozen in its scope, also a body with no client (an NPC)",
        LooseResidence.Of(loose, false, 7, UnitNodeState.Stopped) == (frozen, 7)
            && LooseResidence.Of(body, false, 7, UnitNodeState.Stopped) == (frozen, 7)
    );
    Check(
        "a parked unit holds its loose entities frozen; a controlled body stays local, in no scope",
        LooseResidence.Of(loose, false, 7, UnitNodeState.Parked) == (frozen, 7)
            && LooseResidence.Of(body, false, 7, UnitNodeState.Parked) == (local, 0)
    );
    Check(
        "a leftover of a unit decided to another node (a ghost or shadow here) is an unowned copy in the unit's scope",
        LooseResidence.Of(loose, false, 7, UnitNodeState.Ghost) == (unowned, 7)
            && LooseResidence.Of(loose, false, 7, UnitNodeState.Shadow) == (unowned, 7)
            && LooseResidence.Of(body, false, 7, UnitNodeState.Ghost) == (unowned, 7)
            && LooseResidence.Of(body, true, 7, UnitNodeState.Ghost) == (unowned, 7)
    );
    Check(
        "a voxel, a safe zone or a grid without a unit is unowned whatever else is said: it is on every node or unplaced",
        LooseResidence.Of(other, false, 0, null) == (unowned, 0)
            && LooseResidence.Of(other, true, 7, UnitNodeState.Sim) == (unowned, 0)
    );
    Check(
        "only a grid held here is reported as a jump obstacle, not a body or a floating object held here",
        LooseResidence.BlocksJump(true, true)
            && !LooseResidence.BlocksJump(false, true)
            && !LooseResidence.BlocksJump(true, false)
    );
}

// SE-2996: the frozen mark (CometWorks.Cluster.IsFrozen) is the negation of Acts.
{
    var ghost = new UnitNodeState(20);
    var shadow = new UnitNodeState(21) { Role = UnitNodeState.Shadow };
    var parked = new UnitNodeState(22) { Role = UnitNodeState.Parked };
    var owned = new UnitNodeState(23);
    owned.OnDecision(1, "one", "one", true);
    bool simulated = owned.Role == UnitNodeState.Sim && owned.Acts;
    bool granted = owned.OnGrant(2, "two") && owned.Role == UnitNodeState.Sim && !owned.Acts;
    bool stopped = owned.Stop(2) && owned.Role == UnitNodeState.Stopped && !owned.Acts;
    var back = new UnitNodeState(24);
    back.OnDecision(1, "one", "one", true);
    back.OnGrant(2, "two");
    back.OnDecision(3, "one", "one", true);
    var dropped = new UnitNodeState(25);
    dropped.OnDecision(1, "one", "one", true);
    dropped.OnDecision(2, "two", "one", true);
    Check(
        "a plugin may act on a unit simulated here; not on a ghost, a shadow or a parked unit",
        simulated && !ghost.Acts && !shadow.Acts && !parked.Acts,
        $"{simulated} {ghost.Acts} {shadow.Acts} {parked.Acts}"
    );
    Check(
        "nor on a unit granted to another node, before or after it stops for the flip",
        granted && stopped,
        $"{granted} {stopped}"
    );
    Check(
        "a unit decided back to its owner may be acted on again; one decided away may not",
        back.Acts && !dropped.Acts,
        $"{back.Acts} {back.Role} {back.FlipGrant} {dropped.Acts}"
    );
}

// SE-3016: a node builds the units it resumes under a time budget per frame (UnitBuildQueue). The clock is the test's:
// each build moves it by the unit's cost. A unit's blocks are 3 per ms of cost unless given.
{
    long now = 0;
    List<long> order = new();
    UnitBuildQueue Queue(params (long Unit, int CostMs, bool Static)[] units)
    {
        now = 0;
        order = new();
        var queue = new UnitBuildQueue(() => now);
        foreach ((long unit, int cost, bool isStatic) in units)
            queue.Add(
                unit,
                cost * 3,
                isStatic,
                () =>
                {
                    now += cost;
                    order.Add(unit);
                }
            );
        return queue;
    }
    List<int> Frames(UnitBuildQueue queue, int budgetMs)
    {
        List<int> frames = new();
        while (queue.Count > 0 && frames.Count < 1000)
        {
            frames.Add(queue.RunFrame(budgetMs).Count);
            now += 16;
        }
        return frames;
    }

    // The ticket's case, scaled: 95 units of 600 ms each built in one frame of 57 s. With 100 ms per frame, one each.
    var many = Queue(Enumerable.Range(1, 95).Select(i => ((long)i, 600, false)).ToArray());
    Check("build queue: units and blocks counted", many.Count == 95 && many.Blocks == 95 * 1800);
    List<int> frames = Frames(many, 100);
    Check(
        "build budget: 95 units of 600 ms spread over 95 frames, none longer than one unit",
        frames.Count == 95 && frames.All(built => built == 1),
        $"{frames.Count} frames, largest {frames.Max()}"
    );
    Check(
        "build order: equal units build in their order of arrival",
        order.SequenceEqual(Enumerable.Range(1, 95).Select(i => (long)i))
    );
    Check("build queue: empty after the last frame", many.Count == 0 && many.Blocks == 0);

    // Small units share a frame until the budget is spent: 30 ms each, 100 ms: 4 per frame (the 4th crosses it).
    frames = Frames(
        Queue(Enumerable.Range(1, 10).Select(i => ((long)i, 30, false)).ToArray()),
        100
    );
    Check(
        "build budget: small units fill a frame up to the budget",
        frames.SequenceEqual([4, 4, 2]),
        string.Join(",", frames)
    );

    // The Gateway's rule for supports (UnitRestPlacement.Neighbors): static first, then bigger, then arrival. A ship
    // (1, 3) arrives before its pad (2, static) and a larger ship (4): the pad is built first, over several frames.
    (long, int, bool)[] mixed =
    [
        (1, 200, false),
        (2, 300, true),
        (3, 200, false),
        (4, 900, false),
        (5, 800, true),
        (6, 300, true),
    ];
    frames = Frames(Queue(mixed), 100);
    Check(
        "build order: statics before dynamics, larger before smaller, ties by arrival, across frames",
        order.SequenceEqual([5L, 2, 6, 4, 1, 3]) && frames.Count == 6,
        string.Join(",", order) + " in " + frames.Count + " frames"
    );
    // A unit that arrives while others wait takes its place by the same rule, not at the end.
    var late = Queue((1, 200, false), (2, 200, false), (3, 200, false));
    late.RunFrame(100);
    late.Add(8, 0, false, () => order.Add(8));
    late.Add(9, 30, true, () => order.Add(9));
    Frames(late, 100);
    Check(
        "build order: a static unit that arrives later passes the waiting ships, a small ship goes last",
        order.SequenceEqual([1L, 9, 2, 3, 8]),
        string.Join(",", order)
    );

    // One unit larger than the budget builds alone in its frame, and the units behind it wait for the next.
    var big = Queue((1, 20, false), (2, 5000, false), (3, 20, false), (4, 20, false));
    frames = Frames(big, 100);
    Check(
        "build budget: an oversized unit builds alone, the rest follows in the next frame",
        frames.SequenceEqual([1, 3]) && order.SequenceEqual([2L, 1, 3, 4]),
        string.Join(",", frames) + " order " + string.Join(",", order)
    );
    var alone = Queue((1, 5000, false), (2, 5000, false));
    Check(
        "build budget: two oversized units take a frame each",
        Frames(alone, 100).SequenceEqual([1, 1])
    );

    // Zero and negative: no limit, every unit in one frame, in the same order; never "build nothing".
    foreach (int budget in new[] { 0, -1, int.MinValue })
    {
        var all = Queue(mixed);
        int built = all.RunFrame(budget).Count;
        Check(
            $"build budget {budget}: no limit, all 6 in one frame in the same order",
            built == 6 && all.Count == 0 && order.SequenceEqual([5L, 2, 6, 4, 1, 3]),
            string.Join(",", order)
        );
    }
    // The smallest budget still builds a unit per frame, and an empty queue builds nothing.
    var tiny = Queue((1, 600, false), (2, 600, false));
    Check(
        "build budget 1 ms: one unit per frame",
        tiny.RunFrame(1).SequenceEqual([1L]) && tiny.Count == 1
    );
    Check("build queue: an empty frame builds nothing", Queue().RunFrame(100).Count == 0);
    // Builds that cost no time (the unit went elsewhere while it waited) do not hold the others back.
    frames = Frames(
        Queue(Enumerable.Range(1, 200).Select(i => ((long)i, 0, false)).ToArray()),
        100
    );
    Check(
        "build budget: 200 builds that cost nothing run in one frame",
        frames.SequenceEqual([200])
    );
    // SE-3335: a large pad is made over several frames. The small ships behind it wait, whatever budget is left.
    var held = new UnitBuildQueue(() => now);
    order = new();
    held.Add(1, 100, false, () => order.Add(1));
    held.Add(2, 5000, true, () => held.Held = true);
    Check(
        "build queue: nothing is built behind a unit that is still being made",
        held.RunFrame(100).SequenceEqual([2L])
            && held.RunFrame(100).Count == 0
            && held.RunFrame(0).Count == 0
            && order.Count == 0
            && held.Count == 1
    );
    held.Held = false;
    Check(
        "build queue: and it goes on after that",
        held.RunFrame(100).SequenceEqual([1L]) && order.SequenceEqual([1L]) && held.Count == 0
    );
    // A build that throws still leaves the queue: the count comes down.
    var broken = new UnitBuildQueue(() => now);
    broken.Add(1, 10, false, () => throw new InvalidOperationException("test"));
    bool threw = false;
    try
    {
        broken.RunFrame(100);
    }
    catch (InvalidOperationException)
    {
        threw = true;
    }
    Check("build queue: a failed build is not counted as waiting", threw && broken.Count == 0);
}

// SE-3029: the overlap test of a takeover (UnitOverlap). Large cells are 2.5 m, small ones 0.5 m; the tolerance is
// the default of flip.overlapToleranceCm.
{
    const float large = 2.5f,
        small = 0.5f,
        tolerance = 0.25f;

    UnitOverlap.Body Grid(
        float size,
        MatrixD world,
        IEnumerable<Vector3I> cells,
        int kind = UnitOverlap.Cube
    )
    {
        HashSet<Vector3I> set = cells.ToHashSet();
        Vector3I min = Vector3I.MaxValue,
            max = Vector3I.MinValue;
        foreach (Vector3I cell in set)
        {
            min = Vector3I.Min(min, cell);
            max = Vector3I.Max(max, cell);
        }
        return new UnitOverlap.Body
        {
            World = world,
            CellSize = size,
            Min = min,
            Max = max,
            Blocks = set.Select(cell => (cell, cell, kind == UnitOverlap.Cube)),
            At = cell => set.Contains(cell) ? kind : UnitOverlap.Empty,
        };
    }

    IEnumerable<Vector3I> Box(Vector3I min, Vector3I max)
    {
        for (int x = min.X; x <= max.X; x++)
        for (int y = min.Y; y <= max.Y; y++)
        for (int z = min.Z; z <= max.Z; z++)
            yield return new Vector3I(x, y, z);
    }

    MatrixD At(double x, double y = 0, double z = 0) =>
        MatrixD.CreateTranslation(new Vector3D(x, y, z));

    // Any block counts for a moving pair, only a full armor cube inside a full armor cube for one at rest.
    int Moving(UnitOverlap.Body a, UnitOverlap.Body b) =>
        UnitOverlap.Test(a, b, tolerance, cubesOnly: false).Cells;
    int Resting(UnitOverlap.Body a, UnitOverlap.Body b) =>
        UnitOverlap.Test(a, b, tolerance, cubesOnly: true).Cells;

    // Two ships of 3 x 3 x 3 large armor cubes (7.5 m), the second moved along X.
    IEnumerable<Vector3I> ship = Box(new Vector3I(-1), new Vector3I(1));
    UnitOverlap.Body a = Grid(large, At(1000), ship);
    UnitOverlap.Body Other(double gap) => Grid(large, At(1000 + 7.5 + gap), ship);

    (int inside, float depth) = UnitOverlap.Test(
        a,
        Grid(large, At(1001, 0.5, 0.3), ship),
        0.25f,
        false
    );
    Check(
        "overlap: one ship inside the other",
        inside > 20 && depth > 1,
        $"{inside} cells, {depth:F2} m"
    );
    Check("overlap: the same pair at rest", Resting(a, Grid(large, At(1001, 0.5, 0.3), ship)) > 20);
    Check("overlap: a full block deep", Moving(a, Other(-2.5)) > 0 && Resting(a, Other(-2.5)) > 0);
    Check("overlap: half a meter deep", Moving(a, Other(-0.5)) > 0);
    (_, depth) = UnitOverlap.Test(a, Other(-0.5), tolerance, false);
    Check("overlap: the depth is reported", Math.Abs(depth - 0.5f) < 0.01f, $"{depth:F3} m");
    Check(
        "overlap: hulls that touch are clear",
        Moving(a, Other(0)) == 0 && Resting(a, Other(0)) == 0
    );
    Check("overlap: a landing gear 5 cm into the pad is clear", Moving(a, Other(-0.05)) == 0);
    Check("overlap: 20 cm is within the tolerance", Moving(a, Other(-0.2)) == 0);
    Check("overlap: a gap is clear", Moving(a, Other(0.3)) == 0 && Moving(a, Other(50)) == 0);
    Check(
        "overlap: the order of the grids does not matter",
        Moving(Other(-0.5), a) == Moving(a, Other(-0.5))
    );

    // SE-3484: the way out of a grid of another node (PushSearch).
    Vector3D[] ways =
    [
        Vector3D.Left,
        Vector3D.Right,
        Vector3D.Down,
        Vector3D.Up,
        Vector3D.Forward,
        Vector3D.Backward,
    ];
    PushSearch.Obstacle Part(UnitOverlap.Body body, bool ghost = false) =>
        new(
            body,
            new BoundingBoxD(
                ((Vector3D)body.Min - 0.5) * body.CellSize + body.World.Translation,
                ((Vector3D)body.Max + 0.5) * body.CellSize + body.World.Translation
            ),
            ghost
        );
    PushSearch.Result Way(
        IEnumerable<PushSearch.Obstacle> others,
        IEnumerable<PushSearch.Zone>? zones = null,
        IEnumerable<PushSearch.Obstacle>? unit = null
    ) =>
        new PushSearch(
            unit ?? [Part(a)],
            others,
            (zones ?? []).Select((zone, i) => ((long)i, zone)),
            ways,
            0.05f
        ).Run();
    // Ships of 7.5 m, so 5 m inside a ghost to the right of it means out to the left after 5 m.
    PushSearch.Obstacle inGhost = Part(Other(-5), ghost: true);
    Check(
        "push-out: the shortest way",
        Way([inGhost]) is { Meters: 5 } shortest && shortest.Way == Vector3D.Left,
        Way([inGhost]).ToString()
    );
    PushSearch.Obstacle wall = Part(Grid(large, At(1000 - 8), ship));
    Check("push-out: not into a real grid", Way([inGhost, wall]).Way != Vector3D.Left);
    PushSearch.Obstacle ghostWall = Part(Grid(large, At(1000 - 8), ship), ghost: true);
    Check("push-out: not through another ghost", Way([inGhost, ghostWall]).Way != Vector3D.Left);
    PushSearch.Obstacle thin = Part(Grid(small, At(1000 - 7, 0, 0), [new Vector3I(0)]));
    Check("push-out: nor through a single small block", Way([inGhost, thin]).Way != Vector3D.Left);
    PushSearch.Obstacle touched = Part(Grid(large, At(1000, 0, 7.4), ship));
    Check(
        "push-out: a grid it lies on does not hold it",
        Way([inGhost, touched]) is { Meters: 5 } along && along.Way == Vector3D.Left
    );
    PushSearch.Zone Sphere(double x, double radius, double y = 0) =>
        new(At(1000 + x, y), default, radius);
    PushSearch.Zone Cube(double x, double half) => new(At(1000 + x), new Vector3D(half), 0);
    // The ship reaches 3.75 m from 1000 to each side, and its corners 6.5 m.
    foreach (
        var (name, round) in new (string, Func<double, double, PushSearch.Zone>)[]
        {
            ("round", (x, size) => Sphere(x, size)),
            ("square", Cube),
        }
    )
    {
        Check(
            $"push-out: not into a {name} safe zone",
            Way([inGhost], [round(-12, 6)]).Way != Vector3D.Left
        );
        Check(
            $"push-out: a {name} zone that holds the ship keeps it",
            Way([inGhost], [round(0, 7)]).Meters == 0,
            Way([inGhost], [round(0, 7)]).ToString()
        );
        Check(
            $"push-out: within a large {name} zone it gets out",
            Way([inGhost], [round(0, 20)]) is { Meters: 5 } within && within.Way == Vector3D.Left
        );
        Check(
            $"push-out: partly in a {name} zone, it leaves that",
            Way([inGhost], [round(8, 7)]) is { Meters: 5 } leaves && leaves.Way == Vector3D.Left
        );
        Check(
            $"push-out: partly in a {name} zone, it goes no deeper",
            Way([inGhost], [round(-8, 7)]) is { Meters: > 0 } other && other.Way != Vector3D.Left
        );
    }
    MatrixD slanted = MatrixD.CreateRotationZ(Math.PI / 4);
    slanted.Translation = At(1000).Translation;
    Check(
        "push-out: a turned box zone keeps the ship, too",
        Way([inGhost], [new PushSearch.Zone(slanted, new Vector3D(7), 0)]).Meters == 0
            && Way([inGhost], [new PushSearch.Zone(slanted, new Vector3D(12), 0)]).Meters == 5
    );
    Check(
        "push-out: a zone keeps each grid of the unit it holds",
        Way([inGhost], [Sphere(0, 7)], [Part(a), Part(Grid(large, At(1000, 7.5), ship))]).Meters
            == 0
    );
    Check(
        "push-out: every grid of the unit gets out",
        Way([inGhost], unit: [Part(a), Part(Grid(large, At(1000, 7.5), ship))])
            is { Meters: 5 } both
            && both.Way == Vector3D.Left
    );
    PushSearch.Obstacle[] cage =
    [
        inGhost,
        .. ways.Select(way => Part(Grid(large, At(1000 + way.X * 8, way.Y * 8, way.Z * 8), ship))),
    ];
    Check("push-out: no way at all", Way(cage).Meters == 0);

    // A corner of a ship turned 45 degrees pokes into the other's side: no corner of the other is inside it.
    MatrixD turned = MatrixD.CreateRotationZ(Math.PI / 4);
    turned.Translation = new Vector3D(1000 + 3.75 + 3.75 * Math.Sqrt(2) - 1, 0, 0);
    Check("overlap: a turned ship's corner 1 m inside", Moving(a, Grid(large, turned, ship)) > 0);
    turned.Translation = new Vector3D(1000 + 3.75 + 3.75 * Math.Sqrt(2) + 0.1, 0, 0);
    Check("overlap: a turned ship's corner 10 cm away", Moving(a, Grid(large, turned, ship)) == 0);

    // A hangar: a shell of large cubes around 5 x 5 x 5 empty cells (12.5 m inside, from -6.25 to 6.25).
    UnitOverlap.Body hangar = Grid(
        large,
        At(0),
        Box(new Vector3I(-3), new Vector3I(3))
            .Where(cell =>
                Math.Max(Math.Max(Math.Abs(cell.X), Math.Abs(cell.Y)), Math.Abs(cell.Z)) == 3
            )
    );
    // A small ship of 5 x 3 x 5 small cubes: 2.5 x 1.5 x 2.5 m, its belly at y - 0.75.
    IEnumerable<Vector3I> smallShip = Box(new Vector3I(-2, -1, -2), new Vector3I(2, 1, 2));
    UnitOverlap.Body Parked(double y, MatrixD? turn = null)
    {
        MatrixD world = turn ?? MatrixD.Identity;
        world.Translation = new Vector3D(0, y, 0);
        return Grid(small, world, smallShip);
    }
    Check(
        "overlap: parked on the hangar floor with 3 cm of clearance",
        Moving(hangar, Parked(-6.25 + 0.75 + 0.03)) == 0 && Resting(hangar, Parked(-5.47)) == 0
    );
    Check("overlap: parked on the floor, touching", Moving(hangar, Parked(-5.5)) == 0);
    Check(
        "overlap: floating in the hangar, turned",
        Moving(hangar, Parked(0, MatrixD.CreateFromYawPitchRoll(0.5, 0.3, 0.2))) == 0
    );
    Check(
        "overlap: a small ship sunk 1 m into the floor",
        Moving(hangar, Parked(-6.5)) > 0 && Resting(hangar, Parked(-6.5)) > 0
    );
    Check("overlap: a small ship inside the wall", Moving(hangar, Parked(-7.5)) == 75);

    // A station ring in the XY plane, 25 m in radius, and a ship flying through along Z.
    UnitOverlap.Body ring = Grid(
        large,
        At(0),
        Enumerable
            .Range(0, 360)
            .Select(degree => new Vector3I(
                (int)Math.Round(10 * Math.Cos(degree * Math.PI / 180)),
                (int)Math.Round(10 * Math.Sin(degree * Math.PI / 180)),
                0
            ))
    );
    Check(
        "overlap: a ship in the hollow of a ring",
        Moving(ring, Grid(large, At(0), ship)) == 0
            && Moving(ring, Grid(large, At(3, -4, 1), ship)) == 0
            && Moving(ring, Grid(small, At(0), smallShip)) == 0
    );
    Check("overlap: a ship crossing the ring's rim", Moving(ring, Grid(large, At(24), ship)) > 0);

    // At rest only cube in cube counts: a rover on a ramp shares the cells of the slope blocks, and a sloped hull
    // lying on a pad shares the cells of the pad's cubes.
    IEnumerable<Vector3I> strip = Box(new Vector3I(0), new Vector3I(3, 0, 0));
    UnitOverlap.Body ramp = Grid(large, At(0), strip, UnitOverlap.Block);
    UnitOverlap.Body pad = Grid(large, At(0), strip);
    UnitOverlap.Body rover = Grid(small, At(2.5, 0.4, 0), smallShip);
    UnitOverlap.Body slopes = Grid(small, At(2.5, 0.4, 0), smallShip, UnitOverlap.Block);
    Check("overlap: a rover parked on a ramp is clear", Resting(ramp, rover) == 0);
    Check("overlap: a sloped hull lying on a pad is clear", Resting(pad, slopes) == 0);
    Check("overlap: a rover at rest inside the pad's cubes", Resting(pad, rover) > 0);
    Check(
        "overlap: a ship flying through the ramp's blocks",
        Moving(ramp, rover) > 0 && Moving(pad, slopes) > 0
    );
    Check(
        "overlap: a tolerance larger than the cells switches the test off",
        UnitOverlap.Test(a, Other(-2.5), 6, false).Cells == 0
    );

    // The cells found are the first grid's, whichever of the two is sampled: the blocks the shape test looks at.
    HashSet<Vector3I> found = new();
    UnitOverlap.Test(a, Other(-0.5), tolerance, false, found);
    Check(
        "overlap: the cells found are the first grid's facing side",
        found.Count == 9 && found.All(cell => cell.X == 1),
        string.Join(" ", found)
    );
    found.Clear();
    UnitOverlap.Test(Parked(-6.5), hangar, tolerance, false, found);
    Check(
        "overlap: the small grid's two layers found in the big one's floor",
        found.Count == 50 && found.All(cell => cell.Y <= 0),
        string.Join(" ", found)
    );
    found.Clear();
    UnitOverlap.Test(hangar, Parked(-6.5), tolerance, false, found);
    Check(
        "overlap: the big grid's cells found under the small one",
        found.Count == 1 && found.Contains(new Vector3I(0, -3, 0)),
        string.Join(" ", found)
    );

    // With the block count known, a grid is walked by its cells around the other one where that is fewer: the same
    // answer as by its blocks.
    UnitOverlap.Body Counted(UnitOverlap.Body body) =>
        new()
        {
            World = body.World,
            CellSize = body.CellSize,
            Min = body.Min,
            Max = body.Max,
            Count = 1000000,
            Blocks = body.Blocks,
            At = body.At,
        };
    MatrixD poked = MatrixD.CreateRotationZ(Math.PI / 4);
    poked.Translation = new Vector3D(1000 + 3.75 + 3.75 * Math.Sqrt(2) - 1, 0, 0);
    (UnitOverlap.Body, UnitOverlap.Body)[] pairs =
    [
        (a, Other(-0.5)),
        (a, Other(0.3)),
        (a, Grid(large, poked, ship)),
        (hangar, Parked(-6.5)),
        (hangar, Parked(0, MatrixD.CreateFromYawPitchRoll(0.5, 0.3, 0.2))),
        (ring, Grid(large, At(24), ship)),
        (pad, rover),
    ];
    Check(
        "overlap: walked by cells or by blocks, the same answer",
        pairs.All(pair =>
            new[] { false, true }.All(cubes =>
                UnitOverlap.Test(pair.Item1, pair.Item2, tolerance, cubes)
                == UnitOverlap.Test(Counted(pair.Item1), Counted(pair.Item2), tolerance, cubes)
            )
        )
    );
}

// SE-3032: the pilot in a ghost's seat, step by step
{
    // A seat of a full ghost whose client has the grid, before anything was fetched.
    GhostSeatPlan.Facts seat = new(
        Enabled: true,
        BodyHere: false,
        SeatShown: true,
        SeatFree: true,
        HasBuilder: false,
        Fetching: false,
        HasPuppet: false,
        Attached: false,
        Standing: false,
        ClientsHaveGrid: true,
        ClientsHavePuppet: false,
        StoodMs: 0,
        MaxStandMs: 1500
    );
    void Step(string name, GhostSeatPlan.Facts facts, GhostSeatPlan.Step expected)
    {
        GhostSeatPlan.Step step = GhostSeatPlan.Next(facts);
        Check("seat: " + name, step == expected, $"{step}");
    }
    Step("no builder: fetched", seat, GhostSeatPlan.Step.Fetch);
    Step("being fetched: waits", seat with { Fetching = true }, GhostSeatPlan.Step.Wait);
    GhostSeatPlan.Facts built = seat with { HasBuilder = true };
    Step("builder here: built", built, GhostSeatPlan.Step.Build);
    built = built with { HasPuppet = true };
    Step("a client has the grid only: stands first", built, GhostSeatPlan.Step.Stand);
    Step(
        "no client has the grid: sits at once",
        built with
        {
            ClientsHaveGrid = false,
        },
        GhostSeatPlan.Step.Attach
    );
    GhostSeatPlan.Facts standing = built with { Standing = true, StoodMs = 100 };
    Step("standing, not at every client yet: waits", standing, GhostSeatPlan.Step.Wait);
    Step(
        "standing, at every client: sits",
        standing with
        {
            ClientsHavePuppet = true,
        },
        GhostSeatPlan.Step.Attach
    );
    Step("stood too long: sits", standing with { StoodMs = 1500 }, GhostSeatPlan.Step.Attach);
    GhostSeatPlan.Facts sits = built with { Attached = true };
    Step("sits: kept", sits, GhostSeatPlan.Step.Keep);
    // One character, never two, and no puppet without its ghost seat.
    foreach (GhostSeatPlan.Facts has in new[] { built, standing, sits })
    {
        Step("the body is here: closed", has with { BodyHere = true }, GhostSeatPlan.Step.Close);
        Step("no ghost seat: closed", has with { SeatShown = false }, GhostSeatPlan.Step.Close);
        Step("the seat is taken: closed", has with { SeatFree = false }, GhostSeatPlan.Step.Close);
        Step("switched off: closed", has with { Enabled = false }, GhostSeatPlan.Step.Close);
    }
    Step(
        "the body is here, no puppet: none is built",
        seat with
        {
            HasBuilder = true,
            BodyHere = true,
        },
        GhostSeatPlan.Step.Wait
    );
}

// SE-3032: the damage relay of ghost characters (GhostCharacterHitRules)
{
    Check(
        "hits: what a weapon, a tool, a ram or a bite of this node does is relayed",
        new[]
        {
            "Bullet",
            "Bolt",
            "Rocket",
            "Grind",
            "Weld",
            "Drill",
            "Thruster",
            "Environment",
            "Wolf",
        }.All(GhostCharacterHitRules.Relayed)
    );
    Check(
        "hits: a blast and what a body does to itself are not relayed",
        !new[]
        {
            "Explosion",
            "Suicide",
            "Asphyxia",
            "LowPressure",
            "Temperature",
            "Fall",
            "Hunger",
            "",
        }.Any(GhostCharacterHitRules.Relayed)
    );
    Check(
        "hits: bullets go at once, a ram and a grinder are summed",
        !GhostCharacterHitRules.IsSteady("Bullet")
            && GhostCharacterHitRules.IsSteady("Environment")
            && GhostCharacterHitRules.IsSteady("Grind")
    );

    Vector3D victim = new(1000, 0, 0);
    string Refusal(
        float damage = 10,
        int count = 1,
        float cap = 30,
        Vector3D? from = null,
        Vector3D? shown = null,
        double reach = 800,
        double tolerance = 1
    ) =>
        GhostCharacterHitRules.Refusal(
            damage,
            count,
            cap,
            from ?? new Vector3D(500, 0, 0),
            shown ?? victim,
            victim,
            reach,
            tolerance
        );
    Check("hits: a plain hit is applied", Refusal() == null);
    Check("hits: the head shot figure is the cap", Refusal(30) == null && Refusal(30.5f) != null);
    Check(
        "hits: a sum of calls is capped by its count",
        Refusal(90, 3) == null && Refusal(91, 3) == "damage above the weapon's"
    );
    Check("hits: no figure, no cap", Refusal(5000, cap: 0) == null);
    Check(
        "hits: nothing, negative, not a number and no count are malformed",
        new[]
        {
            Refusal(0),
            Refusal(-1),
            Refusal(float.NaN),
            Refusal(float.PositiveInfinity),
            Refusal(count: 0),
        }.All(reason => reason == "malformed")
    );
    Check(
        "hits: beyond the weapon's reach",
        Refusal(from: new Vector3D(100, 0, 0)) == "out of range"
            && Refusal(from: new Vector3D(200, 0, 0)) == null
    );
    Check(
        "hits: an unknown attacker has no place to check",
        GhostCharacterHitRules.Refusal(10, 1, 30, null, victim, victim, 800, 1) == null
    );
    Check(
        "hits: shown within the tolerance of where the victim was",
        Refusal(shown: victim + new Vector3D(0, 0.9, 0)) == null
            && Refusal(shown: victim + new Vector3D(0, 1.1, 0)) == "beyond the tolerance"
            && Refusal(shown: victim + new Vector3D(0, 50, 0), tolerance: 0) == null
    );
    // A body at 100 m/s, fed every 67 ms with 5 ms on the way, shown and hit at any moment between two samples. The
    // clock of the showing node is a millisecond behind, equal or a millisecond ahead.
    foreach (double offset in new[] { -0.001, 0, 0.001 })
    {
        const double measured = 1000,
            transit = 0.005,
            speed = 100;
        double worst = 0,
            off = 0;
        for (double since = 0; since <= 0.075; since += 0.005)
        {
            double now = measured + transit + since;
            (double age, long stamp) = GhostCharacterHitRules.Shown(
                (long)(measured * TimeSpan.TicksPerSecond),
                now + offset - measured,
                0.5
            );
            double shownAt = speed * (measured + age);
            worst = Math.Max(
                worst,
                Math.Abs(shownAt - speed * (stamp / (double)TimeSpan.TicksPerSecond))
            );
            off = Math.Max(off, Math.Abs(shownAt - speed * (now + offset)));
        }
        Check(
            $"hits: clocks {offset} s apart, the moment a ghost shows is where its body was then",
            worst < 0.001
        );
        Check(
            $"hits: clocks {offset} s apart, a ghost is off its body by the clocks only, not by the sample's way",
            off < 0.001
        );
    }
    Check(
        "hits: a ghost whose feed stops shows its last extrapolated moment",
        GhostCharacterHitRules.Shown(1000, 3, 0.5) == (0.5, 1000 + TimeSpan.TicksPerSecond / 2)
    );
    // A rifle round: 800 m at 400 m/s is 2 s of flight, in which both ends move up to 100 m/s.
    Check(
        "hits: reach of a projectile, a tool and a flame",
        GhostCharacterHitRules.Reach("Bullet", 800, 400, 100) == 1200
            && double.IsInfinity(GhostCharacterHitRules.Reach("Rocket", 0, 0, 100))
            && GhostCharacterHitRules.Reach("Grind", 0, 0, 100) == 25
            && GhostCharacterHitRules.Reach("Thruster", 0, 0, 100) == 50
    );
    Check(
        "hits: a tool's figure",
        GhostCharacterHitRules.ToolCap("Weld") == 20
            && GhostCharacterHitRules.ToolCap("Environment") == 0
    );

    GhostCharacterHitRules.Rate rate = new();
    bool first = rate.Take("node-2", 600, 0, 1000);
    bool second = rate.Take("node-2", 400, 500, 1000);
    bool over = rate.Take("node-2", 1, 900, 1000);
    bool other = rate.Take("node-3", 1000, 900, 1000);
    bool next = rate.Take("node-2", 1000, 1000, 1000);
    Check(
        "hits: the rate cap counts hits per key and second",
        first && second && !over && other && next,
        $"{first} {second} {over} {other} {next}"
    );
    Check("hits: a cap of 0 admits everything", rate.Take("node-2", 1_000_000, 1000, 0));
    rate.Trim(5000);
    Check("hits: an ended window is dropped", rate.Take("node-2", 1000, 5000, 1000));

    // A ram calls every frame: 4 frames become one record; a bullet's record is due at once.
    GhostCharacterHitRules.Sums<(long, long, string), float[]> sums = new();
    int records = 0;
    for (int frame = 0; frame < 4; frame++)
        if (
            sums.Add(
                (1, 2, "Environment"),
                frame * 16,
                64,
                () => new[] { 5f, 1 },
                sum =>
                {
                    sum[0] += 5;
                    sum[1]++;
                }
            )
        )
            records++;
    sums.Add((1, 3, "Bullet"), 48, 0, () => new[] { 12f, 1 }, _ => { });
    List<float[]> early = sums.Due(48);
    List<float[]> late = sums.Due(64);
    Check(
        "hits: calls of one cause on one victim are summed into one record",
        records == 1
            && early.Count == 1
            && early[0][0] == 12
            && late.Count == 1
            && late[0][0] == 20
            && late[0][1] == 4
            && sums.Count == 0,
        $"{records} {early.Count} {late.Count}"
    );

    // A ship passes through a ghost for 20 frames, comes back 2 s later, and a second ship hits meanwhile.
    GhostCharacterHitRules.Contacts<string> rams = new(quietMs: 1000, frames: 2);
    int counted = Enumerable
        .Range(0, 80)
        .Count(call => rams.Counts("ship", call / 4 * 16, call / 4));
    Check("hits: a ram counts with all calls of its first two frames", counted == 8, $"{counted}");
    Check(
        "hits: a ram that lasts longer than the pause stays one contact",
        !Enumerable.Range(1, 5).Any(step => rams.Counts("ship", 304 + step * 900, 19 + step * 54))
    );
    Check("hits: another ship's ram counts by itself", rams.Counts("other", 4900, 300));
    Check("hits: a ram after a pause counts again", rams.Counts("ship", 304 + 4500 + 1000, 350));
}

// SE-2860: weapon batches. A node that stands still (SIGSTOP, a long frame) answers late or not at all.
{
    HttpRequestException refused = new(HttpRequestError.ConnectionError, "connection refused");
    TaskCanceledException timedOut = new("timed out");
    int posts = 0;
    (string Answer, bool Undelivered, string Failure) Deliver(params object[] outcomes)
    {
        posts = 0;
        return WeaponRelay
            .Send(
                () =>
                    outcomes[Math.Min(posts++, outcomes.Length - 1)] switch
                    {
                        Exception failure => Task.FromException<string>(failure),
                        object answer => Task.FromResult((string)answer),
                    },
                giveUpMs: 200,
                pauseMs: 5
            )
            .GetAwaiter()
            .GetResult();
    }
    Check("delivery: answered", Deliver("a") == ("a", false, null) && posts == 1);
    Check(
        "delivery: nobody there, the missiles fly on here",
        Deliver(refused).Undelivered && posts == 2
    );
    Check(
        "delivery: a late answer after timeouts counts",
        Deliver(timedOut, timedOut, "a").Answer == "a"
    );
    (string answer, bool undelivered, _) = Deliver(timedOut);
    Check(
        "delivery: no answer, the fate is unknown and nothing is put back",
        answer == null && !undelivered && posts > 2,
        $"{posts} posts"
    );
    Check(
        "delivery: a refusal after a timeout does not prove that the first post was not taken",
        Deliver(timedOut, refused) is { Answer: null, Undelivered: false }
    );
    Check(
        "delivery: 503 and 403 took nothing, 500 and 504 may have",
        WeaponRelay.NotTaken(
            new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable)
        )
            && WeaponRelay.NotTaken(new HttpRequestException("no", null, HttpStatusCode.Forbidden))
            && !WeaponRelay.NotTaken(
                new HttpRequestException("failed", null, HttpStatusCode.InternalServerError)
            )
            && !WeaponRelay.NotTaken(
                new HttpRequestException("proxy", null, HttpStatusCode.GatewayTimeout)
            )
            && !WeaponRelay.NotTaken(
                new HttpRequestException(HttpRequestError.ResponseEnded, "connection broke")
            )
    );
}
{
    WeaponInbox<string, string> inbox = new(limit: 3, keepMs: 1000);
    List<string> applied = [];
    string Apply(string batch)
    {
        applied.Add(batch);
        return batch == "bad" ? throw new InvalidOperationException("bad batch") : "took " + batch;
    }
    Task<string> second = inbox.Put("a", 2, "a2", out bool added2);
    Task<string> first = inbox.Put("a", 1, "a1", out bool added1);
    Task<string> repeat = inbox.Put("a", 2, "a2 again", out bool addedAgain);
    Check("inbox: a waiting batch repeated gets the same answer", repeat == second && !addedAgain);
    Check("inbox: nothing is applied before the game thread comes", applied.Count == 0);
    inbox.Put("a", 3, "a3", out _);
    Check(
        "inbox: a source over its limit is turned away",
        inbox.Put("a", 4, "a4", out bool added4) == null && !added4
    );
    Check("inbox: a repeat is answered even then", inbox.Put("a", 1, "a1", out _) == first);
    Task<string> other = inbox.Put("b", 1, "b1", out bool addedB);
    Check("inbox: another source is not", other != null && addedB && added1 && added2);
    foreach (string source in new[] { "a", "a", "b", "a", "a" })
        inbox.ApplyNext(source, Apply, 0);
    Check(
        "inbox: each source in its own order, once",
        applied.SequenceEqual(["a1", "a2", "b1", "a3"]),
        string.Join(" ", applied)
    );
    Check("inbox: answers", first.Result == "took a1" && second.Result == "took a2");
    Check(
        "inbox: a repeat after the answer applies nothing",
        inbox.Put("a", 2, "a2", out bool addedLate).Result == "took a2" && !addedLate
    );
    Check(
        "inbox: a batch turned away can come again",
        inbox.Put("a", 4, "a4", out added4) != null && added4
    );
    inbox.ApplyNext("a", Apply, 500);
    Task<string> bad = inbox.Put("a", 5, "bad", out _);
    inbox.ApplyNext("a", Apply, 1400);
    Check("inbox: a failure is an answer", bad.IsFaulted && bad.Exception != null);
    Check(
        "inbox: answers are forgotten by age, not by number",
        inbox.Put("a", 4, "a4", out bool added5) != null
            && !added5
            && inbox.Put("a", 1, "a1", out bool addedOld) != null
            && addedOld
    );
}
{
    // Damage waits for the explosions before it, not for the ones that follow.
    HeldUntil<string> held = new();
    List<(long Frame, string Item)> shown = [];
    for (long frame = 0; frame < 300; frame++)
    {
        // An explosion every frame, done 5 frames on, and its damage.
        held.Add(frame + 5, "blast " + frame);
        while (held.TryTake(frame, out string item))
            shown.Add((frame, item));
    }
    Check(
        "held damage: shown 6 frames after its blast in an endless battle",
        shown.Count == 294
            && shown.Select((due, index) => due == (index + 6, "blast " + index)).All(ok => ok),
        $"{shown.Count} shown"
    );
}
{
    // Ghosts on a line, a blast of 20 m at 100: every ray meets what a scan of all ghosts finds.
    double[] ghosts = Enumerable.Range(0, 500).Select(index => (double)index).ToArray();
    int scans = 0;
    NearBlast<double> near = new();
    List<double> Near(double center, double reach, long frame) =>
        near.Of(
            new Vector3D(center, 0, 0),
            reach,
            frame,
            () =>
            {
                scans++;
                return ghosts;
            },
            ghost => Math.Abs(ghost - center)
        );
    bool all = true;
    for (int ray = 0; ray < 1000; ray++)
        all &= Near(100, 20, 7).Count == 41;
    Check("near blast: one scan for all rays", all && scans == 1, $"{scans} scans");
    Check(
        "near blast: a ray from farther out widens it",
        Near(100, 25, 7).Count == 51 && scans == 2
    );
    Check(
        "near blast: the wider list serves the shorter ray",
        Near(100, 20, 7).Count == 51 && scans == 2
    );
    Check("near blast: another center", Near(300, 20, 7).Count == 41 && scans == 3);
    Check("near blast: the ghosts of another frame", Near(300, 20, 8).Count == 41 && scans == 4);
}
{
    double[][] parts =
    [
        [1, 2],
        [double.NaN],
        [3, double.PositiveInfinity],
        [4],
    ];
    bool throws = false;
    try
    {
        JsonSerializer.Serialize(parts);
    }
    catch (ArgumentException)
    {
        throws = true;
    }
    double[][] sendable = WeaponRelay.Sendable(parts);
    Check(
        "a NaN or an infinity costs its own part only",
        throws && sendable.SequenceEqual([parts[0], parts[3]])
    );
}

// SE-3526: where a ship that went through a wall goes back to (WayBack). It flies along X; a place is free
// unless it is in one of the walls.
{
    string Back(double stuck, double[] places, params (double From, double To)[] walls)
    {
        WayBack way = new();
        foreach (double x in places)
            way.Add(MatrixD.CreateTranslation(x, 0, 0), 0);
        way.Passed(
            MatrixD.CreateTranslation(stuck, 0, 0),
            [Vector3D.Zero],
            (_, _) => true,
            (from, to) =>
                walls.Any(wall =>
                    from.X < wall.From && to.X > wall.From || from.X > wall.To && to.X < wall.To
                ),
            _ => true
        );
        return
            way.Find(
                new Vector3D(stuck, 0, 0),
                by => !walls.Any(wall => stuck + by.X >= wall.From && stuck + by.X <= wall.To)
            )
                is { } move
            ? (stuck + move.X).ToString("F2", System.Globalization.CultureInfo.InvariantCulture)
            : "none";
    }

    Check("way back: close to the wall it is stuck in", Back(10, [0, 5], (8.1, 12)) == "8.00");
    Check(
        "way back: in front of the first wall, not between two",
        Back(10, [0, 2], (4.1, 5), (8, 12)) == "4.00"
    );
    Check(
        "way back: an older place when it doesn't fit at the newest",
        Back(10, [0, 7], (6, 12)) == "5.75"
    );
    Check(
        "way back: out of a closed room it got into",
        Back(10, [0, 2, 7, 9], (4.1, 5), (12, 13)) == "4.00"
    );
    // A wall from the origin along X, without thickness, and a ship at each of the places in turn.
    bool Behind(params (double X, double Y)[] places) => IsBehind(true, places);
    bool IsBehind(bool solid, params (double X, double Y)[] places)
    {
        WayBack way = new();
        foreach ((double x, double y) in places[..^1])
            way.Add(MatrixD.CreateTranslation(x, y, 0), 0);
        return way.Passed(
            MatrixD.CreateTranslation(places[^1].X, places[^1].Y, 0),
            [Vector3D.Zero],
            (_, _) => true,
            (from, to) =>
                from.Y * to.Y < 0 && from.X + (to.X - from.X) * from.Y / (from.Y - to.Y) > 0,
            _ => solid
        );
    }

    Check("way back: behind a wall", Behind((5, 9), (5, 3), (5, -3)));
    Check("way back: behind a wall and on along it", Behind((5, 9), (5, 3), (5, -3), (20, -3)));
    Check("way back: it dipped into the wall", !Behind((5, 9), (5, 3), (5, -1), (5, 2)));
    Check(
        "way back: around the end of the wall",
        !Behind((5, 9), (5, 3), (-4, 1), (-4, -3), (5, -3))
    );
    Check(
        "way back: it dipped into the wall and went around its end",
        !Behind((5, 9), (5, 3), (5, -1), (5, 2), (-4, 1), (-4, -3), (5, -3))
    );
    {
        WayBack way = new();
        for (int i = 0; i < 10; i++)
            way.Add(MatrixD.CreateTranslation(i * 2, 0, 0), i * 100);
        way.ForgetBefore(700);
        Check("way back: forgets what is older", way.Count == 3);
    }
    Check(
        "way back: an empty corner of a wheel's cell is behind the wall",
        !IsBehind(false, (5, 9), (5, 3), (5, -3))
    );
    {
        // At 100 m/s, ten looks a second.
        int Kept(double step, long ms = 100)
        {
            WayBack way = new();
            for (int i = 0; i < 3; i++)
            {
                way.Seen(new Vector3D(i * 10, 0, 0), i * 100, 100);
                way.Add(MatrixD.CreateTranslation(i * 10, 0, 0), i * 100);
            }
            way.Seen(new Vector3D(20 + step, 0, 0), 200 + ms, 100);
            return way.Count;
        }
        Check("way back: a ship at full speed keeps its places", Kept(10) == 3);
        Check("way back: also when the frames catch up", Kept(10, 20) == 3);
        Check("way back: also after a server lag", Kept(50, 500) == 3);
        Check("way back: a ship that jumped has none", Kept(9000) == 0);
    }
    Check("way back: none without a place", Back(10, [], (8, 12)) == "none");
    Check("way back: none when it fits nowhere", Back(10, [0, 5], (-1, 12)) == "none");
    Check(
        "way back: old places are dropped",
        Back(100, [.. Enumerable.Range(0, 40).Select(i => i * 2.0)], (1, 200)) == "none"
    );
    Check(
        "way back: a ship that hovers keeps its older place",
        Back(10, [0, 6, 6.1, 6.2, 6.3], (6.05, 12)) == "6.00"
    );
}

// SE-3029: which resting bodies stay awake because a moving one may be in their island (RestIslands).
{
    // Boxes of 10 m in a row along X, by the gaps between them.
    bool[] WithMoving(int mover, params double[] gaps)
    {
        List<BoundingBoxD> boxes = new() { new(Vector3D.Zero, new Vector3D(10)) };
        foreach (double gap in gaps)
        {
            double x = boxes[^1].Max.X + gap;
            boxes.Add(new(new Vector3D(x, 0, 0), new Vector3D(x + 10, 10, 10)));
        }
        return RestIslands.WithMoving(boxes, boxes.Select((_, i) => i == mover).ToArray());
    }
    string Text(bool[] reached) => string.Concat(reached.Select(x => x ? '1' : '0'));

    Check("rest islands: nothing moves, all may sleep", Text(WithMoving(-1, 0, 0)) == "000");
    Check("rest islands: a ship 0.2 m off a resting station", Text(WithMoving(0, 0.2)) == "11");
    Check("rest islands: a ship 1.3 m off", Text(WithMoving(0, 1.3)) == "10");
    Check("rest islands: over a pile to its far end", Text(WithMoving(0, 0, 0, 0, 0)) == "11111");
    Check("rest islands: a pile apart from it sleeps", Text(WithMoving(0, 0, 5, 0)) == "1100");
    Check("rest islands: the mover in the middle", Text(WithMoving(2, 5, 0.1, 0.1)) == "0111");
}

Console.WriteLine(failed == 0 ? "PASS" : $"FAIL ({failed})");
return failed == 0 ? 0 : 1;
