using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using SpaceEngineers.Game.EntityComponents.Blocks;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ObjectBuilders;
using VRage.Library.Collections;
using VRage.ObjectBuilders.Private;
using VRage.Serialization;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// What a block holds and shows goes to the ghosts as two more settings of it (GhostGrids.Settings.cs): the items of its
/// inventories (SE-3248), and the texts and images of its screens (SE-3255). A working base changes its items all the
/// time and scripts write screens several times a second, so these have a queue with room of their own: a switch never
/// waits for them.
/// </summary>
internal static partial class GhostGrids
{
    private const byte ScreensId = 252,
        ItemsId = 253;

    private static readonly SettingsQueue Contents = new(valueMs: 2000);

    private static SettingsQueue QueueOf(byte id) =>
        id is ScreensId or ItemsId ? Contents : Settings;

    private static void WatchItems(MyCubeBlock block)
    {
        for (int i = 0; i < block.InventoryCount; i++)
            if (block.GetInventoryBase(i) is { } inventory)
                PublicizedEvents.AddOnContentsChanged(inventory, _ => NoteSetting(block, ItemsId));
    }

    /// <summary>Any thread: a screen's text or images changed (<see cref="ScreenChangedPatch"/>).</summary>
    internal static void ScreenChanged(MyCubeBlock block)
    {
        if (block.CubeGrid is { } grid && Fed.ContainsKey(grid.EntityId) && !IsGhost(grid))
            NoteSetting(block, ScreensId);
    }

    private static List<MyInventory> InventoriesOf(MyCubeBlock block) =>
        Enumerable
            .Range(0, block.InventoryCount)
            .Select(i => block.GetInventoryBase(i) as MyInventory)
            .ToList();

    /// <summary>Null when the block has no inventory.</summary>
    private static byte[] ReadItems(MyCubeBlock block)
    {
        List<MyInventory> inventories = InventoriesOf(block);
        if (inventories.Count == 0 || inventories.Contains(null))
            return null;
        using BitStream stream = new();
        stream.ResetWrite();
        foreach (MyInventory inventory in inventories)
        {
            MyObjectBuilder_Inventory items = inventory.GetObjectBuilder();
            MySerializer.Write(stream, ref items, MyObjectBuilderSerializerKeen.Dynamic);
        }
        return Bytes(stream);
    }

    private static void SetItems(MyCubeBlock block, byte[] bytes)
    {
        List<MyInventory> inventories = InventoriesOf(block);
        if (inventories.Contains(null))
            return;
        using BitStream stream = new();
        stream.ResetRead(bytes, 0, (long)bytes.Length * 8);
        // All of them are read before the first one changes.
        List<MyObjectBuilder_Inventory> items = inventories.ConvertAll(_ =>
            MySerializer.CreateAndRead<MyObjectBuilder_Inventory>(
                stream,
                MyObjectBuilderSerializerKeen.Dynamic
            )
        );
        for (int i = 0; i < items.Count; i++)
            DeltaAppliers.SetInventory(inventories[i], items[i]);
    }

    private static List<MyTextPanelComponent> ScreensOf(MyCubeBlock block)
    {
        List<MyTextPanelComponent> screens = new();
        if (block.Components.TryGet(out MyMultiTextPanelComponent panels))
            for (int i = 0; i < panels.SurfaceCount; i++)
                screens.Add(panels.GetPanelComponent(i));
        if (block.Components.TryGet(out MyLcdSurfaceComponent lcd))
            screens.Add(lcd.m_activePanelComponent);
        screens.RemoveAll(screen => screen == null);
        return screens;
    }

    /// <summary>Null when the block has no screen. The font, the colors and the script are synced values.</summary>
    private static byte[] ReadScreens(MyCubeBlock block)
    {
        List<MyTextPanelComponent> screens = ScreensOf(block);
        if (screens.Count == 0)
            return null;
        using MemoryStream bytes = new();
        using BinaryWriter writer = new(bytes);
        foreach (MyTextPanelComponent screen in screens)
        {
            writer.Write(screen.Text ?? "");
            writer.Write7BitEncodedInt(screen.SelectedTexturesToDraw.Count);
            foreach (var image in screen.SelectedTexturesToDraw)
                writer.Write(image.Id.SubtypeName);
        }
        writer.Flush();
        return bytes.ToArray();
    }

    /// <summary>The clients get what changes.</summary>
    private static void SetScreens(MyCubeBlock block, byte[] bytes)
    {
        using BinaryReader reader = new(new MemoryStream(bytes));
        foreach (MyTextPanelComponent screen in ScreensOf(block))
        {
            MySerializedTextPanelData data = new()
            {
                Text = reader.ReadString(),
                SelectedImages = new List<string>(),
            };
            for (int left = reader.Read7BitEncodedInt(); left > 0; left--)
                data.SelectedImages.Add(reader.ReadString());
            DeltaAppliers.TellScreen(screen, data);
        }
    }

    // ================================================================== self-test

