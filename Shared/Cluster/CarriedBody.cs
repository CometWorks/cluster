using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.GameSystems;
using Sandbox.Game.Replication;
using VRage.Network;
using VRage.Replication;

namespace ClusterPlugin;

/// <summary>
/// SE-3032: a standing body that changes nodes stays on its player's client. The client knows an object by its network
/// id alone, so the target's new body takes over the ids the source's has, before any client there can hold it. Ids are
/// unique in the cluster. The ids go with the body's builder, in an XML comment at its end that a reader without this
/// class skips. When the two bodies don't line up, the target keeps its own ids, tells the client to destroy the old body
/// and streams the new one, as every body did before. <c>character.keepBody</c> = false switches it off.
/// Game thread only.
/// </summary>
internal static class CarriedBody
{
    private const string Open = "<!--netids ";
    private const string Close = "-->";

    /// <summary>The body and what hangs below it, when the client may keep them; null: it is streamed again.</summary>
    internal static List<IMyReplicable> Of(ulong client, MyCharacter body)
    {
        if (!ClusterConfig.GetBool("character.keepBody") || body == null)
            return null;
        string refused = Refusal(client, body, out List<IMyReplicable> all);
        if (refused == null && !Floats(body))
            refused = "it may stand on a floor the client is about to lose";
        if (refused == null)
            return all;
        Console.WriteLine(
            $"[ClusterPlugin] character body {body.EntityId} leaves client={client}: {refused}"
        );
        return null;
    }

    private static string Refusal(ulong client, MyCharacter body, out List<IMyReplicable> all)
    {
        all = null;
        if (body.IsDead || body.Parent != null || body.IsOnLadder)
            return "dead, seated or on a ladder";
        MyReplicationServer server = Server();
        if (
            !server.m_clientStates.TryGetValue(
                new Endpoint(new EndpointId(client), 0),
                out MyClient view
            ) || MyExternalReplicable.FindByObject(body) is not IMyReplicable root
        )
            return "no view or no replicable";
        // Using a remote control, turret or camera: the client has to be given its body back.
        if (view.State.ControlledReplicable != root || view.State.CharacterReplicable != root)
            return "the player controls something else: "
                + (view.State.ControlledReplicable?.InstanceName ?? "nothing");
        // Some parts never reach a client: the target's stay with the ids they get there.
        all = Tree(server, root).Where(view.Replicables.ContainsKey).ToList();
        if (all.FirstOrDefault() != root)
            return "the client doesn't have it";
        // A part that is pending is sent again by the adopt. One component of every body stays pending for good: the
        // client has no such component and never answers.
        if (view.Replicables[root].IsPending || view.Replicables[root].IsStreaming)
            return "still on its way to the client";
        return Ids(server, all) == null ? "a part of it has no id of its own" : null;
    }

    /// <summary>SE-3007: whether the client may keep its body when it keeps the grids around it.</summary>
    internal static bool MayStay(ulong client, MyCharacter body) =>
        Refusal(client, body, out _) == null;

    internal static bool Floats(MyCharacter body) =>
        Floats(
            body.JetpackRunning,
            MyGravityProviderSystem
                .CalculateNaturalGravityInPoint(body.PositionComp.GetPosition())
                .Length()
        );

    /// <summary>Whether the body stays where it is while the client has no grids: they all leave its view with the source.
    /// On a planet a kept body sank 5 m on its player's screen until the station was back. A gravity generator is a block
    /// and leaves with its grid.</summary>
    internal static bool Floats(bool jetpack, float naturalGravity) =>
        jetpack || naturalGravity < 0.01f;

    /// <summary>The network ids of <paramref name="carried"/> as the comment behind the body's builder.</summary>
    internal static string IdComment(List<IMyReplicable> carried) =>
        Open + Write(Ids(Server(), carried)) + Close;

