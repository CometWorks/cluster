using System.Text.Json;

namespace ClusterRegistry;

/// <summary>
/// SE-2850: the Registry actions of the GhostFlip model (Models/GhostFlip), one section each, on the unit rows of
/// UnitOwnership.cs. Three regular nodes; the unit starts on "one" at epoch 1 as in the model's Init. A node is lost the
/// way the Registry learns it: its lease lapses and the sweep declares it Dead.
/// </summary>
internal static partial class SelfTest
{
    private const long TestUnit = 7001;

    private sealed class UnitBed : IDisposable
    {
        private readonly string m_directory = Directory
            .CreateTempSubdirectory("gw-selftest-")
            .FullName;
        private readonly TextWriter m_console = Console.Out;
        private readonly HashSet<string> m_silent = [];
        private DateTimeOffset m_now = DateTimeOffset.UnixEpoch;
        public GatewayRegistry Registry { get; private set; }
        public Dictionary<string, NodeRegistration> Nodes { get; } = [];

        /// <summary>The node whose heartbeats in <see cref="Lose"/> say it does not serve yet.</summary>
        public string? Loading { get; set; }

        public UnitBed()
        {
            Console.SetOut(TextWriter.Null);
            Registry = Open();
            foreach (string name in new[] { "one", "two", "three" })
                Nodes[name] = Register(Registry, name, "ep-" + name, Guid.NewGuid());
            Registry.ExpireLeases(); // past the start-up hold
            Registry.CreateUnit(TestUnit, "one");
        }

        private GatewayRegistry Open() =>
            new(m_directory, Admission, () => m_now, TimeSpan.FromSeconds(10));

        /// <summary>A heartbeat of <paramref name="node"/> with these unit reports; the unit messages of its answer.</summary>
        public UnitMessage[] Beat(string node, params UnitReport[] reports)
        {
            NodeRegistration row = Nodes[node];
            Registry.Heartbeat(row.Node, row.Epoch);
            return Registry.UnitHeartbeat(row.Node, row.Epoch, reports);
        }

        /// <summary><paramref name="node"/> goes silent; the others heartbeat until the sweep declares it Dead.</summary>
        public void Lose(string node)
        {
            m_silent.Add(node);
            Elapse(
                ref m_now,
                TimeSpan.FromSeconds(11),
                () =>
                {
                    foreach (NodeRegistration row in Nodes.Values)
                        if (!m_silent.Contains(row.Node))
                            Registry.Heartbeat(row.Node, row.Epoch, serving: row.Node != Loading);
                }
            );
            Registry.ExpireLeases();
            UnitAssert(
                Registry.Nodes().Single(x => x.Node == node).State == NodeState.Dead,
                node + " is Dead"
            );
        }

        /// <summary>The clock moves on; the nodes still talking heartbeat (SE-2940).</summary>
        public void Pass(TimeSpan by) =>
            Elapse(
                ref m_now,
                by,
                () =>
                {
                    foreach (NodeRegistration row in Nodes.Values)
                        if (!m_silent.Contains(row.Node))
                            Registry.Heartbeat(row.Node, row.Epoch);
                }
            );

        /// <summary>Time passes, less than a lease; every node heartbeats after it.</summary>
        public void Wait(double seconds)
        {
            m_now += TimeSpan.FromSeconds(seconds);
            foreach (NodeRegistration row in Nodes.Values)
                Registry.Heartbeat(row.Node, row.Epoch);
        }

        public long NowMs => m_now.ToUnixTimeMilliseconds();

        /// <summary>A Gateway restart: the rows come back from the store.</summary>
        public void Reopen()
        {
            Registry.Dispose();
            Registry = Open();
        }

        public string StorePath => Path.Combine(m_directory, RegistryStore.FileName);

        public UnitRow Row => Registry.UnitOwner(TestUnit)!;

        public void Dispose()
        {
            Registry.Dispose();
            Console.SetOut(m_console);
            Directory.Delete(m_directory, true);
        }
    }

    private static void UnitAssert(bool value, string what)
    {
        if (!value)
            throw new InvalidOperationException("unit ownership: " + what);
    }

    private static bool UnitHas(
        UnitMessage[] messages,
        string type,
        long epoch,
        string? node = null
    ) =>
        messages.Any(x =>
            x.Unit == TestUnit
            && x.Type == type
            && x.Epoch == epoch
            && (node == null || x.Node == node)
        );

