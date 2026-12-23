using System;
using System.Threading.Tasks;
using Sandbox;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using SpaceEngineers.Game.World;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// SE-2330: a client held through a node link loss is resumed with what the node queued for it, but frames that were
/// in flight on the dropped link are gone. A player who died just before the cut can lose the respawn exchange that
/// way (the request for the respawn screen, the screen, or the answer to it) and sit dead with nothing coming
/// (rehearsal 2026-12-05 10:46Z, client 0101). On a resume the node shows a player without a live character the
/// respawn screen again. A player still without one <see cref="CheckSeconds"/> later is sent back through the
/// Gateway's reconnect, so no case leaves a player waiting on a message that never comes.
/// </summary>
public static class ResumedClientRespawn
{
    /// <summary>How long a resumed player without a character has to respawn before the reconnect.</summary>
    internal static double CheckSeconds = ReadSeconds("CLUSTER_RESUME_RESPAWN_SECONDS", 60);

    public static void Install()
    {
        DirectTransportNodeLinkPatch.ClientHeld = ResumedClientView.Held;
        DirectTransportNodeLinkPatch.ClientResumed = client =>
            MySandboxGame.Static?.Invoke(
                () =>
                {
                    Resumed(client);
                    ResumedClientView.Resumed(client);
                },
                "ClusterPlugin resumed respawn"
            );
    }

    private static bool HasNoLiveCharacter(ulong client, out MyPlayer player)
    {
        player = Sync.Players?.GetPlayerById(new MyPlayer.PlayerId(client, 0));
        return player != null && player.Character is not { IsDead: false };
    }

    private static void Resumed(ulong client)
    {
        if (!HasNoLiveCharacter(client, out _))
            return;
        long cryo = MySession.Static.PlayersDeadInCryopods.Dictionary.TryGetValue(
            client,
            out long id
        )
            ? id
            : 0;
        MyLog.Default?.WriteLineAndConsole(
            $"[ClusterPlugin] resumed client {client} has no live character; showing the respawn screen again (SE-2330)"
        );
        MySpaceRespawnComponent.CheckCryoExistsAndShowMedicalScreen(
            MySpaceRespawnComponent.MOTDData.Construct(),
            0,
            cryo,
            client
        );
        Task.Delay(TimeSpan.FromSeconds(CheckSeconds))
            .ContinueWith(_ =>
                MySandboxGame.Static?.Invoke(
                    () => Check(client),
                    "ClusterPlugin resumed respawn check"
                )
            );
    }

    private static void Check(ulong client)
    {
        if (!HasNoLiveCharacter(client, out _))
            return;
        MyLog.Default?.WriteLineAndConsole(
            $"[ClusterPlugin] resumed client {client} still has no character {CheckSeconds:0} s after the respawn screen; reconnecting it (SE-2330)"
        );
        RespawnRegistryService.ReconnectThroughGateway(client, "no-character-after-link-loss");
    }

    private static double ReadSeconds(string name, double fallback) =>
        double.TryParse(
            Environment.GetEnvironmentVariable(name),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out double value
        )
        && value > 0
            ? value
            : fallback;
}
