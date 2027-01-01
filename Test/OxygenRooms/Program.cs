using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Sandbox.Definitions;
using Sandbox.Game.GameSystems;
using Shared.Patches;
using VRage.Game;
using VRage.Game.ModAPI;
using VRageMath;

// SE-3460: a copy of a grid made while its rooms are rebuilt took the game thread as long as the rebuild, up to
// 1.25 s on live. It takes the rooms from just before the rebuild now. This adds and removes walls in random layouts
// of rooms with and without oxygen, copies during the rebuild, and loads the copy as the grid's new node does. Every
// cell must have the oxygen it gets from a copy made after the rebuild. The rooms from before, unchecked, are the
// known positive: they lose or double oxygen in many of the layouts.

string dedicated64 = typeof(OxygenRoomsChecks)
    .Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
    .First(a => a.Key == "Dedicated64Dir")
    .Value;
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    string path = Path.Combine(dedicated64, new AssemblyName(e.Name).Name + ".dll");
    return File.Exists(path) ? Assembly.LoadFrom(path) : null;
};
return OxygenRoomsChecks.Run();

/// <summary>An airtight 1x1x1 block, or an air vent.</summary>
public class FakeBlock : DispatchProxy
{
    public Vector3I At;
    public object Definition;

    protected override object Invoke(MethodInfo method, object[] args) =>
        method.Name switch
        {
            "get_Min" or "get_Max" or "get_Position" => At,
            "get_BlockDefinition" => Definition,
            "get_BuildLevelRatio" => 1f,
            "get_GenerateAirtightAfterMerge" => false,
            _ => null,
        };
}

static class OxygenRoomsChecks
{
    const int Layouts = 3_000;

    /// <summary>Cells that are either open or a full block.</summary>
    class Cells(HashSet<Vector3I> walls, float outside = 0) : IMyGasGridContext
    {
        public Vector3I Min { get; set; } = Vector3I.Zero;
        public Vector3I Max => new(12, 4, 8);
        public float GridSize => 2.5f;
        public int GameTimeMs => 1_000_000;

        public bool IsAirtightBetweenPositions(Vector3I a, Vector3I b) =>
            walls.Contains(a) || walls.Contains(b);

        public float GetEnvironmentOxygen(Vector3I position) => outside;

        public MyGasCellInfo GetCell(Vector3I position) =>
            new() { HasBlock = walls.Contains(position) };

        public IEnumerable<Vector3I> Open()
        {
            for (int x = -1; x <= Max.X + 1; x++)
            for (int y = -1; y <= Max.Y + 1; y++)
            for (int z = -1; z <= Max.Z + 1; z++)
                if (!walls.Contains(new Vector3I(x, y, z)))
                    yield return new Vector3I(x, y, z);
        }
    }

    // Holds the rebuild before its work, and after it while the system still counts as rebuilding
    static readonly ManualResetEventSlim Gate = new(true),
        Rebuilt = new(),
        Done = new(true);

    /// <summary>GenerateAirtightData without a live grid: the rooms of the cells, then the saved amounts.</summary>
    static MyGridGasSystem Load(
        HashSet<Vector3I> walls,
        OxygenRoom[] saved,
        float outside,
        Vector3I min = default
    )
    {
        var cells = new Cells(walls, outside) { Min = min };
        var system = new MyGridGasSystem(cells)
        {
            m_forcePressurize = true,
            m_skipDepressurizeEffect = true,
        };
        system.InitializeForTest(cells.Min - 1, cells.Max + 1);
        system.GenerateTopRoom();
        foreach (Vector3I cell in cells.Open())
            if (system.m_cubeRoom[cell.X, cell.Y, cell.Z] == null)
                system.CreateAirtightRoom(system.GetRoomBlocks(cell), 0, cell);
        foreach (OxygenRoom room in saved)
            if (
                system.m_cubeRoom[
                    room.StartingPosition.X,
                    room.StartingPosition.Y,
                    room.StartingPosition.Z
                ] is
                { Room: not null } link
            )
                link.Room.OxygenAmount = room.OxygenAmount;
        return system;
    }

