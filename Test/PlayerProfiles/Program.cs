// SE-1870: the World Authority broadcasts only the player profiles that changed, and cameras of entities
// nobody reports any more expire instead of piling up to the cap.
using System.Text.Json;
using ClusterPlugin;

const long Week = 604800;
const int MaxCameras = 32;
int failures = 0;
long now = 1_800_000_000;

PlayerCameraSetting Camera(long entity, long seen = 0) => new(entity, 3, 0, 0, false, seen);

PlayerProfile Profile(ulong steam, int toolbarBytes = 2400, params PlayerCameraSetting[] cameras) =>
    new(
        steam,
        0,
        (long)steam,
        "<Toolbar>" + new string('x', toolbarBytes) + "</Toolbar>",
        Enumerable.Range(0, PlayerProfileCodec.ColorSlotCount * 3).Select(i => i / 42f).ToArray(),
        0,
        "",
        false,
        0,
        cameras
    );

var record = new Dictionary<(ulong SteamId, int SerialId), PlayerProfile>();
var published = new GlobalStateDelta<PlayerProfileKey, PlayerProfile>();
var node = new Dictionary<(ulong SteamId, int SerialId), PlayerProfile>();

string Fold(params PlayerProfile[][] reports) =>
    PlayerProfileCodec.TakeDelta(
        record,
        PlayerProfileCodec.Merge(record, reports, now, Week, MaxCameras),
        published
    );

// A live-sized record: 227 players, 2.4 KB toolbars, 19 cameras each.
var everyone = Enumerable
    .Range(1, 227)
    .Select(i =>
        Profile(
            (ulong)i,
            cameras: Enumerable.Range(1, 19).Select(c => Camera(i * 1000 + c)).ToArray()
        )
    )
    .ToArray();
string first = Fold(everyone);
PlayerProfileCodec.Apply(
    node,
    PlayerProfileCodec.ReadSnapshot(PlayerProfileCodec.WriteSnapshot(record.Values))
);
string full = PlayerProfileCodec.WriteSnapshot(record.Values);
Check(first != null, "the first report of every player is a change");

// One player of 227 edits a toolbar slot.
now += 5;
PlayerProfile edited = everyone[100] with { ToolbarXml = "<Toolbar>edited</Toolbar>" };
string delta = Fold([edited]);
Check(delta != null, "a toolbar edit is broadcast");
PlayerProfileSnapshot parsed = PlayerProfileCodec.ReadSnapshot(delta);
Check(
    !parsed.IsFull && parsed.Changed.Length == 1,
    "the broadcast carries only the changed profile"
);
Console.WriteLine($"full snapshot {full.Length} B, one-player delta {delta.Length} B");
Check(delta.Length * 50 < full.Length, "the delta is a small fraction of the full record");
PlayerProfileCodec.Apply(node, parsed);
Check(SameAs(node, record), "a node that applies the delta holds the full record");
Check(node.Count == 227, "the other 226 profiles stay on the node");

// The same report again, a second later: nothing changed, nothing is broadcast.
now += 1;
Check(Fold([edited]) == null, "an unchanged report broadcasts nothing");

// ...also later, while the camera stamps are within their refresh interval.
// ...and re-seen cameras change the record at most once per refresh interval (an hour by default).
int restamps = 0;
for (int second = 0; second < 3600; second += 5, now += 5)
    if (Fold([edited]) != null)
        restamps++;
Check(restamps <= 1, $"re-seen cameras restamp at most once an hour ({restamps})");

// A node that runs the code from before SE-1870 rejects a delta and keeps its record.
var old = JsonSerializer.Deserialize<OldSnapshot>(delta);
Check(
    old.Profiles == null,
    "the pre-delta reader sees no profiles in a delta (it throws and keeps its record)"
);

// A World Authority from before SE-1870 broadcasts full snapshots; a new node takes them whole.
PlayerProfileSnapshot fromOld = PlayerProfileCodec.ReadSnapshot(
    JsonSerializer.Serialize(new OldSnapshot(everyone))
);
Check(
    fromOld.IsFull && fromOld.Profiles.Length == 227,
    "a full snapshot from an old World Authority is accepted"
);

