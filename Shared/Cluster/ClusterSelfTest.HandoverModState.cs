using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using VRage.Game;
using VRage.Game.ObjectBuilders.ComponentSystem;
using VRage.Game.ObjectBuilders.Definitions;
using VRage.ObjectBuilders;
using VRage.Serialization;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// SE-2180: the three causes behind the mod pilot's refused handovers, built from the values its gate logged
    /// (the pilot kept no handover-diff dumps, and the log cuts values at 48 characters).
    /// </summary>
    private static void HandoverModState()
    {
        HandoverModStorage();
        HandoverModStorageToolCore();
        HandoverVendingItems();
        HandoverFrozenWithoutId();
        HandoverAutopilotReset();
        HandoverBlocksAddedAfterActivation();
    }

    private static MyObjectBuilder_CubeGrid ModGrid(
        long gridId,
        params MyObjectBuilder_CubeBlock[] blocks
    ) => new MyObjectBuilder_CubeGrid { EntityId = gridId, CubeBlocks = blocks.ToList() };

    private static MyObjectBuilder_CubeBlock StorageBlock(long id, Guid key, string value)
    {
        MyObjectBuilder_ModStorageComponent storage = new MyObjectBuilder_ModStorageComponent
        {
            Storage = new SerializableDictionary<Guid, string>(),
        };
        storage.Storage[key] = value;
        return new MyObjectBuilder_CubeBlock
        {
            EntityId = id,
            ComponentContainer = new MyObjectBuilder_ComponentContainer
            {
                Components = new List<MyObjectBuilder_ComponentContainer.ComponentData>
                {
                    new MyObjectBuilder_ComponentContainer.ComponentData
                    {
                        TypeId = "MyModStorageComponent",
                        Component = storage,
                    },
                },
            },
        };
    }

    // The gate's XML for the shapes below, so they compare through ResidualsOfXml: offline, the game's XML
    // serializers are not registered.
    private static string StorageXml(MyObjectBuilder_CubeGrid grid, Guid key) =>
        Grid(
            "<MyObjectBuilder_CubeBlock><SubtypeName>Weapon</SubtypeName><EntityId>"
                + grid.CubeBlocks[0].EntityId
                + "</EntityId><ComponentContainer><Components><ComponentData><TypeId>MyModStorageComponent</TypeId>"
                + "<Component xsi:type=\"MyObjectBuilder_ModStorageComponent\"><Storage><dictionary><item><Key>"
                + key
                + "</Key><Value>"
                + StorageValue(grid, key)
                + "</Value></item></dictionary></Storage></Component></ComponentData></Components></ComponentContainer>"
                + "</MyObjectBuilder_CubeBlock>",
            grid.EntityId.ToString()
        );

    private static string VendingXml(MyObjectBuilder_CubeGrid grid)
    {
        MyObjectBuilder_VendingMachine block = (MyObjectBuilder_VendingMachine)grid.CubeBlocks[0];
        return Grid(
            "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_VendingMachine\"><SubtypeName>Dispenser</SubtypeName><EntityId>"
                + block.EntityId
                + "</EntityId><PlayerItems>"
                + string.Concat(
                    block.PlayerItems.Select(item =>
                        "<MyObjectBuilder_StoreItem><Id>"
                        + item.Id
                        + "</Id><Item Type=\"MyObjectBuilder_ConsumableItem\" Subtype=\""
                        + item.Item?.SubtypeName
                        + "\" /><Amount>"
                        + item.Amount
                        + "</Amount></MyObjectBuilder_StoreItem>"
                    )
                )
                + "</PlayerItems></MyObjectBuilder_CubeBlock>",
            grid.EntityId.ToString()
        );
    }

    private static string StorageValue(MyObjectBuilder_CubeGrid grid, Guid key) =>
        grid.CubeBlocks[0]
            .ComponentContainer.Components.Select(data => data.Component)
            .OfType<MyObjectBuilder_ModStorageComponent>()
            .Single()
            .Storage[key];

    /// <summary>
    /// Whole values from the gate's diff dumps of the host runs before the fix. A WeaponCore railgun (3154371364) and a
    /// Defense Shields emitter (3154379105, under 2043339470) write their reset state while the gate serializes the
    /// target; a Defense Shields controller writes it from its update loop after the load, before the gate. Either
    /// way the target's builder shows the reset state where the import restored the source's.
    /// </summary>
    private static void HandoverModStorage()
    {
        Guid weaponCore = new Guid("75BBB4F5-4FB9-4230-BEEF-BB79C9811501"),
            emitter = new Guid("85BBB4F5-4FB9-4230-BEEF-BB79C9811506"),
            controller = new Guid("85BBB4F5-4FB9-4230-BEEF-BB79C9811505");
        // ProtoWeaponRepo (field 1999): the weapon id (1999.2.3.2.4, 0 against 3) and a reload id (1999.2.4.5.4) differ.
        const string weaponSource =
                "+nzWAQoJCAAQAB0AAAAAEsgBCAESSC0AAPpEMkEIABAAGAAgACgAMABIAFAAWAB4AIABAJABAKABALABAMABANABANgBBOgBAPABAPgBAagCALACANACAOACAOgCABo6EgkNAAAAABAAIAAYADAAOABAAEgAUiMaGwkAAAAAAAAAACEAAAAAAAAAADkAAAAAAAAAACAAKAAwACIsCAEQACAAKgUgzZeJfTIbCQAAAAAAAAAAIQAAAAAAAAAAOQAAAAAAAAAAOAAqEAgBIAEoADAAOABAAEgAUAAIIg==",
            weaponTarget =
                "+nzXAQoJCAAQAB0AAAAAEskBCAESSC0AAPpEMkEIABAAGAAgACgAMABIAFAAWAB4AIABAJABAKABALABAMABANABANgBBOgBAPABAPgBAagCALACANACAOACAOgCABo6EgkNAAAAABAAIAMYADAAOABAAEgAUiMaGwkAAAAAAAAAACEAAAAAAAAAADkAAAAAAAAAACAAKAAwACItCAEQACAAKgYg/Iz2nwYyGwkAAAAAAAAAACEAAAAAAAAAADkAAAAAAAAAADgAKhAIASABKAAwADgAQABIAFAACCI=";
        // ControllerStateValues: MId (field 33), the client-sync counter NetworkUpdate bumps, 1 against 2.
        const string controllerSource =
                "DQAAAAA4AEAASABQAFgAYABoAHAAeACAAQCIAQCQAQCYAQChAc07f2aeoPY/qgEbCQAAAAAAAAAAIQAAAAAAAAAAOQAAAAAAAAAAuAEAxQEAAAAA0AEA3QEAAAAA9QEAAAAA+AEAgAIAiAIBkAIAnQIAAAAApQIAAAAAqgIPDQAAAAAlAAAAAD0AAAAAvQIAAAAA8gIHDQAAAAAQAPICBw0AAAAAEADyAgcNAAAAABAA8gIHDQAAAAAQAPICBw0AAAAAEADyAgcNAAAAABAA",
            controllerTarget =
                "DQAAAAA4AEAASABQAFgAYABoAHAAeACAAQCIAQCQAQCYAQChAc07f2aeoPY/qgEbCQAAAAAAAAAAIQAAAAAAAAAAOQAAAAAAAAAAuAEAxQEAAAAA0AEA3QEAAAAA9QEAAAAA+AEAgAIAiAICkAIAnQIAAAAApQIAAAAAqgIPDQAAAAAlAAAAAD0AAAAAvQIAAAAA8gIHDQAAAAAQAPICBw0AAAAAEADyAgcNAAAAABAA8gIHDQAAAAAQAPICBw0AAAAAEADyAgcNAAAAABAA";
        // Whole values: the source's emitter was suspended (Suspend=1, Mode=0, BoundingRange=0); StorageSetup cleared it.
        const string emitterSource = "GAAgASgAMAA4AEEAAAAAAAAAAFAAWAA=",
            emitterTarget = "GAAgACgAMABQAFgA";
        foreach (
            (
                string name,
                long gridId,
                long blockId,
                Guid key,
                string source,
                string target
            ) in new[]
            {
                (
                    "WeaponCore",
                    72057594071490680L,
                    72057594071490780L,
                    weaponCore,
                    weaponSource,
                    weaponTarget
                ),
                (
                    "Defense Shields emitter",
                    72057594088260124L,
                    72057594088260224L,
                    emitter,
                    emitterSource,
                    emitterTarget
                ),
                (
                    "Defense Shields controller",
                    72057594088259806L,
                    72057594088259906L,
                    controller,
                    controllerSource,
                    controllerTarget
                ),
            }
        )
        {
            MyObjectBuilder_CubeGrid Source() =>
                ModGrid(gridId, StorageBlock(blockId, key, source));
            MyObjectBuilder_CubeGrid Target() =>
                ModGrid(gridId, StorageBlock(blockId, key, target));
            List<string> before = ImportRoundTrip.ResidualsOfXml(
                StorageXml(Source(), key),
                StorageXml(Target(), key)
            );
            Assert(
                before.Count == 1 && before[0].Contains("/Storage/"),
                name
                    + ": the recorded storage difference must be a residual without the fix, got: "
                    + DriftReport(before)
            );

            // The import activated the block with the source's value; the mod rewrote it afterwards.
            MyObjectBuilder_CubeGrid imported = Target();
            List<string> kept = ImportRoundTrip.KeepLoadedModStorage(
                imported,
                new Dictionary<long, Dictionary<Guid, string>>
                {
                    [blockId] = new Dictionary<Guid, string> { [key] = source },
                }
            );
            Assert(
                kept.SequenceEqual(new[] { blockId + "/" + key })
                    && StorageValue(imported, key) == source,
                name + ": the loaded storage value was not put back: " + string.Join(", ", kept)
            );
            List<string> after = ImportRoundTrip.ResidualsOfXml(
                StorageXml(Source(), key),
                StorageXml(imported, key)
            );
            Assert(
                after.Count == 0,
                name + ": residuals remain after the fix: " + DriftReport(after)
            );

            // A snapshot taken when the mod had already rewritten its storage (the DS controller's update loop runs
            // before the gate serializes) puts nothing back: the activation snapshot is what the gate needs.
            imported = Target();
            kept = ImportRoundTrip.KeepLoadedModStorage(
                imported,
                new Dictionary<long, Dictionary<Guid, string>>
                {
                    [blockId] = new Dictionary<Guid, string> { [key] = target },
                }
            );
            Assert(
                kept.Count == 0 && StorageValue(imported, key) == target,
                name + ": a snapshot of the rewritten storage must leave the builder alone"
            );

            // Controls: storage the import did not restore stays a residual.
            imported = Target();
            kept = ImportRoundTrip.KeepLoadedModStorage(
                imported,
                new Dictionary<long, Dictionary<Guid, string>>()
            );
            Assert(
                kept.Count == 0 && StorageValue(imported, key) == target,
                name + ": a block without loaded storage was changed"
            );
            imported = Target();
            ImportRoundTrip.KeepLoadedModStorage(
                imported,
                new Dictionary<long, Dictionary<Guid, string>>
                {
                    [blockId] = new Dictionary<Guid, string> { [key] = "lost" },
                }
            );
            after = ImportRoundTrip.ResidualsOfXml(
                StorageXml(Source(), key),
                StorageXml(imported, key)
            );
            Assert(
                after.Count == 1,
                name + ": a value the import LOST must stay a residual, got: " + DriftReport(after)
            );
            // The import activated the block with a value that differs from the source's (a changed byte, as a
            // corrupted transfer would carry): the snapshot holds it, so the gate still refuses.
            string changed =
                source.Substring(0, source.Length - 4)
                + (source.EndsWith("AAAA") ? "AQAA" : "AAAA");
            imported = Target();
            ImportRoundTrip.KeepLoadedModStorage(
                imported,
                new Dictionary<long, Dictionary<Guid, string>>
                {
                    [blockId] = new Dictionary<Guid, string> { [key] = changed },
                }
            );
            after = ImportRoundTrip.ResidualsOfXml(
                StorageXml(Source(), key),
                StorageXml(imported, key)
            );
            Assert(
                after.Count == 1 && after[0].Contains("/Storage/"),
                name
                    + ": an activated value that differs from the source's must stay a residual, got: "
                    + DriftReport(after)
            );
        }
    }

    /// <summary>
    /// Main's ToolCore rule (SE-2291) strips the Activated field before comparing; ToolCore writes its storage from
    /// IsSerialized, so the activation snapshot covers the same case. The two compose: with both, the source's active
    /// record still matches, and a mode the import changed still differs.
    /// </summary>
    private static void HandoverModStorageToolCore()
    {
        Guid tool = new Guid("75bbb4f5-4fb9-4230-aaaa-bb79c9811618");
        const long gridId = 72057618599883818L,
            blockId = 72057618599883918L;
        const string active = "CAEQABgQIAAoDzABOg8NAAAAACUAAAA/PQAAgD9AAQ==",
            inactive = "CAAQABgQIAAoDzABOg8NAAAAACUAAAA/PQAAgD9AAQ==",
            otherMode = "CAEQABgIIAAoDzABOg8NAAAAACUAAAA/PQAAgD9AAQ==";
        MyObjectBuilder_CubeGrid Grid(string value) =>
            ModGrid(gridId, StorageBlock(blockId, tool, value));
        foreach ((string activated, int expected) in new[] { (active, 0), (otherMode, 1) })
        {
            MyObjectBuilder_CubeGrid imported = Grid(inactive);
            ImportRoundTrip.KeepLoadedModStorage(
                imported,
                new Dictionary<long, Dictionary<Guid, string>>
                {
                    [blockId] = new Dictionary<Guid, string> { [tool] = activated },
                }
            );
            List<string> residuals = ImportRoundTrip.ResidualsOfXml(
                StorageXml(Grid(active), tool),
                StorageXml(imported, tool)
            );
            Assert(
                residuals.Count == expected,
                "ToolCore activated as "
                    + activated
                    + " must leave "
                    + expected
                    + " residuals, got: "
                    + DriftReport(residuals)
            );
        }
    }

    private static MyObjectBuilder_VendingMachine Dispenser(long id, Func<int, string> subtype)
    {
        MyObjectBuilder_VendingMachine block = new MyObjectBuilder_VendingMachine
        {
            EntityId = id,
            PlayerItems = new List<MyObjectBuilder_StoreItem>(),
        };
        for (int index = 0; index < 17; index++)
            block.PlayerItems.Add(
                new MyObjectBuilder_StoreItem
                {
                    Id = index + 1,
                    Item = new SerializableDefinitionId(
                        new MyObjectBuilderType(typeof(MyObjectBuilder_ConsumableItem)),
                        subtype(index)
                    ),
                    Amount = 10,
                    PricePerUnit = 100,
                }
            );
        return block;
    }

    /// <summary>
    /// DNSK 1608841667's vodka dispenser (block 72057594088260848): items 11 to 16 left the source with an empty
    /// subtype and came back as Booze to Booze6, the definition's DefaultItems that MyVendingMachine.Init loads
    /// in place of whatever the block carried.
    /// </summary>
    private static void HandoverVendingItems()
    {
        const long gridId = 72057594088260748L,
            blockId = 72057594088260848L;
        string Item(int index) => "Item" + index;
        string Source(int index) => index is >= 11 and <= 16 ? "" : Item(index);
        string Target(int index) =>
            index is >= 11 and <= 16
                ? "Booze" + (index == 11 ? "" : (index - 10).ToString())
                : Item(index);
        MyObjectBuilder_CubeGrid source = ModGrid(gridId, Dispenser(blockId, Source));
        MyObjectBuilder_CubeGrid Imported() => ModGrid(gridId, Dispenser(blockId, Target));

        List<string> before = ImportRoundTrip.ResidualsOfXml(
            VendingXml(source),
            VendingXml(Imported())
        );
        Assert(
            before.Count == 6 && before.All(entry => entry.Contains("/PlayerItems/")),
            "the recorded dispenser items must be 6 residuals without the fix, got: "
                + DriftReport(before)
        );

        MyObjectBuilder_CubeGrid imported = Imported();
        List<long> kept = ImportRoundTrip.KeepSourcePlayerItems(source, imported, _ => true);
        List<string> after = ImportRoundTrip.ResidualsOfXml(
            VendingXml(source),
            VendingXml(imported)
        );
        Assert(
            kept.SequenceEqual(new[] { blockId }) && after.Count == 0,
            "a dispenser whose definition lists DefaultItems is still reported: "
                + DriftReport(after)
        );

        // Control: without DefaultItems, Init keeps the carried items, so they stay compared.
        imported = Imported();
        kept = ImportRoundTrip.KeepSourcePlayerItems(source, imported, _ => false);
        after = ImportRoundTrip.ResidualsOfXml(VendingXml(source), VendingXml(imported));
        Assert(
            kept.Count == 0 && after.Count == 6,
            "a dispenser without DefaultItems lost its comparison, got: " + DriftReport(after)
        );
    }

    /// <summary>
    /// Ladder 600062079, Plane Parts 837058476 and Parachutes 644104483: each grid carried an advanced door whose leaves
    /// the import created with EntityId 0, and the freeze failed with "An item with the same key has already been
    /// added. Key: 0".
    /// </summary>
    private static void HandoverFrozenWithoutId()
    {
        Dictionary<long, string> byId = new Dictionary<long, string>();
        List<(object Entity, string State)> withoutId = new List<(object, string)>();
        object grid = new object(),
            leftLeaf = new object(),
            rightLeaf = new object();
        bool Record(long id, object member, string state) =>
            ClusterControlServer.RecordFrozen(byId, withoutId, id, member, state);

        Assert(Record(72057594088260748L, grid, "grid"), "the grid was not recorded");
        Assert(
            Record(0, leftLeaf, "left") && Record(0, rightLeaf, "right"),
            "two door leaves without ids must both be recorded"
        );
        Assert(
            byId.Count == 1
                && !byId.ContainsKey(0)
                && withoutId.Select(entry => entry.State).SequenceEqual(new[] { "left", "right" }),
            "the leaves must be kept by reference, not under id 0"
        );
        Assert(
            !Record(0, leftLeaf, "again") && !Record(72057594088260748L, grid, "again"),
            "a member already frozen was recorded twice"
        );
        Assert(
            ClusterControlServer.IsFrozen(byId, withoutId, 0, rightLeaf)
                && !ClusterControlServer.IsFrozen(byId, withoutId, 0, new object()),
            "IsFrozen must tell id-less members apart by reference"
        );
    }
}
