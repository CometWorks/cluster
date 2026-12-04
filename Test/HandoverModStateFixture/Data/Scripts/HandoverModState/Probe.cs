using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Sandbox.Definitions;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ObjectBuilders;
using VRage.Utils;
using VRageMath;

namespace HandoverModStateFixture
{
    /// <summary>
    /// SE-2180 lane fixture. spawn.txt (an X offset) builds one static single-block grid per refused handover cause
    /// and logs their ids; report-NAME.txt (the grid ids) logs what the import must keep of each block.
    /// </summary>
    [MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)]
    public class Probe : MySessionComponentBase
    {
        // WeaponCore weapon, Defense Shields emitter, DNSK dispenser, Parachutes door with two leaves.
        private static readonly string[] Blocks =
        {
            "MyObjectBuilder_ConveyorSorter/LargeRailgun",
            "MyObjectBuilder_UpgradeModule/EmitterL",
            "MyObjectBuilder_VendingMachine/FoodDispenser",
            "MyObjectBuilder_AdvancedDoor/LgParachute",
        };

        private readonly HashSet<string> done = new HashSet<string>();
        private int elapsed;

        public override void UpdateAfterSimulation()
        {
            if (++elapsed % 30 != 0)
                return;
            if (Once("spawn"))
                Spawn(double.Parse(Read("spawn"), CultureInfo.InvariantCulture));
            foreach (var name in new[] { "a", "b" })
                if (Once("report-" + name))
                    Report(name, Read("report-" + name));
        }

        private bool Once(string command) =>
            !done.Contains(command)
            && MyAPIGateway.Utilities.FileExistsInModLocation(command + ".txt", ModContext.ModItem)
            && done.Add(command);

        private string Read(string command)
        {
            using (
                var reader = MyAPIGateway.Utilities.ReadFileInModLocation(
                    command + ".txt",
                    ModContext.ModItem
                )
            )
                return reader.ReadToEnd().Trim();
        }

        private static void Spawn(double offset)
        {
            var ids = new List<string>();
            for (int i = 0; i < Blocks.Length; i++)
            {
                MyDefinitionId id;
                MyDefinitionId.TryParse(Blocks[i], out id);
                var definition = MyDefinitionManager.Static.GetCubeBlockDefinition(id);
                if (definition == null)
                {
                    ids.Add("missing:" + Blocks[i]);
                    continue;
                }
                var block = (MyObjectBuilder_CubeBlock)
                    MyObjectBuilderSerializer.CreateNewObject(id);
                block.Min = Vector3I.Zero;
                block.BuildPercent = 1;
                block.IntegrityPercent = 1;
                var grid = new MyObjectBuilder_CubeGrid
                {
                    DisplayName = "SE-2180 " + id.SubtypeName,
                    GridSizeEnum = definition.CubeSize,
                    IsStatic = true,
                    PersistentFlags =
                        MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.Enabled,
                    PositionAndOrientation = new MyPositionAndOrientation(
                        new Vector3D(200 + offset + 60 * i, 250, 120),
                        Vector3.Forward,
                        Vector3.Up
                    ),
                };
                grid.CubeBlocks.Add(block);
                MyAPIGateway.Entities.RemapObjectBuilder(grid);
                var live = MyAPIGateway.Entities.CreateFromObjectBuilderAndAdd(grid);
                ids.Add(live == null ? "failed:" + Blocks[i] : live.EntityId.ToString());
            }
            MyLog.Default.WriteLineAndConsole(
                "handover_mod_state spawned grids=" + string.Join(",", ids)
            );
        }

        /// <summary>
        /// One entry per grid: block subtype, mod storage keys, door leaves and how many of them are still frozen
        /// (physics off), or "missing".
        /// </summary>
        private static void Report(string name, string grids)
        {
            var entries = new List<string>();
            foreach (var text in grids.Split(','))
            {
                long id;
                IMyEntity entity;
                IMyCubeGrid grid = null;
                if (
                    long.TryParse(text, out id)
                    && MyAPIGateway.Entities.TryGetEntityById(id, out entity)
                )
                    grid = entity as IMyCubeGrid;
                var blocks = new List<IMySlimBlock>();
                grid?.GetBlocks(blocks);
                var block = blocks.FirstOrDefault()?.FatBlock;
                if (block == null)
                {
                    entries.Add(text + ":missing");
                    continue;
                }
                var leaves = ((MyEntity)block).Subparts.Values.ToList();
                entries.Add(
                    text
                        + ":"
                        + block.BlockDefinition.SubtypeName
                        + ":storage="
                        + (block.Storage?.Count ?? 0)
                        + ":leaves="
                        + leaves.Count
                        + ":frozenLeaves="
                        + leaves.Count(leaf => leaf.Physics != null && !leaf.Physics.Enabled)
                );
            }
            MyLog.Default.WriteLineAndConsole(
                "handover_mod_state report=" + name + " " + string.Join(" ", entries)
            );
        }
    }
}
