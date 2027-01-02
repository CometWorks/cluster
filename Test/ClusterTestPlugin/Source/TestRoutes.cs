using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using ClusterPlugin;

namespace ClusterTestPlugin;

/// <summary>
/// The test-only route table. A route matches like the product's: the HTTP method, and the trimmed
/// request path ending with the route's suffix. Handlers write their own response; an exception
/// propagates to the control server, which answers it the same way it answers a product route
/// (401, 404 for a not-found exception, otherwise 500 with the exception text).
/// </summary>
internal static class TestRoutes
{
    private static readonly List<(
        string Method,
        string Suffix,
        Action<HttpListenerContext, string> Handler
    )> Routes = new();

    public static int Count => Routes.Count;

    public static void Add(string method, string suffix, Action<HttpListenerContext> handler)
    {
        Routes.Add((method, suffix, (context, _) => handler(context)));
    }

    /// <summary>A handler that also takes the trimmed request path (the moved product arms use it).</summary>
    public static void Add(
        string method,
        string suffix,
        Action<HttpListenerContext, string> handler
    )
    {
        Routes.Add((method, suffix, handler));
    }

    /// <summary>Every route group of this plugin. A lane's routes are added here as it is ported.</summary>
    public static void RegisterAll()
    {
        Routes.Clear();
        Add(
            "GET",
            "/test-plugin",
            context =>
                Json(
                    context,
                    200,
                    new
                    {
                        plugin = Plugin.Name,
                        clusterAssembly = typeof(ClusterControlServer).Assembly.GetName().Name,
                        routes = Routes
                            .Select(route => route.Method + " " + route.Suffix)
                            .ToArray(),
                    }
                )
        );
        TrashRoutes.Register();
        TrashArrivalWatch.Register(); // SE-2961 the trash's view of a unit's grids as they start
        GhostBenchRoutes.Register();
        LooseRoutes.Register();
        ShipAntennaTestRoutes.Register();
        MovedRoutes.Register();
        CommandFloodRoutes.Register();
        PbTestHarness.Register();
        FlightTestRoutes.Register(); // SE-3050 ships that fly themselves across a node change
        ShadowTestHarness.Register();
        BlockBodyTestRoutes.Register();
        SensorBlockTestRoutes.Register(); // SE-3064 the bodies of a taken back ship's blocks
        PenetrationProbeRoutes.Register(); // SE-2906 penetration queries, empty model and placement hulls
        GhostHitTestHarness.Register();
        CharacterDamageRoutes.Register(); // SE-3032 what hurt the characters simulated here
        GhostCharacterTestRoutes.Register();
        SeatRequestTestRoutes.Register(); // SE-3032 a client's request for a ghost's seat
        GhostMoneyTestRoutes.Register(); // SE-2849 money and items at a ghost
        BodyBlastTestRoutes.Register(); // SE-3032 blasts at a client's body on foot
        GpsTestRoutes.Register(); // #1405 GPS requests and table digests per node
        DuplicateTestHarness.Register();
        PluginStorageRoutes.Register();
        PluginStoreRoutes.Register(); // SE-2282 the shared store through the storage service
        PluginBroadcastRoutes.Register();
        PluginViewRoutes.Register();
        PluginHandoverRoutes.Register();
        PluginOfflineRoutes.Register();
        PluginClockRoutes.Register();
        PluginEventRoutes.Register();
        PluginGlobalRoutes.Register();
        FastTestHarness.Register(); // T-0292
        WeakRefRoutes.Register(); // T-0274 closed-entity reachability oracle
        PropertySyncRoutes.Register(); // #1376 null emotion controller Syncs in state sync
        PlayerProfileTestRoutes.Register(); // SE-1870 live-sized player profile record, fake cameras
        StaleViewRoutes.Register(); // SE-1554 what a client holds of a grid after its view moved nodes
        LagCargoRoutes.Register(); // SE-2010 a far client's acknowledgements still on their way at a handover
        InventoryDupeRoutes.Register(); // SE-2052 any inventory by item id, and the node's record of the client's items
        VoxelCarryRoutes.Register(); // T-0368 asteroid carried across a handover
        StreamHoldRoutes.Register(); // T-0396 a grid held mid-stream to one client
        BroadcastChatRoutes.Register(); // SE-943 broadcast controller chat and the chat a node relays; SE-1261 chat events
        PanelTestRoutes.Register(); // SE-1133 maintenance panels open across a handover
        DriftTestRoutes.Register(); // SE-1152..1155 benign drift the round-trip gate rejected
        BotShipTestRoutes.Register(); // SE-1316 bot identities and a seated pilot for the bot ship cleanup
        UnitRespawnTestRoutes.Register(); // SE-2911 a respawn at a unit's medical room
        UnitLifecycleTestRoutes.Register(); // SE-2939 grids made by the game's own paths, and their units
        StayHomeDeclaration.Register(); // SE-3063 grids that stay in the home region
        PilotTestRoutes.Register(); // SE-3032 a ship of seats and who sits in them
        OverlapTestRoutes.Register(); // SE-3029 a seated body and rows of thin blocks for the takeover guard
        PitTestRoutes.Register(); // SE-3484 a pit, a floor and ships in it
        ArrivalTestRoutes.Register(); // SE-3526 a ship that flies into a hollow station
        IdentityListHold.Register(); // SE-2849 the identity list late at a starting node
        BlueprintTestRoutes.Register(); // T-0401 parked ship pastes (Visitor Ion) for the Add bench
        BlockCoverageHarness.Register(); // SE1-0163 one fixture per vanilla functional block type
        ContractConfirmHoldRoutes.Register();
        ContractRefuseKindRoutes.Register();
        ContractSettleRoutes.Register(); // SE-2209
        ContractTestRoutes.Register(); // SE1-0232 contract offers across handover and restart
        GridDeleteFaultRoutes.Register(); // #1295 a grid whose BeforeDelete throws in a cluster close
        CollisionFilterFaultRoutes.Register(); // SE-1491 a stale collision filter refresh left by a drain's close
        GlobalBytesRoutes.Register(); // SE-2947 bytes of global state sent, per subsystem
        CommandResponseDropRoutes.Register(); // #1271 World Authority answers lost on the way back
        RespawnFaultRoutes.Register(); // SE-3104 a node that is slow or dies while a dead player leaves it
        SettleTransitionHoldRoutes.Register(); // SE-2209 a slow transition after an async settlement was queued
        EarlyMirrorPassHarness.Register(); // SE-732 a member message sent before the world request
        GlobalSaveHoldRoutes.Register(); // #1270 a global save held before its registration
        AccountingClockHoldRoutes.Register(); // SE-2231 no accounting clock commits for a while
        PersistenceHeartbeatHoldRoutes.Register(); // SE-2503 the frame heartbeat held, the liveness one goes on
        NpcCensusRoutes.Register(); // #1354 the NPC census slot as mod-mes calls it, and a stand-in gap band
        GridCostRoutes.Register(); // SE-2483 the per-grid cost and bridge slots as the Octahedron plugin reads them
        MeteorRoutes.Register(); // #1381 a meteor probe and its carried lifetime
        BagTestRoutes.Register(); // SE-1313 inventory bags for the parallel staged build
        HandDrillTestRoutes.Register(); // SE-1940 a character holding a hand drill across a handover
        JumpTestRoutes.Register(); // SE-1871 a jump started on the server, no client
        OfflineTestRoutes.Register(); // SE-347 shared LoadRecovery apply/crash boundary and real production
        StaleMemberRoutes.Register(); // SE-1156 a member with no session, injected or through the leave-before-login race
        AccountingInterlockObserver.Register();
        GameThreadLoadRoutes.Register(); // SE-1134 real game-thread time: a busy node, a single hitch
        WaCommandBurstRoutes.Register(); // SE-1228 a node game thread waiting on WA commands back to back
        StorePaymentBurstRoutes.Register(); // SE-1883 store payments back to back on a node game thread
        RemoteWorkloadRoutes.Register(); // SE-2193 a remote node's WA and Registry calls under load
        StoreBulkBuyRoutes.Register(); // SE-1892 a bulk store purchase's item adds, per unit or batched
        ReputationBurstRoutes.Register(); // SE-1280 a MES-style burst of reputation writes in one frame
        EntitlementRoutes.Register(); // SE-1158 DLC and skin ownership as the game checks it
        SleepStatsRoutes.Register(); // SE-3029 what KeepAsleep costs the game thread
        AsleepTestRoutes.Register(); // SE-1272 Havok sleep state of grids across a handover
        AdminMenuRoutes.Register(); // SE-1596 the cluster-wide Alt-F10 Entity List and PCU tab
        MirrorTransitRoutes.Register(); // SE-1476 a member taken off a client between its export and its release
        HeapHoldRoutes.Register(); // SE-1615 managed heap held past the World Authority's wa.heapLimitMb
        AdminSyncRoutes.Register(); // SE-1596 Alt-F10 trash settings and admin weather changes made on a node
        HelmetTestRoutes.Register(); // SE-1976 the server's copy of a client's helmet
        VoxelFenceRoutes.Register(); // SE-2263 a grid in a fresh pit under a planet surface across a handover
        DroneHubRoutes.Register(); // SE-3363 a base with docked drones, projectors and welders
        VoxelFlipWatch.Register(); // SE-2849 the rock under a mining ship at a flip
        ModsRoutes.Register(); // SE-3168 what the mods of the live world keep of a ship
        DockWatchRoutes.Register(); // SE-3407 a docked ship in the first frames after a start
        FirstBuildRoutes.Register(); // SE-3335 a large base that loads and changes nodes
        RoomCopyRoutes.Register(); // SE-3460 oxygen of a ship that changes nodes during a room rebuild
        AntennaShipRoutes.Register(); // SE-3398 a large ship that took seconds to build
        BuildPhaseRoutes.Register(); // SE-2848
        ProjectorBaseRoutes.Register(); // SE-3377 a base with large blueprints that changes nodes
        PrunedRemovals.Register(); // SE-3200 what a client that leaves is told to remove
        KeepViewRoutes.Register(); // SE-3007 grids a client keeps over a change of its node
        ChangesRoutes.Register();
        ReplicationTraceRoutes.Register();
        DockHandoverRoutes.Register(); // SE-2432 docked, gear-locked and resting grids in a planet pit across a handover
        AntennaStationRoutes.Register(); // SE-2849 stations with powered antennas, many on one node
        AntennaLinkRoutes.Register(); // SE-3259 which grids a grid reaches over its antennas
        ScrubTimingRoutes.Register(); // SE-3259 what the scrub of closed objects costs
        PlacementHullRoutes.Register(); // SE-2906 / SE-3027 an empty armor hull in a block placement check
        AddAsyncResultRoute(); // SE-2096 the outcome of a route started with async=1
    }

