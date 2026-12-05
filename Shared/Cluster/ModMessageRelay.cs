using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarmonyLib;
using Sandbox.ModAPI;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-1911: opt-in relay of <c>IMyUtilities.SendModMessage</c> between cluster processes. Vanilla calls the handlers
/// registered in the sending process only, so on a cluster a server mod's message reaches the mod instance on the
/// node that sent it and no other (breakage class B5). For a mod the admin opts in (<c>relay-messages</c> in the
/// placement file), a message it sends is also delivered to its own handlers for the same id on every other active
/// node and the WA, over the mod channel as kind <c>relay</c>. Docs/ModMessageRelay.md is the operator's reference.
/// </summary>
[HarmonyPatch]
internal static class ModMessageRelay
{
    public const string Flag = "relay-messages";
    private const int MaxDepth = 8;

    private static readonly object Sync = new object();

    /// <summary>Opted-in mod assemblies and their mod id. Game thread writes at session load, reads while sending.</summary>
    private static readonly Dictionary<Assembly, string> OptedIn = new();
    private static readonly HashSet<string> Warned = new(StringComparer.Ordinal);

    /// <summary>Set while relayed handlers run: what they send stays on this node, so nothing is relayed twice.</summary>
    [ThreadStatic]
    private static bool t_delivering;

    public static bool Active
    {
        get
        {
            lock (Sync)
                return OptedIn.Count > 0;
        }
    }

    internal static void OptIn(string modId, IEnumerable<Assembly> assemblies)
    {
        lock (Sync)
            foreach (Assembly assembly in assemblies)
                OptedIn[assembly] = modId;
    }

    internal static void Clear()
    {
        lock (Sync)
        {
            OptedIn.Clear();
            Warned.Clear();
        }
    }

    /// <summary>
    /// A prefix, so the relay is queued before the local handlers run: a message they send in reply is queued after
    /// it, and every node sees the sender's order.
    /// </summary>
    [HarmonyPrefix]
    [HarmonyPatch(typeof(MyAPIUtilities), nameof(MyAPIUtilities.SendModMessage))]
    private static void BeforeSend(long id, object payload)
    {
        if (
            t_delivering
            || !ClusterRuntime.IsClustered
            || id
                is ClusterModChannelService.SendMessageId
                    or ClusterModChannelService.ReceiveMessageId
            || !Active
        )
            return;
        string mod = null;
        try
        {
            // Cheap check first: only ids an opted-in mod listens on are worth a stack walk.
            if (OptedInHandlers(id).Count == 0 || (mod = Sender()) == null)
                return;
            string encoded;
            try
            {
                encoded = Encode(payload, 0)?.ToJsonString() ?? "null";
            }
            catch (NotSupportedException unsupported)
            {
                WarnOnce(mod, id, "unsupported", unsupported.Message);
                return;
            }
            if (encoded.Length > ClusterModChannelService.MaxPayloadLength)
            {
                WarnOnce(
                    mod,
                    id,
                    "too-large",
                    $"{encoded.Length} characters encoded, at most {ClusterModChannelService.MaxPayloadLength}"
                );
                return;
            }
            ClusterModChannelService.Relay(Channel("relay:", mod), id, encoded);
        }
        catch (Exception exception)
        {
            // Never the sender's problem: the local handlers run as usual.
            WarnOnce(mod ?? "?", id, "failed", exception.Message);
        }
    }

    /// <summary>Delivers a relayed message to this node's handlers of opted-in mods. Game thread.</summary>
    internal static void Dispatch(string origin, long id, string encoded)
    {
        object payload;
        try
        {
            payload = Decode(JsonNode.Parse(encoded));
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            Log($"WARN mod_relay drop origin={origin} id={id} undecodable: {exception.Message}");
            return;
        }
        List<Action<object>> handlers = OptedInHandlers(id);
        t_delivering = true;
        try
        {
            foreach (Action<object> handler in handlers)
            {
                try
                {
                    handler(payload);
                }
                catch (Exception exception)
                {
                    Log(
                        $"WARN mod_relay handler failed origin={origin} id={id} handler={handler.Method.DeclaringType?.FullName}: {exception.Message}"
                    );
                }
            }
        }
        finally
        {
            t_delivering = false;
        }
    }

    private static List<Action<object>> OptedInHandlers(long id)
    {
        if (
            MyAPIUtilities.Static?.m_registeredListeners.TryGetValue(
                id,
                out List<Action<object>> all
            ) != true
        )
            return new List<Action<object>>();
        lock (Sync)
            return all.Where(handler =>
                    handler.Method.DeclaringType != null
                    && OptedIn.ContainsKey(handler.Method.DeclaringType.Assembly)
                )
                .ToList();
    }

