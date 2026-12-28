using System.Diagnostics;

namespace ClusterRegistry;

/// <summary>
/// SE-2273: the round trips of one relay link over the last two minutes, one sample per answered heartbeat. A
/// heartbeat's clock starts before it waits for the send lock and stops when its echo is read, so the time it spends
/// behind bulk data on the link, in either direction, is part of the number, as it is for every control message.
/// </summary>
internal sealed class RoundTripWindow
{
    /// <summary>About 120 samples, so p99 is the second slowest: one slow heartbeat does not move it. A burst
    /// leaves the window before Quasar's rtt_high alert, which wants five minutes above the limit.</summary>
    public static readonly TimeSpan Length = TimeSpan.FromMinutes(2);

    private readonly object _lock = new();
    private readonly Queue<(TimeSpan At, double Ms)> _samples = new();
    private readonly Dictionary<long, TimeSpan> _sent = new();

    /// <summary>The monotonic clock the callers pass in: a stepped wall clock must not make round trips.</summary>
    public static TimeSpan Now => Stopwatch.GetElapsedTime(0);

    /// <summary>Starts over for a new connection.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _samples.Clear();
            _sent.Clear();
        }
    }

    public void Sent(long seq, TimeSpan now)
    {
        lock (_lock)
        {
            Expire(now);
            _sent[seq] = now;
        }
    }

    /// <summary>An echo of a heartbeat this connection did not send, or a second one, counts for nothing.</summary>
    public void Echoed(long seq, TimeSpan now)
    {
        lock (_lock)
        {
            if (_sent.Remove(seq, out TimeSpan sent))
                _samples.Enqueue((now, Math.Max(0, (now - sent).TotalMilliseconds)));
            Expire(now);
        }
    }

    /// <summary>The nearest-rank percentiles; null without a sample.</summary>
    public (double P50, double P99)? Percentiles(TimeSpan now)
    {
        double[] sorted;
        lock (_lock)
        {
            Expire(now);
            sorted = [.. _samples.Select(s => s.Ms).Order()];
        }
        if (sorted.Length == 0)
            return null;
        double At(double quantile) =>
            Math.Round(sorted[(int)Math.Ceiling(quantile * sorted.Length) - 1], 1);
        return (At(0.50), At(0.99));
    }

    private void Expire(TimeSpan now)
    {
        while (_samples.TryPeek(out var oldest) && now - oldest.At > Length)
            _samples.Dequeue();
        // A relay from before SE-2273 never echoes.
        foreach (long seq in _sent.Where(x => now - x.Value > Length).Select(x => x.Key).ToArray())
            _sent.Remove(seq);
    }
}
