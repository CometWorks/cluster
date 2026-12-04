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
        HandoverVendingItems();
        HandoverFrozenWithoutId();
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
    /// A WeaponCore weapon (2023664724 on WeaponCore 3154371364) and an NPC's Defense Shields emitter (2043339470 on
    /// 3154379105): both mods write their state into mod storage while the gate serializes the target, after their
    /// load reset it, so the target's builder shows the reset state where the import restored the source's.
    /// </summary>
    private static void HandoverModStorage()
    {
        Guid weaponCore = new Guid("75BBB4F5-4FB9-4230-BEEF-BB79C9811501"),
            emitter = new Guid("85BBB4F5-4FB9-4230-BEEF-BB79C9811506");
        // The logged 48-character prefixes: ProtoWeaponRepo (field 1999) with one length byte apart.
        const string weaponSource = "+nzWAQoJCAAQAB0AAAAAEsgBCAESSC0AAPpEMkEIABAAGAAg",
            weaponTarget = "+nzXAQoJCAAQAB0AAAAAEskBCAESSC0AAPpEMkEIABAAGAAg";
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
                    "Defense Shields",
                    72057594088260124L,
                    72057594088260224L,
                    emitter,
                    emitterSource,
                    emitterTarget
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

            // The import restored the source's value; the mod rewrote it while the gate serialized.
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
