using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using ClusterPlugin;
using Sandbox.Game.Entities;
using Sandbox.Game.GameSystems.BankingAndCurrency;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2193 bench: what the World Authority and Registry round trips of a node on a remote host cost its game thread. For
/// `ms`, the node's game thread runs a steady player-like mix on a fixed schedule: balance changes and transfers between
/// two accounts, reputation changes and a faction setting, new NPC identities and one-block grids. It records each
/// operation's game-thread time, the frame times, the simulation speed, the game-thread cross-host waits
/// (<see cref="GameThreadWaits"/>) and the hitch breakdown, so a run with CLUSTER_TEST_LINK_DELAY_MS shows the delay
/// either on the game thread (wa.asyncCommands=false) or not at all.
/// </summary>
internal static class RemoteWorkloadRoutes
{
    private sealed class Op(string name, double everyMs, Func<bool> run)
    {
        public readonly string Name = name;
        public readonly double EveryMs = everyMs;
        public readonly Func<bool> Run = run;
        public readonly List<double> Times = new();
        public double Due;
        public int Succeeded,
            Failed,
            Threw;
    }

    private static readonly Stopwatch Watch = new();
    private static readonly List<double> Frames = new();
    private static readonly List<float> SimSpeeds = new();
    private static readonly List<long> Identities = new();
    private static readonly List<long> Grids = new();
    private static long m_payer,
        m_payee,
        m_ms,
        m_identity,
        m_faction,
        m_lastFrame;
    private static DateTime m_startedUtc;
    private static int m_change,
        m_transfers,
        m_reputation;
    private static Op[] m_ops;
    private static object m_result;

