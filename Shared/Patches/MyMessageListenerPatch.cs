using ClusterPlugin;
using HarmonyLib;
using Sandbox.Game.GameSystems.IntergridCommunication;
using Sandbox.ModAPI.Ingame;

namespace Shared.Patches;

/// <summary>
/// SE-2963: a message for a listener of a programmable block whose unit this node stopped for a flip waits for the
/// unit instead of being enqueued on the stopped copy, where no script reads it. On the node that started the unit, a
/// new message waits behind the ones the old owner held. Unicast and broadcast listeners both enqueue here, from the
/// game's own dispatch and from <see cref="IgcDeliveryService"/>, so one prefix covers every sender. The decision and
/// the held messages live in <see cref="IgcDeliveryService.HoldEnqueue"/>.
/// </summary>
[HarmonyPatch(typeof(MyMessageListener), nameof(MyMessageListener.EnqueueMessage))]
public static class MyMessageListenerPatch
{
    [HarmonyPrefix]
    private static bool EnqueueMessagePrefix(MyMessageListener __instance, MyIGCMessage message) =>
        !IgcDeliveryService.HoldEnqueue(__instance, message);
}
