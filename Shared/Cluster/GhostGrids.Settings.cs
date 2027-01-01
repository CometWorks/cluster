using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using VRage.Game.Entity;
using VRage.Library.Collections;
using VRage.Network;
using VRage.Sync;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3228: a ghost gets the changed settings of its grid's blocks: what a player or a script sets in the terminal, the
/// name and the custom data. The switches of the whole grid (power, dampeners, handbrake) are values of the cell
/// <see cref="BlockTexts.GridCell"/> (SE-3255), and items and screens are in GhostGrids.Contents.cs. Without this it had those of its snapshot until it was built again, and a player who came
/// to its node saw a block that was off as on.
///
/// The owner notes the changed values (<see cref="SettingsQueue"/>) and sends them in the damage feed's messages. The
/// receiver sets them on its ghost, and the game sends them to its clients.
/// </summary>
internal static partial class GhostGrids
{
    /// <summary>In place of the number of a synced value.</summary>
    private const byte NameId = 254,
        DataId = 255;

    /// <summary>Values that players can set, but that say what the block is doing.</summary>
    private static readonly HashSet<string> NoSettings =
    [
        "m_clientState",
        "m_activeViewers",
        "m_countdownMs",
    ];

    /// <summary>Set by the server only, and still needed: a client that loads an open door closes it again without.</summary>
    private const string DoorTarget = "m_syncTargetStatus";

    /// <summary>A jump drive's switch, and also what it is doing.</summary>
    private const string Recharging = "m_isRecharging";

    private static readonly SettingsQueue Settings = new();

    /// <summary>The blocks whose changes are noted. A block can come to another grid.</summary>
    private static readonly ConditionalWeakTable<MyCubeBlock, object> SettingsWatched = new();

    private static long m_settingsStamp = DateTime.UtcNow.Ticks;
    private static long m_settingsSent;
    private static long m_settingsBytes;
    private static long m_settingsShown;

    // ================================================================== source

    private static bool IsSetting(SyncBase value) =>
        value.Id < ScreensId
        && value.DebugName is { } name
        && (
            name == DoorTarget
            || value.GetType().GetGenericArguments() is [_, var direction]
                && direction == typeof(SyncDirection.BothWays)
                && (name == Recharging || !StateSyncs.Contains(name))
                && !NoSettings.Contains(name)
        );

    /// <summary>Game thread: the block's changes are noted from now on, whatever grid it is in.</summary>
    private static void WatchSettings(MyCubeBlock block)
    {
        if (!SettingsWatched.TryAdd(block, null))
            return;
        WatchItems(block);
        void Changed(byte id) => NoteSetting(block, id);
        if (block is Sandbox.ModAPI.IMyTerminalBlock terminal)
        {
            terminal.CustomNameChanged += _ => Changed(NameId);
            terminal.CustomDataChanged += _ => Changed(DataId);
        }
        if (block is not MySyncedBlock { SyncType: { } values })
            return;
        values.PropertyChanged += value =>
        {
            // Looked up only for a grid that has a ghost.
            if (Fed.ContainsKey(block.CubeGrid.EntityId) && IsSetting(value))
                Changed((byte)value.Id);
        };
    }

    /// <summary>Game thread, once per grid.</summary>
    private static void WatchGridSettings(MyCubeGrid grid) =>
        grid.SyncType.PropertyChanged += value =>
        {
            if (Fed.ContainsKey(grid.EntityId) && IsSetting(value))
                Settings.Note(new(grid.EntityId, BlockTexts.GridCell, (byte)value.Id));
        };

    private static void NoteSetting(MyCubeBlock block, byte id)
    {
        long grid = block.CubeGrid.EntityId;
        if (Fed.ContainsKey(grid))
            QueueOf(id).Note(new(grid, block.Position, id));
    }

    /// <summary>Any thread: this server set the block's custom data (<see cref="CustomDataSetPatch"/>). A ghost's is only
    /// what the feed told.</summary>
    internal static void CustomDataSet(MyTerminalBlock block)
    {
        if (block.CubeGrid is not { } grid || IsGhost(grid))
            return;
        DirtyGrids[grid.EntityId] = true;
        NoteSetting(block, DataId);
    }