// Cameras: a player respawns 300 times; every respawn is a new character entity, the old one is gone.
var record2 = new Dictionary<(ulong SteamId, int SerialId), PlayerProfile>();
long t = now;
for (int life = 1; life <= 300; life++)
{
    t += 600;
    PlayerProfileCodec.Merge(
        record2,
        [
            [Profile(7, cameras: [Camera(5000 + life)])],
        ],
        t,
        Week,
        MaxCameras
    );
}
PlayerCameraSetting[] kept = record2[(7, 0)].Cameras;
Check(kept.Length == MaxCameras, $"cameras are capped at {MaxCameras} (got {kept.Length})");
Check(
    kept.Any(c => c.EntityId == 5300),
    "the newest camera survives the cap (the old cap kept the lowest ids)"
);
Check(
    kept.All(c => c.EntityId > 5300 - MaxCameras),
    "the cap keeps the most recently seen cameras"
);

// A node reporting more cameras than the cap, every second: the record settles and stops changing.
var record5 = new Dictionary<(ulong SteamId, int SerialId), PlayerProfile>();
var published5 = new GlobalStateDelta<PlayerProfileKey, PlayerProfile>();
PlayerProfile many = Profile(
    10,
    cameras: Enumerable.Range(1, 200).Select(c => Camera(9000 + c)).ToArray()
);
int changes = 0;
long t5 = now / 3600 * 3600 + 11; // just past player 10's hourly grid point (phase = steam id 10)
for (long second = 0; second < 30; second++)
    if (
        PlayerProfileCodec.TakeDelta(
            record5,
            PlayerProfileCodec.Merge(
                record5,
                [
                    [many],
                ],
                t5 + second,
                Week,
                MaxCameras
            ),
            published5
        ) != null
    )
        changes++;
Check(
    changes == 1,
    $"a player over the camera cap changes the record once, not every merge ({changes})"
);
Check(record5[(10, 0)].Cameras.Length == MaxCameras, "...and keeps the cap");

// Many players online across a refresh boundary: they restamp one by one, not all in one broadcast.
var record6 = new Dictionary<(ulong SteamId, int SerialId), PlayerProfile>();
var published6 = new GlobalStateDelta<PlayerProfileKey, PlayerProfile>();
PlayerProfile[] online = Enumerable
    .Range(1, 200)
    .Select(i => Profile(76561198000000000UL + (ulong)i * 7919, cameras: [Camera(i)]))
    .ToArray();
int biggest = 0;
for (long second = 0; second < 3700; second += 10)
{
    string d = PlayerProfileCodec.TakeDelta(
        record6,
        PlayerProfileCodec.Merge(record6, [online], now + second, Week, MaxCameras),
        published6
    );
    if (second > 0 && d != null)
        biggest = Math.Max(biggest, PlayerProfileCodec.ReadSnapshot(d).Changed.Length);
}
Check(
    biggest < 20,
    $"the hourly restamp is spread over the hour (largest delta {biggest} of 200 players)"
);

// Age: an offline player's cameras expire once no node reported them for the retention period.
var record3 = new Dictionary<(ulong SteamId, int SerialId), PlayerProfile>();
var published3 = new GlobalStateDelta<PlayerProfileKey, PlayerProfile>();
PlayerProfileCodec.TakeDelta(
    record3,
    PlayerProfileCodec.Merge(
        record3,
        [
            [Profile(8, cameras: [Camera(1), Camera(2)])],
        ],
        now,
        60,
        MaxCameras
    ),
    published3
);

// Entity 1 still exists on a node and is reported; entity 2 is gone.
PlayerProfileCodec.TakeDelta(
    record3,
    PlayerProfileCodec.Merge(
        record3,
        [
            [Profile(8, cameras: [Camera(1)])],
        ],
        now + 40,
        60,
        MaxCameras
    ),
    published3
);
string expiry = PlayerProfileCodec.TakeDelta(
    record3,
    PlayerProfileCodec.Merge(record3, [], now + 80, 60, MaxCameras),
    published3
);
Check(expiry != null, "an expiry is broadcast even with nobody reporting");
Check(
    record3[(8, 0)].Cameras.Select(c => c.EntityId).SequenceEqual([1L]),
    "the unreported camera expired, the reported one stays"
);
Check(
    PlayerProfileCodec.TakeDelta(
        record3,
        PlayerProfileCodec.Merge(record3, [], now + 81, 60, MaxCameras),
        published3
    ) == null,
    "an expiry is broadcast once"
);

