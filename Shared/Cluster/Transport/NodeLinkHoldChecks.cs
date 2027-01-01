using System;
using LiteNetLib;

namespace ClusterPlugin;

/// <summary>
/// SE-2197 (acceptance finding on the two-region bed, short cut): the region node dropped a cross-region player at the
/// main relay's peer timeout, so the Gateway's hold re-attached a client the node had already removed. A lost link's
/// clients are now held: what is sent to them queues, the relay's re-attach resumes them on the new link with their queue,
/// and only a release (the window run out, the game closing the session) lets them go. Pure NodeLinkState checks, run by
/// the node self-test section node-link-hold and by Test/NodeLinkHold.
/// </summary>
internal static class NodeLinkHoldChecks
{
    public static void Run(Action<bool, string> check)
    {
        var state = new NodeLinkState<object>();
        object main = new object(),
            back = new object(),
            other = new object();
        check(state.TryConnect(main) && state.TryConnect(other, "eu1"), "two relay links connect");
        check(
            state.Attach(1, main) && state.Attach(2, main) && state.Attach(3, other),
            "three clients attach"
        );
        state.GrantCredit(1, 2000, main);

        ulong[] held = state.Hold(main);
        check(
            held.Length == 2 && state.IsHeld(1) && state.IsHeld(2),
            "a lost link holds both of its clients"
        );
        check(
            !state.IsHeld(3) && state.Contains(3, other),
            "the other relay's client is untouched"
        );
        check(state.Contains(1), "a held client is still known (the game keeps its session)");
        check(!state.IsLink(main), "the lost link itself is gone");

        var frame = new PendingRelay(new byte[100], 0, DeliveryMethod.ReliableOrdered);
        check(
            state.SendOrQueue(1, frame, out PendingRelay immediate) && immediate.Data == null,
            "a frame to a held client queues, its credit gone with the link"
        );

        check(state.TryConnect(back), "the relay's link comes back");
        check(
            state.Resume(1, back, out bool overflowed) && !overflowed,
            "the re-attach resumes client 1"
        );
        check(!state.IsHeld(1) && state.Contains(1, back), "client 1 goes on through the new link");
        PendingRelay[] flushed = state.GrantCredit(1, 2000, back);
        check(
            flushed.Length == 1 && flushed[0].Data.Length == 100,
            "its queued frame goes out on the new link's credit"
        );
        check(!state.Resume(1, back, out _), "a second re-attach is no resume");

        check(state.Release(2) && !state.Contains(2), "the window run out lets client 2 go");
        check(!state.Release(2) && !state.Release(1), "a release only takes a held client");

        // SE-3133: counted by size alone, the window let 40,000 of these go at once, and the client's channel takes 8,192.
        state.Attach(8, back);
        state.GrantCredit(8, 4 * 1024 * 1024, back);
        int gone = 0;
        while (state.SendOrQueue(8, frame, out PendingRelay sent) && sent.Data != null)
            gone++;
        check(gone is > 2000 and < 4096, $"a full window lets {gone} small packets go");
        state.Detach(8);

        // Overflow: a held client whose queue fills up is let go when it comes back, not resumed blind.
        state.Attach(4, back);
        state.Hold(back);
        var big = new PendingRelay(new byte[1024 * 1024], 0, DeliveryMethod.ReliableOrdered);
        bool accepted = true;
        for (int i = 0; i < 6; i++)
            accepted &= state.SendOrQueue(4, big, out _);
        check(accepted, "a held client's sends never fail back to the game");
        object again = new object();
        state.TryConnect(again);
        check(
            state.Resume(4, again, out bool full) && full,
            "past the queue cap the resume says overflowed"
        );

        // A plain Detach (the relay detached the client) also ends a hold.
        state.Attach(5, again);
        state.Hold(again);
        check(state.Detach(5) && !state.IsHeld(5), "a detach ends a hold");

        // SE-2199 freeze case 2: the relay's link came back and its first frame for a held client is the Gateway's
        // stale Detach. It must end the hold, or the next Attach resumes a session the Gateway gave up.
        object relinked = new object();
        state.TryConnect(relinked);
        state.Attach(6, relinked);
        state.Hold(relinked);
        object fresh = new object();
        state.TryConnect(fresh);
        check(
            state.Detach(6, fresh) && !state.IsHeld(6) && !state.Contains(6),
            "a detach through the relay's new link ends the hold"
        );
        check(
            !state.Resume(6, fresh, out _) && state.Attach(6, fresh),
            "the next attach is a new one, not a resume"
        );
        state.Attach(7, again);
        check(
            !state.Detach(7, fresh) && state.Contains(7, again),
            "a detach through another link still leaves a live binding alone"
        );

        // SE-3145: packets the Gateway relays for a client that isn't attached.
        int Reports(ulong client, long from, long to)
        {
            int reports = 0;
            for (long now = from; now < to; now += 100)
                if (state.ReportStray(client, now))
                    reports++;
            return reports;
        }
        check(
            Reports(8, 1_000, 5_900) == 0,
            "packets under way at a detach are dropped without a report"
        );
        check(Reports(8, 5_900, 9_000) == 3, "packets that keep coming are reported once a second");
        check(Reports(8, 20_000, 24_000) == 0, "packets after a pause start over");
        state.Attach(8, fresh);
        check(Reports(8, 24_000, 40_000) == 0, "a client attached through another link is fine");
        state.Detach(8);
        check(Reports(8, 40_000, 44_000) == 0, "the next detach starts over");
    }
}