    private static UnitReport UnitReportOf(string role, long epoch, long handled = 0) =>
        new(TestUnit, role, epoch, Handled: handled);

    /// <summary>Init and RegResend: the owner row is durable and the owner hears it on every heartbeat.</summary>
    private static void TestUnitOwnerRow()
    {
        using var bed = new UnitBed();
        UnitRow row = bed.Row;
        UnitAssert(
            row.Owner.Node == "one"
                && row.Epoch == 1
                && row.Next == 2
                && row.Previous.Node == "one",
            "init row"
        );
        UnitAssert(UnitHas(bed.Beat("one"), UnitMessage.Decision, 1, "one"), "owner hears its row");
        UnitAssert(
            UnitHas(
                bed.Beat("one", UnitReportOf(UnitReport.Sim, 1, handled: 1)),
                UnitMessage.Decision,
                1,
                "one"
            ),
            "again"
        );
        UnitAssert(bed.Beat("two").Length == 0, "another node hears nothing");
        bed.Reopen();
        row = bed.Row;
        UnitAssert(
            row.Owner.Node == "one" && row.Epoch == 1 && row.Next == 2,
            "row survives a Gateway restart"
        );
    }

    /// <summary>RegGrant and RegResendGrant: a grant takes the next epoch and is repeated to the owner until it settles.</summary>
    private static void TestUnitGrant()
    {
        using var bed = new UnitBed();
        long grant = bed.Registry.GrantUnit(TestUnit, "two");
        UnitAssert(
            grant == 2 && bed.Row.Next == 3 && bed.Row.Grant?.Target.Node == "two",
            "grant at the next epoch"
        );
        UnitAssert(
            UnitHas(bed.Beat("one"), UnitMessage.GrantType, 2, "two"),
            "owner hears the grant"
        );
        UnitAssert(
            UnitHas(bed.Beat("one"), UnitMessage.GrantType, 2, "two"),
            "and again until it settles"
        );
        UnitAssert(
            !UnitHas(bed.Beat("two"), UnitMessage.GrantType, 2),
            "the target hears no grant"
        );
        UnitAssert(
            UnitRefused(() => bed.Registry.GrantUnit(TestUnit, "three")),
            "one grant at a time"
        );
        UnitAssert(
            UnitRefused(() => bed.Registry.GrantUnit(TestUnit + 1, "two")),
            "no grant without a row"
        );
        bed.Reopen();
        UnitAssert(bed.Row.Grant?.Epoch == 2, "the grant survives a Gateway restart");
    }

    /// <summary>RegGrant refuses the owner itself as the target.</summary>
    private static void TestUnitGrantToOwner()
    {
        using var bed = new UnitBed();
        UnitAssert(
            UnitRefused(() => bed.Registry.GrantUnit(TestUnit, "one")),
            "the owner is no target"
        );
        bed.Lose("two");
        UnitAssert(
            UnitRefused(() => bed.Registry.GrantUnit(TestUnit, "two")),
            "a lost node is no target"
        );
    }

    /// <summary>RegOnAbandon: the owner gives the grant back; an abandon of another grant is ignored.</summary>
    private static void TestUnitAbandon()
    {
        using var bed = new UnitBed();
        long grant = bed.Registry.GrantUnit(TestUnit, "two");
        bed.Beat("one", UnitReportOf(UnitReport.Sim, 1) with { Abandoned = grant + 5 });
        UnitAssert(bed.Row.Grant != null, "another grant's abandon is ignored");
        bed.Beat("one", UnitReportOf(UnitReport.Sim, 1) with { Abandoned = grant });
        UnitAssert(
            bed.Row.Grant == null && bed.Row.Owner.Node == "one" && bed.Row.Epoch == 1,
            "grant given back"
        );
        UnitAssert(!UnitHas(bed.Beat("one"), UnitMessage.GrantType, grant), "no more grant");
        // RegGrantOver (SE-2849): the target's shadow of the returned grant is told, of the pending one it is not.
        UnitAssert(
            UnitHas(
                bed.Beat("two", UnitReportOf(UnitReport.Shadow, grant)),
                UnitMessage.Over,
                grant
            ),
            "the shadow of the returned grant hears that it is over"
        );
        UnitAssert(
            bed.Registry.GrantUnit(TestUnit, "three") == 3,
            "the next grant takes a new epoch"
        );
        UnitAssert(
            !UnitHas(bed.Beat("three", UnitReportOf(UnitReport.Shadow, 3)), UnitMessage.Over, 3)
                && UnitHas(
                    bed.Beat("two", UnitReportOf(UnitReport.Shadow, grant)),
                    UnitMessage.Over,
                    grant
                ),
            "the pending grant's shadow stays, the older one still ends"
        );
    }

