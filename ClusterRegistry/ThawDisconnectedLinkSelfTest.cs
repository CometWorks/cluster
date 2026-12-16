namespace ClusterRegistry;

/// <summary>SE-2409: a thaw whose World Authority link is not connected (a swapped Gateway whose links were not back by
/// the freeze deadline) drops the queued frames and counts them as rejected. It used to end the Gateway process with
/// the IOException of SendGlobal.</summary>
internal static partial class SelfTest
{
    private static void TestThawDisconnectedLink()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("thaw-disconnected-link: " + what);
        }
        static Queue<(byte[] Payload, string Kind)> Frames() =>
            new([([1], "Command"), ([2], "Request"), ([3], "Resync")]);

        Queue<(byte[] Payload, string Kind)> frames = Frames();
        (int sent, int rejected) = DirectGateway.SendFrozenFrames(
            frames,
            (_, _) =>
                throw new IOException(
                    "Global-state target node link is disconnected: 127.0.0.1:31329"
                )
        );
        Check(
            sent == 0 && rejected == 3,
            $"a disconnected link rejects every frame ({sent} sent, {rejected} rejected)"
        );
        Check(frames.Count == 0, "the queue is empty after the thaw");

        (sent, rejected) = DirectGateway.SendFrozenFrames(Frames(), null);
        Check(sent == 0 && rejected == 3, "without a World Authority every frame is rejected");

        var kinds = new List<string>();
        (sent, rejected) = DirectGateway.SendFrozenFrames(Frames(), (_, kind) => kinds.Add(kind));
        Check(
            sent == 3 && rejected == 0 && kinds.SequenceEqual(["Command", "Request", "Resync"]),
            "a connected link gets every frame, in order"
        );

        int calls = 0;
        (sent, rejected) = DirectGateway.SendFrozenFrames(
            Frames(),
            (_, _) =>
            {
                if (++calls == 2)
                    throw new IOException("disconnected mid-thaw");
            }
        );
        Check(sent == 2 && rejected == 1, "a link lost mid-thaw rejects only what could not go");

        var reports = new FrozenReports();
        for (int i = 0; i < 30; i++)
        {
            Check(
                reports.Repeated("a", 1, "Request", "respawns", [1]) == (i > 0),
                "unchanged periodic report"
            );
            Check(reports.Repeated("a", 1, "Resync", "respawns", [1]) == (i > 0), "snapshot retry");
            Check(!reports.Repeated("a", 1, "Command", "respawns", [1]), "every command");
            Check(!reports.Repeated("a", 1, "Request", "antennas", [1]), "every delta");
            Check(!reports.Repeated("a", 1, "Request", "chat", [1]), "every chat");
        }
        Check(reports.Count == 58, "only identical reports and resyncs coalesce");
        Check(
            !reports.Repeated("a", 1, "Request", "respawns", [2])
                && !reports.Repeated("a", 1, "Request", "respawns", [1])
                && !reports.Repeated("b", 1, "Request", "respawns", [1])
                && !reports.Repeated("a", 2, "Request", "respawns", [1]),
            "changed, reverted, different source or epoch"
        );
        int pauses = 0,
            delivered = 0;
        var backlog = new Queue<(byte[], string)>();
        for (int i = 0; i < 4524; i++)
            backlog.Enqueue((new byte[3500], i.ToString()));
        (sent, rejected) = DirectGateway.SendFrozenFrames(
            backlog,
            (_, kind) => Check(kind == (delivered++).ToString(), "drain reordered frames"),
            ms =>
            {
                Check(ms == 10, "unexpected pause");
                pauses++;
            }
        );
        Check(sent == 4524 && rejected == 0 && pauses == 141, "pace fragmented frames");
        var limit = TimeSpan.FromSeconds(30);
        DirectGateway.CheckThaw(0, limit, limit);
        try
        {
            DirectGateway.CheckThaw(2268, limit, limit);
            throw new InvalidOperationException("partial thaw reported success");
        }
        catch (IOException error)
        {
            Check(error.Message.Contains("2268"), "missing rejection count");
        }
        try
        {
            DirectGateway.CheckThaw(0, limit + TimeSpan.FromMilliseconds(1), limit);
            throw new InvalidOperationException("late thaw reported success");
        }
        catch (TimeoutException error)
        {
            Check(error.Message.Contains("30 s"), "missing freeze limit");
        }
    }
}
