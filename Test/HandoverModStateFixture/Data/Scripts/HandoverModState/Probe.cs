using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Sandbox.Definitions;
using Sandbox.Game.EntityComponents;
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
    /// The cargo container stands in for a mod that rewrites its storage from its update loop after a load, as the
    /// Defense Shields controllers bump their client-sync counter: the spawning server writes 1, and any server that
    /// later loads the block writes the value plus one on its first update after the Add.
    /// </summary>
    [MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)]
    public class Probe : MySessionComponentBase
    {
        // WeaponCore weapon, Defense Shields emitter, DNSK dispenser, Parachutes door with two leaves, and the
        // vanilla cargo container whose storage this fixture rewrites after a load.
        private static readonly string[] Blocks =
        {
            "MyObjectBuilder_ConveyorSorter/LargeRailgun",
            "MyObjectBuilder_UpgradeModule/EmitterL",
            "MyObjectBuilder_VendingMachine/FoodDispenser",
            "MyObjectBuilder_AdvancedDoor/LgParachute",
            "MyObjectBuilder_CargoContainer/LargeBlockSmallContainer",
        };
        private const string Rewritten = "SE-2180 LargeBlockSmallContainer";
        private static readonly Guid Mark = new Guid("5e218000-0000-4000-8000-000000002180");

        private readonly HashSet<string> done = new HashSet<string>();
        private readonly HashSet<long> written = new HashSet<long>();
        private readonly List<IMyCubeGrid> arrived = new List<IMyCubeGrid>();
        private readonly List<long> toMark = new List<long>();
        private int elapsed;

        public override void LoadData() => MyAPIGateway.Entities.OnEntityAdd += Added;

        protected override void UnloadData() => MyAPIGateway.Entities.OnEntityAdd -= Added;

        private void Added(IMyEntity entity)
        {
            var grid = entity as IMyCubeGrid;
            if (grid != null && grid.DisplayName == Rewritten)
                arrived.Add(grid);
        }

        public override void UpdateAfterSimulation()
        {
            MarkSpawned();
            Rewrite();
            if (++elapsed % 30 != 0)
                return;
            if (Once("spawn"))
                Spawn(double.Parse(Read("spawn"), CultureInfo.InvariantCulture));
            foreach (var name in new[] { "a", "b" })
                if (Once("report-" + name))
                    Report(name, Read("report-" + name));
        }

        // The first update after a cargo grid's Add, which is after the import's activation and freeze on a node
        // the grid arrived on: bump the storage this fixture wrote, once per server and block.
        private void Rewrite()
        {
            for (int i = arrived.Count - 1; i >= 0; i--)
            {
                var block = arrived[i].GetCubeBlock(Vector3I.Zero)?.FatBlock;
                if (block == null)
                    continue;
                arrived.RemoveAt(i);
                string value;
                if (!written.Add(block.EntityId))
                    continue;
                if (block.Storage == null || !block.Storage.TryGetValue(Mark, out value))
                {
                    MyLog.Default.WriteLineAndConsole(
                        "handover_mod_state arrived without the mark entity=" + block.EntityId
                    );
                    continue;
                }
                string next = (int.Parse(value) + 1).ToString(CultureInfo.InvariantCulture);
                block.Storage[Mark] = next;
                MyLog.Default.WriteLineAndConsole(
                    "handover_mod_state rewrote storage entity="
                        + block.EntityId
                        + " from="
                        + value
                        + " to="
                        + next
                );
            }
        }

        // The update after the spawn: the cargo block as the world holds it, looked up by its grid's id.
        private void MarkSpawned()
        {
            for (int i = toMark.Count - 1; i >= 0; i--)
            {
                IMyEntity entity;
                var block = MyAPIGateway.Entities.TryGetEntityById(toMark[i], out entity)
                    ? (entity as IMyCubeGrid)?.GetCubeBlock(Vector3I.Zero)?.FatBlock
                    : null;
                if (block == null)
                    continue;
                toMark.RemoveAt(i);
                if (block.Storage == null)
                    block.Storage = new MyModStorageComponent();
                block.Storage[Mark] = "1";
                written.Add(block.EntityId);
                MyLog.Default.WriteLineAndConsole(
                    "handover_mod_state marked storage entity="
                        + block.EntityId
                        + " keys="
                        + block.Storage.Count
                );
            }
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

        private void Spawn(double offset)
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
                if (live != null && grid.DisplayName == Rewritten)
                    toMark.Add(live.EntityId);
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
                        + ":mark="
                        + (
                            block.Storage != null && block.Storage.ContainsKey(Mark)
                                ? block.Storage[Mark]
                                : "-"
                        )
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
