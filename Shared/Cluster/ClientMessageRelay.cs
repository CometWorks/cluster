using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using Sandbox.ModAPI;
using MyModMultiplayer = Sandbox.ModAPI.MyModAPIHelper.MyMultiplayer;

namespace ClusterPlugin;

/// <summary>
/// SE-2162: opt-in delivery of server-to-client mod messages across cluster processes. A server process reaches
/// only the clients attached to it, so a server mod's <c>SendMessageTo</c> for a client on another node is dropped,
/// and the WA, which has no clients, reaches nobody (B5, and B8 after a client switches node). For a mod the admin
/// opts in (<c>relay-client-messages</c> in the placement file):
/// <list type="bullet">
/// <item><c>SendMessageTo(id, message, steamId, reliable)</c> for a client attached elsewhere goes to that client's
/// node and is sent there.</item>
/// <item><c>SendMessageToOthers</c> on the WA goes to every regular node and is broadcast there, but only for a
/// <c>wa-only</c> mod. A mod placed everywhere broadcasts from every regular node already; relaying the WA's copy too
/// would deliver it twice.</item>
/// </list>
/// The messages ride the mod channel as kind <c>to-client</c>. Docs/ModMessageRelay.md is the reference.
/// </summary>
[HarmonyPatch]
internal static class ClientMessageRelay
{
    public const string Flag = "relay-client-messages";

    private static readonly object Sync = new object();
    private static readonly string Node =
        Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? string.Empty;
    private static readonly Dictionary<Assembly, (string Mod, bool WaOnly)> OptedIn = new();
    private static readonly HashSet<string> Noted = new(StringComparer.Ordinal);

    /// <summary>Set while a relayed message is sent on: that send is never relayed again.</summary>
    [ThreadStatic]
    private static bool t_delivering;

    internal static void OptIn(string modId, IEnumerable<Assembly> assemblies, bool waOnly)
    {
        lock (Sync)
            foreach (Assembly assembly in assemblies)
                OptedIn[assembly] = (modId, waOnly);
    }

    internal static void Clear()
    {
        lock (Sync)
        {
            OptedIn.Clear();
            Noted.Clear();
        }
    }

    private static (string Mod, bool WaOnly)? Sender()
    {
        lock (Sync)
            if (OptedIn.Count == 0)
                return null;
        string mod = ModMessageRelay.CallingMod(assembly =>
        {
            lock (Sync)
                return OptedIn.TryGetValue(assembly, out var entry) ? entry.Mod : null;
        });
        if (mod == null)
            return null;
        lock (Sync)
            return OptedIn.Values.First(entry => entry.Mod == mod);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MyModMultiplayer), nameof(MyModMultiplayer.SendMessageTo))]
    private static bool BeforeSendTo(
        ushort id,
        byte[] message,
        ulong recipient,
        bool reliable,
        ref bool __result
    )
    {
        if (t_delivering || !ClusterRuntime.IsClustered || message == null)
            return true;
        string mod = null;
        try
        {
            if (Sender() is not { } sender)
                return true;
            mod = sender.Mod;
            string node = NodeOf(recipient);
            if (node == null || node == Node)
            {
                // here, or not online anywhere we know of: vanilla sends it, or drops it
                Note(mod, id, node == null ? "not-online" : "attached-here", recipient);
                return true;
            }
            if (!Relay(mod, id, message, recipient, reliable, new[] { node }))
                return true;
            __result = true;
            return false;
        }
        catch (Exception exception)
        {
            ModMessageRelay.WarnOnce(mod ?? "?", id, "client-failed", exception.Message);
            return true;
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MyModMultiplayer), nameof(MyModMultiplayer.SendMessageToOthers))]
    private static void BeforeSendToOthers(ushort id, byte[] message, bool reliable)
    {
        if (
            t_delivering
            || !ClusterRuntime.IsClustered
            || !ClusterRuntime.IsWorldAuthority
            || message == null
        )
            return;
        string mod = null;
        try
        {
            if (Sender() is not { } sender || !sender.WaOnly)
                return;
            mod = sender.Mod;
            Relay(mod, id, message, 0, reliable, ClusterModChannelService.RegularNodes());
        }
        catch (Exception exception)
        {
            ModMessageRelay.WarnOnce(mod ?? "?", id, "client-failed", exception.Message);
        }
    }

    /// <summary>
    /// The node serving the client, from the cluster-wide online list (the WA's merge of every node's players,
    /// refreshed about every second); null when the client is not online. The game's own client table is not used:
    /// after a switch the source keeps the connection for a while, though the client's view has moved.
    /// </summary>
    private static string NodeOf(ulong steamId) =>
        OnlinePlayersService.Cluster.FirstOrDefault(player => player.SteamId == steamId)?.Node
            is { Length: > 0 } node
            ? node
            : null;

    /// <summary>Why a directed message stayed on this node, once per mod, id and reason.</summary>
    private static void Note(string mod, ushort id, string reason, ulong recipient)
    {
        lock (Sync)
            if (!Noted.Add(mod + "/" + id + "/" + reason))
                return;
        Console.WriteLine(
            $"[ClusterPlugin] mod_relay client_local mod={mod} id={id} client={recipient} reason={reason}"
        );
    }

    private static bool Relay(
        string mod,
        ushort id,
        byte[] message,
        ulong recipient,
        bool reliable,
        IEnumerable<string> targets
    )
    {
        string payload = JsonSerializer.Serialize(
            new Envelope(id, Convert.ToBase64String(message), reliable)
        );
        if (payload.Length > ClusterModChannelService.MaxPayloadLength)
        {
            ModMessageRelay.WarnOnce(
                mod,
                id,
                "client-too-large",
                $"{message.Length} bytes; at most about {ClusterModChannelService.MaxPayloadLength * 3 / 4}"
            );
            return false;
        }
        ClusterModChannelService.RelayTo(
            ModMessageRelay.Channel("client:", mod),
            "to-client",
            payload,
            (long)recipient,
            targets
        );
        return true;
    }

    /// <summary>Sends a relayed message to this node's clients: one client, or all of them. Game thread.</summary>
    internal static void Dispatch(string origin, long recipient, string payload)
    {
        Envelope envelope = JsonSerializer.Deserialize<Envelope>(payload);
        byte[] message = Convert.FromBase64String(envelope.Data);
        ulong steamId = (ulong)recipient;
        if (steamId != 0 && NodeOf(steamId) is { } now && now != Node)
        {
            // the client moved on while the message travelled; at most once, so it is not chased
            Console.WriteLine(
                $"[ClusterPlugin] WARN mod_relay client_gone origin={origin} id={envelope.Id} client={steamId}"
            );
            return;
        }
        t_delivering = true;
        try
        {
            if (steamId == 0)
                MyModMultiplayer.Static.SendMessageToOthers(
                    envelope.Id,
                    message,
                    envelope.Reliable
                );
            else
                MyModMultiplayer.Static.SendMessageTo(
                    envelope.Id,
                    message,
                    steamId,
                    envelope.Reliable
                );
        }
        finally
        {
            t_delivering = false;
        }
    }

    private sealed record Envelope(ushort Id, string Data, bool Reliable);
}
