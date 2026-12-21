using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.World;
using VRage.Network;
using VRage.Utils;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// T-0300: refreshes a client's replication update layers early when their content went stale.
///
/// Vanilla adds a spatial replicable to a client only when the update layer containing it refreshes
/// (MyReplicationServer.SendUpdate). The layers come from MyLayers.SetSyncDistance: at SyncDistance 3000
/// they are 20/80/320/1280/3000 m, refreshed every 60/120/240/480/960 frames, so 1 to 16 s. Grids in the
/// 1.28-3 km band therefore wait up to 16 s before they are even queued for streaming, and streaming then
/// sends at most one grid per pass (about 30 grids/s). Measured with a Steam client on r30 (2026-09-30,
/// 6 teleport trials to 1.5 km above the Earth base): about 227 grids drained by +11 s, then nothing for
/// about 5 s while the queue was empty, then the last 54 grids at +16 s, when the outer layer refreshed.
/// A ship at cruise speed (~409 m/s) crosses the whole 3 km sync radius in about 7 s, faster than that
/// 16 s refresh.
///
/// When the client has moved more than CLUSTER_LAYER_REFRESH_METERS (default 500; 0 = off) since its last
/// refresh, this calls vanilla MyClient.ResetLayerTimers, which vanilla itself uses to refresh every layer over
/// the next frames (SetClientBatchConfrmation). A fast approacher gets a refresh every ~1.2 s at cruise speed
/// instead of 16 s. The count goes to one summary line every 5 minutes when it moved:
/// <c>client_layer_refresh motion=… (T-0300)</c>.
/// </summary>
internal static class ClientLayerRefresh
{
    private static readonly double MotionMeters = double.TryParse(
        Environment.GetEnvironmentVariable("CLUSTER_LAYER_REFRESH_METERS"),
        NumberStyles.Float,
        CultureInfo.InvariantCulture,
        out double meters
    )
        ? meters
        : 500.0;
    private const double SummarySeconds = 300;

    private static readonly Dictionary<Endpoint, Vector3D> m_anchors =
        new Dictionary<Endpoint, Vector3D>();
    private static readonly List<Endpoint> m_gone = new List<Endpoint>();
    private static double m_nextSummary;
    private static long m_summaryMotion;
    internal static long MotionRefreshes;

    /// <summary>Game thread, every tick.</summary>
    internal static void Update()
    {
        if (MySession.Static?.Ready != true)
            return;
        if (MyMultiplayer.Static?.ReplicationLayer is not MyReplicationServer server)
            return;
        double now = MySession.Static.ElapsedGameTime.TotalSeconds;
        try
        {
            foreach (KeyValuePair<Endpoint, MyClient> entry in server.m_clientStates)
            {
                MyClient client = entry.Value;
                if (!client.IsReady || client.State?.Position is not Vector3D position)
                    continue;
                if (!m_anchors.TryGetValue(entry.Key, out Vector3D anchor))
                    m_anchors[entry.Key] = position;
                else if (
                    MotionMeters > 0
                    && Vector3D.DistanceSquared(anchor, position) > MotionMeters * MotionMeters
                )
                {
                    client.ResetLayerTimers();
                    m_anchors[entry.Key] = position;
                    MotionRefreshes++;
                }
            }
            if (m_anchors.Count > server.m_clientStates.Count)
            {
                foreach (Endpoint endpoint in m_anchors.Keys)
                    if (!server.m_clientStates.ContainsKey(endpoint))
                        m_gone.Add(endpoint);
                foreach (Endpoint endpoint in m_gone)
                    m_anchors.Remove(endpoint);
                m_gone.Clear();
            }
        }
        catch (Exception exception)
        {
            MyLog.Default?.WriteLine("client_layer_refresh failed: " + exception.Message);
        }
        if (now < m_nextSummary)
            return;
        m_nextSummary = now + SummarySeconds;
        if (MotionRefreshes == m_summaryMotion)
            return;
        MyLog.Default?.WriteLine(
            $"client_layer_refresh motion={MotionRefreshes - m_summaryMotion} "
                + $"clients={server.m_clientStates.Count} thresholdM={MotionMeters.ToString(CultureInfo.InvariantCulture)} (T-0300)"
        );
        m_summaryMotion = MotionRefreshes;
    }
}
