using System.Net;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2235 (mr-design GAP A): a failed cross-region handover whose target could not be fenced leaves the source
    /// frozen. The players on that partition get one private line when it is held and one when it runs again, through
    /// the region notice's chat route, and nothing when <c>regionNotice.enabled</c> is off.
    /// </summary>
    private static void TestHeldPartitionNotice()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("held-partition-notice: " + what);
        }
        var options = new GatewayOptions(
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeUdpPort()),
            null,
            false,
            null,
            null,
            null,
            null,
            TimeSpan.FromSeconds(1),
            null,
            null,
            []
        );
        using var gateway = new DirectGateway(options);
        var notice = new RegionNoticeOptions(PausedText: "paused", ResumedText: "resumed");
        gateway.TestRegionPolicy = RegionPolicy.Default with { Notice = notice };
        List<(string Node, ulong Client, string Text)> lines = [];
        gateway.TestNoticeSink = (node, client, text) => lines.Add((node, client, text));
        gateway.TestHeldRecipients = partition =>
            partition == 43 ? [("eu-0", 201UL), ("eu-0", 202UL)] : [("home-0", 101UL)];

        // mr-design's join review of package t: a client adopted on a handover's target while the Gateway waits for a
        // silent source's tee is still routed to the source. The line goes to the node its link is attached to.
        IPEndPoint source = new(IPAddress.Loopback, 27101),
            target = new(IPAddress.Loopback, 27102);
        (string, IPEndPoint)[] served = [("eu-0", source), ("eu-1", target)];
        Check(
            DirectGateway.NoticeNode("eu-0", new IPEndPoint(IPAddress.Loopback, 27102), served)
                == "eu-1"
                && DirectGateway.NoticeNode("eu-0", source, served) == "eu-0"
                && DirectGateway.NoticeNode("eu-0", null, served) == "eu-0"
                && DirectGateway.NoticeNode("eu-0", new IPEndPoint(IPAddress.Loopback, 9), served)
                    == "eu-0",
            "the held line does not go to the node the client is attached to"
        );

        gateway.HeldPartitionNotice(43, true);
        gateway.HeldPartitionNotice(43, false);
        Check(
            lines.SequenceEqual([
                ("eu-0", 201UL, "paused"),
                ("eu-0", 202UL, "paused"),
                ("eu-0", 201UL, "resumed"),
                ("eu-0", 202UL, "resumed"),
            ]),
            "the players on the held partition did not get one paused and one resumed line each: "
                + string.Join(" | ", lines)
        );

        // Mid-hold arrivals (mr-design's real-client run): a player whose session ended in the failed handover rejoins,
        // held off at the join until the abort, and another joins meanwhile. Whoever reaches the held partition after
        // the paused line hears it then; whoever arrives after the release, within the window, hears the resumed line.
        // Nobody hears a line twice.
        lines.Clear();
        CostModel model = CostModel.Deployed();
        DateTime start = new(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc);
        (PartitionReport, string)[] On(params ulong[] clients) =>
            [(new PartitionReport(3000, 1000, [RegionPart(43, 0, 1000, clients)], 0, 50), "eu-0")];
        gateway.TestHeldRecipients = _ => [("eu-0", 201UL)];
        gateway.HeldPartitionNotice(43, true);
        gateway.RegionNoticePassForTest(On(201, 203), model, start);
        gateway.RegionNoticePassForTest(On(201, 203), model, start.AddSeconds(1));
        Check(
            lines.SequenceEqual([("eu-0", 201UL, "paused"), ("eu-0", 203UL, "paused")]),
            "a player who joined the held partition did not hear the paused line once: "
                + string.Join(" | ", lines)
        );
        lines.Clear();
        gateway.HeldPartitionNotice(43, false);
        gateway.RegionNoticePassForTest(On(201, 203, 204), model, start.AddSeconds(30));
        gateway.RegionNoticePassForTest(On(201, 203, 204), model, start.AddSeconds(31));
        Check(
            lines.SequenceEqual([
                ("eu-0", 201UL, "resumed"),
                ("eu-0", 203UL, "resumed"),
                ("eu-0", 204UL, "resumed"),
            ]),
            "the players who arrived during or after the hold did not hear the resumed line once: "
                + string.Join(" | ", lines)
        );
        lines.Clear();
        gateway.RegionNoticePassForTest(
            On(205),
            model,
            DateTime.UtcNow + DirectGateway.HeldResumeWindow + TimeSpan.FromSeconds(1)
        );
        Check(lines.Count == 0, "a player arriving long after the release heard the resumed line");

        // SE-2199 (mr-design's freeze case 1): a client on its way back to the source of a rolled-back handover is not
        // a player there yet. It hears the paused line once the source reports it on the partition, not before, and
        // the resumed line the same way.
        lines.Clear();
        gateway.TestHeldRecipients = _ => [("eu-0", 201UL), ("eu-0", 206UL)];
        gateway.TestHeldNotOnNode = [206];
        gateway.HeldPartitionNotice(44, true);
        Check(
            lines.SequenceEqual([("eu-0", 201UL, "paused")]),
            "a client not back on the source yet was sent the paused line: "
                + string.Join(" | ", lines)
        );
        (PartitionReport, string)[] On44(params ulong[] clients) =>
            [(new PartitionReport(3000, 1000, [RegionPart(44, 0, 1000, clients)], 0, 50), "eu-0")];
        gateway.RegionNoticePassForTest(On44(201), model, start.AddSeconds(40));
        gateway.RegionNoticePassForTest(On44(201, 206), model, start.AddSeconds(41));
        gateway.RegionNoticePassForTest(On44(201, 206), model, start.AddSeconds(42));
        Check(
            lines.SequenceEqual([("eu-0", 201UL, "paused"), ("eu-0", 206UL, "paused")]),
            "the re-adopted client did not hear the paused line once it was back: "
                + string.Join(" | ", lines)
        );
        lines.Clear();
        gateway.HeldPartitionNotice(44, false);
        gateway.RegionNoticePassForTest(On44(201, 206), model, DateTime.UtcNow);
        Check(
            lines.SequenceEqual([("eu-0", 201UL, "resumed"), ("eu-0", 206UL, "resumed")]),
            "both clients did not hear the resumed line once: " + string.Join(" | ", lines)
        );
        gateway.TestHeldNotOnNode = null;

        // SE-2199 (mr-design's case 1 on package t): the balance pass that would have found the re-adopted client
        // waited on the frozen target's report, so the paused line came 22 s late with the resumed one. The end of the
        // client's switch sends it at once, once; a later pass or switch end does not repeat it.
        lines.Clear();
        gateway.TestHeldRecipients = _ => [("eu-0", 201UL), ("eu-0", 207UL)];
        gateway.TestHeldNotOnNode = [207];
        gateway.HeldPartitionNotice(45, true);
        gateway.HeldSwitchEndedForTest(207, "eu-0");
        (PartitionReport, string)[] On45(params ulong[] clients) =>
            [(new PartitionReport(3000, 1000, [RegionPart(45, 0, 1000, clients)], 0, 50), "eu-0")];
        gateway.RegionNoticePassForTest(On45(201, 207), model, DateTime.UtcNow);
        gateway.HeldSwitchEndedForTest(207, "eu-0");
        Check(
            lines.SequenceEqual([("eu-0", 201UL, "paused"), ("eu-0", 207UL, "paused")]),
            "the re-adopted client did not hear the paused line at the end of its switch, once: "
                + string.Join(" | ", lines)
        );
        // Case 2: the resumed line went to the node the client was leaving as the next handover captured it. The end
        // of that switch on another node sends it again there; a switch that stays on the same node does not.
        lines.Clear();
        gateway.TestHeldNotOnNode = null;
        gateway.HeldPartitionNotice(45, false);
        gateway.HeldSwitchEndedForTest(201, "eu-0");
        gateway.HeldSwitchEndedForTest(207, "eu-1");
        gateway.HeldSwitchEndedForTest(207, "eu-1");
        Check(
            lines.SequenceEqual([
                ("eu-0", 201UL, "resumed"),
                ("eu-0", 207UL, "resumed"),
                ("eu-1", 207UL, "resumed"),
            ]),
            "the resumed line overtaken by a move was not sent again on the new node, once: "
                + string.Join(" | ", lines)
        );

        lines.Clear();
        gateway.TestHeldRecipients = partition =>
            partition == 43 ? [("eu-0", 201UL), ("eu-0", 202UL)] : [("home-0", 101UL)];
        gateway.TestRegionPolicy = RegionPolicy.Default with
        {
            Notice = notice with { Enabled = false },
        };
        gateway.HeldPartitionNotice(43, true);
        Check(lines.Count == 0, "a line was sent with regionNotice.enabled off");

        string file = Path.Combine(
            Directory.CreateTempSubdirectory("held-notice-").FullName,
            "relays.json"
        );
        File.WriteAllText(file, """{"regionNotice": {"pausedText": "P", "resumedText": "R"}}""");
        RegionNoticeOptions loaded = RegionPolicy.Load(file).Notice;
        Check(
            loaded is { PausedText: "P", ResumedText: "R", Enabled: true },
            "the region-relays file's pausedText and resumedText keys were not read"
        );
        Console.WriteLine(
            "held-partition-notice: paused and resumed lines to the held partition's players"
        );
    }
}