    /// <summary>Gives the body that was just created here the ids that came with its builder. False: it keeps its own.</summary>
    internal static bool TakeIds(MyCharacter body, string xml)
    {
        int at = xml.LastIndexOf(Open, StringComparison.Ordinal);
        if (at < 0)
            return false;
        at += Open.Length;
        Dictionary<string, uint[]> theirs = Read(
            xml.Substring(at, xml.IndexOf(Close, at, StringComparison.Ordinal) - at)
        );
        MyReplicationServer server = Server();
        IMyReplicable root = MyExternalReplicable.FindByObject(body);
        List<IMyReplicable> all = root == null ? null : Tree(server, root);
        Dictionary<string, uint[]> ours = all == null ? null : Ids(server, all);
        string mismatch =
            ClusterSeams.RefuseBodyIds?.Invoke() == true
                ? "refused by the test seam"
                : Mismatch(
                    ours,
                    theirs,
                    id => server.m_networkIDToObject.ContainsKey(new NetworkId(id))
                );
        if (mismatch == null)
            foreach (IMyReplicable replicable in all)
            {
                string identity = ReplicationNetworkIdPatch.Identity(server, replicable, true);
                if (!theirs.TryGetValue(identity, out uint[] ids))
                    continue;
                int next = 0;
                foreach (IMyNetObject each in Objects(server, replicable))
                    ReplicationNetworkIdPatch.Reassign(server, each, ids[next++]);
            }
        Console.WriteLine(
            $"[ClusterPlugin] character body {body.EntityId} {(mismatch == null ? "keeps its network ids" : "gets new network ids: " + mismatch)} ({theirs.Count} of {ours?.Count ?? 0} replicables)"
        );
        return mismatch == null;
    }

    /// <summary>Why the ids can't be taken over; null when they can.</summary>
    internal static string Mismatch(
        Dictionary<string, uint[]> ours,
        Dictionary<string, uint[]> theirs,
        Func<uint, bool> used
    )
    {
        if (ours == null)
            return "no replicable here";
        foreach ((string identity, uint[] ids) in theirs)
            if (!ours.TryGetValue(identity, out uint[] own))
                return "missing here: " + identity;
            else if (own.Length != ids.Length)
                return $"{own.Length} state groups here, {ids.Length} there: {identity}";
            else if (ids.Any(id => id == 0 || used(id)))
                return "an id is taken: " + identity;
        return null;
    }

    internal static string Write(Dictionary<string, uint[]> ids) =>
        string.Join(
            ';',
            ids.Select(pair =>
                Convert.ToBase64String(Encoding.UTF8.GetBytes(pair.Key))
                + ":"
                + string.Join(',', pair.Value)
            )
        );

    internal static Dictionary<string, uint[]> Read(string text) =>
        text.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(entry => entry.Split(':'))
            .ToDictionary(
                pair => Encoding.UTF8.GetString(Convert.FromBase64String(pair[0])),
                pair =>
                    pair[1]
                        .Split(',')
                        .Select(id => uint.Parse(id, CultureInfo.InvariantCulture))
                        .ToArray()
            );

    /// <summary>Per replicable its own id and those of its state groups; null when one has no id or no identity, or two
    /// share an identity.</summary>
    private static Dictionary<string, uint[]> Ids(
        MyReplicationServer server,
        List<IMyReplicable> replicables
    )
    {
        Dictionary<string, uint[]> ids = new();
        foreach (IMyReplicable replicable in replicables)
        {
            uint[] own = Objects(server, replicable)
                .Select(each => server.GetNetworkIdByObject(each).Value)
                .ToArray();
            if (
                own.Contains(0u)
                || ReplicationNetworkIdPatch.Identity(server, replicable, true)
                    is not string identity
                || !ids.TryAdd(identity, own)
            )
                return null;
        }
        return ids;
    }

    private static IEnumerable<IMyNetObject> Objects(
        MyReplicationServer server,
        IMyReplicable replicable
    ) =>
        server.m_replicableGroups.TryGetValue(replicable, out List<IMyStateGroup> groups)
            ? groups.Prepend<IMyNetObject>(replicable)
            : [replicable];

    private static List<IMyReplicable> Tree(MyReplicationServer server, IMyReplicable root)
    {
        List<IMyReplicable> all = [root];
        for (int i = 0; i < all.Count; i++)
            all.AddRange(server.m_replicables.GetChildren(all[i]));
        return all;
    }

    private static MyReplicationServer Server() =>
        (MyReplicationServer)MyMultiplayer.Static.ReplicationLayer;
}
