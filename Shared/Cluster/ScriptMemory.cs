using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using Sandbox.ModAPI.Ingame;
using VRage.Game;
using VRage.Game.Entity;
using MyGridProgram = Sandbox.ModAPI.Ingame.MyGridProgram;

namespace ClusterPlugin;

/// <summary>
/// SE-3050: a programmable block's script goes on where it was when its unit changes nodes. Before, the target made
/// the script again from its storage, as a world load does. A script that flies a ship keeps its flight mode in memory
/// only, so it came up idle while its thrust overrides stayed on, and the ship flew off.
///
/// At T the source writes each running script's memory (<see cref="ScriptMemoryCodec"/>) into the plugin states of the
/// final state, or of the save when the unit unloads. The target fills the new instance with it in place of running
/// the constructor. A script that can't be carried starts from its storage and the log says why; the ship it may have
/// flown brakes (<c>flip.brakeRestarted</c>). <c>flip.scriptMemory</c>=false turns the carrying off.
///
/// SE-3480: a script that an error or a change of owner stopped stays stopped on the target (<see cref="KeepStopped"/>).
/// </summary>
internal static class ScriptMemory
{
    /// <summary>The key in a grid's plugin states is this plus the block's entity id.</summary>
    private const string Key = "cluster.script:";

    /// <summary>SE-3480: the same for a stopped script: a byte with the reason, then the text in its terminal. A node
    /// that doesn't know the key starts the script.</summary>
    private const string StoppedKey = "cluster.stopped:";

    /// <summary>The terminal shows the echo, which ends at 8,000 characters, and then the error, which can have any
    /// length. This leaves the error as much room as the echo.</summary>
    private const int MaxStoppedText = 16000;

    /// <summary>All scripts of one unit, compressed. They ride in the end marker, which the unit waits for.</summary>
    private const int MaxUnitBytes = 1024 * 1024;

    /// <summary>The terminal texts of one unit's stopped scripts. They have a limit of their own, so that they never
    /// take the room of a running script's memory.</summary>
    private const int MaxUnitStoppedBytes = 256 * 1024;

    private static bool Enabled => ClusterConfig.GetBool("flip.scriptMemory");

    /// <summary>Game thread: memory that arrived for blocks whose script is not made yet. A block that is off keeps it
    /// until it is switched on.</summary>
    private static readonly Dictionary<long, byte[]> Pending = new Dictionary<long, byte[]>();

    /// <summary>Game thread: the scripts of the units that just started here, with the grids of their unit. One that
    /// gets no memory and uses overrides brakes them (<see cref="Brake"/>).</summary>
    private static readonly Dictionary<long, long[]> Starting = new Dictionary<long, long[]>();

    private static readonly ConstructorInfo BaseConstructor = typeof(MyGridProgram).GetConstructor(
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
        null,
        Type.EmptyTypes,
        null
    );

    private static long m_sent;
    private static long m_restored;
    private static long m_restarted;
    private static long m_keptStopped;
    private static long m_braked;
    private static long m_bytes;
    private static long m_maxEncodeUs;
    private static long m_maxDecodeUs;

    internal static object Status() =>
        new
        {
            enabled = Enabled,
            sent = Interlocked.Read(ref m_sent),
            restored = Interlocked.Read(ref m_restored),
            restarted = Interlocked.Read(ref m_restarted),
            keptStopped = Interlocked.Read(ref m_keptStopped),
            braked = Interlocked.Read(ref m_braked),
            bytes = Interlocked.Read(ref m_bytes),
            maxEncodeUs = Interlocked.Read(ref m_maxEncodeUs),
            maxDecodeUs = Interlocked.Read(ref m_maxDecodeUs),
        };

