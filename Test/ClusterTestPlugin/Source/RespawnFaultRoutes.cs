using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage.Game;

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
    private static string m_leaves = "";
    private static int m_dies;
    private static bool m_patched;

    /// <summary>
    /// POST /debug/respawn-fault, for the next session of a dead player that leaves this node:
    /// ?beforeMs= the node lets the client go so much later and goes on with the game meanwhile,
    /// ?stallMs= the game thread stands still before it lets the client go,
    /// ?afterMs= the client is let go, and the Gateway hears of it so much later,
    /// ?leaves=unseat|lose-seat SE-3143, not about the dead: right before the next copy of a pilot is dropped, a pilot whose
    /// seat came back leaves it, or loses it,
    /// ?dies=true the node is killed when the Gateway asks for a room selected late.
    /// </summary>
    public static void Register()
    {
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
                m_leaves = TestRoutes.Query(context, "leaves", "");
                m_dies = TestRoutes.Query(context, "dies", "") == "true" ? 1 : 0;
                Plugin.Log("respawn-fault armed " + context.Request.Url.Query);
                TestRoutes.Json(context, 200, new { armed = true });
            }
        );
        // GET /debug/room-requests -> {pending, outcomes}: the rooms and radio grids clients asked this node for.
        TestRoutes.Add(
            "GET",
            "/debug/room-requests",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    AccessTools
                        .Method(AccessTools.TypeByName("ClusterPlugin.RemotePullService"), "Status")
                        .Invoke(null, null)
                )
        );
        // POST /debug/respawn-owner?grid=[&owner=] -> {owner}: its blocks go to that identity, unshared, or without one to
        // a stranger; answers whose they were.
        TestRoutes.Add(
            "POST",
            "/debug/respawn-owner",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                long to = long.Parse(TestRoutes.Query(context, "owner", "-1"));
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                        long owner = grid.BigOwners.FirstOrDefault();
                        if (to < 0)
                            to = MySession
                                .Static.Players.CreateNewIdentity("Stranger", initialPlayer: true)
                                .IdentityId;
                        foreach (MyCubeBlock block in grid.GetFatBlocks())
                            block.ChangeOwner(to, MyOwnershipShareModeEnum.None);
                        return new { owner };
                    })
                );
            }
        );
    }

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
        else if (path.EndsWith("/character-drop", StringComparison.Ordinal))
            Leave(ulong.Parse(__0.Request.QueryString["client"]));
        else if (
            path.EndsWith("/character-late-room", StringComparison.Ordinal)
            && Interlocked.Exchange(ref m_dies, 0) != 0
        )
        {
            Plugin.Log("respawn-fault: the node dies");
            Process.GetCurrentProcess().Kill();
        }
    }

    private static void Leave(ulong client)
    {
        string how = Interlocked.Exchange(ref m_leaves, "");
        if (how == "")
            return;
        TestRoutes.OnGameThread(() =>
        {
            var seat = MySession
                .Static.Players.GetOnlinePlayers()
                .Select(player => player.Character)
                .Concat(
                    MyEntities
                        .GetEntities()
                        .OfType<MyCubeGrid>()
                        .SelectMany(grid => grid.GetFatBlocks<MyCockpit>())
                        .Select(cockpit => cockpit.Pilot)
                )
                .Where(body =>
                    body != null
                    && MySession.Static.Players.TryGetSteamId(body.GetPlayerIdentityId()) == client
                )
                .Select(body => body.Parent as MyCockpit)
                .FirstOrDefault(cockpit => cockpit != null);
            Plugin.Log(
                $"respawn-fault: {how} of grid {seat?.CubeGrid.EntityId ?? 0} before the copy goes"
            );
            return seat == null ? null : RichTestHarness.Act(seat.CubeGrid.EntityId, how);
        });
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
