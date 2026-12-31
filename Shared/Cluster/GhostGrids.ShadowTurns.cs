using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Threading.Tasks;

namespace ClusterPlugin;

/// <summary>
/// SE-3377: the states of a unit are read and compared off the control server's listener thread, those of one unit in the
/// order they came. A state of a large base with blueprints took the listener 3 to 4.6 s, and every other request to the
/// node waited behind it: the announcements, and the unit's own end marker with the base standing still.
/// </summary>
internal static partial class GhostGrids
{
    /// <summary>The peers' limit for one request (<see cref="PeerClient"/>). After it the source has given up on it.</summary>
    private const int PeerTimeoutMs = 10_000;

    /// <summary>Per unit: the last request taken, and since when requests of it have been worked on without a gap.</summary>
    private static readonly Dictionary<string, (Task Last, long SinceMs)> ShadowTurns = new();

    /// <summary>Listener thread: false when the request is no state of a unit.</summary>
    internal static bool DispatchShadow(HttpListenerContext context, Action serve)
    {
        if (
            context.Request.HttpMethod != "POST"
            || !context.Request.Url.AbsolutePath.EndsWith(
                "/ghost-shadow",
                StringComparison.OrdinalIgnoreCase
            )
        )
            return false;
        // A source before SE-3377 doesn't name the unit: its states keep the order among each other.
        InTurn(
            context.Request.QueryString["unit"] ?? "of " + context.Request.QueryString["source"],
            TestLinkDelay.Carry(serve)
        );
        return true;
    }

    /// <summary>Any thread: runs <paramref name="serve"/> on the pool, after what came before it for this key.</summary>
    private static void InTurn(string key, Action serve)
    {
        void Run(Task before)
        {
            try
            {
                serve();
            }
            catch (Exception exception)
            {
                Log("state of unit " + key + " failed: " + exception);
            }
        }

        lock (ShadowTurns)
        {
            bool busy = ShadowTurns.TryGetValue(key, out (Task Last, long SinceMs) turn);
            Task last = (busy ? turn.Last : Task.CompletedTask).ContinueWith(
                Run,
                TaskScheduler.Default
            );
            ShadowTurns[key] = (last, busy ? turn.SinceMs : Environment.TickCount64);
            last.ContinueWith(
                done =>
                {
                    lock (ShadowTurns)
                        if (ShadowTurns.TryGetValue(key, out var now) && now.Last == done)
                            ShadowTurns.Remove(key);
                },
                TaskScheduler.Default
            );
        }
    }

    /// <summary>
    /// Any thread: a state of the unit is arriving, being compared or applied here. Meanwhile this node is not silent
    /// about it, and its answer to the Registry's probe waits: "not started" binds it, and it would refuse the end marker
    /// it is just working on. Not longer than the source waits for its answer.
    /// </summary>
    internal static bool WorksOn(long unit)
    {
        lock (ShadowTurns)
            return ShadowTurns.TryGetValue(
                    unit.ToString(CultureInfo.InvariantCulture),
                    out (Task Last, long SinceMs) turn
                )
                && Environment.TickCount64 - turn.SinceMs < PeerTimeoutMs;
    }

    /// <summary>States of one unit keep their order, another unit's don't wait for them, and one that fails holds up
    /// nothing.</summary>
    internal static void ShadowTurnsSelfTest()
    {
        static void Check(bool ok, string what)
        {
            if (!ok)
                throw new InvalidOperationException("shadow turns: " + what);
        }
        const long slow = -9_300_001,
            other = -9_300_002;
        using var release = new System.Threading.ManualResetEventSlim();
        using var passed = new System.Threading.ManualResetEventSlim();
        using var ended = new System.Threading.ManualResetEventSlim();
        List<int> order = new();
        InTurn(
            slow.ToString(CultureInfo.InvariantCulture),
            () =>
            {
                release.Wait(5000);
                order.Add(1);
                throw new InvalidOperationException("self-test, expected");
            }
        );
        InTurn(
            slow.ToString(CultureInfo.InvariantCulture),
            () =>
            {
                order.Add(2);
                ended.Set();
            }
        );
        InTurn(other.ToString(CultureInfo.InvariantCulture), passed.Set);
        Check(passed.Wait(5000), "a unit waits for another one's state");
        Check(WorksOn(slow), "a state being worked on is not seen");
        release.Set();
        Check(ended.Wait(5000), "a state that failed holds up the next one");
        Check(order.Count == 2 && order[0] == 1, "the states of a unit changed their order");
        Check(
            System.Threading.SpinWait.SpinUntil(() => !WorksOn(slow), 5000),
            "a unit counts as worked on after its last state"
        );
    }
}
