using System;
using System.Diagnostics;
using System.Net;
using System.Threading;
using HarmonyLib;

namespace ClusterTestPlugin;

/// <summary>
/// SE-3104: a node that is slow, or dies, while a dead player's session leaves it. Harmony patches on the cluster plugin,
/// installed when first armed; each fault happens once.
/// </summary>
internal static class RespawnFaultRoutes
{
    private static long m_beforeMs,
        m_stallMs,
        m_afterMs;
    private static int m_dies;
    private static bool m_patched;

    /// <summary>
    /// POST /debug/respawn-fault, for the next session of a dead player that leaves this node:
    /// ?beforeMs= the node lets the client go so much later and goes on with the game meanwhile,
    /// ?stallMs= the game thread stands still before it lets the client go,
    /// ?afterMs= the client is let go, and the Gateway hears of it so much later,
    /// ?dies=true the node is killed when the Gateway asks for a room selected late.
    /// </summary>
    public static void Register() =>
        TestRoutes.Add(
            "POST",
            "/debug/respawn-fault",
            context =>
            {
                lock (typeof(RespawnFaultRoutes))
                    if (!m_patched)
                    {
                        Patch("ClusterPlugin.CharacterUnits", "TryHandle", nameof(Before));
                        Patch("ClusterPlugin.RemotePullService", "TakePreview", nameof(Stall));
                        Patch(
                            "ClusterPlugin.CharacterUnits",
                            "WaitQueuedPacketsSent",
                            nameof(After)
                        );
                        m_patched = true;
                    }
                m_beforeMs = Ms(context, "beforeMs");
                m_stallMs = Ms(context, "stallMs");
                m_afterMs = Ms(context, "afterMs");
                m_dies = TestRoutes.Query(context, "dies", "") == "true" ? 1 : 0;
                Plugin.Log("respawn-fault armed " + context.Request.Url.Query);
                TestRoutes.Json(context, 200, new { armed = true });
            }
        );

    private static long Ms(HttpListenerContext context, string name) =>
        long.Parse(TestRoutes.Query(context, name, "0"));

    private static void Patch(string type, string method, string prefix) =>
        new Harmony("ClusterTestPlugin.RespawnFault").Patch(
            AccessTools.Method(AccessTools.TypeByName(type), method)
                ?? throw new MissingMethodException(type + "." + method),
            prefix: new HarmonyMethod(typeof(RespawnFaultRoutes), prefix)
        );

    private static void Before(HttpListenerContext __0)
    {
        string path = __0.Request.Url.AbsolutePath;
        if (path.EndsWith("/character-bodyless", StringComparison.Ordinal))
            Wait(ref m_beforeMs, "before the client goes");
        else if (
            path.EndsWith("/character-late-room", StringComparison.Ordinal)
            && Interlocked.Exchange(ref m_dies, 0) != 0
        )
        {
            Plugin.Log("respawn-fault: the node dies");
            Process.GetCurrentProcess().Kill();
        }
    }

    private static void Stall() => Wait(ref m_stallMs, "on the game thread");

    private static void After() => Wait(ref m_afterMs, "after the client went");

    private static void Wait(ref long armed, string where)
    {
        long ms = Interlocked.Exchange(ref armed, 0);
        if (ms <= 0)
            return;
        Plugin.Log($"respawn-fault: waits {ms} ms {where}");
        Thread.Sleep(TimeSpan.FromMilliseconds(ms));
    }
}