    /// <summary>Game thread, the stop at T, while the scripts still have their instances: the plugin states with the
    /// scripts' memory added, and which scripts are stopped.</summary>
    internal static string Leaving(IEnumerable<MyCubeGrid> grids, string pluginStates)
    {
        Dictionary<string, Dictionary<string, byte[]>> states = null;
        int total = 0;
        int stopped = 0;
        foreach (MyCubeGrid grid in grids)
        foreach (MyProgrammableBlock block in grid.GetFatBlocks<MyProgrammableBlock>())
        {
            if (Stopped(block))
            {
                // Memory that still waited here for the script is of no use any more.
                Recompiled(block);
                byte[] stop = PackStop(block);
                // Over the limit it stays stopped all the same, only without the text.
                if (stopped + stop.Length > MaxUnitStoppedBytes)
                    stop = stop[..1];
                stopped += stop.Length;
                Add(grid, StoppedKey + block.EntityId, stop);
                continue;
            }
            byte[] memory = Enabled ? Take(block) : null;
            if (memory == null)
                continue;
            if (total + memory.Length > MaxUnitBytes)
            {
                Refused(
                    block,
                    "its memory of " + memory.Length + " bytes is over the unit's limit"
                );
                continue;
            }
            total += memory.Length;
            Add(grid, Key + block.EntityId, memory);
            Interlocked.Increment(ref m_sent);
        }
        Interlocked.Add(ref m_bytes, total);
        return states == null ? pluginStates : JsonSerializer.Serialize(states);

        void Add(MyCubeGrid grid, string key, byte[] state)
        {
            states ??= Read(pluginStates);
            string id = grid.EntityId.ToString();
            if (!states.TryGetValue(id, out Dictionary<string, byte[]> own))
                states[id] = own = new Dictionary<string, byte[]>();
            own[key] = state;
        }
    }

    private static Dictionary<string, Dictionary<string, byte[]>> Read(string pluginStates) =>
        JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, byte[]>>>(pluginStates)
        ?? new Dictionary<string, Dictionary<string, byte[]>>();

    /// <summary>The script ended and only a recompile or a load of the world starts it again. One that is still to be
    /// made starts all the same: a block welded from a projection changes its owner before its first update.</summary>
    private static bool Stopped(MyProgrammableBlock block) =>
        !block.m_needsInstantiation
        && block.m_terminationReason != MyProgrammableBlock.ScriptTerminationReason.None;

    private static byte[] PackStop(MyProgrammableBlock block)
    {
        string text = block.DetailedInfo.ToString();
        if (text.Length > MaxStoppedText)
            text = text.Substring(0, MaxStoppedText);
        return Encoding.UTF8.GetBytes(text).Prepend((byte)block.m_terminationReason).ToArray();
    }

    /// <summary>
    /// Game thread, right after the unit's grids are simulated here and before their first update: a script that was
    /// stopped where the unit came from is stopped here too, with the same text in its terminal. Not for a unit loaded
    /// from its save: a load of the world starts every script.
    /// </summary>
    internal static void KeepStopped(string pluginStates)
    {
        if (pluginStates?.Contains(StoppedKey) != true)
            return;
        try
        {
            foreach (Dictionary<string, byte[]> grid in Read(pluginStates).Values)
            foreach ((string key, byte[] stop) in grid)
                if (
                    key.StartsWith(StoppedKey, StringComparison.Ordinal)
                    && stop is { Length: > 0 }
                    && long.TryParse(key.Substring(StoppedKey.Length), out long id)
                    && MyEntities.GetEntityById(id) is MyProgrammableBlock block
                )
                {
                    Recompiled(block);
                    // First: the Performance plugin drops a compile that is under way only when none is due.
                    block.m_needsInstantiation = false;
                    block.OnProgramTermination(
                        (MyProgrammableBlock.ScriptTerminationReason)stop[0]
                    );
                    block.SetDetailedInfo(Encoding.UTF8.GetString(stop, 1, stop.Length - 1));
                    Interlocked.Increment(ref m_keptStopped);
                }
        }
        catch (JsonException error)
        {
            Log("stopped scripts unreadable: " + error.Message);
        }
    }

    private static byte[] Take(MyProgrammableBlock block)
    {
        if (block.m_instance is not MyGridProgram program)
        {
            // The unit leaves again before the script was made here: its memory goes on unread.
            Pending.Remove(block.EntityId, out byte[] unread);
            return unread;
        }
        long started = Stopwatch.GetTimestamp();
        try
        {
            byte[] memory = Pack(block, ScriptMemoryCodec.Encode(block, program));
            Longest(ref m_maxEncodeUs, started);
            return memory;
        }
        catch (Exception error)
        {
            Longest(ref m_maxEncodeUs, started);
            Refused(block, Reason(error));
            return null;
        }
    }

