using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Game;
using Sandbox.Game.Components;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using VRage.Sync;

namespace KeepViewProbe;

/// <summary>SE-3228: the settings of a grid and its blocks, with their items and screens, by field and cell. The test plugin
/// compiles this file too.</summary>
internal static class Settings
{
    internal static Dictionary<string, string> Read(MyCubeGrid grid)
    {
        Dictionary<string, string> all = new();
        foreach (SyncBase value in grid.SyncType.Properties)
            if (value.ValueType == typeof(bool))
                all[value.DebugName + "@grid"] = value.ToString();
        foreach (MyTerminalBlock block in grid.GetFatBlocks().OfType<MyTerminalBlock>())
        {
            string at = $"@{block.Position.X},{block.Position.Y},{block.Position.Z}";
            all["name" + at] = block.CustomName.ToString();
            all["data" + at] = block.CustomData;
            // DIS-202: what it takes to use the block.
            all["owner" + at] = $"{block.OwnerId}|{block.IDModule?.ShareMode}";
            if (block.UseObjectsComponent is MyUseObjectsComponent use)
                all["spots" + at] = string.Join(
                    ',',
                    use.DetectorInteractiveObjects.Values.Select(spot => spot.DetectorName).Order()
                );
            for (int i = 0; i < block.InventoryCount; i++)
                all[$"items{i}{at}"] = GridView.Items(MyEntityExtensions.GetInventory(block, i));
            if (block is MyTextPanel { PanelComponent: { } lcd })
                Screen("lcd" + at, lcd);
            if (block.Components.TryGet(out MyMultiTextPanelComponent panels))
                for (int i = 0; i < panels.SurfaceCount; i++)
                    Screen($"screen{i}{at}", panels.GetPanelComponent(i));
            foreach (SyncBase value in block.SyncType.Properties)
                if (value.ValueType != typeof(DateTime))
                    all[value.DebugName.Trim('<').Replace(">k__BackingField", "") + at] =
                        value.ToString();
        }
        return all;

        void Screen(string key, MyTextPanelComponent screen) =>
            all[key] =
                screen.Text
                + "|"
                + string.Join(
                    ',',
                    screen.SelectedTexturesToDraw.Select(image => image.Id.SubtypeName)
                );
    }
}