    public static bool Dispatch(HttpListenerContext context, string path)
    {
        string method = context.Request.HttpMethod;
        foreach (
            (
                string Method,
                string Suffix,
                Action<HttpListenerContext, string> Handler
            ) route in Routes
        )
        {
            if (
                (route.Method == "*" || route.Method == method)
                && path.EndsWith(route.Suffix, StringComparison.OrdinalIgnoreCase)
            )
            {
                route.Handler(context, path);
                return true;
            }
        }
        return false;
    }

    // -- response and request helpers ---------------------------------------------------------

    // SE-2096: results of the routes started with async=1, by operation id, for GET /test-async-result?op=.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        string,
        object
    > AsyncResults = new();

    /// <summary>With <c>async=1</c> in the query: runs <paramref name="work"/> on a pool thread, answers 202 at
    /// once and keeps the outcome for <c>GET /test-async-result?op=</c>; false without the flag. A route that
    /// waits on the World Authority holds the node's one control listener otherwise, and every other request to
    /// the node with it.</summary>
    public static bool StartAsync(HttpListenerContext context, string op, Func<object> work)
    {
        if (context.Request.QueryString["async"] != "1")
            return false;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        System.Threading.Tasks.Task.Run(() =>
        {
            object outcome;
            try
            {
                outcome = new
                {
                    done = true,
                    result = work(),
                    ms = watch.ElapsedMilliseconds,
                };
            }
            catch (Exception error)
            {
                outcome = new
                {
                    done = true,
                    error = error.Message,
                    ms = watch.ElapsedMilliseconds,
                };
            }
            AsyncResults[op] = outcome;
        });
        Json(context, 202, new { op });
        return true;
    }

