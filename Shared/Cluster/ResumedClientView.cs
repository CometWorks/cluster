using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Sandbox;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Replication;
using Sandbox.Game.Replication.StateGroups;
using VRage.Network;
using VRage.Replication;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// SE-2849 (P2-REGION-LINK-HOLD): re-sends what a client had not finished receiving when its node link was lost. The game
/// sends each part of a grid once and relies on the link to deliver it. A link loss is noticed after 10 to 30 s, and what
/// the node sent in that time is gone. A grid half sent at the cut then stays pending on both sides for as long as it is
/// in range: the client never gets it, and a player who respawns keeps the respawn screen, which waits for a client
/// without pending grids. A handover re-sends pending replicables for the same reason (ReplicationClientViewPatch.Adopt).
/// <para>
/// The resume notes what is pending and looks again every <c>control.resumeResendSeconds</c>. What the node has not sent
/// yet, or is still sending, is left alone. The rest is removed from the client and sent again once nothing noted has
/// moved for as long as <see cref="ResendWait"/> says. Only roots are noted: a child comes with its parent, and one
/// component of every body stays pending for good (<see cref="CarriedBody"/>).
/// </para>
/// </summary>
internal static class ResumedClientView
{
    /// <summary>What was pending at a resume, and since when none of it has moved.</summary>
    private sealed class Watch
    {
        public MyReplicationServer Server;
        public Endpoint Endpoint;
        public MyClient Client;
        public Dictionary<IMyReplicable, MyReplicableClientData> Pending;
        public int Seconds;
        public ResendWait Wait;
    }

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
        CheckLater(
            new Watch
            {
                Server = server,
                Endpoint = endpoint,
                Client = client,
                Pending = client
                    .Replicables.Where(entry =>
                        entry.Value.IsPending && entry.Key.GetParent() == null
                    )
                    .ToDictionary(entry => entry.Key, entry => entry.Value),
                Seconds = seconds,
                Wait = new ResendWait(seconds, DateTime.UtcNow),
            }
        );
    }

    private static void CheckLater(Watch watch)
    {
        if (watch.Pending.Count == 0)
            return;
        // A region link's return resumes all its clients at once: spread their checks over 4 s.
        int spreadMs = (int)(watch.Endpoint.Id.Value % 16) * 250;
        Task.Delay(watch.Seconds * 1000 + spreadMs)
            .ContinueWith(_ =>
                MySandboxGame.Static?.Invoke(() => Check(watch), "ClusterPlugin resumed view")
            );
    }

    private static void Check(Watch watch)
    {
        MyClient client = watch.Client;
        // Gone, back with a new session, or leaving in a handover, which re-sends pending replicables itself.
        if (
            !watch.Server.m_clientStates.TryGetValue(watch.Endpoint, out MyClient current)
            || !ReferenceEquals(current, client)
            || !client.IsReady
        )
            return;
        // The game takes one off per answer. A late one, for a copy sent before, would leave the count short for good.
        client.PendingReplicables = client.Replicables.Values.Count(data => data.IsPending);
        // By the entry, not only the replicable: one removed and added again since the resume is a new send.
        watch.Pending = watch
            .Pending.Where(entry =>
                entry.Value.IsPending
                && client.Replicables.TryGetValue(entry.Key, out MyReplicableClientData data)
                && ReferenceEquals(data, entry.Value)
            )
            .ToDictionary(entry => entry.Key, entry => entry.Value);
        var sent = new List<IMyReplicable>();
        long bytes = 0,
            bitsLeft = 0;
        foreach (IMyReplicable replicable in watch.Pending.Keys)
        {
            (bool isSent, long size, long left) = StreamOf(watch, replicable);
            bitsLeft += left;
            if (!isSent)
                continue;
            bytes += size;
            sent.Add(replicable);
        }
        if (watch.Wait.Over(DateTime.UtcNow, sent.Count, watch.Pending.Count, bytes, bitsLeft))
            Resend(watch.Server, watch.Endpoint, client, sent);
        CheckLater(watch);
    }

    /// <summary>
    /// Whether the node waits for the client's answer about a replicable, its size and the bits still to send. The next
    /// part of a stream goes out only after the answer to the last one.
    /// </summary>
    private static (bool Sent, long Bytes, long BitsLeft) StreamOf(
        Watch watch,
        IMyReplicable replicable
    )
    {
        if (watch.Server.m_replicableGroups.TryGetValue(replicable, out List<IMyStateGroup> groups))
            foreach (IMyStateGroup group in groups)
                switch (group)
                {
                    case MyStreamingEntityStateGroup<MyCubeGridReplicable> grid:
                        return StreamOf(grid, watch.Endpoint);
                    case MyStreamingEntityStateGroup<MyVoxelReplicable> voxel:
                        return StreamOf(voxel, watch.Endpoint);
                }
        return (true, 0, 0);
    }

    private static (bool Sent, long Bytes, long BitsLeft) StreamOf<T>(
        MyStreamingEntityStateGroup<T> group,
        Endpoint endpoint
    )
        where T : IMyStreamableReplicable
    {
        // Not streamed to this client (a grid that split off): its create message holds all of it.
        if (
            group.m_clientStreamData == null
            || !group.m_clientStreamData.TryGetValue(endpoint, out var data)
        )
            return (true, 0, 0);
        if (data.CreatingData || data.ObjectData == null)
            return (false, 0, 0);
        return (
            data.LastSent.HasValue || data.RemainingBits == 0,
            data.ObjectData.Length,
            data.RemainingBits
        );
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
            try
            {
                server.RemoveForClient(replicable, client, true);
                server.RefreshReplicable(replicable, endpoint, client);
            }
            catch (Exception exception)
            {
                // The others still go out.
                MyLog.Default?.WriteLineAndConsole(
                    $"[ClusterPlugin] resumed client {endpoint.Id.Value}: sending {ReplicationClientViewPatch.Describe(replicable)} again failed: {exception}"
                );
            }
        }
        MyLog.Default?.WriteLineAndConsole(
            $"[ClusterPlugin] resumed client {endpoint.Id.Value}: sent {plan.Redeliver.Count} pending replicable(s) again, "
                + $"lost with its node link: {string.Join(", ", plan.Redeliver.Take(12).Select(ReplicationClientViewPatch.Describe))}"
        );
    }
}
