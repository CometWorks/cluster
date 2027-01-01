using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Multiplayer;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.Network;

namespace ClusterPlugin;

/// <summary>
/// Seam holder for <see cref="MyFactionCollection"/>. Harmony side: Shared/Patches/MyFactionCollectionPatch.cs.
/// The private success/request handlers referenced below are reached through the publicized assembly.
/// </summary>
public static class MyFactionCollectionSeams
{
    // ClusterPlugin seam adapters for MyFactionCollectionPatch
    public delegate bool ClusterFactionBoolPrefixDelegate(
        string operation,
        object[] arguments,
        ref bool result
    );
    public static Func<string, object[], bool> ClusterFactionRequestPrefix;
    public static ClusterFactionBoolPrefixDelegate ClusterFactionBoolPrefix;
    public static Func<string, object[], bool> ClusterFactionVoidPrefix;
    public static Action<string, object[]> ClusterFactionAcceptedPostfix;

    // #1365: around vanilla CreateDefaultFactions (session load, server only), the NPC factions of the definitions
    public static Action<MyFactionCollection> ClusterDefaultFactionsPrefix;
    public static Action<MyFactionCollection> ClusterDefaultFactionsPostfix;

    // ClusterPlugin seams: client-only broadcasts for corrective-snapshot diffs. A node that
    // reconciled its faction state from a full snapshot never ran the per-operation success
    // path, so its game clients would keep a stale faction table without these. The node itself
    // already applied the snapshot: [Broadcast] events go to clients only, and the one that also
    // runs here (FactionStateChangeSuccess) finds the removed faction gone.
    public static void ClusterBroadcastFactionAdded(MyObjectBuilder_Faction faction)
    {
        MyFactionCollection.AddFactionMsg msg = new MyFactionCollection.AddFactionMsg
        {
            FactionId = faction.FactionId,
            FounderId = faction.Members?.FirstOrDefault(member => member.IsFounder).PlayerId ?? 0L,
            FactionTag = faction.Tag,
            FactionName = faction.Name,
            FactionDescription = faction.Description,
            FactionPrivateInfo = faction.PrivateInfo,
            Type = faction.FactionTypeString ?? faction.FactionType.ToString(),
        };
        MyMultiplayer.RaiseStaticEvent(
            (IMyEventOwner x) => MyFactionCollection.CreateFactionSuccess,
            msg
        );
        MyMultiplayer.RaiseStaticEvent(
            (IMyEventOwner x) => MyFactionCollection.SetDefaultFactionStates,
            faction.FactionId
        );
    }

    public static void ClusterBroadcastFactionRemoved(long factionId) =>
        MyMultiplayer.RaiseStaticEvent(
            (IMyEventOwner x) => MyFactionCollection.FactionStateChangeSuccess,
            MyFactionStateChange.RemoveFaction,
            factionId,
            factionId,
            0L,
            0L
        );

    /// <summary>SE-3297: the faction change raised now is for the clients; the server has it already. Game thread only.</summary>
    public static bool ClusterClientsOnly;

