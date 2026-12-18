// SE-2849: checks of the ghost movement record and the shell filter. Prints a line per check and PASS or FAIL.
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

Console.WriteLine(failed == 0 ? "PASS" : $"FAIL ({failed})");
return failed == 0 ? 0 : 1;