    private static void AddAsyncResultRoute() =>
        Add(
            "GET",
            "/test-async-result",
            context =>
                Json(
                    context,
                    200,
                    AsyncResults.TryRemove(Query(context, "op"), out object outcome)
                        ? outcome
                        : new { done = false }
                )
        );

    public static void Json(HttpListenerContext context, int status, object value)
    {
        Write(
            context,
            status,
            "application/json",
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value))
        );
    }

    public static void Text(HttpListenerContext context, int status, string text)
    {
        Write(context, status, "text/plain", Encoding.UTF8.GetBytes(text));
    }

    public static void Write(
        HttpListenerContext context,
        int status,
        string contentType,
        byte[] body
    )
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = contentType;
        context.Response.ContentLength64 = body.Length;
        context.Response.OutputStream.Write(body, 0, body.Length);
        context.Response.Close();
    }

    public static string Body(HttpListenerContext context)
    {
        using StreamReader reader = new StreamReader(context.Request.InputStream);
        return reader.ReadToEnd();
    }

    public static string Query(HttpListenerContext context, string name, string fallback = null)
    {
        return context.Request.QueryString[name]
            ?? fallback
            ?? throw new ArgumentException("Missing " + name + " query parameter");
    }

    public static double Double(HttpListenerContext context, string name)
    {
        return double.Parse(
            Query(context, name),
            System.Globalization.CultureInfo.InvariantCulture
        );
    }

    /// <summary>A non-zero integer query parameter, like the product's QueryLong.</summary>
    public static long Long(HttpListenerContext context, string name)
    {
        if (
            !long.TryParse(
                context.Request.QueryString[name],
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out long value
            )
            || value == 0
        )
            throw new ArgumentException("Invalid " + name + " query parameter");
        return value;
    }

    /// <summary>Run on the game thread through the control server's own dispatcher (30 s limit).</summary>
    public static T OnGameThread<T>(Func<T> action) => ClusterControlServer.Invoke(action);
}