    /// <summary>RegOnStarted: the target's unit report at the grant's epoch commits the grant; repeating it changes nothing.</summary>
    private static void TestUnitStarted()
    {
        using var bed = new UnitBed();
        long grant = bed.Registry.GrantUnit(TestUnit, "two");
        bed.Beat("two", UnitReportOf(UnitReport.Shadow, grant));
        UnitAssert(bed.Row.Grant != null, "a shadow is no start");
        bed.Beat("three", UnitReportOf(UnitReport.Sim, grant));
        UnitAssert(bed.Row.Grant != null, "a start counts only from the target");
        bed.Beat("two", UnitReportOf(UnitReport.Sim, grant));
        UnitRow row = bed.Row;
        UnitAssert(
            row.Owner.Node == "two"
                && row.Epoch == grant
                && row.Previous.Node == "one"
                && row.Grant == null
                && row.Next == 3,
            "the grant is committed"
        );
        UnitAssert(
            UnitHas(bed.Beat("one"), UnitMessage.Decision, grant, "two"),
            "the old owner hears it"
        );
        UnitAssert(
            UnitHas(bed.Beat("two"), UnitMessage.Decision, grant, "two"),
            "the new owner hears it"
        );
        // The unit report repeats "started" until the row has moved; once it has, a repeat changes nothing.
        bed.Beat("two", UnitReportOf(UnitReport.Sim, grant));
        UnitAssert(bed.Row.Epoch == grant && bed.Row.Next == 3, "a repeated start changes nothing");
        bed.Reopen();
        UnitAssert(
            bed.Row.Owner.Node == "two" && bed.Row.Previous.Node == "one",
            "the commit survives a Gateway restart"
        );
        // A second flip: the owner before it is the one that held the unit, not the first owner.
        long second = bed.Registry.GrantUnit(TestUnit, "three");
        bed.Beat("three", UnitReportOf(UnitReport.Sim, second));
        UnitAssert(
            bed.Row.Owner.Node == "three" && bed.Row.Previous.Node == "two",
            "previous follows the flips"
        );
    }

    /// <summary>The acknowledgement of decisions: a decision owed to a node is repeated until it reports it handled.</summary>
    private static void TestUnitDecisionHandled()
    {
        using var bed = new UnitBed();
        long grant = bed.Registry.GrantUnit(TestUnit, "two");
        bed.Beat("two", UnitReportOf(UnitReport.Sim, grant));
        UnitAssert(
            UnitHas(bed.Beat("one"), UnitMessage.Decision, grant, "two"),
            "owed to the old owner"
        );
        UnitAssert(UnitHas(bed.Beat("one"), UnitMessage.Decision, grant, "two"), "repeated");
        bed.Beat("one", new UnitReport(TestUnit, UnitReport.Stopped, 1, Handled: grant - 1));
        UnitAssert(
            UnitHas(bed.Beat("one"), UnitMessage.Decision, grant, "two"),
            "an older handled epoch does not count"
        );
        bed.Beat("one", new UnitReport(TestUnit, UnitReport.Stopped, 1, Handled: grant));
        UnitAssert(bed.Beat("one").Length == 0, "handled: no longer repeated");
    }

    /// <summary>RegOnQuery without a grant: the asking node is told the row until it has handled it.</summary>
    private static void TestUnitQuery()
    {
        using var bed = new UnitBed();
        bed.Beat("three", new UnitReport(TestUnit, UnitReport.Shadow, 0, Query: true));
        UnitAssert(
            UnitHas(bed.Beat("three"), UnitMessage.Decision, 1, "one"),
            "the querier is told the owner"
        );
        bed.Beat("three", new UnitReport(TestUnit, UnitReport.Shadow, 0, Handled: 1));
        UnitAssert(bed.Beat("three").Length == 0, "until it handled it");
        UnitAssert(
            bed.Row.Grant == null && !bed.Row.Probing,
            "a query without a grant probes nobody"
        );
    }