    /// <summary>Game thread, before the unit's grids are simulated here: the memory waits for its scripts.</summary>
    internal static void Arrived(string pluginStates, MyObjectBuilder_CubeGrid[] builders)
    {
        long[] unit = builders.Select(grid => grid.EntityId).ToArray();
        foreach (MyObjectBuilder_CubeGrid grid in builders)
        foreach (MyObjectBuilder_CubeBlock block in grid.CubeBlocks)
            if (block is MyObjectBuilder_MyProgrammableBlock { Enabled: true })
                Starting[block.EntityId] = unit;
        if (!Enabled || pluginStates?.Contains(Key) != true)
            return;
        try
        {
            foreach (Dictionary<string, byte[]> grid in Read(pluginStates).Values)
            foreach ((string key, byte[] memory) in grid)
                if (
                    key.StartsWith(Key, StringComparison.Ordinal)
                    && long.TryParse(key.Substring(Key.Length), out long block)
                )
                    Pending[block] = memory;
        }
        catch (JsonException error)
        {
            Log("script memory unreadable: " + error.Message);
        }
    }

    /// <summary>A recompile a player or the game asks for makes a new script: it starts from its storage.</summary>
    internal static void Recompiled(MyProgrammableBlock block)
    {
        Pending.Remove(block.EntityId);
        Starting.Remove(block.EntityId);
    }

    /// <summary>A closed block's memory is of no use here, but for a shadow's blocks that close to be built again.</summary>
    internal static void Closed(MyProgrammableBlock block)
    {
        if (!Rebuilding)
            Recompiled(block);
    }

    /// <summary>Game thread: a unit's old entities close and its blocks come back with the same ids.</summary>
    internal static bool Rebuilding { get; set; }

    /// <summary>Where the game runs the script's constructor. True: the instance has its memory back and the
    /// constructor must not run.</summary>
    internal static bool Restore(MyProgrammableBlock block, IMyGridProgram instance)
    {
        Starting.Remove(block.EntityId, out long[] unit);
        if (Fill(block, instance))
            return true;
        // A script that names no override flies nothing: a display script must not stop a ship that another script,
        // whose memory came along, is flying.
        if (
            unit != null
            && block.m_programData?.Contains("Override") == true
            && ClusterConfig.GetBool("flip.brakeRestarted")
        )
            Brake(block, unit);
        return false;
    }

    /// <summary>A script that starts again doesn't know that it was flying, but what it had set is still on. The unit
    /// stops: no thrust or gyro overrides, dampeners on. This comes before the constructor, so a script that finds its
    /// way back from its storage has the last word. A unit with a static grid is docked and is left alone.</summary>
    private static void Brake(MyProgrammableBlock block, long[] unit)
    {
        List<MyCubeGrid> grids = unit.Select(id => MyEntities.GetEntityById(id))
            .OfType<MyCubeGrid>()
            .Where(grid => !grid.MarkedForClose)
            .ToList();
        if (grids.Any(grid => grid.IsStatic))
            return;
        int thrusters = 0;
        int gyros = 0;
        bool dampeners = false;
        foreach (MyCubeGrid grid in grids)
        {
            foreach (MyThrust thruster in grid.GetFatBlocks<MyThrust>())
                if (thruster.ThrustOverride > 0)
                {
                    thruster.ThrustOverride = 0;
                    thrusters++;
                }
            foreach (MyGyro gyro in grid.GetFatBlocks<MyGyro>())
                if (gyro.GyroOverride)
                {
                    gyro.GyroOverride = false;
                    gyros++;
                }
            if (grid.EntityThrustComponent is { DampenersEnabled: false })
            {
                grid.EnableDampingInternal(true, updateProxy: true);
                dampeners = true;
            }
        }
        if (thrusters + gyros == 0 && !dampeners)
            return;
        Interlocked.Increment(ref m_braked);
        Log(
            "script of block "
                + block.EntityId
                + " starts again, its ship brakes: "
                + thrusters
                + " thruster and "
                + gyros
                + " gyro overrides off"
                + (dampeners ? ", dampeners on" : "")
        );
    }