    static Dictionary<Vector3I, float> Air(
        HashSet<Vector3I> walls,
        OxygenRoom[] saved,
        float outside,
        Vector3I min = default
    )
    {
        MyGridGasSystem system = Load(walls, saved, outside, min);
        return new Cells(walls)
            .Open()
            .ToDictionary(
                cell => cell,
                cell =>
                    system.m_cubeRoom[cell.X, cell.Y, cell.Z].Room is { IsAirtight: true } room
                        ? room.OxygenAmount / room.BlockCount
                        : 0
            );
    }

    // A block built in a room of outside air squeezes its cell's air into the other cells, and a removed one thins it,
    // 3 blocks in 27 cells at most here. The new node gives the room the outside level again: no tank lost that air.
    static bool Same(
        Dictionary<Vector3I, float> after,
        Dictionary<Vector3I, float> copy,
        float outside
    )
    {
        float free = outside * 2.5f * 2.5f * 2.5f;
        return after.All(cell =>
            Math.Abs(cell.Value - copy[cell.Key]) < 0.001f
            || Math.Abs(copy[cell.Key] - free) < 0.001f
                && cell.Value > free * 24 / 27 - 0.001f
                && cell.Value < free * 27 / 24 + 0.001f
        );
    }

    static bool RefreshWithoutEmptyRooms(MyGridGasSystem __instance)
    {
        Gate.Wait();
        if (__instance.m_gridExpanded)
        {
            __instance.m_gridExpanded = false;
            __instance.ExpandAirtightData();
        }
        foreach (IMySlimBlock block in __instance.m_addedBlocksSwap)
            __instance.AddBlock(block);
        __instance.m_addedBlocksSwap.Clear();
        __instance.RefreshTopRoom();
        __instance.RefreshDirtyRooms();
        Rebuilt.Set();
        Done.Wait();
        return false;
    }

    static void HoldRemove() => Gate.Wait();

