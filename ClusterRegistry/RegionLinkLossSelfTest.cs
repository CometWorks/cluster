namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2197 (Plan/MultiRegion.md §11) on a fake clock, a 10 s lease TTL and a 30 s window: m1 on the main host, r1 and
    /// r2 on region host eu1. A cut shorter than the window loses nothing; a longer one declares the region nodes Dead,
    /// frees their partitions for recovery and fences a late heartbeat; a flapping link continues its first window; a
    /// handover in flight when the link goes is aborted and a new one is refused; one node of a host failing alone is not
    /// a link loss; and the replica queue keeps a copy of a region save on a main host.
    /// </summary>
    private static void TestRegionLinkLoss()
    {
        const string S = "region-link-loss";
        TimeSpan ttl = TimeSpan.FromSeconds(10);
        TextWriter console = Console.Out;
        var log = new StringWriter();
        Console.SetOut(log);
        try
        {
            Scenario(
                (registry, advance, m1, r1, r2, beat) =>
                {
                    advance(15); // r1 and r2 silent for 15 s: past the TTL, inside the window
                    beat(m1);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        Active(registry, "r1") && Active(registry, "r2"),
                        S,
                        "short cut: region nodes stay Active inside the window"
                    );
                    MultiHostCheck(
                        Owner(registry, 7) == "r1" && Owner(registry, 8) == "r2",
                        S,
                        "short cut: the region partitions keep their owners"
                    );
                    MultiHostCheck(
                        registry.LapsedHeldNodes().Order().SequenceEqual(["r1", "r2"]),
                        S,
                        "short cut: the region nodes are held, so no automatic handover touches them"
                    );
                    MultiHostCheck(
                        registry.LinkLossPause() == "link-loss eu1",
                        S,
                        "short cut: balancing paused: " + registry.LinkLossPause()
                    );
                    RegionLinkState held = registry.LinkLossStatus().Single();
                    MultiHostCheck(
                        held is { Host: "eu1", State: "held", HoldSecondsLeft: 25 },
                        S,
                        "short cut: status held with 25 s left: " + held
                    );
                    MultiHostCheck(
                        registry.LinkLossHoldAt("r1-ep") == TimeSpan.FromSeconds(30),
                        S,
                        "short cut: the Gateway holds a held region node's clients"
                    );
                    MultiHostCheck(
                        Refused(() => Handover(registry, "h-in", 9, m1, r1)),
                        S,
                        "short cut: a handover into a held region node is refused"
                    );
                    advance(10); // 25 s silent: the link comes back, r1 first
                    beat(m1);
                    beat(r1);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        Active(registry, "r2") && Owner(registry, 8) == "r2",
                        S,
                        "return: a node not heard yet keeps its lease while the first one is back"
                    );
                    advance(2);
                    beat(m1);
                    beat(r1);
                    beat(r2);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        registry.LinkLossStatus().Single().State == "up"
                            && Owner(registry, 7) == "r1"
                            && Owner(registry, 8) == "r2"
                            && registry.LapsedHeldNodes().Count == 0,
                        S,
                        "return inside the window: up, owners kept, nothing held"
                    );
                    MultiHostCheck(
                        registry.LinkLossPause()?.Contains("quiet") == true,
                        S,
                        "return: balancing stays paused for the quiet"
                    );
                    for (int i = 0; i < 31; i += 5) // every node heartbeats through the quiet (SE-2343)
                    {
                        advance(Math.Min(5, 31 - i));
                        beat(r1);
                        beat(r2);
                    }
                    MultiHostCheck(
                        registry.LinkLossPause() == null,
                        S,
                        "return: balancing resumes after 30 s of quiet"
                    );
                    MultiHostCheck(
                        !log.ToString().Contains("declared Dead"),
                        S,
                        "short cut: no node declared Dead"
                    );
                }
            );

            Scenario(
                (registry, advance, m1, r1, r2, beat) =>
                {
                    // SE-2199 (v-ll3 on the two-machine bed): the window closed on the region node's own heartbeat,
                    // which carries no partitions, and the lease sweep ran in the same second, before the node's
                    // partition heartbeat. Its partitions had lapsed 17 s before, inside the window, and expired: the
                    // player's partition went to another node while the player stayed on the first.
                    advance(25);
                    beat(m1);
                    registry.ExpireLeases();
                    registry.Heartbeat(r1.Node, r1.Epoch, []);
                    registry.Heartbeat(r2.Node, r2.Epoch, []);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        Owner(registry, 7) == "r1" && Owner(registry, 8) == "r2",
                        S,
                        "return: partitions that lapsed in the window wait a TTL for their node's partition heartbeat"
                    );
                    advance(1);
                    beat(r1);
                    beat(r2);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        Owner(registry, 7) == "r1" && Owner(registry, 8) == "r2",
                        S,
                        "return: the partition heartbeat renews them"
                    );
                    // A partition its node stops reporting expires as before: its lease plus one TTL of grace.
                    for (int i = 0; i < 5; i++)
                    {
                        advance(5);
                        beat(m1);
                        registry.Heartbeat(r1.Node, r1.Epoch, []);
                        beat(r2);
                    }
                    registry.ExpireLeases();
                    MultiHostCheck(
                        Owner(registry, 7) != "r1",
                        S,
                        "return: a partition its node no longer reports expires after the grace"
                    );
                }
            );

            Scenario(
                (registry, advance, m1, r1, r2, beat) =>
                {
                    for (int i = 0; i < 4; i++) // 40 s silent: lapsed at 10 s, the 30 s window runs out at 40 s
                    {
                        advance(10);
                        beat(m1);
                        registry.ExpireLeases();
                    }
                    advance(1);
                    beat(m1);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        !Active(registry, "r1") && !Active(registry, "r2"),
                        S,
                        "long cut: the region nodes are Dead after the window"
                    );
                    MultiHostCheck(
                        registry.DiedOfLinkLoss(r1.Node, r1.Epoch)
                            && registry.DiedOfLinkLoss(r2.Node, r2.Epoch)
                            && !registry.DiedOfLinkLoss(m1.Node, m1.Epoch),
                        S,
                        "long cut: the region nodes are recorded as lost to the link, not as failed (SE-2235)"
                    );
                    MultiHostCheck(
                        Owner(registry, 7) != "r1" && Owner(registry, 8) != "r2",
                        S,
                        $"long cut: their partitions are released for recovery ({Owner(registry, 7)}, {Owner(registry, 8)})"
                    );
                    MultiHostCheck(
                        registry.LinkLossStatus().Single().State == "lost",
                        S,
                        "long cut: status lost"
                    );
                    MultiHostCheck(
                        registry.LinkLossHoldAt("r1-ep") == null,
                        S,
                        "long cut: the Gateway stops holding a Dead region node's clients"
                    );
                    MultiHostCheck(
                        Refused(() => beat(r1)),
                        S,
                        "long cut: a late heartbeat of a region node is refused, so it fences"
                    );
                    NodeRegistration r3 = registry.RegisterNode(
                        Join("r3", "r3-ep", Guid.NewGuid()) with
                        {
                            Host = "eu1",
                        }
                    );
                    beat(r3);
                    MultiHostCheck(
                        registry.LinkLossStatus().Single().State == "up",
                        S,
                        "long cut: a fresh node of the host heartbeating closes the window"
                    );
                }
            );

            Scenario(
                (registry, advance, m1, r1, r2, beat) =>
                {
                    // Flapping: lapsed at 10 s (window to 40 s); one heartbeat at 20 s; lapsed again at 30 s, inside the
                    // quiet: the window continues from 10 s instead of starting over, and runs out at 40 s.
                    advance(10);
                    beat(m1);
                    registry.ExpireLeases();
                    advance(10);
                    beat(m1);
                    beat(r1);
                    beat(r2);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        registry.LinkLossStatus().Single().State == "up",
                        S,
                        "flap: up after the heartbeat"
                    );
                    advance(10);
                    beat(m1);
                    registry.ExpireLeases();
                    RegionLinkState again = registry.LinkLossStatus().Single();
                    MultiHostCheck(
                        again is { State: "held", HoldSecondsLeft: 10 },
                        S,
                        "flap: the second cut continues the first window: " + again
                    );
                    advance(11);
                    beat(m1);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        !Active(registry, "r1"),
                        S,
                        "flap: the window ran out 30 s after the first cut"
                    );
                    // SE-2364: the region relay's hold counts on one clock with the window. Lost at 3 s, back at 20 s,
                    // lost again at 33 s (within the 30 s quiet): it continues from 3 s and ends at 33 s, not before the
                    // Registry declares the region nodes Dead (41 s here) plus a fresh 30 s.
                    long T(double seconds) => TimeSpan.FromSeconds(seconds).Ticks;
                    long since = ClusterPlugin.LinkLossHold.Start(T(33), T(20), T(3));
                    MultiHostCheck(
                        since == T(3) && since + T(30) <= T(41),
                        S,
                        "flap: the relay's hold continues from its first loss and ends by the window's end: "
                            + TimeSpan.FromTicks(since).TotalSeconds
                    );
                    MultiHostCheck(
                        ClusterPlugin.LinkLossHold.Start(T(51), T(20), T(3)) == T(51)
                            && ClusterPlugin.LinkLossHold.Start(T(23), 0, 0) == T(23),
                        S,
                        "flap: a loss after the quiet, or without an earlier hold, starts a fresh hold"
                    );
                }
            );

            Scenario(
                (registry, advance, m1, r1, r2, beat) =>
                {
                    // SE-2365: the Gateway's held-source cap asks LinkLossHolds before it declares a target Dead.
                    MultiHostCheck(
                        !registry.LinkLossHolds(r1.Node, r1.Epoch),
                        S,
                        "cap: a heartbeating region node is not held by a window (the cap may declare it Dead)"
                    );
                    advance(15);
                    beat(m1);
                    MultiHostCheck(
                        registry.LinkLossHolds(r1.Node, r1.Epoch)
                            && registry.LinkLossHolds(r2.Node, r2.Epoch)
                            && !registry.LinkLossHolds(m1.Node, m1.Epoch)
                            && !registry.LinkLossHolds(r1.Node, r1.Epoch + 1),
                        S,
                        "cap: inside the window the region nodes are held, the main node and another epoch are not"
                    );
                    registry.ExpireLeases();
                    MultiHostCheck(
                        Active(registry, "r1")
                            && registry.LinkLossStatus().Single().State == "held",
                        S,
                        "cap: the window still holds r1 when the cap would have fired"
                    );
                    advance(26); // the window opened at 10 s and ran out at 40 s
                    beat(m1);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        !registry.LinkLossHolds(r1.Node, r1.Epoch) && !Active(registry, "r1"),
                        S,
                        "cap: the window's end declares r1 Dead; then the cap's pass aborts and thaws"
                    );
                }
            );

            Scenario(
                (registry, advance, m1, r1, r2, beat) =>
                {
                    // A cross-host handover r1 -> m1 is in flight when the link goes. The Gateway cannot reach the
                    // source, so it aborts; the partition stays on r1, held; nothing new may start; the return resumes.
                    PartitionOwnership seven = registry.GetPartitionOwner(7);
                    registry.Begin(
                        "h-cut",
                        7,
                        r1.Node,
                        r1.Epoch,
                        seven.Generation,
                        m1.Node,
                        m1.Epoch
                    );
                    advance(15);
                    beat(m1);
                    registry.ExpireLeases();
                    registry.Abort("h-cut");
                    MultiHostCheck(
                        Owner(registry, 7) == "r1"
                            && registry.GetPartitionOwner(7).Generation == seven.Generation,
                        S,
                        "cut during handover: the aborted transfer leaves the partition on r1"
                    );
                    MultiHostCheck(
                        Refused(() => Handover(registry, "h-again", 7, r1, m1)),
                        S,
                        "cut during handover: a new handover out of the held node is refused"
                    );
                    advance(5);
                    beat(m1);
                    beat(r1);
                    beat(r2);
                    registry.ExpireLeases();
                    Handover(registry, "h-after", 7, r1, m1);
                    MultiHostCheck(
                        Active(registry, "r1"),
                        S,
                        "cut during handover: after the return the handover can begin again"
                    );
                }
            );

            Scenario(
                (registry, advance, m1, r1, r2, beat) =>
                {
                    // The cut on the bench (P2-LINK-LOSS run 1): r2 heartbeated 2 s after r1, so r1's lease lapses while
                    // r2's still runs. The host is silent all the same; r1 must be held, not declared Dead.
                    advance(2);
                    beat(m1);
                    beat(r2);
                    advance(1);
                    // r2's own heartbeat without its partitions, as the node's runtime heartbeat sends it: its node
                    // lease runs 1 s past its partition lease.
                    registry.Heartbeat(r2.Node, r2.Epoch, []);
                    advance(7.5); // r1 lapsed 0.5 s ago; r2's partition lease 0.5 s ago, its node lease has 2.5 s left
                    beat(m1);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        Active(registry, "r1")
                            && Owner(registry, 7) == "r1"
                            && registry.LinkLossStatus().Single().State == "held",
                        S,
                        "staggered cut: the first node to lapse is held"
                    );
                    MultiHostCheck(
                        Owner(registry, 8) == "r2",
                        S,
                        "staggered cut: a partition lease that lapses before its node's is kept"
                    );
                    advance(3);
                    beat(m1);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        Active(registry, "r2") && Owner(registry, 8) == "r2",
                        S,
                        "staggered cut: once r2 lapses too, the window holds its partition"
                    );
                }
            );

            Scenario(
                (registry, advance, m1, r1, r2, beat) =>
                {
                    // SE-2508 (LINK-HOLD on 0.3.64): r1, the import target, went silent with the cut; r2 got a
                    // heartbeat through 6 s later. r1 lapses while r2 was heard in the last half TTL. It used to be
                    // declared Dead there, before the window could open.
                    int mark = log.ToString().Length;
                    advance(6);
                    beat(m1);
                    beat(r2);
                    advance(4); // r1 lapses now
                    beat(m1);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        Active(registry, "r1") && Owner(registry, 7) == "r1",
                        S,
                        "early lapse: r1 waits for the window while r2 was heard"
                    );
                    advance(1.5); // r2 silent for 5.5 s: the window opens, from r1's lapse
                    beat(m1);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        Active(registry, "r1")
                            && Owner(registry, 7) == "r1"
                            && registry.LinkLossStatus().Single()
                                is { State: "held", HoldSecondsLeft: 28.5 },
                        S,
                        "early lapse: the window opens and counts from r1's lapse: "
                            + registry.LinkLossStatus().Single()
                    );
                    advance(10); // r2 lapses too, inside the window
                    beat(m1);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        Active(registry, "r1")
                            && Active(registry, "r2")
                            && Owner(registry, 7) == "r1"
                            && Owner(registry, 8) == "r2",
                        S,
                        "early lapse: both region nodes are held"
                    );
                    advance(5);
                    beat(m1);
                    beat(r1);
                    beat(r2);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        registry.LinkLossStatus().Single().State == "up"
                            && Owner(registry, 7) == "r1"
                            && Owner(registry, 8) == "r2"
                            && !log.ToString()[mark..].Contains("declared Dead"),
                        S,
                        "early lapse: the return keeps both, nobody declared Dead"
                    );
                }
            );

            Scenario(
                (registry, advance, m1, r1, r2, beat) =>
                {
                    // r2 heartbeats, r1 does not: a node failure, not a link loss. r1 waits one TTL past its lapse
                    // for a window that does not come (SE-2508), then goes Dead.
                    for (int i = 0; i < 2; i++)
                    {
                        advance(5.5);
                        beat(m1);
                        beat(r2);
                        registry.ExpireLeases();
                    }
                    MultiHostCheck(
                        Active(registry, "r1") && Owner(registry, 7) == "r1",
                        S,
                        "one silent node of a live host: it waits one TTL past its lapse (SE-2508)"
                    );
                    for (int i = 0; i < 2; i++)
                    {
                        advance(5);
                        beat(m1);
                        beat(r2);
                        registry.ExpireLeases();
                    }
                    MultiHostCheck(
                        !Active(registry, "r1")
                            && Active(registry, "r2")
                            && registry.LinkLossStatus().Single().State == "up",
                        S,
                        "one silent node of a live host: Dead a TTL after its lapse, no window"
                    );
                    MultiHostCheck(
                        !registry.DiedOfLinkLoss(r1.Node, r1.Epoch),
                        S,
                        "one silent node of a live host: its death is its own, not the link's (SE-2235)"
                    );
                }
            );

            Scenario(
                (registry, advance, m1, r1, r2, beat) =>
                {
                    // SE-2503 (0.3.63 live world): a cut longer than the 90 s simulation stall, inside a 300 s window.
                    // On the return r1's liveness heartbeat (no frame) came first and renewed its lease, the lease
                    // sweep ran before its persistence heartbeat, and with the lease live the window held nothing:
                    // the sweep read the cut as a 95 s game-thread stall and declared r1 Dead.
                    registry.RegionLinkHosts = new Dictionary<string, double> { ["eu1"] = 300 };
                    void Frame(NodeRegistration node, long frame) =>
                        registry.Heartbeat(
                            node.Node,
                            node.Epoch,
                            [
                                .. registry
                                    .Partitions()
                                    .Where(x => x.Node == node.Node && x.Epoch == node.Epoch)
                                    .Select(x => new PartitionVersion(x.Partition, x.Generation)),
                            ],
                            simulationFrame: frame
                        );
                    Frame(r1, 1);
                    Frame(r2, 1);
                    for (int i = 0; i < 19; i++)
                    {
                        advance(5);
                        beat(m1);
                        registry.ExpireLeases();
                    }
                    MultiHostCheck(
                        Active(registry, "r1")
                            && registry.LinkLossStatus().Single().State == "held",
                        S,
                        "stall-length cut: held inside the window"
                    );
                    registry.Heartbeat(r1.Node, r1.Epoch, [], liveness: true);
                    registry.ExpireLeases();
                    Frame(r2, 2);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        Active(registry, "r1") && Owner(registry, 7) == "r1",
                        S,
                        "stall-length cut: a liveness heartbeat first on the return does not make the cut a stall"
                    );
                    MultiHostCheck(
                        Active(registry, "r2") && Owner(registry, 8) == "r2",
                        S,
                        "stall-length cut: a persistence heartbeat first keeps its node as before"
                    );
                }
            );

            Scenario(
                (registry, advance, m1, r1, r2, beat) =>
                {
                    // SE-2417, first route: the relay's hold ends before the window's. The cut starts at 0 s, the
                    // relay notices it at 3 s, the leases lapse at 10 s (window to 40 s). The relay's hold ends at
                    // 33 s and its players rejoin; the link is back at 36 s, inside the window ("nothing lost").
                    TimeSpan slack = TimeSpan.FromSeconds(10);
                    MultiHostCheck(
                        registry.LinkLossContinuation("eu1", slack) == null,
                        S,
                        "ended hold: no window yet, a cut opens a fresh one"
                    );
                    advance(15);
                    beat(m1);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        registry.LinkLossContinuation("eu1", slack) == null,
                        S,
                        "ended hold: no continuation while the window is open"
                    );
                    advance(21);
                    beat(m1);
                    beat(r1);
                    beat(r2);
                    registry.ExpireLeases();
                    RegionLinkState back = registry.LinkLossStatus().Single();
                    var continuation = registry.LinkLossContinuation("eu1", slack);
                    MultiHostCheck(
                        back is { State: "up", Opened: { } opened, Resumed: { } resumed }
                            && continuation
                                == (
                                    resumed + TimeSpan.FromSeconds(40),
                                    opened + TimeSpan.FromSeconds(30)
                                ),
                        S,
                        "ended hold: after the return a cut would continue the window, which ends at 40 s: "
                            + continuation
                    );
                    // A second cut at 37 s; the relay notices it at 40 s. Its own hold ended at 33 s, so on its own
                    // clock it starts a fresh one, to 70 s. The window continues and is over at once when the leases
                    // lapse at 46 s.
                    advance(4);
                    long T(DateTimeOffset at) => at.UtcTicks;
                    DateTimeOffset relayLoss = back.Resumed!.Value + TimeSpan.FromSeconds(4);
                    long own =
                        ClusterPlugin.LinkLossHold.Start(T(relayLoss), 0, 0)
                        + TimeSpan.FromSeconds(30).Ticks;
                    var atLoss = registry.LinkLossContinuation("eu1", slack);
                    advance(7);
                    beat(m1);
                    registry.ExpireLeases();
                    DateTimeOffset dead = relayLoss + TimeSpan.FromSeconds(7);
                    MultiHostCheck(
                        !Active(registry, "r1") && !Active(registry, "r2"),
                        S,
                        "ended hold: the continued window declares the region nodes Dead when the leases lapse"
                    );
                    MultiHostCheck(
                        own > T(dead),
                        S,
                        "ended hold: the relay's own fresh hold would keep its players past that (the defect)"
                    );
                    MultiHostCheck(
                        atLoss is { } window
                            && relayLoss < window.Before
                            && window.Ends - DirectGateway.ContinuedHoldLead <= dead,
                        S,
                        "ended hold: the relay's loss continues the window, so its hold ends by the window's end, "
                            + "before the Dead declaration"
                    );
                }
            );

            Scenario(
                (registry, advance, m1, r1, r2, beat) =>
                {
                    // SE-2509 (LINK-STALL on 0.3.65): one liveness heartbeat of r1 got through 11 s into a 100 s cut.
                    // It used up the once-per-90-s forgiveness, and on the return the liveness heartbeat, without a
                    // frame, was not forgiven; the sweep declared r1 Dead before its persistence heartbeat came. Since
                    // SE-2509 the liveness heartbeat carries the frame, so every heartbeat shows the game thread moved.
                    registry.RegionLinkHosts = new Dictionary<string, double> { ["eu1"] = 300 };
                    void Live(NodeRegistration node, long frame) =>
                        registry.Heartbeat(
                            node.Node,
                            node.Epoch,
                            [],
                            simulationFrame: frame,
                            liveness: true
                        );
                    Live(r1, 1);
                    Live(r2, 1);
                    void Cut(int seconds)
                    {
                        for (int i = 0; i < seconds; i++)
                        {
                            advance(1);
                            beat(m1);
                            registry.ExpireLeases();
                        }
                    }
                    Cut(11);
                    Live(r1, 2); // the one that leaks through
                    registry.ExpireLeases();
                    Cut(89);
                    Live(r1, 3); // the return: liveness first, the persistence heartbeat 8 s later
                    Live(r2, 3);
                    for (int i = 0; i < 8; i++)
                    {
                        advance(1);
                        beat(m1);
                        Live(r1, 4 + i);
                        Live(r2, 4 + i);
                        registry.ExpireLeases();
                    }
                    MultiHostCheck(
                        Active(registry, "r1")
                            && Active(registry, "r2")
                            && Owner(registry, 7) == "r1"
                            && Owner(registry, 8) == "r2",
                        S,
                        "leaked heartbeat: liveness heartbeats with a frame keep both region nodes through the return"
                    );
                }
            );

            Scenario(
                (registry, advance, m1, r1, r2, beat) =>
                {
                    // SE-2417, second route: both region nodes restart together while the link is up, so the window
                    // opens (10 s) without any relay hold. They are back at 20 s; a cut at 25 s continues the window,
                    // which ends at 40 s. The relay, which never held, would start a fresh 30 s hold at 28 s.
                    TimeSpan slack = TimeSpan.FromSeconds(10);
                    advance(15);
                    beat(m1);
                    registry.ExpireLeases();
                    advance(5);
                    beat(m1);
                    beat(r1);
                    beat(r2);
                    registry.ExpireLeases();
                    RegionLinkState back = registry.LinkLossStatus().Single();
                    advance(8);
                    var atLoss = registry.LinkLossContinuation("eu1", slack);
                    MultiHostCheck(
                        atLoss is { } window
                            && window.Ends == back.Opened!.Value + TimeSpan.FromSeconds(30)
                            && window.Before > back.Resumed!.Value + TimeSpan.FromSeconds(8),
                        S,
                        "restart window: a cut 8 s after the return continues the window that opened without a cut"
                    );
                    advance(3);
                    beat(m1);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        registry.LinkLossStatus().Single().State == "held",
                        S,
                        "restart window: the lapse at 30 s continues the window from 10 s"
                    );
                    advance(10);
                    beat(m1);
                    registry.ExpireLeases();
                    MultiHostCheck(
                        !Active(registry, "r1"),
                        S,
                        "restart window: the continued window runs out at 40 s, 12 s after the relay's loss, so a "
                            + "fresh 30 s relay hold would outlive the region nodes by 18 s; the continuation ends it by 35 s"
                    );
                }
            );

            Scenario(
                (registry, advance, m1, r1, r2, beat) =>
                {
                    // SE-2417: the quiet (30 s) plus the relay's IPC timeout (the slack, 10 s) after a return, a cut
                    // opens a fresh window, and the relay's own hold counts again.
                    TimeSpan slack = TimeSpan.FromSeconds(10);
                    advance(15);
                    beat(m1);
                    registry.ExpireLeases();
                    advance(5);
                    beat(m1);
                    beat(r1);
                    beat(r2);
                    for (int i = 0; i < 4; i++)
                    {
                        advance(9.9);
                        beat(m1);
                        beat(r1);
                        beat(r2);
                    }
                    MultiHostCheck(
                        registry.LinkLossContinuation("eu1", slack) != null,
                        S,
                        "quiet: 39.6 s after the return a cut still continues the window (quiet plus slack)"
                    );
                    advance(0.5);
                    MultiHostCheck(
                        registry.LinkLossContinuation("eu1", slack) == null,
                        S,
                        "quiet: 40.1 s after the return it does not"
                    );
                }
            );

            Scenario(
                (registry, advance, m1, r1, r2, beat) =>
                {
                    // SE-2514 (live world on 0.3.67): offline partitions whose save copies were all on the region host
                    // were reported "stranded" 18 s into a 90 s window. The window holds the region nodes' partitions,
                    // but their leases lapse, so the copies counted as unusable until the return, and the alarm then
                    // cleared without a word.
                    registry.RegionLinkHosts = new Dictionary<string, double> { ["eu1"] = 300 };
                    int mark = log.ToString().Length;
                    string Said() => log.ToString()[mark..];
                    PartitionOwnership ten = registry.ClaimPartition(10, r1.Node, r1.Epoch, 0);
                    registry.RegisterSave(
                        new SaveId(10, ten.Generation, 1),
                        r1.Node,
                        r1.Epoch,
                        SaveKind.Final,
                        1,
                        "hash",
                        2,
                        "r1/save",
                        "http://r1/control"
                    );
                    registry.ReleasePartition(10, r1.Node, r1.Epoch, ten.Generation);
                    void Run(int seconds, bool region)
                    {
                        for (int i = 0; i < seconds; i++)
                        {
                            advance(1);
                            beat(m1);
                            if (region)
                            {
                                beat(r1);
                                beat(r2);
                            }
                            registry.ExpireLeases();
                        }
                    }
                    Run(360, true); // offline for six minutes, past the five-minute grace, its copy on r1
                    MultiHostCheck(
                        !Said().Contains("partition 10 is stranded"),
                        S,
                        "stranded alarm: an offline partition with a live holder is not stranded"
                    );
                    Run(90, false); // a 90 s cut inside the 300 s window
                    MultiHostCheck(
                        registry.LinkLossStatus().Single().State == "held",
                        S,
                        "stranded alarm: the window holds during the cut"
                    );
                    MultiHostCheck(
                        !Said().Contains("partition 10 is stranded"),
                        S,
                        "stranded alarm: a copy on a held region host is pending, not stranded: "
                            + Said()
                    );
                    Run(5, true);
                    MultiHostCheck(
                        registry.LinkLossStatus().Single().State == "up"
                            && !Said().Contains("stranded"),
                        S,
                        "stranded alarm: after the return nothing was reported or cleared"
                    );
                    Run(60, true);
                    Run(320, false); // a cut the window does not outlast: r1 is declared Dead
                    MultiHostCheck(
                        !Active(registry, "r1") && Said().Contains("partition 10 is stranded"),
                        S,
                        "stranded alarm: once the window runs out and the holder is Dead, the alarm is real"
                    );
                }
            );
        }
        finally
        {
            Console.SetOut(console);
        }
        TestRegionLinkLossReplica();
        TestRegionLinkLossLeak();
        TestRegionLinkLossRestart();
        TestRegionLinkLossCrash();
        Console.WriteLine($"self-test section {S}: OK");

        void Scenario(
            Action<
                GatewayRegistry,
                Action<double>,
                NodeRegistration,
                NodeRegistration,
                NodeRegistration,
                Action<NodeRegistration>
            > body
        )
        {
            string directory = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
            try
            {
                DateTimeOffset now = DateTimeOffset.UnixEpoch + TimeSpan.FromDays(400);
                using var registry = new GatewayRegistry(directory, Admission, () => now, ttl);
                registry.RegionLinkHosts = GatewayRegistry.RegionLinkHostsFrom(
                    null,
                    name => name == "CLUSTER_REGION_LINK_HOSTS" ? "eu1=30" : null
                );
                // A region host's node is told its window, a main host's 0: it caps its voxel journal fetches (SE-2326),
                // and the WA keeps its online players that long (SE-2310; a main host node's for 30 s).
                Assert(
                    registry.RegionHostHoldSecondsFor("eu1") == 30
                        && registry.RegionHostHoldSecondsFor("main") == 0
                        && registry.RegionHostHoldSecondsFor(null) == 0
                );
                NodeRegistration On(string node, string host) =>
                    registry.RegisterNode(
                        Join(node, node + "-ep", Guid.NewGuid()) with
                        {
                            Host = host,
                        }
                    );
                NodeRegistration m1 = On("m1", "main"),
                    r1 = On("r1", "eu1"),
                    r2 = On("r2", "eu1");
                // SE-2326: the region host's fetch budget is split among its nodes that are behind, at least 1.
                Assert(
                    DirectGateway.RegionFetchShare(
                        registry.Nodes(),
                        new Dictionary<string, bool>(),
                        "eu1"
                    ) == 1
                        && DirectGateway.RegionFetchShare(
                            registry.Nodes(),
                            new Dictionary<string, bool> { ["r1"] = true },
                            "eu1"
                        ) == 1
                        && DirectGateway.RegionFetchShare(
                            registry.Nodes(),
                            new Dictionary<string, bool>
                            {
                                ["r1"] = true,
                                ["r2"] = true,
                                ["m1"] = true,
                            },
                            "eu1"
                        ) == 2
                        && DirectGateway.RegionFetchShare(
                            registry.Nodes(),
                            new Dictionary<string, bool> { ["r1"] = true, ["r2"] = true },
                            null
                        ) == 1
                );
                registry.ClaimPartition(7, r1.Node, r1.Epoch, 0);
                registry.ClaimPartition(8, r2.Node, r2.Epoch, 0);
                registry.ClaimPartition(9, m1.Node, m1.Epoch, 0);
                void Beat(NodeRegistration node) =>
                    registry.Heartbeat(
                        node.Node,
                        node.Epoch,
                        [
                            .. registry
                                .Partitions()
                                .Where(x => x.Node == node.Node && x.Epoch == node.Epoch)
                                .Select(x => new PartitionVersion(x.Partition, x.Generation)),
                        ]
                    );
                // SE-2343: a lapsed lease is final, so the clock steps and the main node, which no cut reaches, beats
                // between the steps; the region nodes stay silent until the scenario beats them.
                void Advance(double seconds)
                {
                    for (double left = seconds; left > 0; left -= 4)
                    {
                        now += TimeSpan.FromSeconds(Math.Min(4, left));
                        Beat(m1);
                    }
                }
                body(registry, Advance, m1, r1, r2, Beat);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }
    }

    private static bool Active(GatewayRegistry registry, string node) =>
        registry.Nodes().Single(x => x.Node == node).State == NodeState.Active;

    private static string? Owner(GatewayRegistry registry, ulong partition) =>
        registry.Partitions().FirstOrDefault(x => x.Partition == partition) is { } row
        && !row.Recovering
            ? row.Node
            : null;

    private static bool Refused(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static void Handover(
        GatewayRegistry registry,
        string id,
        ulong partition,
        NodeRegistration source,
        NodeRegistration target
    ) =>
        registry.Begin(
            id,
            partition,
            source.Node,
            source.Epoch,
            registry.GetPartitionOwner(partition).Generation,
            target.Node,
            target.Epoch
        );

    /// <summary>
    /// §11: a save of a region node gets its second copy on a main host, never only on another region host, so the main
    /// host can recover the partition when the region host is lost.
    /// </summary>
    private static void TestRegionLinkLossReplica()
    {
        const string S = "region-link-loss";
        string directory = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        try
        {
            DateTimeOffset now = DateTimeOffset.UnixEpoch;
            using var registry = new GatewayRegistry(
                directory,
                Admission,
                () => now,
                TimeSpan.FromSeconds(600)
            );
            registry.RegionLinkHosts = GatewayRegistry.RegionLinkHostsFrom(
                null,
                name => name == "CLUSTER_REGION_LINK_HOSTS" ? "eu1,us1=60" : null
            );
            NodeRegistration On(string node, string host) =>
                registry.RegisterNode(
                    Join(node, node + "-ep", Guid.NewGuid()) with
                    {
                        Host = host,
                        ControlEndpoint = "http://" + node,
                    }
                );
            NodeRegistration e1 = On("e1", "eu1"),
                u1 = On("u1", "us1"),
                m1 = On("m1", "main");
            MultiHostCheck(
                registry.LinkLossHoldAt("u1-ep") == TimeSpan.FromSeconds(60)
                    && registry.LinkLossHoldAt("m1-ep") == null
                    && registry.LinkLossHoldAt("unknown-ep") == null,
                S,
                "the Gateway holds the clients of a region node's lost link for its host's window, not a main node's"
            );
            PartitionOwnership one = registry.ClaimPartition(1, e1.Node, e1.Epoch, 0);
            var save = new SaveId(1, one.Generation, 1);
            registry.RegisterSave(
                save,
                e1.Node,
                e1.Epoch,
                SaveKind.Periodic,
                1,
                "a",
                1,
                "e1/1",
                "http://e1"
            );
            MultiHostCheck(
                registry.ReplicaWork(u1.Node, u1.Epoch).Length == 0,
                S,
                "replica: another region host does not take the second copy of a region save"
            );
            ReplicaDirective copy = registry.ReplicaWork(m1.Node, m1.Epoch).Single();
            registry.RegisterHolder(save, m1.Node, m1.Epoch, 1, copy.Checksum, "m1/1", "http://m1");
            MultiHostCheck(
                registry.ReplicaWork(m1.Node, m1.Epoch).Length == 0
                    && registry.ReplicaWork(u1.Node, u1.Epoch).Length == 0,
                S,
                "replica: a region copy and a main copy are enough"
            );
            // Copies on two region hosts only: the main host still takes one.
            PartitionOwnership two = registry.ClaimPartition(2, e1.Node, e1.Epoch, 0);
            var second = new SaveId(2, two.Generation, 1);
            registry.RegisterSave(
                second,
                e1.Node,
                e1.Epoch,
                SaveKind.Periodic,
                1,
                "b",
                2,
                "e1/2",
                "http://e1"
            );
            registry.RegisterHolder(second, u1.Node, u1.Epoch, 1, "b", "u1/2", "http://u1");
            MultiHostCheck(
                registry.ReplicaWork(m1.Node, m1.Epoch).Any(x => x.SaveId == second),
                S,
                "replica: a save on two region hosts still gets a main-host copy"
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// SE-2510 (model finding F9), with the live timings and eu1's region relay disconnected through the cut: lease TTL 60 s, LinkLossQuiet 30 s, a 300 s window. A heartbeat
    /// of a region node that leaks through the cut does not resume the window while the region relay is disconnected,
    /// so the window keeps its first opening and leaks do not stretch the time the main host can lose. That holds for a
    /// leak on the lapsed lease before the sweep too. The control: a real return (the relay reconnects), 40 s of link,
    /// then a cut, opens a fresh window.
    /// </summary>
    private static void TestRegionLinkLossLeak()
    {
        const string S = "region-link-loss-leak";
        string directory = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        TextWriter console = Console.Out;
        var log = new StringWriter();
        try
        {
            Console.SetOut(log);
            DateTimeOffset now = DateTimeOffset.UnixEpoch + TimeSpan.FromDays(400);
            using var registry = new GatewayRegistry(
                directory,
                Admission,
                () => now,
                TimeSpan.FromSeconds(60)
            );
            registry.RegionLinkHosts = GatewayRegistry.RegionLinkHostsFrom(
                null,
                name => name == "CLUSTER_REGION_LINK_HOSTS" ? "eu1=300" : null
            );
            NodeRegistration On(string node, string host) =>
                registry.RegisterNode(
                    Join(node, node + "-ep", Guid.NewGuid()) with
                    {
                        Host = host,
                    }
                );
            NodeRegistration m1 = On("m1", "main"),
                r1 = On("r1", "eu1"),
                r2 = On("r2", "eu1");
            registry.ClaimPartition(7, r1.Node, r1.Epoch, 0);
            registry.ClaimPartition(8, r2.Node, r2.Epoch, 0);
            void Beat(NodeRegistration node) =>
                registry.Heartbeat(
                    node.Node,
                    node.Epoch,
                    [
                        .. registry
                            .Partitions()
                            .Where(x => x.Node == node.Node && x.Epoch == node.Epoch)
                            .Select(x => new PartitionVersion(x.Partition, x.Generation)),
                    ]
                );
            void Run(int seconds, params NodeRegistration[] heard)
            {
                for (int i = 0; i < seconds; i++)
                {
                    now += TimeSpan.FromSeconds(1);
                    Beat(m1);
                    foreach (NodeRegistration node in heard)
                        Beat(node);
                    registry.ExpireLeases();
                }
            }
            double Left() => registry.LinkLossStatus().Single().HoldSecondsLeft ?? -1;
            // The Gateway's view of eu1's region relay: disconnected since, or null while connected.
            DateTimeOffset? relayDown = null;
            registry.RegionRelayDownSince = host => host == "eu1" ? relayDown : null;

            Run(5, r1, r2);
            relayDown = now + TimeSpan.FromSeconds(10); // the relay's IPC times out 10 s into the cut
            Run(70); // the cut: the leases lapse at 65 s and the window opens
            MultiHostCheck(
                registry.LinkLossStatus().Single().State == "held",
                S,
                "the cut opens the window"
            );
            double before = Left();
            Beat(r1); // one heartbeat leaks through the cut
            registry.ExpireLeases();
            Run(70); // r1's lease lapses again a TTL after the leak
            MultiHostCheck(
                registry.LinkLossStatus().Single().State == "held"
                    && log.ToString().Contains("the window holds on")
                    && !log.ToString().Contains("is back after"),
                S,
                "a leaked heartbeat does not resume the window: " + log
            );
            MultiHostCheck(
                Left() <= before - 70,
                S,
                $"the window keeps its first opening: {Left()} s left, {before} s before the leak"
            );
            // Two more leaks a TTL apart: the second lands on r1's lapsed lease, before the sweep.
            Beat(r1);
            registry.ExpireLeases();
            Run(59);
            now += TimeSpan.FromSeconds(1);
            Beat(r1);
            registry.ExpireLeases();
            Run(70);
            MultiHostCheck(
                registry.LinkLossStatus().Single().State == "held"
                    && !log.ToString().Contains("is back after")
                    && Left() <= before - 200,
                S,
                $"more leaks do not stretch the window: {Left()} s left, {before} s before the first leak: "
                    + log
            );
            MultiHostCheck(
                registry.Nodes().All(x => x.State != NodeState.Dead)
                    && registry.Partitions().Single(x => x.Partition == 8).Node == "r2",
                S,
                "the leaks leave every node alive and r2, never heard, keeps its partition: " + log
            );
            relayDown = null; // the real return: the relay reconnects
            Run(5, r1, r2);
            MultiHostCheck(
                registry.LinkLossStatus().Single().State == "up"
                    && log.ToString().Contains("is back after"),
                S,
                "with the relay back, the heartbeats resume the window"
            );
            Run(40, r1, r2); // the link stays up past the quiet
            int mark = log.ToString().Length;
            relayDown = now + TimeSpan.FromSeconds(10);
            Run(70); // a new cut
            MultiHostCheck(
                registry.LinkLossStatus().Single().State == "held"
                    && !log.ToString()[mark..].Contains("the window continues")
                    && Left() > 280,
                S,
                "a cut after the quiet opens a fresh window: " + log.ToString()[mark..]
            );
            MultiHostCheck(!log.ToString().Contains("declared Dead"), S, "no node declared Dead");
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(directory, true);
        }
        Console.WriteLine($"self-test section {S}: OK");
    }

    /// <summary>
    /// SE-2367: a Gateway restart during a cut keeps the link-loss window: it holds to its first end, not one more, and
    /// the epochs it declared Dead are still known as lost to the window (DiedOfLinkLoss) after a second restart.
    /// </summary>
    private static void TestRegionLinkLossRestart()
    {
        const string S = "region-link-loss";
        TimeSpan configured = GatewayRegistry.LateSaveHold;
        GatewayRegistry.LateSaveHold = TimeSpan.FromSeconds(300); // the default: the restart arms it for r1's partition
        string directory = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        try
        {
            DateTimeOffset now = DateTimeOffset.UnixEpoch + TimeSpan.FromDays(400);
            TimeSpan ttl = TimeSpan.FromSeconds(10);
            GatewayRegistry Open()
            {
                var registry = new GatewayRegistry(directory, Admission, () => now, ttl);
                registry.RegionLinkHosts = GatewayRegistry.RegionLinkHostsFrom(
                    null,
                    name => name == "CLUSTER_REGION_LINK_HOSTS" ? "eu1=30" : null
                );
                return registry;
            }
            NodeRegistration m1,
                r1;
            using (GatewayRegistry registry = Open())
            {
                m1 = registry.RegisterNode(
                    Join("m1", "m1-ep", Guid.NewGuid()) with
                    {
                        Host = "main",
                    }
                );
                r1 = registry.RegisterNode(
                    Join("r1", "r1-ep", Guid.NewGuid()) with
                    {
                        Host = "eu1",
                    }
                );
                registry.ClaimPartition(7, r1.Node, r1.Epoch, 0);
                now += TimeSpan.FromSeconds(15); // r1 lapsed at 10 s: the window holds it to 40 s
                registry.Heartbeat(m1.Node, m1.Epoch, []);
                registry.ExpireLeases();
                MultiHostCheck(
                    registry.LinkLossStatus().Single() is { State: "held", HoldSecondsLeft: 25 },
                    S,
                    "restart: the window is open before the restart"
                );
                registry.Flush();
            }
            now += TimeSpan.FromSeconds(10); // the Gateway is down 10 s; back at 25 s
            using (GatewayRegistry registry = Open())
            {
                MultiHostCheck(
                    registry.LateSaveHeldCount == 1,
                    S,
                    "restart: r1's partition is in the late-save hold after the restart"
                );
                RegionLinkState after = registry.LinkLossStatus().Single();
                MultiHostCheck(
                    after is { State: "held", HoldSecondsLeft: 15 },
                    S,
                    "restart: the window survives the restart with its own end: " + after
                );
                registry.Heartbeat(m1.Node, m1.Epoch, []);
                now += TimeSpan.FromSeconds(16); // 41 s: past the first window's end
                registry.Heartbeat(m1.Node, m1.Epoch, []);
                registry.ExpireLeases();
                MultiHostCheck(
                    !Active(registry, "r1") && registry.DiedOfLinkLoss(r1.Node, r1.Epoch),
                    S,
                    "restart: the window ran out at its first end, not one window after the restart"
                );
                MultiHostCheck(
                    registry.LateSaveHeldCount == 0,
                    S,
                    "restart: r1's partition does not wait out the late-save hold (its host cannot report)"
                );
                registry.Flush();
            }
            using (GatewayRegistry registry = Open())
                MultiHostCheck(
                    registry.DiedOfLinkLoss(r1.Node, r1.Epoch)
                        && registry.LinkLossStatus().Single().State == "lost",
                    S,
                    "restart: the epochs the window declared Dead are still known after a restart"
                );
        }
        finally
        {
            GatewayRegistry.LateSaveHold = configured;
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// SE-2444: a window opening, resuming or running out, and the epochs it declares Dead, are on disk when they happen.
    /// A copy of the store taken without a flush stands in for a Gateway crash: before the fix it had none of them, as
    /// the interval flush (60 s by default) had not run yet.
    /// </summary>
    private static void TestRegionLinkLossCrash()
    {
        const string S = "region-link-loss";
        string directory = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        int crashes = 0;
        try
        {
            DateTimeOffset now = DateTimeOffset.UnixEpoch + TimeSpan.FromDays(400);
            TimeSpan ttl = TimeSpan.FromSeconds(10);
            GatewayRegistry Open(string from)
            {
                var registry = new GatewayRegistry(from, Admission, () => now, ttl);
                registry.RegionLinkHosts = GatewayRegistry.RegionLinkHostsFrom(
                    null,
                    name => name == "CLUSTER_REGION_LINK_HOSTS" ? "eu1=30,eu2=30" : null
                );
                return registry;
            }
            // The store as a crash leaves it: the database and its WAL, nothing flushed on the way out.
            GatewayRegistry Crashed()
            {
                string to = Path.Combine(directory, "crash-" + ++crashes);
                Directory.CreateDirectory(to);
                foreach (string file in Directory.GetFiles(directory, RegistryStore.FileName + "*"))
                    if (!file.EndsWith("-shm", StringComparison.Ordinal))
                        File.Copy(file, Path.Combine(to, Path.GetFileName(file)), true);
                return Open(to);
            }
            RegionLinkState Window(GatewayRegistry registry, string host) =>
                registry.LinkLossStatus().Single(x => x.Host == host);
            using GatewayRegistry registry = Open(directory);
            NodeRegistration m1 = registry.RegisterNode(
                Join("m1", "m1-ep", Guid.NewGuid()) with
                {
                    Host = "main",
                }
            );
            NodeRegistration r1 = registry.RegisterNode(
                Join("r1", "r1-ep", Guid.NewGuid()) with
                {
                    Host = "eu1",
                }
            );
            NodeRegistration r2 = registry.RegisterNode(
                Join("r2", "r2-ep", Guid.NewGuid()) with
                {
                    Host = "eu2",
                }
            );
            registry.ClaimPartition(7, r1.Node, r1.Epoch, 0);
            registry.Flush();
            // both region hosts lapsed at 10 s: their windows hold to 40 s
            Elapse(
                ref now,
                TimeSpan.FromSeconds(15),
                () => registry.Heartbeat(m1.Node, m1.Epoch, [])
            );
            registry.ExpireLeases();
            using (GatewayRegistry crashed = Crashed())
                MultiHostCheck(
                    Window(crashed, "eu1") is { State: "held", HoldSecondsLeft: 25 }
                        && Window(crashed, "eu2") is { State: "held" },
                    S,
                    "crash: the windows are on disk as they open: " + Window(crashed, "eu1")
                );
            now += TimeSpan.FromSeconds(5);
            registry.Heartbeat(m1.Node, m1.Epoch, []);
            registry.Heartbeat(r2.Node, r2.Epoch, []); // eu2 is back
            using (GatewayRegistry crashed = Crashed())
                MultiHostCheck(
                    Window(crashed, "eu2").Resumed == now,
                    S,
                    "crash: a return is on disk at once: " + Window(crashed, "eu2")
                );
            // 41 s: eu1's window ran out
            Elapse(
                ref now,
                TimeSpan.FromSeconds(21),
                () =>
                {
                    registry.Heartbeat(m1.Node, m1.Epoch, []);
                    registry.Heartbeat(r2.Node, r2.Epoch, []);
                }
            );
            registry.ExpireLeases();
            using (GatewayRegistry crashed = Crashed())
                MultiHostCheck(
                    Window(crashed, "eu1").State == "lost"
                        && crashed.DiedOfLinkLoss(r1.Node, r1.Epoch),
                    S,
                    "crash: the run-out window and the epoch it declared Dead are on disk at once: "
                        + Window(crashed, "eu1")
                );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
