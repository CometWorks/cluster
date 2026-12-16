using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Sandbox.Definitions;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRage.Utils;
using VRageMath;

namespace HandoverLoadStateFixture
{
    /// <summary>
    /// SE-2472 and SE-2473 lane fixture. spawn.txt (an X offset) builds one static single-block grid per case and
    /// logs their ids; report-NAME.txt (the grid ids) logs each grid's blocks. The Remote Control is this mod's
    /// subtype, whose autopilot the game resets on every load. The armor grid stands in for VCZ Elevator: a server
    /// that loads it (any server but the one that spawned it) adds a second block on its first update after the Add.
    /// </summary>
    [MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)]
    public class Probe : MySessionComponentBase
    {
        private static readonly string[] Blocks =
        {
            "MyObjectBuilder_RemoteControl/HandoverLoadRemote",
            "MyObjectBuilder_CubeBlock/LargeBlockArmorBlock",
        };
        private const string Prefix = "SE-2472 ";
        private const string Grows = Prefix + "LargeBlockArmorBlock";

        private readonly HashSet<string> done = new HashSet<string>();
        private readonly List<IMyCubeGrid> arrived = new List<IMyCubeGrid>();
        private bool spawning;
        private int elapsed;

        public override void LoadData() => MyAPIGateway.Entities.OnEntityAdd += Added;

        protected override void UnloadData() => MyAPIGateway.Entities.OnEntityAdd -= Added;

        private void Added(IMyEntity entity)
        {
            var grid = entity as IMyCubeGrid;
            if (grid != null && grid.DisplayName == Grows && !spawning)
                arrived.Add(grid);
        }

        public override void UpdateAfterSimulation()
        {
            Grow();
            if (++elapsed % 30 != 0)
                return;
            if (Once("spawn"))
                Spawn(double.Parse(Read("spawn"), CultureInfo.InvariantCulture));
            foreach (var name in new[] { "a", "b" })
                if (Once("report-" + name))
                    Report(name, Read("report-" + name));
        }

        // The first update after the grid's Add on a server that loaded it: after the import's activation.
        private void Grow()
        {
            foreach (var grid in arrived)
            {
                if (grid.GetCubeBlock(Vector3I.Up) != null)
                    continue;
                var block = (MyObjectBuilder_CubeBlock)
                    MyObjectBuilderSerializer.CreateNewObject(
                        new MyDefinitionId(
                            typeof(MyObjectBuilder_CubeBlock),
                            "LargeBlockArmorBlock"
                        )
                    );
                block.Min = Vector3I.Up;
                block.BuildPercent = 1;
                block.IntegrityPercent = 1;
                var added = grid.AddBlock(block, false);
                MyLog.Default.WriteLineAndConsole(
                    "handover_load_state added block grid="
                        + grid.EntityId
                        + " ok="
                        + (added != null)
                );
            }
            arrived.Clear();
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
            spawning = true;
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
                    DisplayName = Prefix + id.SubtypeName,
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
            spawning = false;
            MyLog.Default.WriteLineAndConsole(
                "handover_load_state spawned grids=" + string.Join(",", ids)
            );
        }

        /// <summary>One entry per grid: the first block's subtype and the block count, or "missing".</summary>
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
                var first = grid?.GetCubeBlock(Vector3I.Zero);
                entries.Add(
                    first == null
                        ? text + ":missing"
                        : text
                            + ":"
                            + first.BlockDefinition.Id.SubtypeName
                            + ":blocks="
                            + blocks.Count
                );
            }
            MyLog.Default.WriteLineAndConsole(
                "handover_load_state report=" + name + " " + string.Join(" ", entries)
            );
        }
    }
}
