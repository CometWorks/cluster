using System;
using System.Threading;
using HarmonyLib;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2503 bench route: hold this node's persistence heartbeat, the one that carries the simulation frame, while its
/// liveness heartbeat goes on. A Harmony prefix on <c>HitchRecorder.Snapshot</c>, which the heartbeat thread
/// (<c>ClusterRegistryHeartbeat</c>) calls right before each frame heartbeat, waits there until the hold ends; other
/// callers pass. Installed on first arm, on this test plugin only. (<c>PostJson</c> itself cannot be patched: MonoMod
/// fails on its exception block.) P2-REGION-LINK-STALL arms it right before
/// a cut, so on the return the liveness heartbeat is first, as node-37's was on the 0.3.63 live world.
/// </summary>
internal static class PersistenceHeartbeatHoldRoutes
{
    private static long m_until;
    private static long m_held;
    private static bool m_patched;

    public static void Register()
    {
        // POST /persistence-heartbeat-hold?ms=N - no persistence heartbeat for N ms from now (0 ends the hold).
        TestRoutes.Add(
            "POST",
            "/persistence-heartbeat-hold",
            context =>
            {
                long ms = TestRoutes.Long(context, "ms");
                if (ms is < 0 or > 600000)
                    throw new ArgumentOutOfRangeException("ms");
                EnsurePatched();
                Interlocked.Exchange(
                    ref m_until,
                    ms == 0 ? 0 : DateTime.UtcNow.AddMilliseconds(ms).Ticks
                );
                Plugin.Log($"persistence-heartbeat-hold ms={ms} (SE-2503)");
                TestRoutes.Json(context, 200, new { until = Interlocked.Read(ref m_until) });
            }
        );
        // GET /persistence-heartbeat-hold - how many heartbeats waited.
        TestRoutes.Add(
            "GET",
            "/persistence-heartbeat-hold",
            context => TestRoutes.Json(context, 200, new { held = Interlocked.Read(ref m_held) })
        );
    }

    private static void EnsurePatched()
    {
        if (m_patched)
            return;
        var type =
            AccessTools.TypeByName("ClusterPlugin.HitchRecorder")
            ?? throw new TypeLoadException("ClusterPlugin.HitchRecorder");
        var original =
            AccessTools.Method(type, "Snapshot")
            ?? throw new MissingMethodException("HitchRecorder.Snapshot");
        new Harmony("ClusterTestPlugin.PersistenceHeartbeatHold").Patch(
            original,
            prefix: new HarmonyMethod(
                AccessTools.Method(typeof(PersistenceHeartbeatHoldRoutes), nameof(SnapshotPrefix))
            )
        );
        m_patched = true;
    }

    private static void SnapshotPrefix()
    {
        if (
            Thread.CurrentThread.Name != "ClusterRegistryHeartbeat"
            || DateTime.UtcNow.Ticks >= Interlocked.Read(ref m_until)
        )
            return;
        Interlocked.Increment(ref m_held);
        while (DateTime.UtcNow.Ticks < Interlocked.Read(ref m_until))
            Thread.Sleep(100);
    }
}
