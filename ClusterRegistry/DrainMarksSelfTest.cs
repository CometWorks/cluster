namespace ClusterRegistry;

/// <summary>
/// SE-2199: only a drain marks its source, and a mark refreshed for more than 10 minutes in a row stops pausing
/// balancing. Red before the fix: every /handover marked its source, so the region soak's move every 30 s kept
/// DrainingNodes() non-empty, and balancing paused, for the whole run.
/// </summary>
internal static partial class SelfTest
{
    private static void TestDrainMarks()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("drain-marks: " + what);
        }
        DateTime now = new(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);
        List<string> warnings = [];
        DrainMarks marks = new(
            () => now,
            TimeSpan.FromSeconds(90),
            TimeSpan.FromMinutes(10),
            warnings.Add
        );
        void Handover(string? drain)
        {
            if (DirectGateway.DrainRequested(drain))
                marks.Note("node-1");
        }

        // The region soak: a plain move every 30 s marks nothing.
        for (int i = 0; i < 30; i++, now = now.AddSeconds(30))
        {
            Handover(null);
            Check(marks.Draining().Length == 0, $"plain move {i} left a drain mark");
        }
        Handover("false");
        Check(marks.Draining().Length == 0, "drain=false marks its source");
        bool refused = false;
        try
        {
            Handover("yes");
        }
        catch (ArgumentException)
        {
            refused = true;
        }
        Check(refused, "an invalid drain value is refused");

        // One drain move marks the node for 90 s.
        Handover("true");
        now = now.AddSeconds(89);
        Check(marks.Draining().SequenceEqual(["node-1"]), "a drain marks its source for 90 s");
        now = now.AddSeconds(1);
        Check(marks.Draining().Length == 0, "the mark ends 90 s after the last drain move");

        // A drain refreshed every 30 s counts for 10 minutes, then stops and warns once.
        DateTime started = now;
        for (; now - started <= TimeSpan.FromMinutes(10); now = now.AddSeconds(30))
        {
            Handover("true");
            Check(marks.Draining().SequenceEqual(["node-1"]), "a drain within 10 min counts");
        }
        for (int i = 0; i < 5; i++, now = now.AddSeconds(30))
        {
            Handover("true");
            Check(marks.Draining().Length == 0, "a drain past 10 min still pauses balancing");
        }
        Check(
            warnings.Count == 1
                && warnings[0].StartsWith("WARNING: node-1 ", StringComparison.Ordinal)
                && warnings[0].Contains("10.5 min"),
            $"warned once with the node and the time: {string.Join(" | ", warnings)}"
        );

        // A pause in the drain longer than the window starts a fresh mark.
        now = now.AddSeconds(90);
        Handover("true");
        Check(marks.Draining().SequenceEqual(["node-1"]), "a new drain after a gap counts again");
        Console.WriteLine(
            "drain-marks: plain handovers mark nothing; a drain marks its source for 90 s, for at most 10 min in a row"
        );
    }
}
