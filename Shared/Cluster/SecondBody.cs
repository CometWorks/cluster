using Sandbox.Game.Entities.Character;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;

namespace ClusterPlugin;

/// <summary>
/// SE-2849: a body that loads while its player lives in another one here, like the old one in a ship that comes back
/// after the player respawned. <c>MyCharacter.UpdateOnceBeforeFrame</c> tells every client that the player controls it.
/// The player's own game then takes it for its character (<c>MyCharacter.ControlChanged</c>), and has none once the
/// server removes that body.
/// </summary>
internal static class SecondBody
{
    /// <summary>Game thread, right after the body's first frame.</summary>
    internal static void NameNoPlayer(MyCharacter body)
    {
        if (
            !Sync.IsServer
            || !ClusterRuntime.IsClustered
            || body.ControllerInfo.Controller != null
            || body.ControlInfo.SteamId == 0
        )
            return;
        if (
            Sync.Players.GetPlayerById(body.ControlInfo)?.Character
                is { IsDead: false, MarkedForClose: false } own
            && own != body
        )
            body.m_controlInfo.Value = default;
    }
}