// Unknown age (0) never expires by age.
var record4 = new Dictionary<(ulong SteamId, int SerialId), PlayerProfile>
{
    [(9, 0)] = Profile(9, cameras: [Camera(3, 0)]),
};
PlayerProfileCodec.Merge(record4, [], now + 10 * Week, Week, MaxCameras);
Check(record4[(9, 0)].Cameras.Length == 1, "a camera of unknown age is kept");

// SE-3302: one invalid profile costs only itself, and a part that is missing from a report keeps the stored one.
PlayerProfile good = Profile(20);
PlayerProfile Received(string what, PlayerProfile bad)
{
    try
    {
        PlayerProfile[] entries = PlayerProfileCodec
            .ReadReport(JsonSerializer.Serialize(new PlayerProfileReport("node-1", [bad, good])))
            .Entries;
        Check(
            entries.Any(entry => entry.SteamId == 20 && entry.ToolbarXml == good.ToolbarXml),
            $"{what}: the other player of the report is kept"
        );
        return entries.FirstOrDefault(entry => entry.SteamId != 20);
    }
    catch (Exception error)
    {
        Check(false, $"{what}: the report is accepted ({error.Message})");
        return null;
    }
}

PlayerProfile large = Received(
    "a toolbar over the limit",
    Profile(21, PlayerProfileCodec.MaxToolbarBytes)
);
Check(
    large != null && large.ToolbarXml == null && large.Colors != null,
    "...and only the toolbar is dropped"
);
PlayerProfile palette = Received("an incomplete palette", Profile(21) with { Colors = [1, 2, 3] });
Check(
    palette != null && palette.Colors == null && palette.ToolbarXml != null,
    "...and only the palette is dropped"
);
Check(
    Received("a profile without an identity", Profile(21) with { IdentityId = 0 }) == null,
    "...and that profile is dropped"
);

var record7 = new Dictionary<(ulong SteamId, int SerialId), PlayerProfile>();
PlayerProfileCodec.Merge(
    record7,
    [
        [good with { ArmorSkin = "Clean_Armor" }],
    ],
    now,
    Week,
    MaxCameras
);
PlayerProfileCodec.Merge(
    record7,
    [
        [good with { ToolbarXml = null, Colors = null, ArmorSkin = null, SelectedColor = 3 }],
    ],
    now,
    Week,
    MaxCameras
);
PlayerProfile kept7 = record7[(20, 0)];
Check(
    kept7.ToolbarXml == good.ToolbarXml,
    "a toolbar that could not be written keeps the stored one"
);
Check(
    kept7.Colors != null && kept7.ArmorSkin == "Clean_Armor",
    "...and so do a missing palette and skin"
);
Check(kept7.SelectedColor == 3, "...while the rest of the report is taken");
PlayerProfileCodec.Merge(
    record7,
    [
        [good with { ArmorSkin = "" }],
    ],
    now,
    Week,
    MaxCameras
);
Check(record7[(20, 0)].ArmorSkin == "", "an empty skin is a choice, not a missing one");

Console.WriteLine(failures == 0 ? "PASS" : $"FAIL ({failures})");
return failures == 0 ? 0 : 1;

bool SameAs(
    Dictionary<(ulong SteamId, int SerialId), PlayerProfile> a,
    Dictionary<(ulong SteamId, int SerialId), PlayerProfile> b
) =>
    a.Count == b.Count
    && a.All(entry =>
        b.TryGetValue(entry.Key, out PlayerProfile other)
        && JsonSerializer.Serialize(entry.Value) == JsonSerializer.Serialize(other)
    );

void Check(bool condition, string what)
{
    Console.WriteLine((condition ? "ok   " : "FAIL ") + what);
    if (!condition)
        failures++;
}

/// <summary>The snapshot shape every node read before SE-1870.</summary>
sealed record OldSnapshot(PlayerProfile[] Profiles);