    private static bool Fill(MyProgrammableBlock block, IMyGridProgram instance)
    {
        if (
            !Pending.Remove(block.EntityId, out byte[] memory)
            || instance is not MyGridProgram program
        )
            return false;
        long started = Stopwatch.GetTimestamp();
        try
        {
            byte[] data = Unpack(
                block,
                memory,
                out UpdateFrequency frequency,
                out long lifetime,
                out long idle
            );
            // MyGridProgram's own constructor finds the script's Main and Save.
            BaseConstructor.Invoke(program, null);
            ScriptMemoryCodec.Decode(block, program, data);
            int frame = MySession.Static.GameplayFrameCounter;
            block.m_runtime.m_firstRunFrame = (int)(frame - lifetime);
            block.m_runtime.m_lastRunFrame = (int)(frame - idle);
            block.m_scriptComponent.UpdateFrequency = frequency;
            Interlocked.Increment(ref m_restored);
            Longest(ref m_maxDecodeUs, started);
            Log(
                "script of block "
                    + block.EntityId
                    + " goes on with its memory ("
                    + memory.Length
                    + " bytes, "
                    + frequency
                    + ")"
            );
            return true;
        }
        catch (Exception error)
        {
            Refused(block, Reason(error));
            return false;
        }
    }

    private static byte[] Pack(MyProgrammableBlock block, byte[] data)
    {
        var result = new MemoryStream();
        using (var packed = new DeflateStream(result, CompressionLevel.Fastest))
        using (var writer = new BinaryWriter(packed, Encoding.UTF8))
        {
            int frame = MySession.Static.GameplayFrameCounter;
            writer.Write(TextHash(block.m_programData));
            writer.Write((int)block.m_scriptComponent.UpdateFrequency);
            writer.Write((long)frame - block.m_runtime.m_firstRunFrame);
            writer.Write((long)frame - block.m_runtime.m_lastRunFrame);
            writer.Write(data.Length);
            writer.Write(data);
        }
        return result.ToArray();
    }

    private static byte[] Unpack(
        MyProgrammableBlock block,
        byte[] memory,
        out UpdateFrequency frequency,
        out long lifetime,
        out long idle
    )
    {
        using var packed = new DeflateStream(new MemoryStream(memory), CompressionMode.Decompress);
        using var reader = new BinaryReader(packed, Encoding.UTF8);
        if (reader.ReadUInt64() != TextHash(block.m_programData))
            throw new ScriptMemoryException("the program was edited");
        frequency = (UpdateFrequency)reader.ReadInt32();
        lifetime = reader.ReadInt64();
        idle = reader.ReadInt64();
        int length = reader.ReadInt32();
        byte[] data = reader.ReadBytes(length);
        return data.Length == length ? data : throw new ScriptMemoryException("it was cut short");
    }

    /// <summary>FNV-1a: string.GetHashCode differs between processes.</summary>
    private static ulong TextHash(string text)
    {
        ulong hash = 14695981039346656037;
        foreach (char letter in text ?? "")
            hash = (hash ^ letter) * 1099511628211;
        return hash;
    }

    private static string Reason(Exception error) =>
        error is ScriptMemoryException
            ? error.Message
            : error.GetType().Name + ": " + error.Message;

    private static void Refused(MyProgrammableBlock block, string why)
    {
        Interlocked.Increment(ref m_restarted);
        Log("script of block " + block.EntityId + " starts from its storage: " + why);
    }

    private static void Longest(ref long longest, long started)
    {
        long us = (Stopwatch.GetTimestamp() - started) * 1_000_000 / Stopwatch.Frequency;
        if (us > Interlocked.Read(ref longest))
            Interlocked.Exchange(ref longest, us);
    }

    private static void Log(string text) =>
        VRage.Utils.MyLog.Default?.WriteLineAndConsole("[ClusterPlugin] " + text);
}
