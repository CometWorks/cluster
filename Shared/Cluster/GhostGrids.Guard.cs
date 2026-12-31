using System;
using System.Collections.Generic;
using System.Linq;
using Shared.Tools;

namespace ClusterPlugin;

/// <summary>SE-3379: an exception in the ghost grid tick costs the unit or the step it came from, and only this frame.
/// It used to end the frame's tick for every unit of the node, also for one that was due to stop.</summary>
internal static partial class GhostGrids
{
    private static readonly Dictionary<string, LogGate> FailureGates = new();

    /// <summary>Game thread: one step of the tick, for what is no unit's own.</summary>
    private static void Step(string name, Action step)
    {
        try
        {
            step();
        }
        catch (Exception exception)
        {
            Failed(name, 0, exception);
        }
    }

    /// <summary>Game thread: <paramref name="action"/> for each unit, whatever happens to the ones before it.</summary>
    private static void EachUnit<T>(
        string part,
        IEnumerable<T> items,
        Func<T, long> unitOf,
        Action<T> action,
        Action<string, long, Exception> failed = null
    )
    {
        foreach (T item in items)
            try
            {
                action(item);
            }
            catch (Exception exception)
            {
                (failed ?? Failed)(part, unitOf(item), exception);
            }
    }

    /// <summary>Game thread. <paramref name="unit"/>: the unit or grid it was about, or 0.</summary>
    private static void Failed(string part, long unit, Exception exception)
    {
        if (!FailureGates.TryGetValue(part, out LogGate gate))
            gate = new LogGate(60_000);
        bool pass = gate.Pass(Environment.TickCount64, out int unlogged);
        FailureGates[part] = gate;
        if (pass)
            Log(
                $"tick failed at {part}{(unit == 0 ? "" : " " + unit)} ({unlogged} more since the last such line, logged once a minute): {exception}"
            );
    }

    /// <summary>A grant is given back while its shadow stream still lives, and a unit's failure is its own.</summary>
    internal static void StaleGrantSelfTest()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("stale-grant: " + what);
        }
        UnitNodeState state = new(1);
        state.OnDecision(1, "here", "here", mayDrop: true);
        Check(state.OnGrant(2, "there"), "the first grant is taken");
        ShadowStream stream = new() { Unit = 1, Grant = 2 };
        Check(!MayFlip(stream, state.FlipGrant), "flips before the target has a state");
        stream.Acked = new Dictionary<long, GridState>();
        Check(MayFlip(stream, state.FlipGrant), "no flip with the grant's own stream");
        state.Abandon();
        Check(!MayFlip(stream, state.FlipGrant), "flips after the grant was given back");
        Check(state.OnGrant(4, "elsewhere"), "the next grant is taken");
        Check(!MayFlip(stream, state.FlipGrant), "flips the next grant with the old stream");

        List<long> ran = new(),
            failed = new();
        EachUnit(
            "self-test",
            new long[] { 1, 2, 3 },
            unit => unit,
            unit =>
            {
                if (unit == 2)
                    throw new InvalidOperationException();
                ran.Add(unit);
            },
            (_, unit, _) => failed.Add(unit)
        );
        Check(
            ran.SequenceEqual(new long[] { 1, 3 }) && failed.SequenceEqual(new long[] { 2 }),
            "one unit's failure reaches the others"
        );
    }
}