    /// <summary>
    /// SE-3297: tells this node's clients what a faction snapshot changed in the factions they have: the members and
    /// leaders, the relations between factions and the players' reputations. They keep the old ones otherwise, and show a
    /// player in the wrong color, as the game sends a client these only when they change.
    /// </summary>
    public static int ClusterBroadcastFactionChanges(
        MyObjectBuilder_FactionCollection before,
        MyObjectBuilder_FactionCollection after
    )
    {
        int changes = 0;
        void Change(MyFactionStateChange action, long from, long to, long player)
        {
            // The game also runs this event on the server that raises it. Here that would set the members' reputations to
            // the default of the relation, on this node and then on the World Authority.
            ClusterClientsOnly = true;
            try
            {
                MyMultiplayer.RaiseStaticEvent(
                    (IMyEventOwner x) => MyFactionCollection.FactionStateChangeSuccess,
                    action,
                    from,
                    to,
                    player,
                    0L
                );
            }
            finally
            {
                ClusterClientsOnly = false;
            }
            changes++;
        }

        // A faction that is new to the clients is announced without its members.
        Dictionary<long, Dictionary<long, bool>> old = new();
        foreach (var faction in before.Factions ?? new())
            old[faction.FactionId] = Members(faction);
        var now = (after.Factions ?? new()).ToDictionary(faction => faction.FactionId, Members);
        // Who changed the faction has to leave the old one first.
        foreach (var (faction, members) in now)
            if (old.TryGetValue(faction, out var had))
                foreach (long player in had.Keys.Where(player => !members.ContainsKey(player)))
                    Change(MyFactionStateChange.FactionMemberLeave, faction, faction, player);
        foreach (var (faction, members) in now)
        {
            old.TryGetValue(faction, out var had);
            long founder = after
                .Factions.First(one => one.FactionId == faction)
                .Members.FirstOrDefault(member => member.IsFounder)
                .PlayerId;
            foreach (var (player, leads) in members)
            {
                bool led = false;
                bool was = had != null ? had.TryGetValue(player, out led) : player == founder;
                if (!was)
                {
                    Change(MyFactionStateChange.FactionMemberSendJoin, faction, faction, player);
                    Change(MyFactionStateChange.FactionMemberAcceptJoin, faction, faction, player);
                }
                if (leads != led && player != founder)
                    Change(
                        leads
                            ? MyFactionStateChange.FactionMemberPromote
                            : MyFactionStateChange.FactionMemberDemote,
                        faction,
                        faction,
                        player
                    );
            }
        }

        var relations = (before.Relations ?? new()).ToDictionary(
            one => Pair(one.FactionId1, one.FactionId2),
            one => one.Relation
        );
        HashSet<(long Player, long Faction)> reset = new();
        foreach (var one in after.Relations ?? new())
            if (
                relations.GetValueOrDefault(
                    Pair(one.FactionId1, one.FactionId2),
                    Sandbox.Game.MyPerGameSettings.DefaultFactionRelationship
                ) != one.Relation
                && now.TryGetValue(one.FactionId1, out var first)
                && now.TryGetValue(one.FactionId2, out var second)
            )
            {
                Change(StateChange(one.Relation), one.FactionId1, one.FactionId2, 0);
                // The client also sets the members' own reputations then, so they are sent again.
                reset.UnionWith(first.Keys.Select(player => (player, one.FactionId2)));
                reset.UnionWith(second.Keys.Select(player => (player, one.FactionId1)));
            }

        var reputations = (before.RelationsWithPlayers ?? new()).ToDictionary(
            one => (one.PlayerId, one.FactionId),
            one => one.Reputation
        );
        return changes
            + ClusterBroadcastReputations(
                (after.RelationsWithPlayers ?? new())
                    .Where(one =>
                        now.ContainsKey(one.FactionId)
                        && (
                            reset.Contains((one.PlayerId, one.FactionId))
                            || !reputations.TryGetValue(
                                (one.PlayerId, one.FactionId),
                                out int reputation
                            )
                            || reputation != one.Reputation
                        )
                    )
                    .Select(one => (one.PlayerId, one.FactionId, one.Reputation))
            );
    }

    /// <summary>SE-3297: players' reputations with factions, for this node's clients. They show no message for it.</summary>
    public static int ClusterBroadcastReputations(
        IEnumerable<(long Player, long Faction, int Reputation)> reputations
    )
    {
        int changes = 0;
        foreach (var player in reputations.GroupBy(one => one.Player))
        {
            List<MyFactionCollection.MyReputationChangeWrapper> list = player
                .Select(one => new MyFactionCollection.MyReputationChangeWrapper
                {
                    FactionId = one.Faction,
                    RepTotal = one.Reputation,
                })
                .ToList();
            MyMultiplayer.RaiseStaticEvent(
                (IMyEventOwner x) => MyFactionCollection.AddFactionPlayerReputationSuccess,
                player.Key,
                list,
                ReputationChangeReason.None
            );
            changes += list.Count;
        }
        return changes;
    }