    /// <summary>RegOnQuery with a grant and RegReprobe (decision 1): the target is probed until it answers, and the grant
    /// is no longer repeated to the owner meanwhile.</summary>
    private static void TestUnitQueryProbes()
    {
        using var bed = new UnitBed();
        long grant = bed.Registry.GrantUnit(TestUnit, "two");
        bed.Beat("one", new UnitReport(TestUnit, UnitReport.Stopped, 1, Query: true));
        UnitAssert(bed.Row.Probing, "the query starts the probe");
        UnitAssert(UnitHas(bed.Beat("two"), UnitMessage.Probe, grant), "the target is probed");
        UnitAssert(UnitHas(bed.Beat("two"), UnitMessage.Probe, grant), "again until it answers");
        UnitAssert(
            !UnitHas(bed.Beat("one"), UnitMessage.GrantType, grant),
            "no grant to the owner while probing"
        );
        bed.Reopen();
        UnitAssert(
            bed.Row.Probing && UnitHas(bed.Beat("two"), UnitMessage.Probe, grant),
            "the probe survives a restart"
        );
    }

    /// <summary>SE-3446: a shadow's question about an older grant doesn't end the pending one; about the pending one it
    /// starts the probe.</summary>
    private static void TestUnitQueryOutdated()
    {
        using var bed = new UnitBed();
        long old = bed.Registry.GrantUnit(TestUnit, "two");
        bed.Beat("one", UnitReportOf(UnitReport.Sim, 1) with { Abandoned = old });
        long grant = bed.Registry.GrantUnit(TestUnit, "two");
        UnitMessage[] answer = bed.Beat(
            "two",
            new UnitReport(TestUnit, UnitReport.Shadow, old, Query: true)
        );
        UnitAssert(!bed.Row.Probing && bed.Row.Grant?.Epoch == grant, "the pending grant goes on");
        UnitAssert(UnitHas(answer, UnitMessage.Over, old), "the old grant's shadow ends");
        bed.Beat("two", new UnitReport(TestUnit, UnitReport.Shadow, grant, Query: true));
        UnitAssert(bed.Row.Probing, "a question about the pending grant starts the probe");
    }

    /// <summary>RegOnAnswer "started": the grant is committed.</summary>
    private static void TestUnitAnswerStarted()
    {
        using var bed = new UnitBed();
        long grant = bed.Registry.GrantUnit(TestUnit, "two");
        bed.Beat("two", new UnitReport(TestUnit, UnitReport.Shadow, grant, Query: true));
        bed.Beat(
            "three",
            UnitReportOf(UnitReport.Shadow, 0) with
            {
                Answer = new UnitAnswer(grant, true, false),
            }
        );
        UnitAssert(bed.Row.Grant != null, "an answer counts only from the target");
        bed.Beat(
            "two",
            UnitReportOf(UnitReport.Sim, grant) with
            {
                Answer = new UnitAnswer(grant, true, false),
            }
        );
        UnitAssert(
            bed.Row.Owner.Node == "two" && bed.Row.Epoch == grant && bed.Row.Previous.Node == "one",
            "committed"
        );
    }

    /// <summary>RegOnAnswer "not started" with the owner live: the owner resumes at a new epoch that outdates the grant,
    /// and the target is told.</summary>
    private static void TestUnitAnswerRefused()
    {
        using var bed = new UnitBed();
        long grant = bed.Registry.GrantUnit(TestUnit, "two");
        bed.Beat("one", new UnitReport(TestUnit, UnitReport.Stopped, 1, Query: true));
        bed.Beat(
            "two",
            UnitReportOf(UnitReport.Shadow, grant) with
            {
                Answer = new UnitAnswer(grant, false, true),
            }
        );
        UnitRow row = bed.Row;
        UnitAssert(
            row.Owner.Node == "one"
                && row.Epoch == 3
                && row.Grant == null
                && !row.Probing
                && row.Next == 4,
            "owner resumes"
        );
        UnitAssert(row.Previous.Node == "one", "no flip happened");
        UnitAssert(
            UnitHas(bed.Beat("one"), UnitMessage.Decision, 3, "one"),
            "the owner hears its new epoch"
        );
        UnitAssert(UnitHas(bed.Beat("two"), UnitMessage.Decision, 3, "one"), "the target is told");
        // A late "started" at the refused grant changes nothing (the target promised never to start at it).
        bed.Beat("two", UnitReportOf(UnitReport.Sim, grant));
        UnitAssert(
            bed.Row.Owner.Node == "one" && bed.Row.Epoch == 3,
            "the refused grant stays refused"
        );
    }