    public static void Register()
    {
        // POST /test-remote-workload?payerId=&payeeId=&ms= - from the next frame on, the mix for `ms`.
        TestRoutes.Add(
            "POST",
            "/test-remote-workload",
            context =>
            {
                long payer = TestRoutes.Long(context, "payerId");
                long payee = TestRoutes.Long(context, "payeeId");
                long ms = TestRoutes.Long(context, "ms");
                if (payer <= 0 || payee <= 0 || ms is <= 0 or > 300000)
                    throw new ArgumentOutOfRangeException("payerId, payeeId or ms");
                Volatile.Write(ref m_result, null);
                Interlocked.Exchange(ref m_payer, payer);
                Interlocked.Exchange(ref m_payee, payee);
                Interlocked.Exchange(ref m_ms, ms);
                Plugin.Log($"remote-workload armed payer={payer} payee={payee} ms={ms} (SE-2193)");
                TestRoutes.Json(
                    context,
                    200,
                    new
                    {
                        payer,
                        payee,
                        ms,
                    }
                );
            }
        );
        // GET /test-remote-workload - the last run's outcome; done=false while it runs.
        TestRoutes.Add(
            "GET",
            "/test-remote-workload",
            context =>
                TestRoutes.Json(context, 200, Volatile.Read(ref m_result) ?? new { done = false })
        );
        // SE-2200..2202: the game-thread cross-host waits since the last reset, by kind (POST resets).
        TestRoutes.Add(
            "GET",
            "/test-game-thread-waits",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    new { total = GameThreadWaits.Total, kinds = GameThreadWaits.Snapshot() }
                )
        );
        TestRoutes.Add(
            "POST",
            "/test-game-thread-waits",
            context =>
            {
                GameThreadWaits.Reset();
                TestRoutes.Json(context, 200, new { reset = true });
            }
        );
        // POST /test-accounting-clock-read - SE-2211: has the WA commit a fresh accounting clock sample now (the read an
        // offline freeze makes), from this node's handler thread. Its frame reaches the other nodes in their next
        // Registry heartbeat answer.
        TestRoutes.Add(
            "POST",
            "/test-accounting-clock-read",
            context =>
            {
                var (epoch, frame, generation, _) = AccountingClock.ReadFresh();
                TestRoutes.Json(
                    context,
                    200,
                    new
                    {
                        epoch,
                        frame,
                        generation,
                    }
                );
            }
        );
        // GET /test-remote-workload-check?identities=1,2&identityId=&factionId= - on any node: which of the identities
        // it knows and the identity's reputation with the faction, to compare the WA with the node that ran the mix.
        TestRoutes.Add(
            "GET",
            "/test-remote-workload-check",
            context =>
            {
                long[] ids = (context.Request.QueryString["identities"] ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(long.Parse)
                    .ToArray();
                // Both optional: without them only the identities and accounts are counted.
                long.TryParse(context.Request.QueryString["identityId"], out long identity);
                long.TryParse(context.Request.QueryString["factionId"], out long faction);
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        (object)
                            new
                            {
                                known = ids.Count(id =>
                                    MySession.Static.Players.TryGetIdentity(id) != null
                                ),
                                accounts = ids.Count(id =>
                                    MyBankingSystem.Static.TryGetAccountInfo(id, out _)
                                ),
                                reputation = identity == 0 || faction == 0
                                    ? 0
                                    : MySession
                                        .Static.Factions.GetRelationBetweenPlayerAndFaction(
                                            identity,
                                            faction
                                        )
                                        .Item2,
                            }
                    )
                );
            }
        );
    }

    private static Op[] Mix(long payer, long payee) =>
        new[]
        {
            // A balance change: alternately a debit and a credit of 1 SC, so the payer ends where it started or 1 lower.
            new Op(
                "bank-change",
                100,
                () =>
                {
                    bool debit = m_change++ % 2 == 0;
                    return MyBankingSystem.ChangeBalance(payer, debit ? -1 : 1);
                }
            ),
            // A player-to-player transfer, as vanilla's Transfer_Internal settles one.
            new Op(
                "bank-transfer",
                100,
                () =>
                {
                    bool done = MyBankingSystemSeams.ClusterTransfer(payer, payee, 1) == true;
                    if (done)
                        m_transfers++;
                    return done;
                }
            ),
            new Op(
                "reputation",
                250,
                () =>
                {
                    bool done = MySession.Static.Factions.AddFactionPlayerReputation(
                        m_identity,
                        m_faction,
                        1,
                        ReputationChangeReason.Contract,
                        propagate: false
                    );
                    if (done)
                        m_reputation++;
                    return done;
                }
            ),
            new Op(
                "faction-setting",
                2000,
                () =>
                {
                    var faction = (MyFaction)MySession.Static.Factions.TryGetFactionById(m_faction);
                    faction.AcceptHumans = !faction.AcceptHumans;
                    return true;
                }
            ),
            new Op(
                "identity",
                1000,
                () =>
                {
                    MyIdentity identity = MySession.Static.Players.CreateNewNpcIdentity(
                        "se2193-" + Identities.Count
                    );
                    Identities.Add(identity.IdentityId);
                    return identity.IdentityId != 0;
                }
            ),
            new Op(
                "block",
                1000,
                () =>
                {
                    MyEntity grid = SpawnBlock(
                        new Vector3D(-60000 - Grids.Count * 50, 30000, 30000)
                    );
                    Grids.Add(grid.EntityId);
                    return true;
                }
            ),
        };

    public static void Update()
    {
        long ms = Interlocked.Read(ref m_ms);
        if (ms <= 0)
            return;
        double now = Watch.Elapsed.TotalMilliseconds;
        if (!Watch.IsRunning)
        {
            Start();
            return;
        }
        Frames.Add(now - m_lastFrame);
        m_lastFrame = (long)now;
        SimSpeeds.Add(Sync.ServerSimulationRatio);
        foreach (Op op in m_ops)
        {
            if (now < op.Due)
                continue;
            op.Due = now + op.EveryMs;
            long started = Stopwatch.GetTimestamp();
            try
            {
                if (op.Run())
                    op.Succeeded++;
                else
                    op.Failed++;
            }
            catch (Exception exception)
            {
                op.Threw++;
                if (op.Threw <= 3)
                    Plugin.Log($"remote-workload {op.Name} threw: {exception.Message} (SE-2193)");
            }
            op.Times.Add(Ms(Stopwatch.GetTimestamp() - started));
        }
        if (now < ms)
            return;
        Finish();
    }

    private static void Start()
    {
        long payer = Interlocked.Read(ref m_payer);
        long payee = Interlocked.Read(ref m_payee);
        Frames.Clear();
        SimSpeeds.Clear();
        Identities.Clear();
        Grids.Clear();
        m_change = m_transfers = m_reputation = 0;
        // The reputation subject: an identity of its own, made before the clock starts, and the first NPC faction.
        m_identity = MySession.Static.Players.CreateNewNpcIdentity("se2193-subject").IdentityId;
        m_faction = MySession
            .Static.Factions.Select(pair => pair.Value)
            .Where(faction => faction.IsEveryoneNpc())
            .OrderBy(faction => faction.FactionId)
            .First()
            .FactionId;
        m_ops = Mix(payer, payee);
        GameThreadWaits.Reset();
        m_startedUtc = DateTime.UtcNow;
        Watch.Restart();
        m_lastFrame = 0;
    }

    private static void Finish()
    {
        Watch.Reset();
        Interlocked.Exchange(ref m_ms, 0);
        foreach (long grid in Grids)
            if (MyEntities.TryGetEntityById(grid, out MyEntity entity))
                entity.Close();
        static double Percentile(IReadOnlyList<double> values, double p)
        {
            if (values.Count == 0)
                return 0;
            double[] sorted = values.OrderBy(x => x).ToArray();
            return Math.Round(sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))], 2);
        }
        var result = new
        {
            done = true,
            frames = Frames.Count,
            frameP50Ms = Percentile(Frames, 0.5),
            frameP99Ms = Percentile(Frames, 0.99),
            frameMaxMs = Math.Round(Frames.DefaultIfEmpty(0).Max(), 1),
            framesOver100Ms = Frames.Count(x => x > 100),
            simSpeedMean = Math.Round(SimSpeeds.DefaultIfEmpty(0).Average(), 3),
            simSpeedMin = Math.Round(SimSpeeds.DefaultIfEmpty(0).Min(), 3),
            ops = m_ops.ToDictionary(
                op => op.Name,
                op =>
                    (object)
                        new
                        {
                            count = op.Times.Count,
                            succeeded = op.Succeeded,
                            failed = op.Failed,
                            threw = op.Threw,
                            p50Ms = Percentile(op.Times, 0.5),
                            p90Ms = Percentile(op.Times, 0.9),
                            maxMs = Math.Round(op.Times.DefaultIfEmpty(0).Max(), 2),
                            totalMs = Math.Round(op.Times.Sum(), 1),
                        }
            ),
            changes = m_change,
            transfers = m_transfers,
            reputation = m_reputation,
            identity = m_identity,
            faction = m_faction,
            identities = Identities.ToArray(),
            gameThreadWaits = GameThreadWaits.Snapshot(),
            gameThreadWaitCount = GameThreadWaits.Total,
            hitches = HitchRecorder.Snapshot(m_startedUtc).Length,
            hitchMaxMs = Math.Round(
                HitchRecorder.Snapshot(m_startedUtc).Select(h => h.Ms).DefaultIfEmpty(0).Max(),
                1
            ),
            startedUtc = m_startedUtc.ToString("O"),
            outboxDepth = WaOutbox.Depth,
            asyncCommands = ClusterConfig.GetBool("wa.asyncCommands"),
            linkDelayMs = TestLinkDelay.Milliseconds,
        };
        Volatile.Write(ref m_result, result);
        Plugin.Log(
            $"remote-workload done {System.Text.Json.JsonSerializer.Serialize(result)} (SE-2193)"
        );
    }

    private static MyEntity SpawnBlock(Vector3D position)
    {
        var grid = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        grid.GridSizeEnum = MyCubeSize.Small;
        grid.IsStatic = false;
        grid.CreatePhysics = true;
        grid.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
        grid.PositionAndOrientation = new MyPositionAndOrientation(
            position,
            Vector3D.Forward,
            Vector3D.Up
        );
        grid.DisplayName = "se2193-workload";
        var block = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeBlock>(
            "SmallBlockArmorBlock"
        );
        block.Min = new SerializableVector3I(0, 0, 0);
        grid.CubeBlocks.Add(block);
        return MyEntities.CreateFromObjectBuilderAndAdd(grid, fadeIn: false)
            ?? throw new InvalidOperationException("Could not spawn the workload block");
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
}