    static void Finish(MyGridGasSystem system)
    {
        Gate.Set();
        system.m_backgroundTask.WaitOrExecute();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Run()
    {
        AccessTools
            .PropertySetter(typeof(ClusterPlugin.ClusterRuntime), "IsClustered")
            .Invoke(null, [true]);
        var harmony = new Harmony("SE-3460.test");
        harmony.CreateClassProcessor(typeof(MyGridGasSystemPatch)).Patch();
        // The real pass also asks the live grid for its blocks, in the search for rooms it doesn't have yet
        harmony.Patch(
            AccessTools.Method(typeof(MyGridGasSystem), "RefreshRoomData"),
            new HarmonyMethod(typeof(OxygenRoomsChecks), nameof(RefreshWithoutEmptyRooms))
        );
        harmony.Patch(
            AccessTools.Method(typeof(MyGridGasSystem), "RemoveBlocks"),
            new HarmonyMethod(typeof(OxygenRoomsChecks), nameof(HoldRemove))
        );
        ParallelTasks.Parallel.Scheduler = new ParallelTasks.FixedPriorityScheduler(
            1,
            ThreadPriority.Normal
        );
        var definition = new MyCubeBlockDefinition { IsAirTight = true };
        IMySlimBlock Block(Vector3I at)
        {
            IMySlimBlock block = DispatchProxy.Create<IMySlimBlock, FakeBlock>();
            ((FakeBlock)(object)block).At = at;
            ((FakeBlock)(object)block).Definition = definition;
            return block;
        }

        bool casesPass = true;
        void Case(string name, bool ok, string found)
        {
            casesPass &= ok;
            Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}: {found}");
        }

        // One room, 11 x 3 x 7 cells
        HashSet<Vector3I> Hull()
        {
            var walls = new HashSet<Vector3I>();
            for (int x = 0; x <= 12; x++)
            for (int y = 0; y <= 4; y++)
            for (int z = 0; z <= 8; z++)
                if (x % 12 == 0 || y % 4 == 0 || z % 8 == 0)
                    walls.Add(new Vector3I(x, y, z));
            return walls;
        }

        // The outside keeps the oxygen of a room opened earlier. Then the grid grows, and the same rebuild closes a
        // one-cell room around its old corner, which must stay empty.
        {
            HashSet<Vector3I> walls = Hull();
            MyGridGasSystem source = Load(walls, [], 0);
            Vector3I inside = new(2, 2, 2),
                hole = new(0, 2, 2),
                corner = new(-1, -1, -1),
                low = new(-2, -2, -2);
            source.GetOxygenRoomForCubeGridPosition(ref inside).OxygenAmount = 1000;
            walls.Remove(hole);
            source.m_deletedBlocks.Add(Block(hole));
            source.StartRemoveBlocks();
            source.m_backgroundTask.WaitOrExecute();
            source.m_isProcessingData = false;
            for (int i = 0; i < 27; i++)
            {
                Vector3I at = low + new Vector3I(i % 3, i / 3 % 3, i / 9);
                if (at != corner && walls.Add(at))
                    source.m_addedBlocks.Add(Block(at));
            }
            ((Cells)source.m_context).Min = low;
            source.m_gridExpanded = true;
            Gate.Reset();
            source.StartRefreshRoomData();
            using var release = new Timer(_ => Gate.Set(), null, 2000, Timeout.Infinite);
            OxygenRoom[] during = source.GetOxygenAmount();
            bool waited = source.m_backgroundTask.IsComplete;
            float before = during[0].OxygenAmount;
            Finish(source);
            float after = Air(walls, source.GetOxygenAmount(), 0, low)[corner],
                copied = Air(walls, during, 0, low)[corner];
            Case(
                "the grid grows around its old corner",
                !waited && before > 0 && after == 0 && copied == 0,
                $"outside {before:0} L, the closed cell {copied:0.0} L, a copy after the rebuild {after:0.0} L"
            );
        }

        // A vent goes on filling during the rebuild. late: after the rebuild has made its rooms, before it ends.
        void Vent(string name, bool open, Vector3I changed, bool late)
        {
            HashSet<Vector3I> walls = Hull();
            if (open)
                walls.Remove(changed);
            MyGridGasSystem source = Load(walls, [], 0);
            Vector3I vent = new(10, 2, 2);
            IMyGasBlock gas = DispatchProxy.Create<IMyGasBlock, FakeBlock>();
            ((FakeBlock)(object)gas).At = vent;
            source.m_gasBlocks.Add(gas);
            var added = new List<Vector3I> { changed };
            if (!open) // a bulkhead
                for (int y = 1; y < 4; y++)
                for (int z = 1; z < 8; z++)
                    added.Add(new Vector3I(changed.X, y, z));
            foreach (Vector3I at in added.Distinct().Where(walls.Add))
                source.m_addedBlocks.Add(Block(at));
            Gate.Reset();
            Rebuilt.Reset();
            Done.Reset();
            source.StartRefreshRoomData();
            if (late)
            {
                Gate.Set();
                Rebuilt.Wait();
            }
            source.GetOxygenRoomForCubeGridPosition(ref vent).OxygenAmount += 500;
            using var release = new Timer(
                _ =>
                {
                    Gate.Set();
                    Done.Set();
                },
                null,
                50,
                Timeout.Infinite
            );
            OxygenRoom[] during = source.GetOxygenAmount();
            Done.Set();
            Finish(source);
            float after = Air(walls, source.GetOxygenAmount(), 0).Values.Sum(),
                copied = Air(walls, during, 0).Values.Sum();
            Case(
                name,
                after > 499 && Math.Abs(after - copied) < 1,
                $"{copied:0} L in the copy, {after:0} L in one after the rebuild"
            );
        }
        Vent("a vent fills the room before it is split", false, new Vector3I(6, 2, 2), false);
        Vent("a vent fills the part split off", false, new Vector3I(6, 2, 2), true);
        Vent("a vent fills a room just closed", true, new Vector3I(0, 2, 2), true);

        var random = new Random(3460);
        int direct = 0,
            waits = 0,
            wrong = 0,
            uncheckedWrong = 0,
            dryWaits = 0;
        double longest = 0;
        for (int n = 0; n < Layouts; n++)
        {
            // A hull with two bulkheads and a deck, with holes in some of them
            var walls = new HashSet<Vector3I>();
            for (int x = 0; x <= 12; x++)
            for (int y = 0; y <= 4; y++)
            for (int z = 0; z <= 8; z++)
                if (x % 4 == 0 || y % 4 == 0 || z % 4 == 0)
                    walls.Add(new Vector3I(x, y, z));
            for (int i = random.Next(6); i > 0; i--)
                walls.Remove(walls.ElementAt(random.Next(walls.Count)));
            float outside = n % 2 == 0 ? 0 : 0.5f; // in space, or in thin air
            MyGridGasSystem source = Load(walls, [], outside);
            bool dry = n % 3 == 0;
            foreach (MyOxygenRoom room in source.m_rooms)
                if (!dry && room.IsAirtight && random.Next(2) == 0)
                    room.OxygenAmount = room.MaxOxygen(2.5f) * random.NextSingle();
            OxygenRoom[] before = source.GetOxygenAmount();

            bool add = random.Next(2) == 0;
            Vector3I[] pool = add
                ? new Cells(walls)
                    .Open()
                    .Where(c =>
                        c.X is >= 0 and <= 12 && c.Y is >= 0 and <= 4 && c.Z is >= 0 and <= 8
                    )
                    .ToArray()
                : walls.ToArray();
            foreach (Vector3I at in random.GetItems(pool, random.Next(1, 4)).Distinct())
            {
                if (add)
                    walls.Add(at);
                else
                    walls.Remove(at);
                (add ? source.m_addedBlocks : source.m_deletedBlocks).Add(Block(at));
            }
            Gate.Reset();
            if (add)
                source.StartRefreshRoomData();
            else
                source.StartRemoveBlocks();

            // The gate holds the rebuild, so a copy that waits comes back only after the release below
            OxygenRoom[] during = null;
            using var release = new Timer(_ => Gate.Set(), null, 20, Timeout.Infinite);
            long start = Stopwatch.GetTimestamp();
            during = source.GetOxygenAmount();
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            bool waited = source.m_backgroundTask.IsComplete;
            Finish(source);
            OxygenRoom[] after = source.GetOxygenAmount();
            var expected = Air(walls, after, outside);
            if (waited)
            {
                waits++;
                if (dry)
                    dryWaits++;
            }
            else
            {
                direct++;
                longest = Math.Max(longest, ms);
            }
            if (!Same(expected, Air(walls, during, outside), outside))
                wrong++;
            if (!Same(expected, Air(walls, before, outside), outside))
                uncheckedWrong++;
        }
        Console.WriteLine(
            $"{Layouts} layouts: {direct} copies took the rooms from before, {waits} waited ({dryWaits} of them without oxygen aboard), longest direct copy {longest:0.00} ms"
        );
        Console.WriteLine(
            $"wrong oxygen on the new node: {wrong} (rooms from before, unchecked: {uncheckedWrong})"
        );
        bool pass =
            casesPass
            && wrong == 0
            && dryWaits == 0
            && uncheckedWrong > 0
            && waits > 0
            && direct > waits;
        Console.WriteLine(pass ? "PASS" : "FAIL");
        return pass ? 0 : 1;
    }
}