    /// <summary>The opted-in mod whose code called SendModMessage, or null when the caller is not one.</summary>
    private static string Sender() =>
        CallingMod(assembly =>
        {
            lock (Sync)
                return OptedIn.TryGetValue(assembly, out string mod) ? mod : null;
        });

    /// <summary>
    /// Walks the stack to the first mod frame: the mod <paramref name="optedIn"/> names for its assembly, or null when
    /// that frame belongs to another mod or no mod is on the stack (the game or a plugin sent it).
    /// </summary>
    internal static string CallingMod(Func<Assembly, string> optedIn)
    {
        foreach (StackFrame frame in new StackTrace(2, false).GetFrames() ?? [])
        {
            Assembly assembly = frame.GetMethod()?.DeclaringType?.Assembly;
            if (assembly == null || assembly == typeof(ModMessageRelay).Assembly)
                continue;
            if (optedIn(assembly) is { } mod)
                return mod;
            if (ModCompatService.IsModAssembly(assembly))
                return null; // another mod calling an opted-in mod's id: not relayed
        }
        return null;
    }

    /// <summary>One ordered stream per mod and kind; the mod channel limits channel names to 64 characters.</summary>
    internal static string Channel(string prefix, string mod)
    {
        string name = prefix + mod;
        return name.Length <= ClusterModChannelService.MaxChannelLength
            ? name
            : name[..ClusterModChannelService.MaxChannelLength];
    }

    // -- payload ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>null</c>, the primitive types, strings, <c>byte[]</c>, <c>Vector3D</c> and <c>object[]</c> of these nest as
    /// <c>[type, value]</c> pairs. Anything else (a delegate, a dictionary, a game object) throws
    /// <see cref="NotSupportedException"/>: its meaning does not survive a copy to another process.
    /// </summary>
    internal static JsonNode Encode(object value, int depth)
    {
        if (depth > MaxDepth)
            throw new NotSupportedException($"nested deeper than {MaxDepth}");
        switch (value)
        {
            case null:
                return null;
            case string text:
                return new JsonArray("s", text);
            case byte[] bytes:
                return new JsonArray("y", Convert.ToBase64String(bytes));
            case Vector3D vector:
                return new JsonArray("v", R(vector.X), R(vector.Y), R(vector.Z));
            case object[] items:
                return new JsonArray(
                    items.Select(item => Encode(item, depth + 1)).Prepend((JsonNode)"a").ToArray()
                );
            case float number:
                return new JsonArray("f", number.ToString("R", CultureInfo.InvariantCulture));
            case double number:
                return new JsonArray("d", R(number));
            case bool or byte or sbyte or short or ushort or int or uint or long or ulong or char:
                return new JsonArray(
                    Type.GetTypeCode(value.GetType()).ToString(),
                    Convert.ToString(value, CultureInfo.InvariantCulture)
                );
            default:
                throw new NotSupportedException(value.GetType().FullName);
        }
    }

    internal static object Decode(JsonNode node)
    {
        if (node == null)
            return null;
        JsonArray pair = node.AsArray();
        string tag = (string)pair[0];
        return tag switch
        {
            "s" => (string)pair[1],
            "y" => Convert.FromBase64String((string)pair[1]),
            "v" => new Vector3D(D(pair[1]), D(pair[2]), D(pair[3])),
            "a" => pair.Skip(1).Select(Decode).ToArray(),
            "f" => float.Parse((string)pair[1], CultureInfo.InvariantCulture),
            "d" => D(pair[1]),
            _ => Convert.ChangeType(
                (string)pair[1],
                (TypeCode)Enum.Parse(typeof(TypeCode), tag),
                CultureInfo.InvariantCulture
            ),
        };
    }

    private static string R(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static double D(JsonNode node) =>
        double.Parse((string)node, CultureInfo.InvariantCulture);

    // -- logging ---------------------------------------------------------------------------------------------------

    /// <summary>One warning per (mod, id, reason): a mod sending the same bad payload every tick must not flood the log.</summary>
    internal static void WarnOnce(string mod, long id, string reason, string detail)
    {
        lock (Sync)
            if (!Warned.Add(mod + "/" + id + "/" + reason))
                return;
        Log($"WARN mod_relay skip mod={mod} id={id} reason={reason}: {detail}");
    }

    private static void Log(string line) => Console.WriteLine("[ClusterPlugin] " + line);
}