    private static Dictionary<long, bool> Members(MyObjectBuilder_Faction faction) =>
        (faction.Members ?? new()).ToDictionary(
            member => member.PlayerId,
            member => member.IsLeader
        );

    private static (long, long) Pair(long a, long b) => a < b ? (a, b) : (b, a);

    private static MyFactionStateChange StateChange(MyRelationsBetweenFactions relation) =>
        relation switch
        {
            MyRelationsBetweenFactions.Enemies => MyFactionStateChange.DeclareWar,
            MyRelationsBetweenFactions.Neutral => MyFactionStateChange.AcceptPeace,
            _ => MyFactionStateChange.AcceptFriendRequest,
        };

    /// <summary>
    /// Thin private-event access adapter that raises the original success events on a replica; it contains
    /// no authority decisions or state.
    /// </summary>
    public static void ClusterApplyFactionSuccess(string operation, object[] arguments)
    {
        switch (operation)
        {
            case "CreateSuccess":
                MyMultiplayer.RaiseStaticEvent(
                    (IMyEventOwner x) => MyFactionCollection.CreateFactionSuccess,
                    (MyFactionCollection.AddFactionMsg)arguments[0]
                );
                MyFactionCollection.CreateFactionSuccess(
                    (MyFactionCollection.AddFactionMsg)arguments[0]
                );
                MyFactionCollection.SetDefaultFactionStates(
                    ((MyFactionCollection.AddFactionMsg)arguments[0]).FactionId
                );
                MyMultiplayer.RaiseStaticEvent(
                    (IMyEventOwner x) => MyFactionCollection.SetDefaultFactionStates,
                    ((MyFactionCollection.AddFactionMsg)arguments[0]).FactionId
                );
                break;
            case "EditSuccess":
                MyMultiplayer.RaiseStaticEvent(
                    (IMyEventOwner x) => MyFactionCollection.EditFactionSuccess,
                    (MyFactionCollection.AddFactionMsg)arguments[0],
                    (long)arguments[1]
                );
                break;
            case "AutoAcceptSuccess":
                MyMultiplayer.RaiseStaticEvent(
                    (IMyEventOwner x) => MyFactionCollection.ChangeAutoAcceptSuccess,
                    (long)arguments[0],
                    (bool)arguments[1],
                    (bool)arguments[2]
                );
                break;
            case "AcceptHumansSuccess":
                MyMultiplayer.RaiseStaticEvent(
                    (IMyEventOwner x) => MyFactionCollection.EditFactionSuccess_AcceptHumans,
                    (long)arguments[0],
                    (bool)arguments[1]
                );
                break;
            case "StateChangeSuccess":
                MyMultiplayer.RaiseStaticEvent(
                    (IMyEventOwner x) => MyFactionCollection.FactionStateChangeSuccess,
                    (MyFactionStateChange)arguments[0],
                    (long)arguments[1],
                    (long)arguments[2],
                    (long)arguments[3],
                    (long)arguments[4]
                );
                break;
            case "ReputationSuccess":
                MyMultiplayer.RaiseStaticEvent(
                    (IMyEventOwner x) => MyFactionCollection.AddFactionPlayerReputationSuccess,
                    (long)arguments[0],
                    (List<MyFactionCollection.MyReputationChangeWrapper>)arguments[1],
                    (ReputationChangeReason)arguments[2]
                );
                MyFactionCollection.AddFactionPlayerReputationSuccess(
                    (long)arguments[0],
                    (List<MyFactionCollection.MyReputationChangeWrapper>)arguments[1],
                    (ReputationChangeReason)arguments[2]
                );
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }
}
