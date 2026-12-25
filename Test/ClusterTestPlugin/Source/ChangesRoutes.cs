using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Screens.Helpers;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-3168 (changes_scenario.py): a ship whose blocks change all the time while it flips, and the comparison of
/// what the next owner starts with and the owner's last state.</summary>
internal static class ChangesRoutes
{
    private const int Wide = 24;

    private static readonly Dictionary<long, Run> Runs = new();
    private static readonly List<object> Results = new();
    private static string s_dir;

    private sealed class Run
    {
        public string Mode;
        public int Every;
        public int Frame;
        public int Structural;
        public Random Random;
        public readonly Dictionary<string, int> Made = new();
    }

    public static void Register()
    {
        // POST /changes-watch?dir=: every final state is kept in the folder, and every start is compared with it.
        TestRoutes.Add(
            "POST",
            "/changes-watch",
            context =>
            {
                string dir = TestRoutes.Query(context, "dir");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Watch(dir)));
            }
        );
        // GET /changes-results: the comparisons so far.
        TestRoutes.Add(
            "GET",
            "/changes-results",
            context =>
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Results.ToArray()))
        );
        // POST /changes-ship?x=&y=&z=&armor=N -> {grid}: a ship with N armor blocks under its functional ones.
        TestRoutes.Add(
            "POST",
            "/changes-ship",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                int armor = (int)TestRoutes.Long(context, "armor");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Ship(at, armor)));
            }
        );
        // POST /changes-run?grid=&mode=&every=FRAMES&seed=: one change after another for as long as this node simulates
        // the ship. mode values: what a shadow follows; once: two changes of blocks first, then values; all: any.
        TestRoutes.Add(
            "POST",
            "/changes-run",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                var run = new Run
                {
                    Mode = TestRoutes.Query(context, "mode"),
                    Every = (int)TestRoutes.Long(context, "every"),
                    Random = new Random((int)TestRoutes.Long(context, "seed")),
                };
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        Dictionary<string, int> before = Runs.TryGetValue(grid, out Run old)
                            ? old.Made
                            : new();
                        Runs[grid] = run;
                        return before;
                    })
                );
            }
        );
        // POST /changes-stop?grid= -> the changes made since the run began, by kind.
        TestRoutes.Add(
            "POST",
            "/changes-stop",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        Runs.Remove(grid, out Run run) ? run.Made : new Dictionary<string, int>()
                    )
                );
            }
        );
    }

    // ------------------------------------------------------------------ the comparison

    private static object Watch(string dir)
    {
        Directory.CreateDirectory(dir);
        if (s_dir == null)
        {
            var harmony = new Harmony("ClusterTestPlugin.changes");
            Type type = typeof(GhostGrids);
            harmony.Patch(
                AccessTools.Method(type, "SendEnd"),
                prefix: new HarmonyMethod(typeof(ChangesRoutes), nameof(Ending))
            );
            harmony.Patch(
                AccessTools.Method(type, "WriteUnitSave"),
                prefix: new HarmonyMethod(typeof(ChangesRoutes), nameof(Saved))
            );
            harmony.Patch(
                AccessTools.Method(type, "StartFromShadow"),
                postfix: new HarmonyMethod(typeof(ChangesRoutes), nameof(Started))
            );
            harmony.Patch(
                AccessTools.Method(type, "Materialize"),
                postfix: new HarmonyMethod(typeof(ChangesRoutes), nameof(Built))
            );
        }
        s_dir = dir;
        return new { dir };
    }

    private static string FileOf(long unit, long stamp) => Path.Combine(s_dir, $"{unit}-{stamp}");

    /// <summary>The state of a stopped or parked unit, as its owner has it.</summary>
    private static void Saved(
        long unit,
        MyObjectBuilder_CubeGrid[] builders,
        long stamp,
        long periodicEpoch
    )
    {
        string file = FileOf(unit, stamp);
        if (periodicEpoch != 0 || File.Exists(file + ".json"))
            return;
        File.WriteAllBytes(file + ".state", PartitionSaveFile.SerializeEntities(builders));
        foreach (MyObjectBuilder_CubeGrid grid in builders)
            File.WriteAllBytes(
                $"{file}-{grid.EntityId}.owner-header",
                GhostGrids.Encode(grid).Header
            );
        var hashes = builders.ToDictionary(
            grid => grid.EntityId,
            grid => Hashes(GhostGrids.Encode(grid))
        );
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(hashes));
        File.Move(file + ".tmp", file + ".json");
    }

    /// <summary>The save of a stopped unit can come after its start, when a periodic one is still being written.</summary>
    private static void Ending(GhostGrids.StoppedUnit stopped) =>
        Saved(stopped.Unit, stopped.Builders, stopped.Stamp, 0);

    private static Dictionary<long, string> Hashes(GhostGrids.GridState state)
    {
        Dictionary<long, string> hashes = state.Blocks.ToDictionary(
            block => block.Key,
            block => Hash(block.Value)
        );
        hashes[0] = Hash(state.Header);
        return hashes;
    }

    private static string Hash(byte[] bytes) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes), 0, 8);

    private static void Started(GhostGrids.ShadowUnit shadow)
    {
        // Byte by byte: what this node was sent and what the owner stopped with.
        string file = FileOf(shadow.Unit, shadow.Stamp) + ".json";
        List<string> wire = new();
        if (!File.Exists(file))
            wire.Add("no final state of the owner");
        else
        {
            var owner = JsonSerializer.Deserialize<Dictionary<long, Dictionary<long, string>>>(
                File.ReadAllText(file)
            );
            foreach (long grid in owner.Keys.Union(shadow.Grids.Keys))
            {
                if (
                    !owner.TryGetValue(grid, out Dictionary<long, string> theirs)
                    || !shadow.Grids.TryGetValue(grid, out GhostGrids.GridState state)
                )
                {
                    wire.Add($"grid {grid} is on one side only");
                    continue;
                }
                Dictionary<long, string> mine = Hashes(state);
                if (theirs.GetValueOrDefault(0) != mine[0])
                    File.WriteAllBytes(
                        FileOf(shadow.Unit, shadow.Stamp) + $"-{grid}.target-header",
                        state.Header
                    );
                wire.AddRange(
                    theirs
                        .Keys.Union(mine.Keys)
                        .Where(key => theirs.GetValueOrDefault(key) != mine.GetValueOrDefault(key))
                        .Select(key => $"grid {grid} block {key}")
                );
            }
        }
        Compare("flip", shadow.Unit, shadow.Stamp, wire, shadow.Patched, shadow.Rebuilt);
    }

    private static void Built(long unit, long stamp, string from)
    {
        if (!from.StartsWith("its shadow", StringComparison.Ordinal))
            Compare(from, unit, stamp, new(), 0, 0);
    }

    /// <summary>Field by field, in the frame of the start: the grids here and the owner's last state.</summary>
    private static void Compare(
        string how,
        long unit,
        long stamp,
        List<string> wire,
        long patched,
        long rebuilt
    )
    {
        List<string> differs;
        int blocks = 0,
            grids = 0;
        string file = FileOf(unit, stamp) + ".state";
        if (!File.Exists(file))
            differs = ["no final state of the owner"];
        else
        {
            int count = JsonSerializer
                .Deserialize<Dictionary<long, Dictionary<long, string>>>(
                    File.ReadAllText(FileOf(unit, stamp) + ".json")
                )
                .Count;
            MyObjectBuilder_EntityBase[] owner = PartitionSaveFile
                .DeserializeEntities(File.ReadAllBytes(file), count)
                .OrderBy(grid => grid.EntityId)
                .ToArray();
            MyObjectBuilder_EntityBase[] mine = owner
                .Select(grid => MyEntities.GetEntityById(grid.EntityId))
                .Where(grid => grid is { MarkedForClose: false } && !GhostGrids.IsGhost(grid))
                .Select(grid => grid.GetObjectBuilder())
                .ToArray();
            grids = mine.Length;
            blocks = mine.OfType<MyObjectBuilder_CubeGrid>().Sum(grid => grid.CubeBlocks.Count);
            // The order of a grid's blocks says nothing.
            foreach (
                MyObjectBuilder_CubeGrid grid in owner.Concat(mine).Cast<MyObjectBuilder_CubeGrid>()
            )
                grid.CubeBlocks.Sort(
                    (a, b) =>
                        (a.Min.X, a.Min.Y, a.Min.Z, a.EntityId).CompareTo(
                            (b.Min.X, b.Min.Y, b.Min.Z, b.EntityId)
                        )
                );
            differs = ImportRoundTrip.Residuals(owner, mine);
            if (mine.Length != owner.Length)
                differs.Add($"{mine.Length} grids of {owner.Length}");
        }
        Results.Add(
            new
            {
                how,
                unit,
                stamp,
                grids,
                blocks,
                patched,
                rebuilt,
                wire = wire.Count,
                wireFirst = wire.Take(5).ToArray(),
                differs = differs.Count,
                differsFirst = differs.Take(12).ToArray(),
                shape = ImportRoundTrip.ResidualShape(differs, out _).Take(12).ToArray(),
            }
        );
        Plugin.Log(
            $"changes: {how} unit={unit} stamp={stamp} grids={grids} blocks={blocks} wire={wire.Count} differs={differs.Count} {string.Join(" | ", differs.Take(6))}"
        );
    }

    // ------------------------------------------------------------------ the ship

    private static object Ship(Vector3D at, int armor)
    {
        var ship = new RichTestHarness.GridBuilder("changes-ship", at, Owner(0));
        int made = 0;
        for (int y = 0; made < Math.Max(armor, Wide * Wide); y--)
        for (int x = 0; x < Wide; x++)
        for (int z = 0; z < Wide && made < Math.Max(armor, Wide * Wide); z++, made++)
            ship.Armor(x, y, z);
        // The panel and the light hold on to one of their neighbors.
        for (int x = 12; x <= 16; x++)
        {
            ship.Armor(x, 2, 1);
            ship.Armor(x, 1, 0);
            ship.Armor(x, 1, 2);
            if (x % 2 == 0)
                ship.Armor(x, 1, 1);
        }
        ship.Add<MyObjectBuilder_Reactor>("LargeBlockSmallGenerator", 1, 1, 1);
        ship.Add<MyObjectBuilder_BatteryBlock>(
            "LargeBlockBatteryBlock",
            3,
            1,
            1
        ).CurrentStoredPower = 1;
        ship.Add<MyObjectBuilder_Cockpit>("LargeBlockCockpitSeat", 5, 1, 1);
        ship.Add<MyObjectBuilder_TimerBlock>("TimerBlockLarge", 7, 1, 1);
        ship.Add<MyObjectBuilder_CargoContainer>("LargeBlockSmallContainer", 9, 1, 1);
        ship.Add<MyObjectBuilder_CargoContainer>("LargeBlockSmallContainer", 11, 1, 1);
        ship.Add<MyObjectBuilder_TextPanel>("LargeTextPanel", 13, 1, 1);
        ship.Add<MyObjectBuilder_InteriorLight>("SmallLight", 15, 1, 1);
        ship.Add<MyObjectBuilder_Gyro>("LargeBlockGyro", 17, 1, 1);
        ship.Add<MyObjectBuilder_RemoteControl>("LargeBlockRemoteControl", 19, 1, 1);
        ship.Add<MyObjectBuilder_MyProgrammableBlock>("LargeProgrammableBlock", 21, 1, 1);
        ship.Add<MyObjectBuilder_Assembler>("LargeAssembler", 1, 1, 6);
        ship.Add<MyObjectBuilder_Refinery>("LargeRefinery", 6, 1, 6);
        ship.Add<MyObjectBuilder_OxygenTank>("LargeHydrogenTank", 11, 1, 6);
        ship.Add<MyObjectBuilder_MotorStator>("LargeStator", 17, 1, 6);
        ship.Add<MyObjectBuilder_SmallMissileLauncher>("LargeMissileLauncher", 20, 1, 6);
        // It holds on to one of its neighbors too.
        ship.Armor(14, 1, 3);
        ship.Armor(14, 1, 5);
        ship.Armor(13, 1, 4);
        ship.Armor(15, 1, 4);
        ship.Armor(14, 2, 4);
        ship.Add<MyObjectBuilder_SoundBlock>("LargeBlockSoundBlock", 14, 1, 4);
        ship.Add<MyObjectBuilder_Jukebox>("Jukebox", 23, 1, 4);
        ship.Add<MyObjectBuilder_Thrust>("LargeBlockSmallThrust", 23, 1, 6);
        var grid = (MyCubeGrid)ship.Build();
        foreach (MyRefinery refinery in grid.GetFatBlocks<MyRefinery>())
            refinery.InputInventory.AddItems(
                5000,
                new MyObjectBuilder_Ore { SubtypeName = "Iron" }
            );
        return new { grid = grid.EntityId, blocks = grid.BlocksCount };
    }

    /// <summary>Identities every node has. Their ids are near each other.</summary>
    private static long Owner(int index)
    {
        long[] all = MySession
            .Static.Players.GetAllIdentities()
            .Select(identity => identity.IdentityId)
            .OrderBy(id => id)
            .ToArray();
        return all.Length == 0 ? 0 : all[index % all.Length];
    }

    // ------------------------------------------------------------------ the changes

    public static void Update()
    {
        foreach ((long id, Run run) in Runs)
        {
            if (
                MyEntities.GetEntityById(id) is not MyCubeGrid { MarkedForClose: false } grid
                || GhostGrids.IsGhost(grid)
                || ++run.Frame % run.Every != 0
            )
                continue;
            bool structural =
                run.Mode == "all" && run.Random.Next(3) == 0
                || run.Mode != "values" && run.Structural < 2;
            Action<MyCubeGrid, Random>[] kinds = structural ? Structural : Values;
            Action<MyCubeGrid, Random> kind = kinds[run.Random.Next(kinds.Length)];
            if (structural)
                run.Structural++;
            try
            {
                kind(grid, run.Random);
            }
            catch (InvalidOperationException exception)
            {
                Results.Add(
                    new
                    {
                        unit = id,
                        how = "change",
                        kind = kind.Method.Name,
                    }
                );
                Plugin.Log(
                    $"changes: {kind.Method.Name} of {id} fails, {exception.Message}: {string.Join(", ", grid.GetFatBlocks().Select(block => block.GetType().Name + block.Position))}"
                );
                continue;
            }
            run.Made[kind.Method.Name] = run.Made.GetValueOrDefault(kind.Method.Name) + 1;
        }
    }

    private static readonly Action<MyCubeGrid, Random>[] Structural =
    [
        AddBlock,
        AddLight,
        Raze,
        Grind,
        Damage,
        Paint,
    ];

    private static readonly Action<MyCubeGrid, Random>[] Values =
    [
        Name,
        CustomData,
        Text,
        Light,
        Move,
        Items,
        Produce,
        Ore,
        Bar,
        NewOwner,
        Share,
        Battery,
        Tank,
        Gyro,
        Rotor,
        Sound,
        Music,
        Thrust,
        Dampeners,
    ];

    private static T First<T>(MyCubeGrid grid)
        where T : MyCubeBlock => grid.GetFatBlocks<T>().First();

    private static MyTerminalBlock Any(MyCubeGrid grid, Random random)
    {
        MyTerminalBlock[] all = grid.GetFatBlocks<MyTerminalBlock>().ToArray();
        return all[random.Next(all.Length)];
    }

    private static Vector3I Spot(Random random) =>
        new(random.Next(Wide), 1, 14 + random.Next(Wide - 14));

    private static void Place(MyCubeGrid grid, Vector3I at, MyObjectBuilder_CubeBlock block)
    {
        if (grid.GetCubeBlock(at) != null)
            return;
        block.Min = at;
        block.EntityId = MyEntityIdentifier.AllocateId();
        block.Owner = block.BuiltBy = Owner(0);
        grid.AddBlock(block, false);
    }

    private static void AddBlock(MyCubeGrid grid, Random random) =>
        Place(
            grid,
            Spot(random),
            new MyObjectBuilder_CubeBlock { SubtypeName = "LargeBlockArmorBlock" }
        );

    private static void AddLight(MyCubeGrid grid, Random random) =>
        Place(grid, Spot(random), new MyObjectBuilder_InteriorLight { SubtypeName = "SmallLight" });

    /// <summary>One of the blocks added, else one of the armor blocks at the edge.</summary>
    private static MySlimBlock Loose(MyCubeGrid grid, Random random)
    {
        MySlimBlock[] added = grid
            .CubeBlocks.Where(block => block.Position.Y == 1 && block.Position.Z >= 14)
            .OrderBy(block => block.Position.X * 100 + block.Position.Z)
            .ToArray();
        return added.Length > 0
            ? added[random.Next(added.Length)]
            : grid.GetCubeBlock(new Vector3I(random.Next(Wide), 0, Wide - 1));
    }

    private static void Raze(MyCubeGrid grid, Random random)
    {
        if (Loose(grid, random) is { } block)
            grid.RazeBlock(block.Position);
    }

    private static void Grind(MyCubeGrid grid, Random random) =>
        grid.GetCubeBlock(new Vector3I(random.Next(Wide), 0, random.Next(14, Wide)))
            ?.DecreaseMountLevel(20 + random.Next(100), null);

    private static void Damage(MyCubeGrid grid, Random random) =>
        grid.GetCubeBlock(new Vector3I(random.Next(Wide), 0, random.Next(14, Wide)))
            ?.DoDamage(10 + random.Next(300), MyDamageType.Bullet, true, null, 0);

    private static void Paint(MyCubeGrid grid, Random random)
    {
        var at = new Vector3I(random.Next(Wide), 0, random.Next(Wide));
        grid.SkinBlocks(at, at, new Vector3((float)random.NextDouble(), 0.5f, 0.2f), null, false);
    }

    private static void Name(MyCubeGrid grid, Random random) =>
        Any(grid, random).SetCustomName("name " + random.Next());

    private static void CustomData(MyCubeGrid grid, Random random) =>
        Any(grid, random).CustomData = new string('x', random.Next(200)) + random.Next();

    private static void Text(MyCubeGrid grid, Random random)
    {
        var panel = (Sandbox.ModAPI.Ingame.IMyTextSurface)First<MyTextPanel>(grid);
        panel.WriteText("text " + random.Next());
        panel.FontSize = 1 + random.Next(20) / 10f;
    }

    private static void Light(MyCubeGrid grid, Random random)
    {
        MyInteriorLight light = First<MyInteriorLight>(grid);
        light.Enabled = !light.Enabled;
        light.Color = new Color(random.Next(256), random.Next(256), random.Next(256));
    }

    private static MyInventory[] Cargo(MyCubeGrid grid) =>
        grid.GetFatBlocks<MyCargoContainer>()
            .Where(box => box.Position.Y == 1)
            .Select(box => (MyInventory)box.GetInventory(0))
            .ToArray();

    private static void Move(MyCubeGrid grid, Random random)
    {
        MyInventory[] cargo = Cargo(grid);
        int from = random.Next(2);
        if (cargo[from].GetItemAt(0) is { } item)
            MyInventory.TransferByUser(
                cargo[from],
                cargo[1 - from],
                item.ItemId,
                -1,
                (MyFixedPoint)(random.NextDouble() * 5)
            );
    }

    private static void Items(MyCubeGrid grid, Random random)
    {
        MyInventory box = Cargo(grid)[random.Next(2)];
        if (random.Next(4) == 0)
            box.RemoveItemsOfType(
                (MyFixedPoint)(random.NextDouble() * 20),
                new MyObjectBuilder_Ingot { SubtypeName = "Iron" }
            );
        else
            box.AddItems(
                (MyFixedPoint)(random.NextDouble() * 10),
                random.Next(2) == 0
                    ? new MyObjectBuilder_Ingot { SubtypeName = "Iron" }
                    : new MyObjectBuilder_Ore { SubtypeName = "Ice" }
            );
    }

    private static void Produce(MyCubeGrid grid, Random random)
    {
        MyAssembler assembler = First<MyAssembler>(grid);
        assembler.InputInventory.AddItems(50, new MyObjectBuilder_Ingot { SubtypeName = "Iron" });
        MyBlueprintDefinitionBase plate =
            MyDefinitionManager.Static.TryGetBlueprintDefinitionByResultId(
                new MyDefinitionId(
                    typeof(MyObjectBuilder_Component),
                    random.Next(2) == 0 ? "SteelPlate" : "InteriorPlate"
                )
            );
        assembler.InsertQueueItemRequest(-1, plate, 1 + random.Next(20));
    }

    private static void Ore(MyCubeGrid grid, Random random) =>
        First<MyRefinery>(grid)
            .InputInventory.AddItems(
                1 + random.Next(100),
                new MyObjectBuilder_Ore { SubtypeName = "Iron" }
            );

    private static void Bar(MyCubeGrid grid, Random random)
    {
        MyToolbar bar =
            random.Next(2) == 0
                ? First<MyCockpit>(grid).Toolbar
                : First<MyTimerBlock>(grid).Toolbar;
        MyTerminalBlock target = Any(grid, random);
        bar.SetItemAtIndex(
            random.Next(9),
            random.Next(4) == 0
                ? null
                : MyToolbarItemFactory.CreateToolbarItem(
                    new MyObjectBuilder_ToolbarItemTerminalBlock
                    {
                        _Action = "OnOff",
                        BlockEntityId = target.EntityId,
                    }
                )
        );
    }

    private static void NewOwner(MyCubeGrid grid, Random random) =>
        Any(grid, random).ChangeOwner(Owner(random.Next(6)), MyOwnershipShareModeEnum.Faction);

    private static void Share(MyCubeGrid grid, Random random)
    {
        MyTerminalBlock block = Any(grid, random);
        block.ChangeOwner(block.OwnerId, (MyOwnershipShareModeEnum)random.Next(3));
    }

    private static void Battery(MyCubeGrid grid, Random random)
    {
        MyBatteryBlock battery = First<MyBatteryBlock>(grid);
        battery.CurrentStoredPower = (float)random.NextDouble() * battery.MaxStoredPower;
        ((Sandbox.ModAPI.Ingame.IMyBatteryBlock)battery).ChargeMode =
            (Sandbox.ModAPI.Ingame.ChargeMode)random.Next(3);
    }

    private static void Tank(MyCubeGrid grid, Random random) =>
        First<MyGasTank>(grid).ChangeFilledRatio(random.NextDouble(), true);

    private static void Gyro(MyCubeGrid grid, Random random)
    {
        var gyro = (Sandbox.ModAPI.Ingame.IMyGyro)First<MyGyro>(grid);
        gyro.GyroPower = (float)random.NextDouble();
        gyro.GyroOverride = random.Next(2) == 0;
        if (gyro.GyroOverride)
            gyro.Yaw = random.Next(3);
    }

    private static void Rotor(MyCubeGrid grid, Random random) =>
        ((Sandbox.ModAPI.Ingame.IMyMotorStator)First<MyMotorStator>(grid)).TargetVelocityRPM =
            random.Next(10) / 10f;

    private static void Sound(MyCubeGrid grid, Random random)
    {
        MySoundBlock sound = grid.GetFatBlocks<MySoundBlock>()
            .First(block => block is not MyJukebox);
        sound.Volume = (float)random.NextDouble();
        sound.LoopPeriod = 600;
        sound.SelectSound(random.Next(2) == 0 ? "SoundBlockAlert1" : "SoundBlockAlert2", true);
        if (random.Next(2) == 0)
            sound.RequestPlaySound();
        else
            sound.RequestStopSound();
    }

    private static void Music(MyCubeGrid grid, Random random)
    {
        MyJukebox box = First<MyJukebox>(grid);
        if (box.m_selectedSounds.Count == 0)
            box.m_selectedSounds.AddRange(["SoundBlockAlert1", "SoundBlockAlert2"]);
        if (random.Next(2) == 0)
            box.PlayNext();
        else
            box.PlayOrStop();
    }

    private static void Thrust(MyCubeGrid grid, Random random) =>
        ((Sandbox.ModAPI.Ingame.IMyThrust)First<MyThrust>(grid)).ThrustOverridePercentage =
            random.Next(4) / 100f;

    private static void Dampeners(MyCubeGrid grid, Random random) =>
        grid.EnableDampingInternal(!grid.DampenersEnabled, true);
}
