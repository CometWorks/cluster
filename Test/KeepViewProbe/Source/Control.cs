using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using VRage.Game;
using VRage.Game.Entity;

namespace KeepViewProbe;

/// <summary>What the client controls, for the probe file: control (that changed), told (the server says who controls an
/// entity) and take (a controller takes one).</summary>
internal static class Control
{
    private static string last;

    internal static void Sample()
    {
        MyPlayer me = MySession.Static?.LocalHumanPlayer;
        if (me == null)
            return;
        MyCharacter body = me.Character;
        string now =
            $",\"holds\":\"{Name(me.Controller?.ControlledEntity?.Entity as MyEntity)}\",\"body\":\"{Name(body)}\",\"bodyBy\":\"{body?.ControllerInfo?.Controller?.Player?.Id}\",\"uses\":\"{Name(body?.UsingEntity)}\",\"session\":\"{Name(MySession.Static.ControlledEntity as MyEntity)}\",\"camera\":\"{MySession.Static.CameraController?.GetType().Name}\",\"mode\":\"{MySession.Static.GetCameraControllerEnum()}\",\"map\":\"{string.Join(' ', Sync.Players.ControlledEntities.Where(x => x.Value == me.Id).Select(x => x.Key))}\",\"cache\":\"{Cache(me)}\"";
        if (now != last)
            Plugin.Write("control", last = now);
    }

    private static string Cache(MyPlayer me) =>
        AccessTools
            .Field(typeof(MyPlayerCollection), "m_controlledEntitiesClientCache")
            .GetValue(null)
            is Dictionary<long, MyPlayer.PlayerId> cache
            ? string.Join(' ', cache.Where(x => x.Value == me.Id).Select(x => x.Key))
            : "";

    internal static string Name(object any) =>
        any is not MyEntity entity
            ? ""
            : $"{entity.GetType().Name} {entity.EntityId} {RuntimeHelpers.GetHashCode(entity)}{(entity.Closed ? " closed" : entity.MarkedForClose ? " closing" : "")}{(entity.InScene ? "" : " out")}";
}

[HarmonyPatch(typeof(MyPlayerCollection), "OnControlChangedSuccess")]
internal static class ToldPatch
{
    [HarmonyPrefix]
    private static void Prefix(ulong clientSteamId, long entityId, bool justUpdateClientCache) =>
        Plugin.Write(
            "told",
            $",\"client\":{clientSteamId},\"id\":{entityId},\"cacheOnly\":\"{justUpdateClientCache}\",\"here\":\"{Control.Name(MyEntities.GetEntityByIdOrDefault(entityId))}\""
        );
}

[HarmonyPatch(typeof(MyEntityController), nameof(MyEntityController.TakeControl))]
internal static class TakePatch
{
    [HarmonyPrefix]
    private static void Prefix(
        MyEntityController __instance,
        Sandbox.Game.Entities.IMyControllableEntity entity
    ) =>
        Plugin.Write(
            "take",
            $",\"player\":\"{__instance.Player?.Id}\",\"entity\":\"{Control.Name(entity as MyEntity)}\",\"by\":\"{entity?.ControllerInfo?.Controller?.Player?.Id}\",\"stack\":\"{string.Join(" < ", new System.Diagnostics.StackTrace(2, false).GetFrames().Take(7).Select(x => x.GetMethod()?.Name))}\""
        );
}

/// <summary>SE-3261: every change of the camera, with who asked for it.</summary>
[HarmonyPatch(typeof(MySession), nameof(MySession.SetCameraController))]
internal static class CameraPatch
{
    [HarmonyPostfix]
    private static void Postfix(
        MyCameraControllerEnum cameraControllerEnum,
        VRage.ModAPI.IMyEntity cameraEntity
    ) =>
        Plugin.Write(
            "camera",
            $",\"asked\":\"{cameraControllerEnum}\",\"entity\":\"{Control.Name(cameraEntity)}\",\"now\":\"{MySession.Static?.CameraController?.GetType().Name}\",\"stack\":\"{string.Join(" < ", new System.Diagnostics.StackTrace(2, false).GetFrames().Take(7).Select(x => x.GetMethod()?.Name))}\""
        );
}
