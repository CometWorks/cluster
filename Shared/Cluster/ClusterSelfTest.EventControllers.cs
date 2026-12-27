using System;
using System.Diagnostics;
using System.Threading;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using SpaceEngineers.Game.Entities.Blocks;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRageMath;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>SE-3256: an event controller that toggles a lamp when another one goes off. It does so on a grid this node
    /// simulates, and not when the grid has left and its ghost gets the change.</summary>
    private static void EventControllerRules()
    {
        MyCubeGrid grid = null;
        MyEventControllerBlock controller = null;
        MyFunctionalBlock watched = null,
            toggled = null;
        int actions = 0;
        try
        {
            ClusterControlServer.Invoke(() =>
            {
                grid = EventControllerGrid();
                MyFunctionalBlock At(int x) =>
                    (MyFunctionalBlock)grid.GetCubeBlock(new Vector3I(x, 0, 0)).FatBlock;
                (watched, toggled, controller) = (At(1), At(2), (MyEventControllerBlock)At(3));
                ((Sandbox.ModAPI.IMyFunctionalBlock)toggled).EnabledChanged += _ => actions++;
                return true;
            });
            // It gets power and finds its blocks in the grid's updates.
            var waited = Stopwatch.StartNew();
            while (
                !ClusterControlServer.Invoke(() =>
                    controller.IsWorking && controller.m_selectedBlockIds == null
                )
            )
            {
                Assert(waited.Elapsed.TotalSeconds < 20, "the event controller doesn't work");
                Thread.Sleep(50);
            }
            ClusterControlServer.Invoke(() =>
            {
                watched.Enabled = false;
                Assert(
                    actions == 1 && !toggled.Enabled,
                    $"the action runs on the grid's node: {actions}, on={toggled.Enabled}"
                );
                watched.Enabled = true;
                Assert(actions == 1, "nothing is set for on");
                GhostGrids.LeftGridSelfTest(
                    grid,
                    builder =>
                    {
                        foreach (MyObjectBuilder_CubeBlock block in builder.CubeBlocks)
                            if (block.EntityId == watched.EntityId)
                                ((MyObjectBuilder_FunctionalBlock)block).Enabled = false;
                    }
                );
                Assert(controller.IsWorking, "the ghost's event controller is still on");
                Assert(!watched.Enabled, "the ghost shows the change");
                Assert(
                    actions == 1 && !toggled.Enabled,
                    $"the ghost's event controller ran its action too: {actions}, on={toggled.Enabled}"
                );
                return true;
            });
        }
        finally
        {
            ClusterControlServer.Invoke(() =>
            {
                GhostGrids.EndSelfTest(grid);
                return true;
            });
        }
    }

    private static MyCubeGrid EventControllerGrid()
    {
        long lamp = MyEntityIdentifier.AllocateId(),
            other = MyEntityIdentifier.AllocateId();
        MyObjectBuilder_Toolbar toolbar = new();
        // The even slots are for on, the odd ones for off.
        toolbar.Slots.Add(
            new MyObjectBuilder_Toolbar.Slot
            {
                Index = 1,
                Item = "",
                Data = new MyObjectBuilder_ToolbarItemTerminalBlock
                {
                    BlockEntityId = other,
                    _Action = "OnOff",
                },
            }
        );
        var builder = new MyObjectBuilder_CubeGrid
        {
            EntityId = MyEntityIdentifier.AllocateId(),
            GridSizeEnum = MyCubeSize.Large,
            IsStatic = true,
            PersistentFlags = MyPersistentEntityFlags2.InScene,
            PositionAndOrientation = new MyPositionAndOrientation(
                new Vector3D(5000, 0, -1.1e7),
                Vector3.Forward,
                Vector3.Up
            ),
        };
        MyObjectBuilder_CubeBlock[] blocks =
        [
            new MyObjectBuilder_BatteryBlock
            {
                SubtypeName = "LargeBlockBatteryBlock",
                EntityId = MyEntityIdentifier.AllocateId(),
                CurrentStoredPower = 1f,
                ProducerEnabled = true,
                Enabled = true,
            },
            new MyObjectBuilder_InteriorLight
            {
                SubtypeName = "SmallLight",
                EntityId = lamp,
                Enabled = true,
            },
            new MyObjectBuilder_InteriorLight
            {
                SubtypeName = "SmallLight",
                EntityId = other,
                Enabled = true,
            },
            new MyObjectBuilder_EventControllerBlock
            {
                SubtypeName = "EventControllerLarge",
                EntityId = MyEntityIdentifier.AllocateId(),
                Enabled = true,
                SelectedEvent = 14, // block switched on or off
                SelectedBlocks = [lamp],
                Toolbar = toolbar,
            },
        ];
        for (int i = 0; i < blocks.Length; i++)
        {
            blocks[i].Min = new Vector3I(i, 0, 0);
            builder.CubeBlocks.Add(blocks[i]);
        }
        MyCubeGrid grid = (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(builder, false);
        Assert(grid?.BlocksCount == 4, $"{grid?.BlocksCount} of 4 blocks");
        return grid;
    }
}
