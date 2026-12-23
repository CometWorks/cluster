using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Sandbox;
using Sandbox.Engine.Multiplayer;
using VRage.Network;
using VRage.Replication;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// SE-2849 (P2-REGION-LINK-HOLD): re-sends what a client had not finished receiving when its node link was lost. The game
/// sends each part of a grid once and relies on the link to deliver it. A link loss is noticed after 10 to 30 s, and what the
/// node sent in that time is gone. A grid half sent at the cut then stays pending on both sides for as long as it is in
/// range: the client never gets it, and a player who respawns keeps the respawn screen, which waits for a client without
/// pending grids. A handover re-sends pending replicables for the same reason (ReplicationClientViewPatch.Adopt).
/// <para>
/// The resume notes what is pending and looks again every <c>control.resumeResendSeconds</c>. While some of it still
/// arrives (the queue of the hold, a big base) nothing is done; once none arrived for a whole interval, the rest is
/// removed from the client and sent again. Only for a client resumed after a link loss.
/// </para>
/// </summary>
internal static class ResumedClientView
{
    /// <summary>Game thread, from <see cref="ResumedClientRespawn"/>.</summary>
    internal static void Resumed(ulong clientId)
    {
        int seconds = ClusterConfig.GetInt("control.resumeResendSeconds");
        Endpoint endpoint = new Endpoint(new EndpointId(clientId), 0);
        if (
            seconds <= 0
            || MyMultiplayer.Static?.ReplicationLayer is not MyReplicationServer server
            || !server.m_clientStates.TryGetValue(endpoint, out MyClient client)
        )
            return;
        var pending = new Dictionary<IMyReplicable, MyReplicableClientData>();
        foreach (KeyValuePair<IMyReplicable, MyReplicableClientData> entry in client.Replicables)
            if (entry.Value.IsPending)
                pending.Add(entry.Key, entry.Value);
        if (pending.Count != 0)
            CheckLater(server, endpoint, client, pending, seconds);
    }

    private static void CheckLater(
        MyReplicationServer server,
        Endpoint endpoint,
        MyClient client,
        Dictionary<IMyReplicable, MyReplicableClientData> pending,
        int seconds
    ) =>
        Task.Delay(TimeSpan.FromSeconds(seconds))
            .ContinueWith(_ =>
                MySandboxGame.Static?.Invoke(
                    () => Check(server, endpoint, client, pending, seconds),
                    "ClusterPlugin resumed view"
                )
            );

    private static void Check(
        MyReplicationServer server,
        Endpoint endpoint,
        MyClient client,
        Dictionary<IMyReplicable, MyReplicableClientData> pending,
        int seconds
    )
    {
        // Gone, back with a new session, or leaving in a handover, which re-sends pending replicables itself.
        if (
            !server.m_clientStates.TryGetValue(endpoint, out MyClient current)
            || !ReferenceEquals(current, client)
            || !client.IsReady
        )
            return;
        // By the entry, not only the replicable: one removed and added again since the resume is a new send.
        Dictionary<IMyReplicable, MyReplicableClientData> left = pending
            .Where(entry =>
                entry.Value.IsPending
                && client.Replicables.TryGetValue(entry.Key, out MyReplicableClientData data)
                && ReferenceEquals(data, entry.Value)
            )
            .ToDictionary(entry => entry.Key, entry => entry.Value);
        if (left.Count == 0)
            return;
        if (left.Count < pending.Count)
        {
            CheckLater(server, endpoint, client, left, seconds);
            return;
        }
        try
        {
            Resend(server, endpoint, client, left.Keys);
        }
        catch (Exception exception)
        {
            MyLog.Default?.WriteLineAndConsole(
                $"[ClusterPlugin] resumed client {endpoint.Id.Value}: sending its pending replicables again failed: {exception}"
            );
        }
    }

    private static void Resend(
        MyReplicationServer server,
        Endpoint endpoint,
        MyClient client,
        ICollection<IMyReplicable> pending
    )
    {
        // The client's packets name the body or ship it controls: it has that one, only its answer was lost. Never
        // destroy it there.
        bool Held(IMyReplicable replicable) =>
            (
                replicable == client.State.CharacterReplicable
                || replicable == client.State.ControlledReplicable
            ) && client.State is MyClientState { ClusterLastGate: "applied" };

        foreach (IMyReplicable held in pending.Where(Held))
        {
            // What the client's answer would have done (MyReplicationServer.ReplicableReady).
            MyReplicableClientData data = client.Replicables[held];
            data.IsPending = false;
            data.IsStreaming = false;
            client.PendingReplicables--;
        }

        RedeliverPolicy.Plan<IMyReplicable> plan = RedeliverPolicy.Decide(
            pending.Where(replicable => !Held(replicable)),
            parent => server.m_replicables.GetChildren(parent).ToList(),
            client.Replicables.ContainsKey,
            Held
        );
        foreach (IMyReplicable child in plan.Destroy)
        {
            NetworkId id = server.GetNetworkIdByObject(child);
            if (!id.IsInvalid)
                ReplicationClientViewPatch.SendDestroy(server, endpoint, id.Value);
        }
        foreach (IMyReplicable replicable in plan.Redeliver)
        {
            server.RemoveForClient(replicable, client, true);
            server.RefreshReplicable(replicable, endpoint, client);
        }
        MyLog.Default?.WriteLineAndConsole(
            $"[ClusterPlugin] resumed client {endpoint.Id.Value}: sent {plan.Redeliver.Count} pending replicable(s) again, "
                + $"lost with its node link: {string.Join(", ", plan.Redeliver.Take(12).Select(ReplicationClientViewPatch.Describe))}"
        );
    }
}
