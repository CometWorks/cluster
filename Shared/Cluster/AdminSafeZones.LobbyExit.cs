using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Game;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using SpaceEngineers.Game.World;
using VRage;
using VRage.Game;
using VRage.Game.ModAPI;

namespace ClusterPlugin;

internal static partial class AdminSafeZones
{
    private const long LobbyRespawnMessage = 0x4D47545000000004;

    private sealed record LobbyExit(
        MyPlayer Player,
        MyCharacter Character,
        long MoveRevision,
        Queued Travel
    );

    // LobbyExits is shared with the outbox worker under Gate. Picker state belongs to the game thread.
    private static readonly Dictionary<ulong, LobbyExit> LobbyExits = [];
    private static readonly Dictionary<
        ulong,
        (MyPlayer Player, MyCharacter Character)
    > AwaitingLobbyPicker = [];

    private static void OnLobbyRespawn(object message)
    {
        if (
            !Active
            || message is not MyTuple<ulong, long, bool, Action> request
            || request.Item1 == 0
            || request.Item4 == null
            || !TryPad(request.Item2, out var block)
            || block is not MyTerminalBlock { IsWorking: true } pad
        )
            return;

        ulong user = request.Item1;
        var player = MySession.Static?.Players.GetPlayerById(new MyPlayer.PlayerId(user, 0));
        if (
            player?.Character is not { IsDead: false } character
            || player.Identity == null
            || !pad.HasPlayerAccess(player.Identity.IdentityId)
        )
            return;

        lock (Gate)
        {
            if (
                s_newest?.Lobby is not { } lobby
                || !ClusterRuntime.AcceptAuthorityMessage(s_newest.Generation)
                || pad.CubeGrid.EntityId != lobby.Grid
                || s_newest.PadLinks?.ContainsKey(pad.EntityId) == true
                || LobbyExits.ContainsKey(user)
                || !CanCompleteLobbyExit(player, character, lobby)
            )
                return;
            if (request.Item3)
            {
                var travel = QueueLobbyTravel(lobby, user, departed: true);
                LobbyExits.Add(user, new LobbyExit(player, character, lobby.MoveRevision, travel));
            }
        }
        request.Item4();
    }

    private static bool CanCompleteLobbyExit(MyPlayer player, MyCharacter character, Lobby lobby) =>
        player.Character == character
        && !player.IsImmortal
        && !character.MarkedForClose
        && !character.IsDead
        && character.Physics != null
        && character.StatComp != null
        && (character.CharacterCanDie || MyPerGameSettings.CharacterSuicideEnabled)
        && player.Controller?.ControlledEntity == character
        && character.Parent == null
        && MyPlayerCollectionPatch.AccessLobbyFor(player.Id.SteamId) == null
        && s_spawnGrid?.EntityId == lobby.Grid
        && !s_spawnGrid.MarkedForClose
        && !ClusterRuntime.IsFrozen(lobby.Grid)
        && !ClusterRuntime.IsFrozen(character.EntityId)
        && TryZone(lobby, out var zone)
        && zone.Enabled
        && zone.Contains(character.PositionComp.GetPosition());

    internal static bool LobbyExitConfirmed(Set current, long moveRevision, Request travel) =>
        current?.Lobby is { } lobby
        && travel.Trip is { Departed: true } trip
        && current.Generation == trip.Generation
        && lobby.Grid == travel.Id
        && lobby.MoveRevision == moveRevision
        && lobby.Travel.GetValueOrDefault(travel.Player) == trip;

    private static void CompleteLobbyExit(LobbyExit exit, bool acknowledged)
    {
        ulong user = exit.Player.Id.SteamId;
        bool confirmed;
        lock (Gate)
        {
            LobbyExits.Remove(user);
            confirmed =
                acknowledged
                && LobbyExitConfirmed(s_newest, exit.MoveRevision, exit.Travel.Request)
                && ClusterRuntime.AcceptAuthorityMessage(s_newest.Generation)
                && CanCompleteLobbyExit(exit.Player, exit.Character, s_newest.Lobby);
        }

        if (MySession.Static?.Players.GetPlayerById(exit.Player.Id) != exit.Player)
            return;
        if (!confirmed)
        {
            MyVisualScriptLogicProvider.ShowNotification(
                "Lobby respawn cancelled. Step off and board again.",
                4000,
                "Red",
                exit.Player.Identity.IdentityId
            );
            return;
        }

        AwaitingLobbyPicker[user] = (exit.Player, exit.Character);
        // Native death gives the client its normal death-to-respawn transition.
        exit.Character.Kill(
            true,
            new MyDamageInformation(false, 0, MyDamageType.Suicide, exit.Character.EntityId)
        );
    }

    private static void ExpireLobbyPickers()
    {
        if (AwaitingLobbyPicker.Count == 0)
            return;
        foreach (var (user, picker) in AwaitingLobbyPicker.ToArray())
            if (
                MySession.Static.Players.GetPlayerById(picker.Player.Id) != picker.Player
                || picker.Player.Character is { } character && character != picker.Character
            )
                AwaitingLobbyPicker.Remove(user);
    }

    internal static bool TryShowLobbyExitPicker(ulong user, int serialId)
    {
        if (
            serialId != 0
            || !AwaitingLobbyPicker.TryGetValue(user, out var picker)
            || MySession.Static?.Players.GetPlayerById(picker.Player.Id) != picker.Player
            || !picker.Character.IsDead
            || picker.Player.Character is { IsDead: false }
            || picker.Player.SavedCharacters.Any(saved => !saved.IsDead)
        )
            return false;

        ShowRespawnPicker(user);
        MyRespawnComponentBase.NotifyRespawnRequested(picker.Player);
        return true;
    }

    internal static void ShowRespawnPicker(ulong user) =>
        MySpaceRespawnComponent.CheckCryoExistsAndShowMedicalScreen(
            MySpaceRespawnComponent.MOTDData.Construct(),
            0,
            0,
            user
        );

    internal static long LobbyRespawnGrid
    {
        get
        {
            lock (Gate)
                return ClusterRuntime.IsWorldAuthority ? s_lobby?.Grid ?? 0
                    : s_newest?.Generation == ClusterRuntime.AuthorityGeneration
                        ? s_newest.Lobby?.Grid ?? 0
                    : 0;
        }
    }
}