    /// <summary>Game thread, every flush.</summary>
    private static void SendSettings()
    {
        Dictionary<long, (MemoryStream Bytes, BinaryWriter Writer)> messages = new();
        Settings.Flush(Environment.TickCount64, Send);
        Contents.Flush(Environment.TickCount64, Send);
        int Send(SettingsQueue.Key key)
        {
            if (
                !Fed.ContainsKey(key.Grid)
                || MyEntities.GetEntityById(key.Grid)
                    is not MyCubeGrid { MarkedForClose: false } grid
                || IsGhost(grid)
                || OwnerAt(grid, key.Cell) is not { } block
                || ReadSetting(block, key.Id) is not { } value
            )
                return 0;
            if (!messages.TryGetValue(key.Grid, out var message))
            {
                MemoryStream bytes = new();
                messages[key.Grid] = message = (bytes, new BinaryWriter(bytes));
            }
            long before = message.Bytes.Length;
            WriteSetting(message.Writer, key.Cell, key.Id, value);
            Interlocked.Increment(ref m_settingsSent);
            return (int)(message.Bytes.Length - before);
        }
        foreach ((long id, var (bytes, _)) in messages)
        {
            Interlocked.Add(ref m_settingsBytes, bytes.Length);
            DamageMessage message = new()
            {
                Grid = id,
                Settings = bytes.ToArray(),
                SettingsStamp = ++m_settingsStamp,
            };
            foreach (Subscriber subscriber in Subscribers.Values)
                if (Array.IndexOf(subscriber.Grids, id) >= 0)
                    To(subscriber.Node).Damage.Add(message);
        }
    }

    /// <summary>Pool thread: they are sent again as they are then.</summary>
    private static void SettingsUndelivered(DamageMessage message)
    {
        foreach ((Vector3I cell, byte id, _) in SettingsOf(message.Settings))
            QueueOf(id).Note(new(message.Grid, cell, id));
    }

    // ================================================================== receiver

    /// <summary>What the feed set on a ghost: the value that belongs to <see cref="Ghost.State"/> and the stamp of the
    /// last message that set it.</summary>
    private sealed class FedSetting
    {
        public byte[] Was;
        public long Stamp;
    }

    /// <summary>Game thread. A shadow that follows its unit's state gets the settings from that.</summary>
    private static void ShowSettings(Ghost ghost, MyCubeGrid grid, DamageMessage message)
    {
        if (message.Settings == null || ghost.Unit != 0 && ghost.Stale == null)
            return;
        // Another owner counts from its own clock.
        if (ghost.SettingsFrom != ghost.Source)
            foreach (FedSetting one in ghost.Settings.Values)
                one.Stamp = 0;
        ghost.SettingsFrom = ghost.Source;
        foreach ((Vector3I cell, byte id, byte[] value) in SettingsOf(message.Settings))
        {
            if (OwnerAt(grid, cell) is not { } block || ReadSetting(block, id) is not { } was)
                continue;
            if (!ghost.Settings.TryGetValue((cell, id), out FedSetting fed))
                ghost.Settings[(cell, id)] = fed = new() { Was = was };
            // A batch without an answer is sent again and can come after a newer one.
            if (message.SettingsStamp <= fed.Stamp)
                continue;
            fed.Stamp = message.SettingsStamp;
            if (value.AsSpan().SequenceEqual(was))
                continue;
            SetSetting(block, id, value);
            Interlocked.Increment(ref m_settingsShown);
        }
    }

    /// <summary>
    /// Game thread: the ghost is again what <see cref="Ghost.State"/> says, since a shadow's state is applied as the
    /// difference to that. Without it a block that was switched off and on would stay off, also when its grid starts here.
    /// Returns what the ghost had, for <see cref="SettingsForth"/>. The clients get only what is set at the end of the
    /// frame.
    /// </summary>
    private static List<(Vector3I Cell, byte Id, byte[] Value)> SettingsBack(long id)
    {
        List<(Vector3I, byte, byte[])> had = new();
        if (
            !Ghosts.TryGetValue(id, out Ghost ghost)
            || ghost is not { State: not null, Entity: { } grid }
        )
            return had;
        foreach (((Vector3I cell, byte setting), FedSetting fed) in ghost.Settings)
            if (
                OwnerAt(grid, cell) is { } block
                && ReadSetting(block, setting) is { } value
                && !value.AsSpan().SequenceEqual(fed.Was)
            )
            {
                had.Add((cell, setting, value));
                SetSetting(block, setting, fed.Was);
            }
        return had;
    }

    /// <summary>Game thread: the state wasn't applied, and the ghost goes on showing what the feed told.</summary>
    private static void SettingsForth(long id, List<(Vector3I Cell, byte Id, byte[] Value)> had)
    {
        if (Ghosts.TryGetValue(id, out Ghost ghost) && ghost.Entity is { } grid)
            foreach ((Vector3I cell, byte setting, byte[] value) in had)
                if (OwnerAt(grid, cell) is { } block)
                    SetSetting(block, setting, value);
    }

    // ================================================================== values

