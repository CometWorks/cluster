namespace ClusterRegistry;

/// <summary>
/// SE-2294 (octahedron-test 2026-12-05, SE-2291): a co-location blocked on both sides logged its INCIDENT once a second
/// for over an hour, raised nothing a monitor pages on, and was retried only when the up-to-an-hour HandoverBlocked
/// backoff ran out, while a player next to the drone saw it as an impostor. Each check here fails on cluster 0.3.46.
/// </summary>
internal static partial class SelfTest
{
    private static void TestColocationBlocked()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("colocation-blocked: " + what);
        }

        // The planner: drone 2 (no client) beside the Moon partition 1 (client 77), both HandoverBlocked. The incident
        // names both blocked members, counts the client, and retries the client-less side.
        static PartitionInfo At(ulong id, double x, params ulong[] clients) =>
            new(id, 1, true, new PartitionSphere(x, 0, 0, 100), 0, clients, 10, 10_000);
        static PartitionReport Report(params PartitionInfo[] partitions) =>
            new(3000, 1000, partitions, 0, 50);
        List<DirectGateway.Move> seen = [];
        DirectGateway.Move? decision = DirectGateway.ChooseMove(
            Report(At(1, 0, 77)),
            Report(At(2, 1200)),
            4000,
            [],
            _ => false,
            validationBlocked: _ => true,
            blockedComponent: seen.Add
        );
        Check(decision is { Reason: "co-location-blocked" }, "both sides blocked is the incident");
        Check(seen.Count == 1, $"one blocked component reported, got {seen.Count}");
        DirectGateway.Move stuck = seen[0];
        Check(stuck.Blocked is [1, 2], "the incident names both blocked members");
        Check(stuck.Clients == 1, $"the client counts, got {stuck.Clients}");
        Check(stuck.Retry is [2], "the retry releases the client-less side (2)");
        // Mirrored: the client side as the target. Still the drone.
        DirectGateway.ChooseMove(
            Report(At(2, 1200)),
            Report(At(1, 0, 77)),
            4000,
            [],
            _ => false,
            validationBlocked: _ => true,
            blockedComponent: seen.Add
        );
        Check(seen[^1].Retry is [2], "the client-less side is retried whichever side it is on");
        // A component reported even when another pair's move wins the pass: the planner reports every one.
        seen.Clear();
        DirectGateway.ChooseMove(
            Report(At(1, 0, 77), At(5, 100_000)),
            Report(At(2, 1200), At(6, 101_000)),
            4000,
            [],
            _ => false,
            validationBlocked: id => id is 1 or 2,
            blockedComponent: seen.Add
        );
        Check(seen.Count == 1 && seen[0].Blocked is [1, 2], "the blocked component beside a move");

        // The watch, on a fake clock and the production defaults: log 60 s, alarm 300 s, retry 60 s.
        DateTime now = new(2026, 12, 5, 3, 4, 0, DateTimeKind.Utc);
        ColocationBlockedWatch watch = new(
            () => now,
            TimeSpan.FromSeconds(60),
            TimeSpan.FromSeconds(300),
            TimeSpan.FromSeconds(60)
        );
        ColocationBlockedWatch.Blocked drone = new(1, 1, [2]);
        int logs = 0,
            alarms = 0;
        List<(int Second, ulong[] Release)> retries = [];
        for (int second = 0; second <= 600; second++)
        {
            now = now.AddSeconds(second == 0 ? 0 : 1);
            foreach (ColocationBlockedWatch.Verdict verdict in watch.Observe([drone]))
            {
                logs += verdict.Log ? 1 : 0;
                alarms += verdict.Alarm ? 1 : 0;
                if (verdict.Alarm)
                    Check(verdict.For >= TimeSpan.FromSeconds(300), "no alarm before 300 s");
                if (verdict.Release.Length != 0)
                    retries.Add((second, verdict.Release));
            }
        }
        // 0.3.46 logged 601 lines here, no alarm and no retry.
        Check(logs == 11, $"INCIDENT once a minute: 11 in 600 s, got {logs}");
        Check(alarms == 1, $"one ALARM within the hour, got {alarms}");
        Check(
            retries.Count == 10 && retries.All(x => x.Release is [2]) && retries[0].Second == 60,
            $"the drone side retried every 60 s from 60 s: {string.Join(",", retries.Select(x => x.Second))}"
        );

        // Without a client nobody is kept from anything: logged, but neither paged nor retried.
        ColocationBlockedWatch quiet = new(
            () => now,
            TimeSpan.Zero,
            TimeSpan.Zero,
            TimeSpan.FromSeconds(1)
        );
        for (int second = 0; second < 10; second++, now = now.AddSeconds(1))
            foreach (ColocationBlockedWatch.Verdict verdict in quiet.Observe([new(9, 0, [10])]))
                Check(
                    verdict.Log && !verdict.Alarm && verdict.Release.Length == 0,
                    "a client-less block is logged only"
                );

        // A retry takes the released member out of the incident set for a few passes; the episode, and so its age and
        // its alarm, carries on. Gone longer than two minutes, a new block is a new episode.
        ColocationBlockedWatch gaps = new(
            () => now,
            TimeSpan.FromSeconds(60),
            TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(10)
        );
        gaps.Observe([drone]);
        now = now.AddSeconds(25);
        gaps.Observe([]);
        now = now.AddSeconds(10);
        ColocationBlockedWatch.Verdict back = gaps.Observe([drone])[0];
        Check(back.For == TimeSpan.FromSeconds(35) && back.Alarm, "a short gap keeps the episode");
        now = now.AddMinutes(3);
        gaps.Observe([]);
        back = gaps.Observe([drone])[0];
        Check(back.For == TimeSpan.Zero && !back.Alarm, "a long gap ends the episode");

        // Retry off (0): never released.
        ColocationBlockedWatch off = new(() => now, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
        for (int second = 0; second < 5; second++, now = now.AddSeconds(1))
            Check(off.Observe([drone])[0].Release.Length == 0, "retry 0 is off");
    }
}
