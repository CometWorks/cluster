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

        lines.Clear();
        gateway.TestRegionPolicy = RegionPolicy.Default with { Notice = notice with { Enabled = false } };
        gateway.HeldPartitionNotice(43, true);
        Check(lines.Count == 0, "a line was sent with regionNotice.enabled off");

        string file = Path.Combine(Directory.CreateTempSubdirectory("held-notice-").FullName, "relays.json");
        File.WriteAllText(file, """{"regionNotice": {"pausedText": "P", "resumedText": "R"}}""");
        RegionNoticeOptions loaded = RegionPolicy.Load(file).Notice;
        Check(
            loaded is { PausedText: "P", ResumedText: "R", Enabled: true },
            "the region-relays file's pausedText and resumedText keys were not read"
        );
        Console.WriteLine("held-partition-notice: paused and resumed lines to the held partition's players");
    }
}
