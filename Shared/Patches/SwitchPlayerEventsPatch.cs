using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Game;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;

namespace Shared.Patches;

/// <summary>
/// SE-1881: a client node switch is not a logout and a login. The source removes the player
/// (<c>MyPlayerCollection.RemovePlayerFromDictionary</c>) and the target adds it (<c>AddPlayer</c>), and each raises
/// <c>MyVisualScriptLogicProvider.PlayerDisconnected</c> / <c>PlayerConnected</c> on the way, so mods greeting
/// players, handing out starter items or writing "joined/left" lines do it at every switch.
///
/// While the cluster knows the player is riding a handover (<see cref="ClusterControlServer.IsLeavingByHandover"/>,
/// <see cref="ClusterControlServer.IsArrivingByHandover"/>), these two methods raise the event only to subscribers of
/// mods placed with <c>switch-events</c>: mods that keep per-node player state and need to learn about the player on
/// every node. Everything else in the methods runs as in vanilla: the player is removed and added, the login and
/// logout times and PlayersChanged are updated. Config <c>mods.suppressSwitchPlayerEvents</c> (default true) turns
/// the filter off. Fails safe like the toast patch: no handover marker, vanilla behavior.
/// </summary>
[HarmonyPatch(typeof(MyPlayerCollection))]
public static class SwitchPlayerEventsPatch
{
    public const string Flag = "switch-events";

    private static readonly object Sync = new object();
    private static readonly HashSet<Assembly> KeepEvents = new();
    private static long m_suppressed;

    internal static void Keep(IEnumerable<Assembly> assemblies)
    {
        lock (Sync)
            KeepEvents.UnionWith(assemblies);
    }

    internal static void Clear()
    {
        lock (Sync)
            KeepEvents.Clear();
    }

    public static long Suppressed => m_suppressed;

    [HarmonyPrefix]
    [HarmonyPatch("RemovePlayerFromDictionary")]
    private static void BeforeRemove(MyPlayer.PlayerId playerId, out SingleKeyPlayerEvent __state)
    {
        __state = null;
        if (Switching(playerId, leaving: true))
            __state = Filter(
                ref MyVisualScriptLogicProvider.PlayerDisconnected,
                playerId,
                "disconnected"
            );
    }

    [HarmonyFinalizer]
    [HarmonyPatch("RemovePlayerFromDictionary")]
    private static void AfterRemove(SingleKeyPlayerEvent __state)
    {
        if (__state != null)
            MyVisualScriptLogicProvider.PlayerDisconnected = __state;
    }

    [HarmonyPrefix]
    [HarmonyPatch("AddPlayer")]
    private static void BeforeAdd(MyPlayer.PlayerId playerId, out SingleKeyPlayerEvent __state)
    {
        __state = null;
        if (Switching(playerId, leaving: false))
            __state = Filter(
                ref MyVisualScriptLogicProvider.PlayerConnected,
                playerId,
                "connected"
            );
    }

    [HarmonyFinalizer]
    [HarmonyPatch("AddPlayer")]
    private static void AfterAdd(SingleKeyPlayerEvent __state)
    {
        if (__state != null)
            MyVisualScriptLogicProvider.PlayerConnected = __state;
    }

    private static bool Switching(MyPlayer.PlayerId playerId, bool leaving) =>
        ClusterRuntime.IsClustered
        && Sandbox.Game.Multiplayer.Sync.IsServer
        && ClusterConfig.GetBool("mods.suppressSwitchPlayerEvents")
        && (
            leaving
                ? ClusterControlServer.IsLeavingByHandover(playerId.SteamId)
                : ClusterControlServer.IsArrivingByHandover(playerId.SteamId)
        );

    /// <summary>
    /// Swaps the event for the subscribers that keep switch events and returns the full one for the finalizer to put
    /// back. Null when there is nothing to filter. Game thread, like the vanilla raise.
    /// </summary>
    private static SingleKeyPlayerEvent Filter(
        ref SingleKeyPlayerEvent field,
        MyPlayer.PlayerId playerId,
        string kind
    )
    {
        SingleKeyPlayerEvent all = field;
        if (all == null)
            return null;
        Delegate[] kept;
        lock (Sync)
            kept = all.GetInvocationList()
                .Where(handler =>
                    handler.Method.DeclaringType != null
                    && KeepEvents.Contains(handler.Method.DeclaringType.Assembly)
                )
                .ToArray();
        field = (SingleKeyPlayerEvent)Delegate.Combine(kept);
        m_suppressed++;
        Console.WriteLine(
            $"[ClusterPlugin] switch_player_event suppressed kind={kind} client={playerId.SteamId}"
                + $" subscribers={all.GetInvocationList().Length} kept={kept.Length} (SE-1881)"
        );
        return all;
    }
}
