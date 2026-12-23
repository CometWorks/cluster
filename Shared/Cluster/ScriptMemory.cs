using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using Sandbox.ModAPI.Ingame;
using VRage.Game.Entity;
using MyGridProgram = Sandbox.ModAPI.Ingame.MyGridProgram;

namespace ClusterPlugin;

/// <summary>
/// SE-3050: a programmable block's script goes on where it was when its unit changes nodes. Before, the target made
/// the script again from its storage, as a world load does. A script that flies a ship keeps its flight mode in memory
/// only, so it came up idle while its thrust overrides stayed on, and the ship flew off.
///
/// At T the source writes each running script's memory (<see cref="ScriptMemoryCodec"/>) into the plugin states of the
/// final state. The target fills the new instance with it in place of running the constructor. A script that can't be
/// carried starts from its storage and the log says why. CLUSTER_SCRIPT_HANDOVER=0 on a node turns off both ends.
/// </summary>
internal static class ScriptMemory
{
    /// <summary>The key in a grid's plugin states is this plus the block's entity id.</summary>
    private const string Key = "cluster.script:";

    /// <summary>All scripts of one unit, compressed. They ride in the end marker, which the unit waits for.</summary>
    private const int MaxUnitBytes = 1024 * 1024;

    private static readonly bool Enabled =
        Environment.GetEnvironmentVariable("CLUSTER_SCRIPT_HANDOVER") != "0";

    /// <summary>Game thread: memory that arrived for blocks whose script is not made yet. A block that is off keeps it
    /// until it is switched on.</summary>
    private static readonly Dictionary<long, byte[]> Pending = new Dictionary<long, byte[]>();

    private static readonly ConstructorInfo BaseConstructor = typeof(MyGridProgram).GetConstructor(
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
        null,
        Type.EmptyTypes,
        null
    );

    private static long m_sent;
    private static long m_restored;
    private static long m_restarted;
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
            bytes = Interlocked.Read(ref m_bytes),
            maxEncodeUs = Interlocked.Read(ref m_maxEncodeUs),
            maxDecodeUs = Interlocked.Read(ref m_maxDecodeUs),
        };

    /// <summary>Game thread, the stop at T, while the scripts still have their instances: the plugin states with the
    /// scripts' memory added.</summary>
    internal static string Leaving(IEnumerable<MyCubeGrid> grids, string pluginStates)
    {
        if (!Enabled)
            return pluginStates;
        Dictionary<string, Dictionary<string, byte[]>> states = null;
        int total = 0;
        foreach (MyCubeGrid grid in grids)
        foreach (MyProgrammableBlock block in grid.GetFatBlocks<MyProgrammableBlock>())
        {
            byte[] memory = Take(block);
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
            states ??=
                JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, byte[]>>>(
                    pluginStates
                ) ?? new Dictionary<string, Dictionary<string, byte[]>>();
            string id = grid.EntityId.ToString();
            if (!states.TryGetValue(id, out Dictionary<string, byte[]> own))
                states[id] = own = new Dictionary<string, byte[]>();
            own[Key + block.EntityId] = memory;
            Interlocked.Increment(ref m_sent);
        }
        Interlocked.Add(ref m_bytes, total);
        return states == null ? pluginStates : JsonSerializer.Serialize(states);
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
    internal static void Arrived(string pluginStates)
    {
        if (!Enabled || pluginStates?.Contains(Key) != true)
            return;
        try
        {
            foreach (
                Dictionary<string, byte[]> grid in JsonSerializer
                    .Deserialize<Dictionary<string, Dictionary<string, byte[]>>>(pluginStates)
                    .Values
            )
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
    internal static void Recompiled(MyProgrammableBlock block) => Pending.Remove(block.EntityId);

    /// <summary>A closed block's memory is of no use here, but for a shadow's blocks that close to be built again.</summary>
    internal static void Closed(MyProgrammableBlock block)
    {
        if (!Rebuilding)
            Pending.Remove(block.EntityId);
    }

    /// <summary>Game thread: a unit's old entities close and its blocks come back with the same ids.</summary>
    internal static bool Rebuilding { get; set; }

    /// <summary>Where the game runs the script's constructor. True: the instance has its memory back and the
    /// constructor must not run.</summary>
    internal static bool Restore(MyProgrammableBlock block, IMyGridProgram instance)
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
