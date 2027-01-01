using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Replication;
using VRage.Network;

namespace ClusterPlugin;

/// <summary>What a change of the node did to the grids on a client's screen, one line on each node: <c>kept_view_leave</c>
/// says what went with the client and what it lost, <c>kept_view_done</c> how the next node dealt with what it brought.</summary>
internal static partial class KeptView
{
    /// <summary>Longest time without <c>kept_view_done</c>: what is still open by then is counted as that.</summary>
    private const long ReportMs = FetchMs + 30_000;

    /// <summary>The grids a client came with, until each has this node's copy or is gone.</summary>
    internal sealed class Report
    {
        private readonly long m_since;
        private readonly int m_grids;
        private readonly HashSet<ulong> m_open;
        private readonly SortedDictionary<string, int> m_lost = new();
        private readonly Dictionary<ulong, long> m_off = new();
        private int m_atOnce,
            m_late,
            m_again;
        private long m_waitMs,
            m_offMs;

        public Report(IEnumerable<ulong> grids, long now)
        {
            m_open = grids.ToHashSet();
            m_grids = m_open.Count;
            m_since = now;
        }

        /// <summary>This node's copy took over the client's.</summary>
        public void Claimed(ulong key, long now)
        {
            if (!m_open.Remove(key))
                return;
            m_waitMs = Math.Max(m_waitMs, now - m_since);
            if (now - m_since < 100)
                m_atOnce++;
            else
                m_late++;
        }

        /// <summary>The client was told to destroy it.</summary>
        public void Lost(ulong key, string reason, long now)
        {
            if (!m_open.Remove(key))
                return;
            m_waitMs = Math.Max(m_waitMs, now - m_since);
            m_lost[reason] = m_lost.GetValueOrDefault(reason) + 1;
            if (reason != "grid gone")
                m_off[key] = now;
        }

        /// <summary><paramref name="isBack"/>: this node has sent the client all of the grid again.</summary>
        public void Tick(Func<ulong, bool> isBack, long now)
        {
            foreach ((ulong key, long since) in m_off.ToArray())
                if (isBack(key))
                {
                    m_off.Remove(key);
                    m_again++;
                    m_offMs = Math.Max(m_offMs, now - since);
                }
        }

        public bool IsOver(long now) =>
            m_open.Count == 0 && m_off.Count == 0 || now - m_since >= ReportMs;

        public string Text(long now) =>
            string.Create(
                CultureInfo.InvariantCulture,
                $"grids={m_grids} atOnce={m_atOnce} late={m_late} lost={m_lost.Values.Sum()} reasons={Reasons(m_lost)} sentAgain={m_again} open={m_open.Count} off={m_off.Count} longestWaitMs={m_waitMs} longestOffMs={m_offMs} ms={now - m_since}"
            );
    }

    private static string Reasons(SortedDictionary<string, int> counts) =>
        counts.Count == 0
            ? "-"
            : string.Join(
                ",",
                counts.Select(pair => pair.Key.Replace(' ', '_') + ":" + pair.Value)
            );

    private static bool IsGrid(ClientReplicableState state) =>
        state.Key != 0
        && state.Key == state.RootKey
        && !state.IsBody
        && !state.IsZone
        && !state.IsLoose;

    /// <summary>What the client had here and what becomes of it. Before anything has left its view.</summary>
    internal static void ReportLeaving(
        ulong clientId,
        List<List<IMyReplicable>> trees,
        Dictionary<IMyReplicable, ClientReplicableState> unconfirmed,
        List<IMyReplicable> voxels
    )
    {
        MyReplicationServer server = Server();
        if (!TryClient(server, clientId, out MyClient client))
            return;
        HashSet<IMyReplicable> stays = trees.Select(tree => tree[0]).ToHashSet();
        int whole = stays.Count(root => root is MyCubeGridReplicable);
        stays.UnionWith(unconfirmed.Keys);
        stays.UnionWith(voxels);
        int inView = 0,
            waiting = Views.TryGetValue(clientId, out View view)
                ? view.ByKey.Values.Count(held => IsGrid(held.State))
                : 0;
        SortedDictionary<string, int> lost = new(),
            others = new();
        List<long> ids = new();
        foreach (IMyReplicable root in client.Replicables.Keys)
        {
            if (ReplicationNetworkIdPatch.ParentOf(server, root) != null)
                continue;
            MyCubeGrid grid = (root as MyCubeGridReplicable)?.Instance;
            if (grid != null)
                inView++;
            if (stays.Contains(root))
                continue;
            string name = root.GetType().Name;
            if (grid != null)
            {
                ids.Add(grid.EntityId);
                // Not sent whole: the client hasn't built it yet, so it isn't on the screen.
                name = SentWhole(server, client, client.State.EndpointId, root)
                    ? "sent"
                    : "notSentYet";
            }
            SortedDictionary<string, int> counts = grid != null ? lost : others;
            counts[name] = counts.GetValueOrDefault(name) + 1;
        }
        Log(
            $"kept_view_leave client={clientId} grids={inView} kept={whole} unconfirmed={unconfirmed.Count} waiting={waiting} lost={ids.Count} reasons={Reasons(lost)} lostGrids={(ids.Count == 0 ? "-" : string.Join(",", ids.Take(10)))} others={Reasons(others)}"
        );
    }

    private static void TickReport(
        MyReplicationServer server,
        ulong clientId,
        MyClient client,
        View view,
        long now
    )
    {
        if (view.Report == null)
            return;
        view.Report.Tick(
            key =>
                server.GetObjectByNetworkId(new NetworkId(StableNetworkIds.IdOf(key)))
                    is IMyReplicable root
                && SentWhole(server, client, client.State.EndpointId, root),
            now
        );
        if (view.Report.IsOver(now))
            EndReport(clientId, view, now);
    }

    private static void EndReport(ulong clientId, View view, long now)
    {
        if (view?.Report == null)
            return;
        Log($"kept_view_done client={clientId} {view.Report.Text(now)}");
        view.Report = null;
    }

    /// <summary>Node self-test.</summary>
    internal static bool ReportsAdd()
    {
        Report report = new([1, 2, 3, 4], 1000);
        report.Claimed(1, 1000);
        report.Claimed(2, 3000);
        report.Claimed(2, 9000); // Counted already.
        report.Lost(3, "unconfirmed", 4000);
        report.Lost(4, "grid gone", 4500);
        bool open = !report.IsOver(5000);
        report.Tick(_ => false, 5500);
        open &= !report.IsOver(5500);
        report.Tick(key => key == 3, 6000);
        return open
            && report.IsOver(6100)
            && report.Text(6100)
                == "grids=4 atOnce=1 late=1 lost=2 reasons=grid_gone:1,unconfirmed:1 sentAgain=1 open=0 off=0 longestWaitMs=3500 longestOffMs=2000 ms=5100"
            && new Report([1], 0).IsOver(ReportMs);
    }
}
