using System;
using System.Collections.Generic;
using System.Threading;

namespace ClusterPlugin;

/// <summary>
/// SE-3016: the units a node has read from a save and still has to build, and how many of them one frame builds. A
/// node given many units at once (a cluster start, the units of a dead node) built all of them in the frame their
/// saves arrived in: 48 units with 79,440 blocks held one frame for 28 s, and the Gateway closes a node after 45 s
/// without a frame. Now a frame builds units until <c>unit.buildBudgetMs</c> is spent and leaves the rest to the next
/// frames. A unit is never split, so one that takes longer than the budget builds alone in its frame. Game thread
/// only, except <see cref="Count"/>. Without the game.
/// </summary>
internal sealed class UnitBuildQueue
{
    private readonly Func<long> m_nowMs;
    private readonly List<(long Unit, int Blocks, bool Waited, Action Build)> m_waiting = new();
    private int m_count;

    /// <param name="nowMs">A monotonic clock in milliseconds; the tests pass their own.</param>
    internal UnitBuildQueue(Func<long> nowMs = null) =>
        m_nowMs = nowMs ?? (() => Environment.TickCount64);

    /// <summary>Any thread: the units waiting, with the one a frame is building right now.</summary>
    internal int Count => Volatile.Read(ref m_count);

    /// <summary>The blocks of the waiting units, as far as their saves told.</summary>
    internal long Blocks { get; private set; }

    /// <summary>Queues the build of <paramref name="unit"/>. <paramref name="waited"/>: somebody waits for this unit
    /// (a body is aboard, or it was simulated here a moment ago), so it builds before the units nobody waits for.
    /// <paramref name="build"/> must not throw.</summary>
    internal void Add(long unit, int blocks, bool waited, Action build)
    {
        m_waiting.Add((unit, blocks, waited, build));
        Blocks += blocks;
        Interlocked.Increment(ref m_count);
    }

    /// <summary>
    /// One frame's share: builds the next unit, then goes on while less than <paramref name="budgetMs"/> has passed
    /// since the call. The waited-for units go first; inside each group the order of <see cref="Add"/> holds. Zero or
    /// less is no limit: every waiting unit builds in this frame, as before SE-3016. Returns the units built.
    /// </summary>
    internal List<long> RunFrame(int budgetMs)
    {
        List<long> built = new();
        long started = m_nowMs();
        while (m_waiting.Count > 0)
        {
            int next = Math.Max(0, m_waiting.FindIndex(entry => entry.Waited));
            (long unit, int blocks, _, Action build) = m_waiting[next];
            m_waiting.RemoveAt(next);
            Blocks -= blocks;
            try
            {
                build();
            }
            finally
            {
                Interlocked.Decrement(ref m_count);
            }
            built.Add(unit);
            if (budgetMs > 0 && m_nowMs() - started >= budgetMs)
                break;
        }
        return built;
    }
}
