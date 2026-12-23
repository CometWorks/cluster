using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2860: the parts of the weapon batches (GhostGrids.Weapons.cs) that need no game: how a batch is posted until its
/// fate is known, and which of its parts can be sent.
/// </summary>
internal static class WeaponRelay
{
    /// <summary>A batch is posted until it is answered or this long has passed.</summary>
    internal const int GiveUpMs = 20_000;

    /// <summary>
    /// Posts until there is an answer. After a failure that proves the receiver did not take the batch it posts once
    /// more and then gives up with <c>Undelivered</c> set: the sender may undo what it sent. After any other failure (a
    /// timeout, a broken connection) the receiver may have taken the batch, or may still take it, so only its answer
    /// settles that: it is posted on, and the receiver answers a repeat with the first answer. Without an answer until
    /// <paramref name="giveUpMs"/> the fate stays unknown, and undoing it could make it happen twice.
    /// </summary>
    internal static async Task<(TAnswer Answer, bool Undelivered, string Failure)> Send<TAnswer>(
        Func<Task<TAnswer>> post,
        int giveUpMs = GiveUpMs,
        int pauseMs = 250
    )
        where TAnswer : class
    {
        long start = Environment.TickCount64;
        bool maybeTaken = false;
        string failure = null;
        for (int attempt = 0; attempt < 2 || maybeTaken; attempt++)
        {
            if (attempt > 0)
            {
                if (Environment.TickCount64 - start + pauseMs > giveUpMs)
                    break;
                await Task.Delay(pauseMs).ConfigureAwait(false);
            }
            try
            {
                if (await post().ConfigureAwait(false) is { } answer)
                    return (answer, false, null);
                failure = "empty answer";
                maybeTaken = true;
            }
            catch (Exception exception)
            {
                failure = exception.Message;
                maybeTaken |= !NotTaken(exception);
            }
        }
        return (null, !maybeTaken, failure);
    }

    /// <summary>The failure proves that the receiver did nothing with the request: it was never sent, or it was
    /// refused before it was read.</summary>
    internal static bool NotTaken(Exception exception) =>
        exception is HttpRequestException failure
        && (
            failure.StatusCode is { } status
                ? status == HttpStatusCode.ServiceUnavailable || (int)status is >= 400 and < 500
                : failure.HttpRequestError
                    is HttpRequestError.ConnectionError
                        or HttpRequestError.NameResolutionError
        );

    /// <summary>The parts that can be written as JSON: a NaN or an infinity in one of them must not cost the
    /// others.</summary>
    internal static T[] Sendable<T>(T[] parts) =>
        parts
            .Where(part =>
            {
                try
                {
                    JsonSerializer.Serialize(part);
                    return true;
                }
                catch (ArgumentException)
                {
                    return false;
                }
            })
            .ToArray();
}

/// <summary>
/// SE-2860: the batches that wait for the game thread, by source. The control listener puts them in and never waits;
/// the game thread takes every waiting batch in its next frame, each source's in the order it numbered them. A batch
/// is applied once: a repeat gets the task of the first. A source that has <c>limit</c> batches waiting is turned away.
/// Thread-safe.
/// </summary>
internal sealed class WeaponInbox<TBatch, TAnswer>(int limit, long keepMs)
{
    private readonly Dictionary<
        string,
        PriorityQueue<(TBatch Batch, TaskCompletionSource<TAnswer> Answer), long>
    > m_waiting = new();
    private readonly Dictionary<(string Source, long Seq), Task<TAnswer>> m_answers = new();
    private readonly Queue<((string Source, long Seq) Key, long Ms)> m_answered = new();

    /// <summary>The answer to come, or null when the source has too many waiting. With <paramref name="added"/> set
    /// the caller has the game thread call <see cref="ApplyNext"/> once.</summary>
    internal Task<TAnswer> Put(string source, long seq, TBatch batch, out bool added)
    {
        added = false;
        lock (m_answers)
        {
            if (m_answers.TryGetValue((source, seq), out Task<TAnswer> known))
                return known;
            if (!m_waiting.TryGetValue(source, out var waiting))
                m_waiting[source] = waiting = new();
            if (waiting.Count >= limit)
                return null;
            // The answer is written on a pool thread, never by the game thread that completes it.
            TaskCompletionSource<TAnswer> answer = new(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            waiting.Enqueue((batch, answer), seq);
            added = true;
            return m_answers[(source, seq)] = answer.Task;
        }
    }

    /// <summary>Game thread: applies the source's waiting batch with the lowest number.</summary>
    internal void ApplyNext(string source, Func<TBatch, TAnswer> apply, long nowMs)
    {
        (TBatch Batch, TaskCompletionSource<TAnswer> Answer) next;
        lock (m_answers)
        {
            if (
                !m_waiting.TryGetValue(source, out var waiting)
                || !waiting.TryDequeue(out next, out long seq)
            )
                return;
            // Kept by age, counted from here: a sender that gives up after WeaponRelay.GiveUpMs never repeats a batch
            // whose answer is gone.
            m_answered.Enqueue(((source, seq), nowMs));
            while (m_answered.TryPeek(out var oldest) && nowMs - oldest.Ms > keepMs)
                m_answers.Remove(m_answered.Dequeue().Key);
        }
        try
        {
            next.Answer.SetResult(apply(next.Batch));
        }
        catch (Exception exception)
        {
            next.Answer.SetException(exception);
        }
    }
}

/// <summary>SE-2860: what waits for a frame of its own, first in, first out. Not thread-safe.</summary>
internal sealed class HeldUntil<T>
{
    private readonly Queue<(long Frame, T Item)> m_held = new();

    /// <summary>Holds the item until <paramref name="frame"/> is over. Later items don't move that.</summary>
    internal void Add(long frame, T item) => m_held.Enqueue((frame, item));

    internal bool TryTake(long now, out T item)
    {
        bool due = m_held.TryPeek(out (long Frame, T Item) first) && now > first.Frame;
        item = due ? m_held.Dequeue().Item : default;
        return due;
    }
}

/// <summary>
/// SE-2860: the ghosts an explosion's rays can meet, looked up once per explosion instead of once per ray. A ray ends in
/// the center, so everything on it is at most its length from there. Game thread.
/// </summary>
internal sealed class NearBlast<T>
{
    private readonly List<T> m_near = new();
    private Vector3D m_center;
    private long m_frame = -1;
    private double m_reach;

    /// <summary>All with a gap to the center of at most <paramref name="reach"/>, and maybe some farther ones.</summary>
    internal List<T> Of(
        Vector3D center,
        double reach,
        long frame,
        Func<IEnumerable<T>> all,
        Func<T, double> gap
    )
    {
        if (frame == m_frame && center == m_center && reach <= m_reach)
            return m_near;
        m_center = center;
        m_frame = frame;
        m_reach = reach;
        m_near.Clear();
        foreach (T one in all())
            if (gap(one) <= reach)
                m_near.Add(one);
        return m_near;
    }
}
