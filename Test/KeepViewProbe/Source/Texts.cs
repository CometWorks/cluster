using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.GameSystems;
using Sandbox.ModAPI.Ingame;
using SpaceEngineers.Game.Entities.Blocks;

namespace KeepViewProbe;

/// <summary>SE-3107: every text and block group of a grid that an edit replaces as a whole, with what the game does when a player closes
/// the editor. The test plugin compiles this file too.</summary>
internal static class Texts
{
    private static IEnumerable<(string Key, string Text, Action<string> Edit)> Of(MyCubeGrid grid)
    {
        yield return ("grid", grid.DisplayName, grid.ChangeDisplayNameRequest);
        yield return (
            "group",
            string.Join(' ', Members(grid).Select(block => block.EntityId).Order()),
            // Two players don't pick the same block: A takes the first, B the last.
            text => AddMember(grid, text.Contains("|a") ? 1 : -1)
        );
        foreach (MyTerminalBlock block in grid.GetFatBlocks().OfType<MyTerminalBlock>())
        {
            string at = $"@{block.Position.X},{block.Position.Y},{block.Position.Z}";
            yield return ("name" + at, block.CustomName.ToString(), block.SetCustomName);
            yield return ("data" + at, block.CustomData, text => block.CustomData = text);
            if (block.Components.TryGet(out MyMultiTextPanelComponent panels))
                for (int i = 0; i < panels.SurfaceCount; i++)
                {
                    int screen = i;
                    yield return (
                        $"screen{i}{at}",
                        panels.GetPanelComponent(i).Text ?? "",
                        text => Call(panels, "SendChangeTextRequest", screen, text)
                    );
                }
            if (block is MyTextPanel panel)
            {
                yield return (
                    "lcd" + at,
                    panel.PublicDescription.ToString(),
                    text => Call(panel, "SendChangeDescriptionMessage", new(text), true)
                );
                yield return (
                    "title" + at,
                    panel.PublicTitle.ToString(),
                    text => Call(panel, "SendChangeTitleMessage", new(text), true)
                );
            }
            if (block is MyProgrammableBlock programmable)
                yield return (
                    "program" + at,
                    (string)
                        AccessTools
                            .Field(typeof(MyProgrammableBlock), "m_programData")
                            .GetValue(programmable)
                        ?? "",
                    text => Call(programmable, "SendUpdateProgramRequest", text)
                );
            if (block is MyBeacon beacon)
                yield return (
                    "hud" + at,
                    beacon.HudText.ToString(),
                    text => ((Sandbox.ModAPI.Ingame.IMyBeacon)beacon).HudText = text
                );
            if (block is MyButtonPanel buttons)
                yield return (
                    "button" + at,
                    buttons.HasCustomButtonName(0) ? buttons.GetCustomButtonName(0) : "",
                    text => buttons.SetCustomButtonName(text, 0)
                );
        }
    }

    private static HashSet<MyTerminalBlock> BlocksOf(object group) =>
        (HashSet<MyTerminalBlock>)AccessTools.Field(group.GetType(), "Blocks").GetValue(group);

    private static IEnumerable<MyTerminalBlock> Members(MyCubeGrid grid) =>
        (
            (System.Collections.IEnumerable)
                AccessTools.Field(typeof(MyCubeGrid), "BlockGroups").GetValue(grid)
        )
            .Cast<IMyBlockGroup>()
            .Where(group => group.Name == "group")
            .SelectMany(BlocksOf);

    /// <summary>As the terminal does when the player selects the group and one more block, and saves.</summary>
    private static void AddMember(MyCubeGrid grid, int order)
    {
        HashSet<MyTerminalBlock> members = Members(grid).ToHashSet();
        MyTerminalBlock next = grid.GetFatBlocks()
            .OfType<MyTerminalBlock>()
            .OrderBy(block => order * block.EntityId)
            .FirstOrDefault(block => !members.Contains(block));
        if (next == null)
            return;
        members.Add(next);
        var group = (MyBlockGroup)Activator.CreateInstance(typeof(MyBlockGroup), true);
        group.Name.Append("group");
        BlocksOf(group).UnionWith(members);
        object systems = AccessTools.Property(typeof(MyCubeGrid), "GridSystems").GetValue(grid);
        var terminal = (MyGridTerminalSystem)
            AccessTools.Property(systems.GetType(), "TerminalSystem").GetValue(systems);
        terminal.AddUpdateGroup(group, true, true);
    }

    private static void Call(object target, string method, params object[] with) =>
        AccessTools.Method(target.GetType(), method).Invoke(target, with);

    private static void Call(
        object target,
        string method,
        System.Text.StringBuilder text,
        bool on
    ) => Call(target, method, new object[] { text, on });

    internal static Dictionary<string, string> Read(MyCubeGrid grid) =>
        Of(grid)
            .Select(one => (one.Key, one.Text))
            // A text panel has its text twice: "lcd" is the block's, for scripts and the editor.
            .Concat(
                grid.GetFatBlocks()
                    .OfType<MyTextPanel>()
                    .Select(panel =>
                        (
                            $"drawn@{panel.Position.X},{panel.Position.Y},{panel.Position.Z}",
                            panel.PanelComponent?.Text ?? ""
                        )
                    )
            )
            .ToDictionary(one => one.Item1, one => one.Item2);

    /// <summary>Edits every text as a player does who adds to what is on the screen.</summary>
    internal static void Append(MyCubeGrid grid, string tag)
    {
        foreach ((string _, string text, Action<string> edit) in Of(grid).ToArray())
            edit(text + tag);
    }
}