    /// <summary>Game thread. <paramref name="grid"/> and <paramref name="copy"/> have the same blocks at the same places;
    /// the copy plays the ghost.</summary>
    internal static void ContentsSelfTest(
        MyCubeGrid grid,
        MyCubeGrid copy,
        Vector3I container,
        Vector3I screen
    )
    {
        static void Check(bool ok, string what)
        {
            if (!ok)
                throw new Exception("ghost contents: " + what);
        }
        MyCubeBlock box = FatAt(grid, container),
            shownBox = FatAt(copy, container);
        MyTextPanel panel = (MyTextPanel)FatAt(grid, screen),
            shownPanel = (MyTextPanel)FatAt(copy, screen);
        MyInventory items = (MyInventory)box.GetInventoryBase(0),
            shown = (MyInventory)shownBox.GetInventoryBase(0);
        string Items(MyInventory of) =>
            string.Join(
                ' ',
                of.GetItems().Select(item => $"{item.Content.SubtypeName}:{item.Amount}")
            );
        static void Write(MyTextPanel on, string text) =>
            on.PanelComponent.m_changeTextRequest(on.PanelComponent, text);

        // The game raises these as events, and the two grids aren't known to replication.
        foreach (MyTextPanel each in new[] { panel, shownPanel })
        {
            each.PanelComponent.m_changeTextRequest = (on, text) =>
                each.OnChangeDescription(text, isPublic: true);
            each.PanelComponent.AddImagesToSelectionRequest = (on, images) =>
                on.SelectItems(images);
            each.PanelComponent.RemoveImagesFromSelectionRequest = (on, images) =>
                on.RemoveItems(images);
        }

        Ghost ghost = Ghosts[copy.EntityId] = new Ghost
        {
            Source = "self-test",
            SourceGrid = copy.EntityId,
            Entity = copy,
            State = new GridState(),
        };
        long stamp = 0,
            at = 0;
        Fed[grid.EntityId] = 0;
        Settings.Clear();
        Contents.Clear();
        // What the owner noted reaches the ghost, as SendSettings and ShowSettings do it.
        List<byte> Feed()
        {
            List<byte> noted = new();
            MemoryStream bytes = new();
            using BinaryWriter writer = new(bytes);
            int Send(SettingsQueue.Key key)
            {
                noted.Add(key.Id);
                WriteSetting(
                    writer,
                    key.Cell,
                    key.Id,
                    ReadSetting(OwnerAt(grid, key.Cell), key.Id)
                );
                return 0;
            }
            at += 10_000;
            Settings.Flush(at, Send);
            Contents.Flush(at, Send);
            ShowSettings(
                ghost,
                copy,
                new()
                {
                    Grid = copy.EntityId,
                    Settings = bytes.ToArray(),
                    SettingsStamp = ++stamp,
                }
            );
            return noted;
        }
        try
        {
            WatchGridSettings(grid);
            WatchSettings(box);
            WatchSettings(panel);

            items.AddItems(100, new MyObjectBuilder_Ore { SubtypeName = "Iron" });
            items.AddItems(7, new MyObjectBuilder_Component { SubtypeName = "SteelPlate" });
            Check(Feed().SequenceEqual([ItemsId]), "new items are noted, once");
            Check(Items(shown) == "Iron:100 SteelPlate:7", "the ghost has " + Items(shown));
            items.RemoveItemsAt(0, 40);
            Feed();
            Check(Items(shown) == "Iron:60 SteelPlate:7", "after some left: " + Items(shown));
            Check(
                shown
                    .GetItems()
                    .Select(item => item.ItemId)
                    .SequenceEqual(items.GetItems().Select(item => item.ItemId)),
                "the items keep their ids"
            );
            items.Clear();
            Feed();
            Check(Items(shown) == "", "the last ones are gone: " + Items(shown));

            Write(panel, "one");
            panel.PanelComponent.SelectItems([0]);
            Check(Feed().SequenceEqual([ScreensId]), "a screen is noted, once");
            Check(
                shownPanel.PublicDescription.ToString() == "one"
                    && shownPanel.PanelComponent.Text == "one"
                    && shownPanel.PanelComponent.SelectedTexturesToDraw.SequenceEqual(
                        panel.PanelComponent.SelectedTexturesToDraw
                    ),
                "the ghost's screen shows " + shownPanel.PanelComponent.Text
            );
            Write(panel, "one");
            Check(Feed().Count == 0, "the same text again is no change");

            bool powered = grid.IsPowerSwitchOn,
                dampened = grid.DampenersEnabled;
            grid.m_isPowerSwitchOn.Value = !powered;
            grid.m_dampenersEnabled.Value = !dampened;
            grid.m_handBrakeSync.Value = true;
            Check(Feed().Count == 3, "the three switches of the grid are noted");
            Check(
                copy.IsPowerSwitchOn == !powered
                    && copy.DampenersEnabled == !dampened
                    && copy.m_handBrakeSync,
                "the ghost has the switches of the grid"
            );

            // The state of a shadow is applied as the difference to what the ghost was built from.
            items.AddItems(5, new MyObjectBuilder_Ore { SubtypeName = "Iron" });
            Feed();
            var had = SettingsBack(copy.EntityId);
            Check(
                Items(shown) == ""
                    && shownPanel.PanelComponent.Text == ""
                    && copy.IsPowerSwitchOn == powered,
                "the ghost is as it was built"
            );
            SettingsForth(copy.EntityId, had);
            Check(
                Items(shown) == "Iron:5"
                    && shownPanel.PanelComponent.Text == "one"
                    && copy.IsPowerSwitchOn == !powered,
                "and shows again what it was told"
            );
        }
        finally
        {
            Ghosts.Remove(copy.EntityId);
            Fed.TryRemove(grid.EntityId, out _);
            Settings.Clear();
            Contents.Clear();
        }
    }
}
