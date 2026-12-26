using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using VRage.Sync;

namespace KeepViewProbe;

/// <summary>SE-3228: the settings of a grid's blocks, by field and cell. The test plugin compiles this file too.</summary>
internal static class Settings
{
    internal static Dictionary<string, string> Read(MyCubeGrid grid)
    {
        Dictionary<string, string> all = new();
        foreach (MyTerminalBlock block in grid.GetFatBlocks().OfType<MyTerminalBlock>())
        {
            string at = $"@{block.Position.X},{block.Position.Y},{block.Position.Z}";
            all["name" + at] = block.CustomName.ToString();
            all["data" + at] = block.CustomData;
            foreach (SyncBase value in block.SyncType.Properties)
                if (value.ValueType != typeof(DateTime))
                    all[value.DebugName.Trim('<').Replace(">k__BackingField", "") + at] =
                        value.ToString();
        }
        return all;
    }
}
