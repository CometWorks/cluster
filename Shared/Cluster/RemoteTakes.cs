using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Replication;
using VRage.Game.Entity;
using VRage.Game.Entity.UseObject;
using VRage.Network;

namespace ClusterPlugin;

/// <summary>
/// SE-3034: a client's remote control take that the block can't grant yet waits on the node for up to
/// <c>control.takeWaitSeconds</c>. The client asks once, in the moment it receives the grid, and the game answers a
/// take it can't grant (<c>CanControl</c>) with nothing the player sees. A grid pulled here for the take is sent as
/// soon as its unit is simulated, some frames before its antenna link to the player may be up.
/// <para>
/// The wait grants what another click would: every try makes the game's checks of a client's request again (access,
/// ownership, nobody in control, power, antenna link). One take waits per client. It ends with the client's next
/// request or release, and when the player no longer controls what it asked with, dies or leaves this node, or when
/// this node stops acting on the grid.
/// </para>
/// Game thread only.
/// </summary>
internal static class RemoteTakes
{
    private sealed record Take(
        MyRemoteControl Block,
        UseActionEnum Action,
        long UsedBy,
        EndpointId Sender,
        double Since,
        double Until
    );

    private static readonly Dictionary<EndpointId, Take> Waiting = new();
    private static bool m_replaying;

    /// <summary>The client asked for another remote control or released one: its waiting take is over.</summary>
    internal static void Forget()
    {
        if (!m_replaying && !MyEventContext.Current.IsLocallyInvoked)
            Waiting.Remove(MyEventContext.Current.Sender);
    }

    /// <summary>True when the request waits here and vanilla must not answer it now.</summary>
    internal static bool Hold(MyRemoteControl block, UseActionEnum action, long usedBy)
    {
        int seconds = ClusterConfig.GetInt("control.takeWaitSeconds");
        if (m_replaying || seconds <= 0 || MyEventContext.Current.IsLocallyInvoked)
            return false;
        EndpointId sender = MyEventContext.Current.Sender;
        if (
            User(usedBy, sender) is not { } user
            || block.CanUse(action, user) != UseActionResult.OK
            || block.CanControl(user)
        )
            return false;
        double now = ClusterRuntime.LocalMilliseconds;
        Waiting[sender] = new Take(block, action, usedBy, sender, now, now + seconds * 1000);
        return true;
    }

    internal static void Update()
    {
        if (Waiting.Count == 0)
            return;
        foreach (Take take in Waiting.Values.ToArray())
        {
            IMyControllableEntity user = User(take.UsedBy, take.Sender);
            bool gone =
                user == null
                || take.Block.MarkedForClose
                || UnitService.Frozen(take.Block.CubeGrid.EntityId);
            bool allowed = !gone && Allowed(take);
            bool free = !gone && take.Block.CanUse(take.Action, user) == UseActionResult.OK;
            bool ready = allowed && free && take.Block.CanControl(user);
            if (!gone && free && !ready && ClusterRuntime.LocalMilliseconds < take.Until)
                continue;
            Waiting.Remove(take.Sender);
            Console.WriteLine(
                $"[ClusterPlugin] remote control take block={take.Block.EntityId} client={take.Sender.Value}"
                    + $" {(gone ? "dropped" : ready ? "granted" : "refused")}"
                    + $" afterMs={ClusterRuntime.LocalMilliseconds - take.Since:0}"
            );
            if (!allowed)
                continue;
            // The request as it came: vanilla checks it again and grants it, or sends its refusal.
            m_replaying = true;
            try
            {
                using (MyEventContext.Set(take.Sender, null, false))
                    take.Block.RequestUseMessage(take.Action, take.UsedBy);
            }
            finally
            {
                m_replaying = false;
            }
        }
    }

    /// <summary>The living body or the seat the client asked with, null once the client controls something else or is
    /// gone from this node.</summary>
    private static IMyControllableEntity User(long usedBy, EndpointId sender) =>
        MyMultiplayer.Static?.ReplicationLayer is MyReplicationServer server
        && server.m_clientStates.ContainsKey(new Endpoint(sender, 0))
        && MyEntities.TryGetEntityById(usedBy, out MyEntity entity)
        && entity is IMyControllableEntity user and not MyCharacter { IsDead: true }
        && user.ControllerInfo?.Controller?.Player?.Id.SteamId == sender.Value
            ? user
            : null;

    /// <summary>The check of the event itself (<c>[Server(Access | Ownership)]</c>), which a client's request passes
    /// before it reaches the block.</summary>
    private static bool Allowed(Take take) =>
        MyExternalReplicable
            .FindByObject(take.Block)
            ?.HasRights(take.Sender, ValidationType.Access | ValidationType.Ownership)
        == ValidationResult.Passed;
}
