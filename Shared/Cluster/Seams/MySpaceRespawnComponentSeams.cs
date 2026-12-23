using System;
using System.Collections.Generic;
using Sandbox;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using SpaceEngineers.Game.World;

namespace ClusterPlugin;

/// <summary>
/// Seam holder for <see cref="MySpaceRespawnComponent"/>. The static seam is raised by
/// Shared/Patches/MySpaceRespawnComponentPatch.cs from a postfix on <c>SpawnAtShip</c>; the cooldown
/// visit/apply helpers are extension methods over the private map.
/// </summary>
public static class MySpaceRespawnComponentSeams
{
    /// <summary>
    /// Cluster seam: raised on the node that executed a respawn-ship spawn, right after the vanilla
    /// cooldown reset. Vanilla serves OnSyncCooldownRequest from the local map only, so a client whose
    /// next join lands on another node would be handed an empty cooldown list without replication.
    /// </summary>
    public static Action<MyPlayer.PlayerId> ClusterCooldownChanged;

    /// <summary>
    /// Cluster seam (Shared/Patches/MySpaceRespawnComponentPatch.cs): runs before vanilla answers a client's respawn
    /// request with <c>(sender, serialId)</c>. False skips vanilla: no respawn screen and no automatic respawn.
    /// </summary>
    public static Func<ulong, int, bool> ClusterRespawnScreenRequest;

    /// <summary>
    /// SE-3034: the player's controller already holds its living character, or the seat that character sits in. A
    /// respawn request in that state is a late one: a second click on the respawn screen, which stays open while the
    /// room's unit loads and the body is streamed. Vanilla's <c>TryFindExistingCharacter</c> answers it with
    /// <c>SetControlledEntity</c> for the entity the player holds. That removes the controlling-player entry on the
    /// server and on the client and takes nothing, because the controller has the entity already: the client then
    /// reports that it controls nothing and the server drops its inputs (see <see cref="ControlReassertService"/>).
    /// </summary>
    public static bool ClusterHoldsLivingBody(MyPlayer player) =>
        player?.Character is { IsDead: false, MarkedForClose: false } body
        && player.Controller?.ControlledEntity?.Entity is { MarkedForClose: false } held
        && (held == body || held is MyCockpit && body.Parent == held);

    public static void ClusterVisitCooldowns(
        this MySpaceRespawnComponent self,
        ulong steamId,
        Action<int, string, int> visitor
    )
    {
        int totalTimeInMilliseconds = MySandboxGame.TotalTimeInMilliseconds;
        foreach (
            KeyValuePair<
                MySpaceRespawnComponent.RespawnKey,
                int
            > globalRespawnTimesM in self.m_globalRespawnTimesMs
        )
        {
            if (globalRespawnTimesM.Key.ControllerId.SteamId == steamId)
            {
                visitor(
                    globalRespawnTimesM.Key.ControllerId.SerialId,
                    globalRespawnTimesM.Key.RespawnShipId,
                    globalRespawnTimesM.Value - totalTimeInMilliseconds
                );
            }
        }
    }

    public static void ClusterApplyCooldown(
        this MySpaceRespawnComponent self,
        ulong steamId,
        int serialId,
        string respawnShipId,
        int remainingMs
    )
    {
        MySpaceRespawnComponent.RespawnKey key = new MySpaceRespawnComponent.RespawnKey
        {
            ControllerId = new MyPlayer.PlayerId(steamId, serialId),
            RespawnShipId = respawnShipId,
        };
        if (remainingMs > 0)
        {
            self.m_globalRespawnTimesMs.Add(
                key,
                MySandboxGame.TotalTimeInMilliseconds + remainingMs,
                immediate: true
            );
            return;
        }
        self.m_globalRespawnTimesMs.Remove(key);
        self.m_globalRespawnTimesMs.ApplyRemovals();
    }
}
