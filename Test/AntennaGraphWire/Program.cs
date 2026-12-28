// SE-3306: a world with more antennas than the receivers accept made every node refuse every antenna message and ask for
// the whole graph again without end. Those snapshots filled the World Authority's ordered queue, and chat waited in it.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using ClusterPlugin;

int failures = 0;
void Check(bool condition, string what)
{
    Console.WriteLine((condition ? "ok   " : "FAIL ") + what);
    if (!condition)
        failures++;
}
bool Accepts(Action read)
{
    try
    {
        read();
        return true;
    }
    catch (InvalidOperationException error)
    {
        Console.WriteLine("     refused: " + error.Message);
        return false;
    }
}
AntennaGraphEntry[] Antennas(int count, int builder, long from = 1, string origin = "node-1") =>
    Enumerable
        .Range(0, count)
        .Select(i => new AntennaGraphEntry(origin, from + i, new string('A', builder), from + i))
        .ToArray();

// A real builder is 2 to 3 KB.
const int Builder = 2700;
AntennaGraphEntry[] world = Antennas(8000, Builder);
Check(
    Accepts(() => AntennaGraphCodec.ReadMessage(AntennaGraphCodec.WriteFull(world, 1))),
    "a snapshot of 8000 antennas is accepted"
);
AntennaGraphEntry[] before = Antennas(4096, Builder);
AntennaGraphEntry[] after = Antennas(4097, Builder);
Check(
    Accepts(() =>
        AntennaGraphCodec.ApplyDelta(
            before,
            AntennaGraphCodec.ReadMessage(
                AntennaGraphCodec.WriteDelta(
                    after.Skip(4096),
                    Array.Empty<long>(),
                    1,
                    2,
                    AntennaGraphCodec.Digest(after)
                )
            )
        )
    ),
    "antenna 4097 is accepted"
);

// The authority leaves out what the receivers would refuse, antennas of offline units first.
foreach ((int count, int builder) in new[] { (20000, 1000), (16000, 6000) })
{
    AntennaGraphEntry[] offline = Antennas(count, builder, origin: "offline");
    AntennaGraphEntry[] live = Antennas(100, builder, from: 1_000_000);
    var graph = offline.Concat(live).ToDictionary(x => x.AntennaEntityId);
    int leftOut = AntennaGraphCodec.Fit(graph, live.Select(x => x.AntennaEntityId).ToHashSet());
    string full = AntennaGraphCodec.WriteFull(graph.Values, 1);
    Check(
        leftOut > 0 && graph.Count == count + 100 - leftOut,
        $"{count} antennas of {builder} B: {leftOut} left out, {graph.Count} sent, {full.Length >> 20} MB"
    );
    Check(Accepts(() => AntennaGraphCodec.ReadMessage(full)), "the graph that is sent is accepted");
    Check(live.All(x => graph.ContainsKey(x.AntennaEntityId)), "every live antenna is in it");
    Check(
        JsonSerializer.SerializeToUtf8Bytes(new { Payload = full }).Length < 64 * 1024 * 1024,
        "its envelope fits a global frame"
    );
}

// Builders as the game writes them, with a hud entry per block of a big ship: Base64 of XML, whose '+' JSON escapes.
string hud = string.Concat(
    Enumerable
        .Range(0, 40)
        .Select(i =>
            "    <MyObjectBuilder_HudEntityParams>\n      <Position>\n        <X>158737.21875</X>\n        "
            + "<Y>-67251.33203125</Y>\n        <Z>1234.5078125</Z>\n      </Position>\n      "
            + $"<EntityId>{72057632155762700 + i}</EntityId>\n      <Text>&gt;&gt;&gt; Block {i} >>></Text>\n      "
            + "<FlagsEnum>NONE</FlagsEnum>\n      <Owner>144115188075855873</Owner>\n      <Share>None</Share>\n"
            + "    </MyObjectBuilder_HudEntityParams>\n"
        )
);
string xml =
    "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<MyObjectBuilder_ProxyAntenna>\n  <HudParams>\n"
    + hud
    + "  </HudParams>\n  <InfoName>Ship</InfoName>\n</MyObjectBuilder_ProxyAntenna>";
string real = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(xml));
foreach (
    (string name, string builder) in new[] { ("XML", real), ("only '+'", new string('+', 3000)) }
)
{
    var graph = Antennas(16000, 1)
        .Select(x => x with { Builder = builder })
        .ToDictionary(x => x.AntennaEntityId);
    AntennaGraphCodec.Fit(graph, new HashSet<long>());
    string full = AntennaGraphCodec.WriteFull(graph.Values, 1);
    Check(
        Accepts(() => AntennaGraphCodec.ReadMessage(full)),
        $"builders of {name}, {builder.Count(c => c == '+')} '+' in {builder.Length}: {graph.Count} sent, "
            + $"{full.Length / 1048576.0:F1} of 48 MB"
    );
    Check(
        JsonSerializer.SerializeToUtf8Bytes(new { Payload = full }).Length < 64 * 1024 * 1024,
        "its envelope fits a global frame"
    );
}
var small = before.ToDictionary(x => x.AntennaEntityId);
Check(
    AntennaGraphCodec.Fit(small, new HashSet<long>()) == 0 && small.Count == before.Length,
    "a graph with room keeps every antenna"
);

// A change of one antenna must not hash the text of all the others again.
AntennaGraphCodec.Digest(world);
var clock = Stopwatch.StartNew();
long digest = AntennaGraphCodec.Digest(world);
double again = clock.Elapsed.TotalMilliseconds;
clock.Restart();
long fresh = world.Aggregate(0L, (sum, x) => unchecked(sum + AntennaGraphCodec.EntryDigest(x)));
double hashed = clock.Elapsed.TotalMilliseconds;
Check(digest == fresh, "the remembered digest is the computed one");
Check(again * 4 < hashed, $"digest of known antennas: {again:F2} ms, hashing them: {hashed:F2} ms");
Check(
    AntennaGraphCodec.Digest(new[] { world[0] with { Builder = "B" } })
        != AntennaGraphCodec.Digest(new[] { world[0] }),
    "a changed copy of an antenna gets its own digest"
);

Console.WriteLine(failures == 0 ? "PASS" : $"FAIL: {failures}");
return failures == 0 ? 0 : 1;