    private static MyCubeBlock FatAt(MyCubeGrid grid, Vector3I cell) =>
        grid.GetCubeBlock(cell) is { FatBlock: { } block } slim && slim.Position == cell
            ? block
            : null;

    /// <summary>The block with the settings of that cell, or the grid itself.</summary>
    private static MyEntity OwnerAt(MyCubeGrid grid, Vector3I cell) =>
        cell == BlockTexts.GridCell ? grid : FatAt(grid, cell);

    private static SyncBase SettingOf(MyEntity owner, byte id) =>
        owner is IMySyncedEntity { SyncType: { } values }
        && id < values.Properties.Count
        && values.Properties[id] is { } value
        && IsSetting(value)
            ? value
            : null;

    /// <summary>Null when the block has no such setting.</summary>
    internal static byte[] ReadSetting(MyEntity block, byte id)
    {
        if (id == ItemsId)
            return block is MyCubeBlock holder ? ReadItems(holder) : null;
        if (id == ScreensId)
            return block is MyCubeBlock shown ? ReadScreens(shown) : null;
        if (id >= NameId)
            return block is MyTerminalBlock terminal
                ? Encoding.UTF8.GetBytes(
                    (id == NameId ? terminal.CustomName?.ToString() : terminal.CustomData) ?? ""
                )
                : null;
        if (SettingOf(block, id) is not { } value)
            return null;
        using BitStream stream = new();
        stream.ResetWrite();
        value.Serialize(stream, validate: false);
        return Bytes(stream);
    }

    internal static void SetSetting(MyEntity block, byte id, byte[] bytes)
    {
        if (id is ItemsId or ScreensId)
        {
            if (block is not MyCubeBlock one)
                return;
            if (id == ItemsId)
                SetItems(one, bytes);
            else
                SetScreens(one, bytes);
            return;
        }
        if (id >= NameId)
        {
            if (block is not MyTerminalBlock terminal)
                return;
            string text = Encoding.UTF8.GetString(bytes);
            if (id == NameId)
                terminal.SetCustomName(text);
            else
                terminal.CustomData = text;
            return;
        }
        if (SettingOf(block, id) is not { } value)
            return;
        using BitStream stream = new();
        stream.ResetRead(bytes, 0, (long)bytes.Length * 8);
        // SE-3168: the grid's own setter wakes the body up, unless the thrusters have the value already.
        if (
            block is MyCubeGrid { EntityThrustComponent: { } thrusters } grid
            && ReferenceEquals(value, grid.m_dampenersEnabled)
        )
            thrusters.DampenersEnabled = !grid.DampenersEnabled;
        value.Serialize(stream, validate: false);
    }

    private static void WriteSetting(BinaryWriter writer, Vector3I cell, byte id, byte[] value)
    {
        writer.Write(checked((short)cell.X));
        writer.Write(checked((short)cell.Y));
        writer.Write(checked((short)cell.Z));
        writer.Write(id);
        writer.Write7BitEncodedInt(value.Length);
        writer.Write(value);
    }

    private static List<(Vector3I Cell, byte Id, byte[] Value)> SettingsOf(byte[] bytes)
    {
        List<(Vector3I, byte, byte[])> all = new();
        using BinaryReader reader = new(new MemoryStream(bytes ?? []));
        while (reader.BaseStream.Position < reader.BaseStream.Length)
            all.Add(
                (
                    new Vector3I(reader.ReadInt16(), reader.ReadInt16(), reader.ReadInt16()),
                    reader.ReadByte(),
                    reader.ReadBytes(reader.Read7BitEncodedInt())
                )
            );
        return all;
    }

    // ================================================================== self-test