    /// <summary>RegWithdraw (SE-2851): placement withdraws a pending grant. The target is probed; "not started" returns the
    /// unit to its owner at a new epoch and tells the target, which ends its shadow; a second withdraw is refused.</summary>
    private static void TestUnitWithdraw()
    {
        using var bed = new UnitBed();
        UnitAssert(!bed.Registry.WithdrawUnit(TestUnit), "nothing to withdraw without a grant");
        long grant = bed.Registry.GrantUnit(TestUnit, "two");
        bed.Beat("one", UnitReportOf(UnitReport.Sim, 1));
        UnitAssert(bed.Registry.WithdrawUnit(TestUnit), "withdrawn");
        UnitAssert(bed.Row.Probing, "probing");
        UnitAssert(!bed.Registry.WithdrawUnit(TestUnit), "the probe is already out");
        UnitAssert(
            !UnitHas(bed.Beat("one"), UnitMessage.GrantType, grant),
            "no grant while probing"
        );
        UnitAssert(
            UnitHas(bed.Beat("two"), UnitMessage.Probe, grant, null),
            "the target is probed"
        );
        bed.Beat(
            "two",
            UnitReportOf(UnitReport.Shadow, grant) with
            {
                Answer = new UnitAnswer(grant, false, true),
            }
        );
        UnitRow row = bed.Row;
        UnitAssert(
            row.Owner.Node == "one" && row.Epoch == grant + 1 && row.Grant == null && !row.Probing,
            "the owner keeps the unit at a new epoch"
        );
        UnitAssert(
            UnitHas(bed.Beat("two"), UnitMessage.Decision, grant + 1, "one"),
            "the target is told, which ends its shadow"
        );
    }

    /// <summary>SE-2851 auto-saves: only the owner (or the owner before the last flip) writes, a newer stamp replaces an
    /// older one, and the save survives a Gateway restart.</summary>
    private static void TestUnitSave()
    {
        using var bed = new UnitBed();
        NodeRegistration one = bed.Nodes["one"],
            two = bed.Nodes["two"];
        byte[] body = [1, 2, 3];
        UnitAssert(
            bed.Registry.SaveUnit(TestUnit, "one", one.Epoch, 10, 100, 1, body),
            "owner saves"
        );
        UnitAssert(
            !bed.Registry.SaveUnit(TestUnit, "one", one.Epoch, 9, 100, 1, [9]),
            "an older stamp is not kept"
        );
        UnitAssert(
            UnitRefused(() => bed.Registry.SaveUnit(TestUnit, "two", two.Epoch, 11, 100, 1, [9])),
            "a stranger"
        );
        UnitAssert(
            UnitRefused(() =>
                bed.Registry.SaveUnit(TestUnit, "one", one.Epoch + 1, 11, 100, 1, [9])
            ),
            "an old process"
        );
        UnitAssert(
            bed.Registry.SaveUnit(TestUnit, "one", one.Epoch, 12, 120, 2, [4, 5]),
            "newer stamp"
        );
        // SE-2893: a periodic save takes no commit of its own. SE-2942: it is answered once a group commit holds it,
        // which the saves of one commit interval share.
        long commits = bed.Registry.StoreCommits;
        UnitAssert(
            bed.Registry.SaveUnit(TestUnit, "one", one.Epoch, 13, 130, 2, [6, 7], durable: false),
            "a periodic save is kept"
        );
        UnitAssert(
            bed.Registry.StoreCommits <= commits + 1,
            "a periodic save takes at most one group commit"
        );
        bed.Registry.Flush();
        bed.Reopen();
        UnitSave save = bed.Registry.UnitSaveOf(TestUnit)!;
        UnitAssert(
            save.Stamp == 13
                && save.Grids == 2
                && Convert.FromBase64String(save.Body).SequenceEqual(new byte[] { 6, 7 }),
            "the newest save survives a Gateway restart"
        );
    }

