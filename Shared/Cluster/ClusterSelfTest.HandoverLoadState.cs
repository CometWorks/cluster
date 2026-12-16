using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using VRage;
using VRage.Game;
using VRage.Game.ObjectBuilders.ComponentSystem;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    private static MyObjectBuilder_RemoteControl RemoteControl(
        long id,
        bool collisionAvoidance,
        float minHeight,
        long? previousControlled = null
    ) =>
        new MyObjectBuilder_RemoteControl
        {
            EntityId = id,
            PreviousControlledEntityId = previousControlled,
            ComponentContainer = new MyObjectBuilder_ComponentContainer
            {
                Components = new List<MyObjectBuilder_ComponentContainer.ComponentData>
                {
                    new MyObjectBuilder_ComponentContainer.ComponentData
                    {
                        TypeId = "MyAutopilotComponent",
                        Component = new MyObjectBuilder_AutopilotComponent
                        {
                            CollisionAvoidance = collisionAvoidance,
                            MinHeightAboveTerrain = minHeight,
                        },
                    },
                },
            },
        };

    private static string RemoteControlXml(MyObjectBuilder_CubeGrid grid)
    {
        MyObjectBuilder_RemoteControl block = (MyObjectBuilder_RemoteControl)grid.CubeBlocks[0];
        MyObjectBuilder_AutopilotComponent autopilot = (MyObjectBuilder_AutopilotComponent)
            block.ComponentContainer.Components[0].Component;
        return Grid(
            "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_RemoteControl\"><SubtypeName>XWingRemote</SubtypeName><EntityId>"
                + block.EntityId
                + "</EntityId><ComponentContainer><Components><ComponentData><TypeId>MyAutopilotComponent</TypeId>"
                + "<Component xsi:type=\"MyObjectBuilder_AutopilotComponent\"><CollisionAvoidance>"
                + (autopilot.CollisionAvoidance ? "true" : "false")
                + "</CollisionAvoidance><MinHeightAboveTerrain>"
                + autopilot.MinHeightAboveTerrain
                + "</MinHeightAboveTerrain></Component></ComponentData></Components></ComponentContainer>"
                + "<PreviousControlledEntityId>"
                + block.PreviousControlledEntityId
                + "</PreviousControlledEntityId></MyObjectBuilder_CubeBlock>",
            grid.EntityId.ToString()
        );
    }

    /// <summary>
    /// SE-2472, ARMCO X-wing Kit 1457376670 (the same on 1523204540 and 925033777): a modded Remote Control saved
    /// CollisionAvoidance false and MinHeightAboveTerrain 0 and loads with true and 25, the values of the gate's dump
    /// pair 4-*-source/target of the SE-1846 run.
    /// </summary>
    private static void HandoverAutopilotReset()
    {
        const long gridId = 72057594071483824L,
            blockId = 72057594071483924L;
        MyObjectBuilder_CubeGrid source = ModGrid(gridId, RemoteControl(blockId, false, 0));
        MyObjectBuilder_CubeGrid Imported(long? previous = null) =>
            ModGrid(gridId, RemoteControl(blockId, true, 25, previous));

        List<string> before = ImportRoundTrip.ResidualsOfXml(
            RemoteControlXml(source),
            RemoteControlXml(Imported())
        );
        Assert(
            before.Count == 2
                && before.Any(entry => entry.Contains("/CollisionAvoidance"))
                && before.Any(entry => entry.Contains("/MinHeightAboveTerrain")),
            "the recorded autopilot reset must be 2 residuals without the fix, got: "
                + DriftReport(before)
        );

        MyObjectBuilder_CubeGrid imported = Imported();
        List<long> kept = ImportRoundTrip.KeepSourceAutopilot(source, imported, _ => true);
        List<string> after = ImportRoundTrip.ResidualsOfXml(
            RemoteControlXml(source),
            RemoteControlXml(imported)
        );
        Assert(
            kept.SequenceEqual(new[] { blockId }) && after.Count == 0,
            "a Remote Control whose load resets the autopilot is still reported: "
                + DriftReport(after)
        );

        // Negative: a subtype whose container definition creates the component (every vanilla Remote Control)
        // restores the saved values, so a difference there is a transfer loss and stays.
        imported = Imported();
        kept = ImportRoundTrip.KeepSourceAutopilot(source, imported, _ => false);
        after = ImportRoundTrip.ResidualsOfXml(
            RemoteControlXml(source),
            RemoteControlXml(imported)
        );
        Assert(
            kept.Count == 0 && after.Count == 2,
            "a Remote Control that restores its autopilot lost its comparison, got: "
                + DriftReport(after)
        );

        // Negative: only the autopilot component is taken from the source; the rest of the block stays compared.
        imported = Imported(previous: 42);
        ImportRoundTrip.KeepSourceAutopilot(source, imported, _ => true);
        after = ImportRoundTrip.ResidualsOfXml(
            RemoteControlXml(source),
            RemoteControlXml(imported)
        );
        Assert(
            after.Count == 1 && after[0].Contains("/PreviousControlledEntityId"),
            "a difference outside the autopilot component must stay a residual, got: "
                + DriftReport(after)
        );

        // A block the source does not have keeps the target's component.
        imported = Imported();
        kept = ImportRoundTrip.KeepSourceAutopilot(ModGrid(gridId), imported, _ => true);
        Assert(kept.Count == 0, "an autopilot without a source block was replaced");
    }

    private static MyObjectBuilder_CubeBlock BlockAt(long id, int y) =>
        new MyObjectBuilder_CubeBlock { EntityId = id, Min = new SerializableVector3I(0, y, 0) };

    private static string BlocksXml(MyObjectBuilder_CubeGrid grid) =>
        Grid(
            string.Concat(
                grid.CubeBlocks.Select(block =>
                    "<MyObjectBuilder_CubeBlock><SubtypeName>Block</SubtypeName><EntityId>"
                    + block.EntityId
                    + "</EntityId><Min x=\""
                    + block.Min.X
                    + "\" y=\""
                    + block.Min.Y
                    + "\" z=\""
                    + block.Min.Z
                    + "\" /></MyObjectBuilder_CubeBlock>"
                )
            ),
            grid.EntityId.ToString()
        );

    /// <summary>
    /// SE-2473, VCZ Elevator 3030780799: the target grid had the source's one block plus a button panel
    /// (72057594071482488 at 0,1,0) the mod added after the import activated the grid.
    /// </summary>
    private static void HandoverBlocksAddedAfterActivation()
    {
        const long gridId = 72057594088260222L,
            elevator = 72057594088260322L,
            buttons = 72057594071482488L,
            other = 72057594088260323L;
        MyObjectBuilder_CubeGrid source = ModGrid(gridId, BlockAt(elevator, 0));
        MyObjectBuilder_CubeGrid Imported() =>
            ModGrid(gridId, BlockAt(elevator, 0), BlockAt(buttons, 1));
        List<string> Compare(MyObjectBuilder_CubeGrid from, MyObjectBuilder_CubeGrid to) =>
            ImportRoundTrip.ResidualsOfXml(BlocksXml(from), BlocksXml(to));

        List<string> before = Compare(source, Imported());
        Assert(
            before.Count == 2 && before.Any(entry => entry.Contains("#" + buttons)),
            "the recorded added block must be 2 residuals without the fix, got: "
                + DriftReport(before)
        );

        // Activated with the source's one block: the second came later.
        MyObjectBuilder_CubeGrid imported = Imported();
        List<SerializableVector3I> dropped = ImportRoundTrip.DropBlocksAddedAfterActivation(
            source,
            imported,
            1
        );
        List<string> after = Compare(source, imported);
        Assert(
            dropped.Count == 1 && dropped[0].Y == 1 && after.Count == 0,
            "a block added after activation is still reported: " + DriftReport(after)
        );

        // Negative: the import itself created two blocks from a one-block source. That is a transfer defect.
        imported = Imported();
        dropped = ImportRoundTrip.DropBlocksAddedAfterActivation(source, imported, 2);
        Assert(
            dropped.Count == 0 && Compare(source, imported).Count == 2,
            "a block the import created beyond the source's must stay a residual"
        );

        // A grid this import did not create has no activation count and is compared whole.
        imported = Imported();
        dropped = ImportRoundTrip.DropBlocksAddedAfterActivation(source, imported, null);
        Assert(dropped.Count == 0 && imported.CubeBlocks.Count == 2, "a kept grid lost a block");

        // Negative: the transfer lost a block and the mod added one. The added one is left out, the lost one
        // stays a residual.
        MyObjectBuilder_CubeGrid twoBlocks = ModGrid(
            gridId,
            BlockAt(elevator, 0),
            BlockAt(other, 2)
        );
        imported = Imported();
        dropped = ImportRoundTrip.DropBlocksAddedAfterActivation(twoBlocks, imported, 1);
        after = Compare(twoBlocks, imported);
        Assert(
            dropped.Count == 1
                && after.Count > 0
                && after.Any(entry => entry.Contains("#" + other)),
            "a block the transfer lost must stay a residual, got: " + DriftReport(after)
        );

        // Negative: the target lacks a source block and holds an extra one, with the activated count matching the
        // source. The numbers do not add up to "the source's blocks plus later ones", so nothing is left out.
        imported = ModGrid(gridId, BlockAt(buttons, 1));
        dropped = ImportRoundTrip.DropBlocksAddedAfterActivation(source, imported, 1);
        Assert(
            dropped.Count == 0 && Compare(source, imported).Count > 0,
            "a block replaced by another must stay a residual"
        );
    }
}
