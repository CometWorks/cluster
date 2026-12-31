using System;
using System.Collections.Generic;
using System.Threading;

namespace ClusterPlugin;

/// <summary>
/// SE-3016: the units a node has read from a save and still has to build, and how many of them one frame builds. A
/// node given many units at once (a cluster start, the units of a dead node) built all of them in the frame their
/// saves arrived in: 48 units with 79,440 blocks held one frame for 28 s, and the Gateway closes a node after 45 s
/// without a frame. Now a frame builds units until <c>unit.buildBudgetMs</c> is spent and leaves the rest to the next
/// frames. A unit's grids enter the world in one frame, so one that takes longer than the budget builds alone in its
/// frame. The grids of a large one are made over the frames before (SE-3335), and the queue is <see cref="Held"/>
/// meanwhile. Game thread only, except <see cref="Count"/>. Without the game.
/// </summary>
internal sealed class UnitBuildQueue
{
    private readonly Func<long> m_nowMs;
    private readonly List<(long Unit, int Blocks, bool Static, Action Build)> m_waiting = new();
    private int m_count;

    /// <param name="nowMs">A monotonic clock in milliseconds; the tests pass their own.</param>
    internal UnitBuildQueue(Func<long> nowMs = null) =>
        m_nowMs = nowMs ?? (() => Environment.TickCount64);

    /// <summary>Any thread: the units waiting, with the one a frame is building right now.</summary>
    internal int Count => Volatile.Read(ref m_count);

    /// <summary>A build that goes on over the next frames sets this: no other unit is built until it is done, so the order
    /// stays.</summary>
    internal bool Held { get; set; }

    /// <summary>The blocks of the waiting units, as far as their saves told.</summary>
    internal long Blocks { get; private set; }

    /// <summary>Queues the build of <paramref name="unit"/>. <paramref name="blocks"/> and
    /// <paramref name="hasStatic"/> (one of its grids is static) are what its copy told, 0 and false when unknown; they
    /// decide its turn (<see cref="RunFrame"/>). <paramref name="build"/> must not throw.</summary>
    internal void Add(long unit, int blocks, bool hasStatic, Action build)
    {
        m_waiting.Add((unit, blocks, hasStatic, build));
        Blocks += blocks;
        Interlocked.Increment(ref m_count);
    }

    /// <summary>
    /// One frame's share: builds the next unit, then goes on while less than <paramref name="budgetMs"/> has passed
    /// since the call. Of the waiting units the next is one with a static grid before one without, then the one with
    /// the most blocks, then the one that arrived first. That is the Gateway's rule for a unit's supports, "static and
    /// bigger first" (<c>UnitRestPlacement.Neighbors</c>, SE-2943), with blocks standing in for the volume of the grid
    /// boxes: a pad is built before the ship resting on it. The order the Gateway decided the loads in does not reach
    /// this queue, since every save is read on a thread of its own and the small ones arrive first. Zero or less is no
    /// limit: every waiting unit builds in this frame, in the same order. Returns the units built.
    /// </summary>
    internal List<long> RunFrame(int budgetMs)
    {
        List<long> built = new();
        long started = m_nowMs();
        while (m_waiting.Count > 0 && !Held)
        {
            int next = 0;
            for (int i = 1; i < m_waiting.Count; i++)
                if (
                    (m_waiting[i].Static, m_waiting[i].Blocks).CompareTo(
                        (m_waiting[next].Static, m_waiting[next].Blocks)
                    ) > 0
                )
                    next = i;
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