    /// <summary>RegOnAnswer "not started" with the owner lost (finding 6): the target takes the unit only with a shadow;
    /// without one the grant ends and the owner before the last flip gets the unit.</summary>
    private static void TestUnitAnswerOwnerLost()
    {
        using (var bed = new UnitBed())
        {
            long grant = bed.Registry.GrantUnit(TestUnit, "two");
            bed.Lose("one");
            UnitAssert(bed.Row.Probing, "the lost owner's grant is probed");
            bed.Beat(
                "two",
                UnitReportOf(UnitReport.Shadow, grant) with
                {
                    Answer = new UnitAnswer(grant, false, true),
                }
            );
            UnitAssert(
                bed.Row.Owner.Node == "two" && bed.Row.Epoch == 3 && bed.Row.Grant == null,
                "the shadow takes it"
            );
            UnitAssert(UnitHas(bed.Beat("two"), UnitMessage.Decision, 3, "two"), "and is told");
        }
        using (var bed = new UnitBed())
        {
            // A flip to "two", then a grant to "three" that has no shadow yet, then "two" is lost.
            long first = bed.Registry.GrantUnit(TestUnit, "two");
            bed.Beat("two", UnitReportOf(UnitReport.Sim, first));
            long second = bed.Registry.GrantUnit(TestUnit, "three");
            bed.Lose("two");
            UnitAssert(
                bed.Row.Probing && bed.Row.Owner.Node == "two",
                "probing, the unit not given away yet"
            );
            bed.Beat(
                "three",
                new UnitReport(
                    TestUnit,
                    UnitReport.Shadow,
                    0,
                    Answer: new UnitAnswer(second, false, false)
                )
            );
            UnitAssert(bed.Row.Grant == null, "without a shadow the grant ends");
            bed.Registry.ExpireLeases();
            UnitRow row = bed.Row;
            UnitAssert(
                row.Owner.Node == "one" && row.Epoch == 4,
                "the owner before the flip gets the unit back"
            );
        }
    }

    /// <summary>RegLost of the grant's target: the owner keeps the unit at a new epoch.</summary>
    private static void TestUnitTargetLost()
    {
        using var bed = new UnitBed();
        long grant = bed.Registry.GrantUnit(TestUnit, "two");
        bed.Lose("two");
        UnitRow row = bed.Row;
        UnitAssert(
            row.Owner.Node == "one"
                && row.Epoch == grant + 1
                && row.Grant == null
                && row.Next == grant + 2,
            "owner keeps it"
        );
        UnitAssert(
            UnitHas(bed.Beat("one"), UnitMessage.Decision, grant + 1, "one"),
            "and hears the new epoch"
        );
    }

    /// <summary>RegLost of the owner while a grant is pending: decided like a frozen group, by probing the target.</summary>
    private static void TestUnitOwnerLostProbes()
    {
        using var bed = new UnitBed();
        long grant = bed.Registry.GrantUnit(TestUnit, "two");
        bed.Lose("one");
        UnitAssert(
            bed.Row.Owner.Node == "one" && bed.Row.Probing,
            "no reassignment while the grant is pending"
        );
        UnitAssert(UnitHas(bed.Beat("two"), UnitMessage.Probe, grant), "the target is probed");
        bed.Beat(
            "two",
            UnitReportOf(UnitReport.Sim, grant) with
            {
                Answer = new UnitAnswer(grant, true, false),
            }
        );
        UnitAssert(
            bed.Row.Owner.Node == "two" && bed.Row.Epoch == grant,
            "its start commits the grant"
        );
    }

