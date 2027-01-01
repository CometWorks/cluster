using System;
using Sandbox;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks.SafeZone;
using SpaceEngineers.Game.EntityComponents.Blocks;
using VRage.Game;
using VRage.Network;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// SE-3319: why a block's zone went off, stayed off or was not switched on. The game says none of it, neither to the
/// player nor in the log. Every case is one log line, and the player gets the reason in chat.
/// </summary>
internal static partial class BlockSafeZones
{
    private const double RepeatMs = 10000;

    /// <summary>SafeZoneRemove_Server prefix: the block takes its zone away. Not when the block itself goes, with its
    /// grid or to another node.</summary>
    internal static void Removing(MySafeZoneComponent component)
    {
        MySafeZoneBlock block = component.m_parentBlock;
        if (!Reports(block) || component.SafeZoneEntityId == 0)
            return;
        Report(block, component, "went off", OffReason(block, component), block.OwnerId);
    }

    /// <summary>OnSafezoneCreateRemove postfix: what a player's switch came to.</summary>
    /// <param name="before">The block's zone id before the switch.</param>
    internal static void Switched(MySafeZoneComponent component, bool on, long before)
    {
        MySafeZoneBlock block = component.m_parentBlock;
        if (!Reports(block))
            return;
        ulong client = MyEventContext.Current.Sender.Value;
        long asker = MySession.Static.Players.TryGetIdentityId(client);
        long now = component.SafeZoneEntityId;
        if (before != 0 && now == 0)
            Log(
                block,
                before,
                "switched off",
                "client " + client + " asked for " + (on ? "on" : "off")
            );
        else if (now == before && (on || before != 0))
            Report(
                block,
                component,
                on ? "was not switched on" : "was not switched off",
                RefusedReason(block, asker),
                asker
            );
        else if (now != 0 && !component.m_activating)
            Report(block, component, "is not starting", OffReason(block, component), asker);
        else if (now != 0)
            Log(block, now, "switched on", "client " + client);
    }

    /// <summary>Not a block of a ghost, and not one on its way out of the scene.</summary>
    private static bool Reports(MySafeZoneBlock block) =>
        Active
        && OnGameThread
        && block is { InScene: true, MarkedForClose: false, CubeGrid: { MarkedForClose: false } }
        && !GhostGrids.IsGhost(block.CubeGrid);

    private static string RefusedReason(MySafeZoneBlock block, long asker)
    {
        if (!block.CubeGrid.IsStatic)
            return "the grid is not a station";
        if (MySession.Static.Players.TryGetIdentity(asker)?.Character == null)
            return "the server has no character of yours yet, try again in a moment";
        return block.GetUserRelationToOwner(asker).IsFriendly()
            ? "unknown reason, please report it"
            : "the block belongs to someone else";
    }

    private static string OffReason(MySafeZoneBlock block, MySafeZoneComponent component)
    {
        if (!block.CubeGrid.IsStatic)
            return "the grid is not a station";
        if (!block.Enabled)
            return "the block is switched off";
        if (!block.IsFunctional)
            return "the block is damaged or unfinished";
        if (!block.ResourceSink.IsPoweredByType(MyResourceDistributorComponent.ElectricityId))
            return "not enough power";
        if (
            Zone(block, component.SafeZoneEntityId) is { } zone
            && MySessionComponentSafeZones.IsSafeZoneColliding(
                zone.EntityId,
                zone.WorldMatrix,
                zone.Shape,
                zone.Radius,
                zone.Size
            )
            && !zone.Enabled
        )
            return "another safe zone is in the way";
        return
            component.m_upkeepTime.TotalMilliseconds < MySandboxGame.TotalGamePlayTimeInMilliseconds
            ? "no zone chips left"
            : "unknown reason, please report it";
    }

    /// <summary>One line and one chat message. The same again within ten seconds is left out: power that comes and goes
    /// takes the zone away each time.</summary>
    private static void Report(
        MySafeZoneBlock block,
        MySafeZoneComponent component,
        string what,
        string reason,
        long identity
    )
    {
        State state = States.GetValue(block, _ => new State());
        double now = ClusterRuntime.LocalMilliseconds;
        string report = what + ": " + reason;
        if (report == state.Reported && now - state.ReportedAt < RepeatMs)
            return;
        state.Reported = report;
        state.ReportedAt = now;
        // The caller is what tells an unknown reason apart.
        Log(
            block,
            component.SafeZoneEntityId,
            what,
            reason.StartsWith("unknown", StringComparison.Ordinal)
                ? reason + " stack=" + Environment.StackTrace.Replace(Environment.NewLine, " |")
                : reason
        );
        if (identity != 0 && !MySession.Static.Players.IdentityIsNpc(identity))
            MyVisualScriptLogicProvider.SendChatMessage(
                $"The safe zone on {block.CubeGrid.DisplayName} {what}: {reason}.",
                "Safe zone",
                identity
            );
    }

    private static void Log(MySafeZoneBlock block, long zone, string what, string reason)
    {
        double now = MySandboxGame.TotalGamePlayTimeInMilliseconds;
        MyLog.Default?.WriteLineAndConsole(
            $"[ClusterPlugin] safe zone {what} block={block.EntityId} zone={zone} grid={block.CubeGrid.EntityId}"
                + $" owner={block.OwnerId} paidS={(block.m_safeZoneManager.m_upkeepTime.TotalMilliseconds - now) / 1000:F0}"
                + $" reason={reason}"
        );
    }
}
