using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRageMath;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>SE-3161: a grid built block by block over many steps is the grid that a build in one go gives, is in nobody's
    /// way until it is done, and never takes an id that something in the world has.</summary>
    private static void SlicedBuildRules()
    {
        int dropped = 0;
        Assert(
            GhostGrids.LeaseEndFits(ref dropped, 6000),
            "the first ghost goes, whatever its size"
        );
        Assert(!GhostGrids.LeaseEndFits(ref dropped, 1), "no other one after a large one");
        dropped = 0;
        int small = 0;
        while (GhostGrids.LeaseEndFits(ref dropped, 70))
            small++;
        Assert(small == 28, $"{small} small ghosts go at once");

        // SE-3168: a velocity that goes to zero leaves the builder, and the number of the grid's children changes with it.
        const string Grid = "MyObjectBuilder_Sector/SectorObjects/MyObjectBuilder_EntityBase#7";
        const string Gun = Grid + "/CubeBlocks/MyObjectBuilder_CubeBlock#8/GunBase";
        List<string> left = DeltaClassifier.WithoutCounts(
            new List<string>
            {
                Grid + ": 9 != 8 child elements",
                Grid + "/AngularVelocity: present on the source side, absent on the target side",
                Gun + "/Items: 3 != 2 child elements",
            }
        );
        Assert(left.Count == 2, "a count whose element is named is no change of its own");
        Assert(
            DeltaClassifier.Classify(left[0]) == DeltaClassifier.Tier.Pose,
            "a velocity that comes or goes is the pose"
        );
        Assert(
            left[1].EndsWith("child elements", StringComparison.Ordinal),
            "a count that nothing explains stays"
        );
        Assert(
            DeltaClassifier.Field(Gun + "/RemainingAmmo") == "GunBase",
            "a gun's state is applied as a whole"
        );
        Assert(
            DeltaClassifier.Where(Gun + "/RemainingAmmo: 3 != 2") == "GunBase/RemainingAmmo",
            "the log names the place without ids and values"
        );
        Assert(
            DeltaClassifier.NeedsParts(Gun.Replace("GunBase", "GyroPower") + ": 1 != 0.5"),
            "what a script switches is applied in place only with flip.keepParts"
        );
        Assert(
            !DeltaClassifier.NeedsParts(
                Grid
                    + "/CubeBlocks/MyObjectBuilder_CubeBlock#8/ComponentContainer/Components/ComponentData[0]/Component/Volume: 1 != 2"
            ) && !DeltaClassifier.NeedsParts(Gun + "/RemainingAmmo: 3 != 2"),
            "a component's value of the same name and a gun's state are, without it too"
        );
        // A mod that keeps a table of blocks has read what it stored: a change of that is no change in place.
        Assert(
            GhostGrids.StorageChange(Stored(ModKey, "1"), Stored(ModKey, "1")) == null,
            "the same storage is no change"
        );
        Assert(
            GhostGrids.StorageChange(Stored(ModKey, "1"), Stored(ModKey, "2")) == ModKey,
            "a mod's changed value is named"
        );
        Assert(
            GhostGrids.StorageChange(Stored(null, null), Stored(ModKey, "2")) == ModKey,
            "and so is its first one"
        );
        // SE-3358: the log names all that keeps a grid from staying, not only the first of it.
        const string OtherKey = "11111111-2222-3333-4444-555555555555";
        MyObjectBuilder_CubeGrid two = Stored(ModKey, "1");
        two.ComponentContainer = Stored(OtherKey, "1").CubeBlocks[0].ComponentContainer;
        Assert(
            GhostGrids.StorageChange(Stored(null, null), two) is { } both
                && both.Contains(ModKey)
                && both.Contains(OtherKey),
            "the stored values of two mods are both named"
        );
        // Two of a type, as a block with two maintenance panels has: the paths don't say which one differs.
        static MyObjectBuilder_CubeGrid Zones(string text, double upkeep)
        {
            MyObjectBuilder_CubeGrid grid = Stored(ModKey, text);
            foreach (string name in new[] { "One", "Two" })
                grid.CubeBlocks[0]
                    .ComponentContainer.Components.Add(
                        new()
                        {
                            TypeId = "MySafeZoneComponent",
                            Component =
                                new VRage.Game.ObjectBuilders.Components.Beacon.MyObjectBuilder_SafeZoneComponent
                                {
                                    SubtypeName = name,
                                    UpkeepTime = upkeep,
                                },
                        }
                    );
            return grid;
        }
        Assert(
            !DeltaAppliers.WithoutApplier(Zones("1", 5), Zones("2", 5)).Any(),
            "a component that is as it was needs no applier when another one of its block changes"
        );
        Assert(
            DeltaAppliers.WithoutApplier(Zones("1", 5), Zones("1", 600_000)).Single()
                == "MyObjectBuilder_SafeZoneComponent",
            "one that differs and has no applier is named"
        );
        const string CustomData = "74de02b3-27f9-4960-b1c4-27351f2b06d1";
        Assert(
            GhostGrids.StorageChange(Stored(CustomData, "1"), Stored(CustomData, "2")) == null,
            "custom data follows in place"
        );
        LiveStorageRules();
        ToolRules();
        HandlerRules();
        GhostGrids.OutdatedShadowSelfTest();
        GhostGrids.ShadowTurnsSelfTest();
        GhostGrids.BlueprintSelfTest();
        GhostGrids.SumSelfTest();
        Assert(GhostGrids.Lead(500, 220) == 500, "a target that answers in time changes no T");
        Assert(GhostGrids.Lead(500, 800) == 1200, "T is later for one that answers slowly");
        Assert(GhostGrids.Lead(500, 9000) == 2000, "but no more than 2 s ahead");

        const int Blocks = 24;
        long first = MyEntityIdentifier.AllocateId();
        long second = MyEntityIdentifier.AllocateId();
        MyObjectBuilder_CubeGrid Builder()
        {
            var builder = new MyObjectBuilder_CubeGrid
            {
                EntityId = first,
                GridSizeEnum = MyCubeSize.Large,
                IsStatic = true,
                PersistentFlags = MyPersistentEntityFlags2.InScene,
                PositionAndOrientation = new MyPositionAndOrientation(
                    new Vector3D(0, 0, -1e7),
                    Vector3.Forward,
                    Vector3.Up
                ),
            };
            for (int i = 0; i < Blocks; i++)
                builder.CubeBlocks.Add(
                    i == 0
                        ? new MyObjectBuilder_Reactor
                        {
                            SubtypeName = "LargeBlockSmallGenerator",
                            EntityId = second,
                        }
                        : new MyObjectBuilder_CubeBlock
                        {
                            SubtypeName = "LargeBlockArmorBlock",
                            Min = new Vector3I(i, 0, 0),
                        }
                );
            return builder;
        }

        // SE-3431: a ghost that nobody needs any more gets no more blocks, and nothing of it stays.
        foreach (int steps in new[] { 0, 5 })
        {
            var unused = new SlicedBuild(Builder());
            for (int i = 0; i < steps; i++)
                Assert(!unused.Step(0), "the build is not done yet");
            unused.Abandoned = true;
            Assert(unused.Step(0), $"a build left after {steps} steps is done in the next one");
            Assert(
                unused.Slices == steps + 1 && (unused.Grid?.BlocksCount ?? 0) <= steps,
                $"{unused.Grid?.BlocksCount} blocks in a build left after {steps} steps"
            );
            unused.Close();
            Assert(
                !MyEntityIdentifier.ExistsById(first) && !MyEntityIdentifier.ExistsById(second),
                "a build that was left has an id in the world"
            );
        }

        var build = new SlicedBuild(Builder());
        while (!build.Step(0))
            Assert(
                !MyEntityIdentifier.ExistsById(first) && !MyEntityIdentifier.ExistsById(second),
                "an unfinished grid is in the world"
            );
        MyCubeGrid grid = build.Register();
        Assert(grid != null, "the grid was not built");
        try
        {
            Assert(build.Slices == Blocks + 1, $"{build.Slices} steps for {Blocks} blocks");
            Assert(grid.BlocksCount == Blocks, $"{grid.BlocksCount} of {Blocks} blocks");
            Assert(
                MyEntities.GetEntityById(first) == grid
                    && MyEntities.GetEntityById(second) is MyCubeBlock block
                    && block.CubeGrid == grid,
                "the grid and its reactor don't have their ids"
            );
            var again = new SlicedBuild(Builder());
            while (!again.Step(long.MaxValue)) { }
            MyObjectBuilder_CubeGrid stamped = Builder();
            BlockBuilderEntry.Write(stamped, BotShipCleaner.Key, "1762700000");
            GhostGrids.SetStorage(grid, stamped);
            Assert(
                grid.Storage?.ContainsKey(BotShipCleaner.Key) != true,
                "a bot ship's stamp stays out of the grid's own storage, as at a build"
            );
            BotShipCleaner.SetLastUse(first, 1);
            GhostGrids.SetStorage(grid, Builder());
            Assert(
                BotShipCleaner.LastUse(first) == null,
                "the unit's state replaces the stamp this node remembers"
            );
            Assert(again.Slices == 1, "a build with time left stopped");
            Assert(again.Register() == null, "a second grid got ids that are taken");
            Assert(MyEntities.GetEntityById(first) == grid, "the first grid lost its id");
        }
        finally
        {
            grid.Close();
        }
        AntennaLookupsSection();
    }

    /// <summary>On the game thread: the controller's block makes a Havok shape, which kills the node on this one.</summary>
    private static void AntennaLookupsSection()
    {
        Exception failure = null;
        using var done = new System.Threading.ManualResetEventSlim();
        Sandbox.MySandboxGame.Static.Invoke(
            () =>
            {
                try
                {
                    AntennaLookups();
                }
                catch (Exception error)
                {
                    failure = error;
                }
                finally
                {
                    done.Set();
                }
            },
            "self-test antenna-lookups"
        );
        Assert(
            done.Wait(TimeSpan.FromSeconds(30)),
            "the game thread did not run the section within 30 s"
        );
        if (failure != null)
            throw failure;
    }

    /// <summary>SE-3398: a controller looks for the antennas once per build, and knows those behind it in the list.</summary>
    private static void AntennaLookups()
    {
        const int Armor = 40;
        var builder = new MyObjectBuilder_CubeGrid
        {
            EntityId = MyEntityIdentifier.AllocateId(),
            GridSizeEnum = MyCubeSize.Large,
            IsStatic = true,
            PersistentFlags = MyPersistentEntityFlags2.InScene,
            PositionAndOrientation = new MyPositionAndOrientation(
                new Vector3D(0, 5000, -1e7),
                Vector3.Forward,
                Vector3.Up
            ),
        };
        builder.CubeBlocks.Add(
            new MyObjectBuilder_BroadcastController
            {
                SubtypeName = "LargeBlockBroadcastController",
                Min = new Vector3I(0, 1, 0),
            }
        );
        for (int i = 0; i < Armor; i++)
            builder.CubeBlocks.Add(
                new MyObjectBuilder_CubeBlock
                {
                    SubtypeName = "LargeBlockArmorBlock",
                    Min = new Vector3I(i, 0, 0),
                }
            );
        for (int i = 1; i <= 3; i++)
            builder.CubeBlocks.Add(
                new MyObjectBuilder_Beacon
                {
                    SubtypeName = "LargeBlockBeacon",
                    Min = new Vector3I(i * 5, 1, 0),
                }
            );
        int before = BroadcastAntennas.Lookups;
        var grid = (MyCubeGrid)MyEntities.CreateFromObjectBuilder(builder, false);
        try
        {
            int lookups = BroadcastAntennas.Lookups - before;
            Assert(lookups is 1 or 2, $"{lookups} lookups for {grid.BlocksCount} blocks");
            var controller = grid.GetFatBlocks()
                .Select(block =>
                    block.Components.Get<SpaceEngineers.Game.EntityComponents.Blocks.MyChatBroadcastEntityComponent>()
                )
                .Single(component => component != null);
            Assert(
                controller.m_antennas.Count == 3,
                $"the controller knows {controller.m_antennas.Count} of 3 antennas"
            );
        }
        finally
        {
            grid.Close();
        }
    }

    private const string ModKey = "9de1a7eb-af07-4a4c-8423-a41c6ab04d2d";

    private static MyObjectBuilder_CubeGrid Stored(string key, string value)
    {
        var block = new MyObjectBuilder_CubeBlock();
        if (key != null)
        {
            var storage =
                new VRage.Game.ObjectBuilders.ComponentSystem.MyObjectBuilder_ModStorageComponent
                {
                    Storage = new VRage.Serialization.SerializableDictionary<Guid, string>(),
                };
            storage.Storage[new Guid(key)] = value;
            block.ComponentContainer =
                new VRage.Game.ObjectBuilders.ComponentSystem.MyObjectBuilder_ComponentContainer();
            block.ComponentContainer.Components.Add(
                new VRage.Game.ObjectBuilders.ComponentSystem.MyObjectBuilder_ComponentContainer.ComponentData
                {
                    TypeId = "MyModStorageComponentBase",
                    Component = storage,
                }
            );
        }
        var grid = new MyObjectBuilder_CubeGrid();
        grid.CubeBlocks.Add(block);
        return grid;
    }

    /// <summary>SE-3074: a value that its plugin reads from the entity each time makes no shadow outdated.</summary>
    private static void LiveStorageRules()
    {
        string live = ClusterConfig.DefaultOf("flip.liveStorageKeys").Split(',')[0];
        foreach (
            (MyObjectBuilder_CubeGrid old, MyObjectBuilder_CubeGrid next, string what) in new[]
            {
                (Stored(live, "1"), Stored(live, "2"), "another value"),
                (Stored(null, null), Stored(live, "2"), "a first value"),
                (Stored(live, "1"), Stored(null, null), "a value that went"),
            }
        )
        {
            Assert(GhostGrids.FollowLiveStorage(old, next), what + " of a live key is noticed");
            Assert(GhostGrids.StorageChange(old, next) == null, what + " is no other mod's change");
            Assert(
                ImportRoundTrip.DiffPaths(old, next).Count == 0,
                what + " of a live key leaves nothing to build again"
            );
        }
        Assert(
            ClusterConfig.Normalize("flip.liveStorageKeys", $" {live.ToUpper()} , ,") == live,
            "the keys are trimmed and blanks dropped"
        );
        // SE-3358: this plugin keeps a bot ship's last use by grid.
        string stamp = BotShipCleaner.Key.ToString();
        MyObjectBuilder_CubeGrid used = Stored(stamp, "1");
        Assert(
            GhostGrids.FollowLiveStorage(used, Stored(stamp, "2"))
                && GhostGrids.StorageChange(used, Stored(stamp, "2")) == null,
            "a bot ship that was used again is not built again"
        );
        MyObjectBuilder_CubeGrid was = Stored(ModKey, "1");
        Assert(
            !GhostGrids.FollowLiveStorage(was, Stored(ModKey, "2"))
                && GhostGrids.StorageChange(was, Stored(ModKey, "2")) == ModKey,
            "another mod's value still is one"
        );
        MyObjectBuilder_CubeGrid both = Stored(ModKey, "2");
        (
            (VRage.Game.ObjectBuilders.ComponentSystem.MyObjectBuilder_ModStorageComponent)
                both.CubeBlocks[0].ComponentContainer.Components[0].Component
        ).Storage[new Guid(live)] = "1";
        Assert(
            GhostGrids.FollowLiveStorage(was, both)
                && GhostGrids.StorageChange(was, both) == ModKey,
            "and so it is when a live one changes with it"
        );
        const string Block =
            "MyObjectBuilder_Sector/SectorObjects/MyObjectBuilder_EntityBase#7/CubeBlocks/MyObjectBuilder_CubeBlock#8";
        Assert(
            DeltaClassifier.Classify(Block + "/Capacity: 1 != 2") == DeltaClassifier.Tier.Scalar,
            "the fuel an engine burned is applied in place"
        );
        // SE-3184
        Assert(
            new[] { "/Open: true != false", "/State: true != false" }.All(path =>
                DeltaClassifier.Classify(Block + path) == DeltaClassifier.Tier.Scalar
                && DeltaClassifier.NeedsParts(Block + path)
            ),
            "a door that opened is applied in place"
        );
    }

    /// <summary>What ToolCore's ToolComp does with its stored state.</summary>
    private sealed class Tool
    {
        internal bool FullInit = true;
        internal bool Powered;
        public bool Active;
        public bool Stored = true;
        public int Reads;

        private void StorageInit()
        {
            Reads++;
            Active = Stored && Powered;
        }
    }

    /// <summary>SE-3335: a tool that was switched makes no shadow outdated, and reads its state again at the start.</summary>
    private static void ToolRules()
    {
        const string Key = ImportRoundTrip.ToolCoreCompDataKey;
        // On and off, as live had them (SE-1601).
        MyObjectBuilder_CubeGrid on = Stored(Key, "CAEQABgQ"),
            off = Stored(Key, "CAAQABgQ");
        Assert(GhostGrids.FollowLiveStorage(on, off), "a switched tool is noticed");
        Assert(
            GhostGrids.StorageChange(on, off) == null
                && ImportRoundTrip.DiffPaths(on, off).Count == 0,
            "a switched tool builds its grid again"
        );
        Assert(
            GhostGrids.FollowLiveStorage(Stored(null, null), off),
            "a tool's first value is followed"
        );
        MyObjectBuilder_CubeGrid had = Stored(Key, "CAEQABgQ");
        Assert(
            !GhostGrids.FollowLiveStorage(had, Stored(null, null))
                && GhostGrids.StorageChange(had, Stored(null, null)) == Key,
            "a tool's value that went is no change in place"
        );
        var tool = new Tool();
        GhostGrids.RereadTool(tool);
        Assert(tool.Active && tool.Reads == 1, "an active tool stays active over the start");
        tool.Stored = false;
        GhostGrids.RereadTool(tool);
        Assert(!tool.Active, "a tool that was switched off meanwhile stays on");
        tool = new Tool { FullInit = false };
        GhostGrids.RereadTool(tool);
        Assert(tool.Reads == 0, "a tool that hasn't started yet reads by itself");
        bool refused = false;
        try
        {
            GhostGrids.RereadTool(new Mod());
        }
        catch (MissingMemberException)
        {
            refused = true;
        }
        Assert(refused, "a changed ToolCore goes unnoticed");
    }

    private sealed class Mod
    {
        public int Calls;

        public void Named() => Calls++;

        public Action Lambda(int by) => () => Calls += by;
    }

    /// <summary>SE-3168: the handlers of a mod's logic that ended go from the entity, those of others stay.</summary>
    private static void HandlerRules()
    {
        Mod ended = new Mod(),
            other = new Mod();
        Action all = ended.Named;
        all += other.Named;
        all += ended.Lambda(1);
        all += other.Lambda(10);
        var left = (Action)GhostGrids.Without(all, new HashSet<object> { ended });
        left();
        Assert(ended.Calls == 0, "no handler of the ended logic is left, no lambda either");
        Assert(other.Calls == 11, "the others are called, each once");
        Assert(
            GhostGrids.Without((Action)ended.Named, new HashSet<object> { ended }) == null,
            "an event that only the ended logic had is empty"
        );
    }
}
