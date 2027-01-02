using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Replication;
using VRage.Game.Entity;
using VRage.Network;
using VRage.Replication;

namespace KeepViewProbe;

/// <summary>SE-3497: who sits down and gets up on this client, for the probe file: pilot (the server says who sits in a
/// seat, with the seat's pilot before and after), out (a pilot leaves the seat here), person+ and person- (a body comes
/// from the server and goes).</summary>
internal static class Seats
{
    internal static string Stack() =>
        string.Join(
            " < ",
            new StackTrace(2, false).GetFrames().Take(8).Select(x => x.GetMethod()?.Name)
        );
}

[HarmonyPatch(typeof(MyCockpit), "NotifyClientPilotChanged")]
internal static class PilotToldPatch
{
    [HarmonyPrefix]
    private static void Prefix(MyCharacter ___m_pilot, out string __state) =>
        __state = Control.Name(___m_pilot);

    [HarmonyPostfix]
    private static void Postfix(
        MyCockpit __instance,
        long pilotEntityId,
        MyCharacter ___m_pilot,
        bool ___m_retryAttachPilot,
        string __state
    ) =>
        Plugin.Write(
            "pilot",
            $",\"seat\":{__instance.EntityId},\"id\":{pilotEntityId},\"block\":\"{Control.Name(__instance)}\",\"before\":\"{__state}\",\"after\":\"{Control.Name(___m_pilot)}\",\"retry\":\"{___m_retryAttachPilot}\",\"body\":\"{Control.Name(MyEntities.GetEntityByIdOrDefault(pilotEntityId))}\""
        );
}

[HarmonyPatch(typeof(MyCockpit), nameof(MyCockpit.RemovePilot))]
internal static class PilotOutPatch
{
    [HarmonyPrefix]
    private static void Prefix(MyCockpit __instance, MyCharacter ___m_pilot)
    {
        if (___m_pilot != null)
            Plugin.Write(
                "out",
                $",\"seat\":{__instance.EntityId},\"body\":\"{Control.Name(___m_pilot)}\",\"stack\":\"{Seats.Stack()}\""
            );
    }
}

[HarmonyPatch(typeof(MyCharacter), nameof(MyCharacter.OnAddedToScene))]
internal static class PersonInPatch
{
    [HarmonyPostfix]
    private static void Postfix(MyCharacter __instance) =>
        Plugin.Write(
            "person+",
            $",\"id\":{__instance.EntityId},\"body\":\"{Control.Name(__instance)}\",\"parent\":\"{Control.Name(__instance.Parent)}\",\"stack\":\"{Seats.Stack()}\""
        );
}

[HarmonyPatch(typeof(MyCharacter), nameof(MyCharacter.OnRemovedFromScene))]
internal static class PersonOutPatch
{
    [HarmonyPrefix]
    private static void Prefix(MyCharacter __instance) =>
        Plugin.Write(
            "person-",
            $",\"id\":{__instance.EntityId},\"body\":\"{Control.Name(__instance)}\",\"parent\":\"{Control.Name(__instance.Parent)}\",\"stack\":\"{Seats.Stack()}\""
        );
}

/// <summary>queued: an event waits instead of running, since the client lacks its object or has events waiting for it.
/// Only the seats' events matter here, but the id may have no object to tell, so all go to the file.</summary>
[HarmonyPatch(typeof(MyEventsBuffer), nameof(MyEventsBuffer.EnqueueEvent))]
internal static class EventQueuedPatch
{
    [HarmonyPostfix]
    private static void Postfix(NetworkId targetObjectId, uint eventId) =>
        Plugin.Write(
            "queued",
            $",\"net\":{Nets.Id(targetObjectId)},\"event\":{eventId},\"object\":\"{Nets.Name(targetObjectId)}\""
        );
}

/// <summary>ready: an object of the server's is there, or couldn't be made. second: its id had another object already.
/// Seats, bodies and grids only.</summary>
[HarmonyPatch(typeof(MyReplicationClient), "SetReplicableReady")]
internal static class ReadyPatch
{
    [HarmonyPrefix]
    private static void Prefix(NetworkId networkId, IMyReplicable replicable, bool loaded)
    {
        string before = Nets.Name(networkId);
        object made = Nets.Instance(replicable);
        if (loaded && before == "" && made is not (MyCockpit or MyCharacter or MyCubeGrid))
            return;
        Plugin.Write(
            "ready",
            $",\"net\":{Nets.Id(networkId)},\"loaded\":\"{loaded}\",\"second\":\"{before}\",\"type\":\"{replicable.GetType().Name}\",\"object\":\"{Control.Name(made)}\""
        );
    }
}

internal static class Nets
{
    internal static object Id(NetworkId id) =>
        AccessTools.Field(typeof(NetworkId), "Value").GetValue(id);

    internal static object Instance(object replicable) =>
        replicable is MyExternalReplicable
            ? AccessTools.Method(replicable.GetType(), "GetInstance").Invoke(replicable, null)
            : null;

    internal static string Name(NetworkId id)
    {
        object known = AccessTools
            .Method(typeof(MyReplicationLayer), "GetObjectByNetworkId")
            .Invoke(MyMultiplayer.Static.ReplicationLayer, new object[] { id });
        return Control.Name(Instance(known)) is { Length: > 0 } name
            ? name
            : known?.GetType().Name ?? "";
    }
}