    /// <summary>RegReassign (decision 2): a lost owner's unit goes to the owner before the last flip if it is live, else to
    /// the live node with the fewest units; a restarted owner process counts as lost.</summary>
    private static void TestUnitReassign()
    {
        using (var bed = new UnitBed())
        {
            long grant = bed.Registry.GrantUnit(TestUnit, "three");
            bed.Beat("three", UnitReportOf(UnitReport.Sim, grant));
            bed.Lose("three");
            UnitAssert(
                bed.Row.Owner.Node == "one" && bed.Row.Epoch == grant + 1,
                "the previous owner first"
            );
            UnitAssert(
                UnitHas(bed.Beat("one"), UnitMessage.Decision, grant + 1, "one"),
                "and it is told"
            );
        }
        using (var bed = new UnitBed())
        {
            bed.Registry.CreateUnit(TestUnit + 1, "two");
            bed.Lose("one");
            UnitAssert(
                bed.Row.Owner.Node == "three" && bed.Row.Epoch == 2,
                "else the node with the fewest units"
            );
        }
        using (var bed = new UnitBed())
        {
            // "one" restarts under a new epoch before its old lease lapsed: the old process is lost.
            NodeRegistration again = Register(bed.Registry, "one", "ep-one", Guid.NewGuid());
            bed.Nodes["one"] = again;
            bed.Registry.ExpireLeases();
            UnitAssert(
                bed.Row.Owner.Node != "one" || bed.Row.Owner.Epoch == again.Epoch,
                "a restarted owner is replaced"
            );
            UnitAssert(bed.Row.Epoch == 2, "at a new epoch");
        }
        using (var bed = new UnitBed())
        {
            // SE-3066: "three" owns nothing, but it still loads its world.
            bed.Registry.CreateUnit(TestUnit + 1, "two");
            bed.Loading = "three";
            bed.Lose("one");
            UnitAssert(bed.Row.Owner.Node == "two", "a loading node only when no other can");
        }
    }

    /// <summary>The heartbeat route carries the unit reports and messages as JSON: a grant reaches the owner and the
    /// target's report of simulating at the grant's epoch commits it.</summary>
    private static void TestUnitHeartbeatHttp()
    {
        TextWriter console = Console.Out;
        Console.SetOut(TextWriter.Null);
        try
        {
            using var f = new MultiHostGateway();
            long Join(string node)
            {
                (int status, string body) = f.Send(
                    HttpMethod.Post,
                    "/registry/nodes",
                    CurrentToken,
                    JoinJson(node, "http://127.0.0.1:1")
                );
                UnitAssert(status == 200, $"join {node}: {status} {body}");
                return Prop(JsonDocument.Parse(body).RootElement, "epoch").GetInt64();
            }
            JsonElement Beat(string node, long epoch, object[] units)
            {
                (int status, string body) = f.Send(
                    HttpMethod.Post,
                    "/registry/nodes/heartbeat",
                    CurrentToken,
                    JsonSerializer.Serialize(
                        new
                        {
                            Node = node,
                            Epoch = epoch,
                            Ownerships = Array.Empty<object>(),
                            Units = units,
                        }
                    )
                );
                UnitAssert(status == 200, $"heartbeat {node}: {status} {body}");
                return JsonDocument.Parse(body).RootElement;
            }
            static JsonElement Prop(JsonElement element, string name) =>
                element
                    .EnumerateObject()
                    .FirstOrDefault(x =>
                        x.NameEquals(name)
                        || string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)
                    )
                    .Value;
            long one = Join("one");
            long two = Join("two");
            GatewayRegistry registry = f.Gateway.RegistryForSelfTest!;
            registry.CreateUnit(TestUnit, "one");
            long grant = registry.GrantUnit(TestUnit, "two");
            JsonElement answer = Beat("one", one, []);
            UnitAssert(
                Prop(answer, "units") is { ValueKind: JsonValueKind.Array } units
                    && units
                        .EnumerateArray()
                        .Any(x =>
                            Prop(x, "type").GetString() == UnitMessage.GrantType
                            && Prop(x, "epoch").GetInt64() == grant
                            && Prop(x, "node").GetString() == "two"
                        ),
                "the owner's heartbeat answer carries the grant: " + answer
            );
            Beat(
                "two",
                two,
                [
                    new
                    {
                        Unit = TestUnit,
                        Role = UnitReport.Sim,
                        Epoch = grant,
                    },
                ]
            );
            UnitRow row = registry.UnitOwner(TestUnit)!;
            UnitAssert(
                row.Owner.Node == "two" && row.Epoch == grant,
                "the target's report commits the grant"
            );
        }
        finally
        {
            Console.SetOut(console);
        }
    }

    private static bool UnitRefused(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (RegistryConflictException)
        {
            return true;
        }
    }
}