    /// <summary>Game thread. <paramref name="grid"/> and <paramref name="copy"/> have the same blocks at the same places;
    /// the copy plays the ghost.</summary>
    internal static void SettingsSelfTest(
        MyCubeGrid grid,
        MyCubeGrid copy,
        Vector3I light,
        Vector3I door
    )
    {
        static void Check(bool ok, string what)
        {
            if (!ok)
                throw new Exception("ghost settings: " + what);
        }
        MyLightingBlock lamp = (MyLightingBlock)FatAt(grid, light),
            shown = (MyLightingBlock)FatAt(copy, light);
        long stamp = 0;
        Dictionary<string, byte> ids = new();
        foreach (SyncBase value in lamp.SyncType.Properties)
            if (IsSetting(value))
                ids[value.DebugName] = (byte)value.Id;
        DamageMessage Message(MyCubeBlock from, params byte[] settings)
        {
            MemoryStream bytes = new();
            using BinaryWriter writer = new(bytes);
            foreach (byte id in settings)
                WriteSetting(writer, from.Position, id, ReadSetting(from, id));
            return new()
            {
                Grid = copy.EntityId,
                Settings = bytes.ToArray(),
                SettingsStamp = ++stamp,
            };
        }

        byte enabled = ids["m_enabled"];
        Ghost ghost = Ghosts[copy.EntityId] = new Ghost
        {
            Source = "self-test",
            SourceGrid = copy.EntityId,
            Entity = copy,
            State = new GridState(),
        };
        try
        {
            lamp.Enabled = false;
            lamp.Color = new Color(10, 200, 30);
            lamp.Radius = 3f;
            lamp.SetCustomName("Lampe \u00e4");
            lamp.CustomData = "one\ntwo";
            byte[] all = ids.Values.Append(NameId).Append(DataId).ToArray();
            DamageMessage off = Message(lamp, all);
            Check(shown.Enabled, "the ghost's light starts switched on");
            ShowSettings(ghost, copy, off);
            foreach (byte id in all)
                Check(
                    ReadSetting(shown, id).AsSpan().SequenceEqual(ReadSetting(lamp, id)),
                    "value " + id + " is not the one of the grid"
                );
            Check(
                !shown.Enabled && shown.CustomData == "one\ntwo",
                "the light is off, with its data"
            );

            MyDoorBase real = (MyDoorBase)FatAt(grid, door),
                pictured = (MyDoorBase)FatAt(copy, door);
            foreach (SyncBase value in real.SyncType.Properties)
                if (value.DebugName is "m_open" or DoorTarget)
                    Check(IsSetting(value), value.DebugName + " belongs to the door's settings");
            real.m_open.Value = true;
            ShowSettings(
                ghost,
                copy,
                Message(
                    real,
                    (byte)real.SyncType.Properties.First(value => value.DebugName == "m_open").Id
                )
            );
            Check(pictured.Open, "the ghost's door opens");

            // The state of a shadow is applied as the difference to what the ghost was built from.
            var had = SettingsBack(copy.EntityId);
            Check(shown.Enabled && !pictured.Open, "the ghost is as it was built");
            SettingsForth(copy.EntityId, had);
            Check(!shown.Enabled && pictured.Open, "and shows again what it was told");

            lamp.Enabled = true;
            DamageMessage on = Message(lamp, enabled);
            ShowSettings(ghost, copy, on);
            ShowSettings(ghost, copy, off);
            Check(shown.Enabled, "an older message that comes late changes nothing");

            ghost.Unit = 1;
            lamp.Enabled = false;
            ShowSettings(ghost, copy, Message(lamp, enabled));
            Check(shown.Enabled, "a shadow follows its unit's state");
            ghost.Stale = "self-test";
            ShowSettings(ghost, copy, Message(lamp, enabled));
            Check(!shown.Enabled, "one that can't gets the settings");
        }
        finally
        {
            Ghosts.Remove(copy.EntityId);
        }

        // Changes are noted for a grid that another node shows, and only for that.
        long at = 0;
        Settings.Clear();
        WatchSettings(lamp);
        lamp.Enabled = !lamp.Enabled;
        Check(Noted().Count == 0, "nobody shows the grid");
        Fed[grid.EntityId] = 0;
        try
        {
            lamp.Enabled = !lamp.Enabled;
            lamp.Enabled = !lamp.Enabled;
            lamp.SetCustomName("other");
            Check(
                Noted().ToHashSet().SetEquals([enabled, NameId]),
                "a switch and a name are noted, once each"
            );
            lamp.OnCustomDataChanged("by a client");
            Check(Noted().SequenceEqual([DataId]), "custom data that a client wrote is noted");
            DirtyGrids.TryRemove(grid.EntityId, out _);
            lamp.CustomData = "by a script";
            Check(Noted().SequenceEqual([DataId]), "custom data that this server wrote is noted");
            Check(
                DirtyGrids.TryRemove(grid.EntityId, out _),
                "and its unit isn't skipped by the periodic save"
            );
            lamp.CustomData = "by a script";
            Check(
                Noted().Count == 0 && !DirtyGrids.ContainsKey(grid.EntityId),
                "the same text again is no change"
            );
        }
        finally
        {
            Fed.TryRemove(grid.EntityId, out _);
            Settings.Clear();
        }
        return;

        // Each later than the last one by more than a value waits.
        List<byte> Noted()
        {
            List<byte> noted = new();
            Settings.Flush(
                at += 2 * SettingsQueue.ValueMs,
                key =>
                {
                    noted.Add(key.Id);
                    return 0;
                }
            );
            return noted;
        }
    }
}
