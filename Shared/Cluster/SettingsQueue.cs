using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using VRageMath;

namespace ClusterPlugin;

/// <summary>SE-3228: which changed settings go to the ghosts next. A value that changed several times goes once, as it is
/// then, and again after that many ms at the earliest. They go in the order in which they came, as long as there
/// is room. <see cref="Note"/> from any thread, the rest from the game thread.</summary>
internal sealed class SettingsQueue(int valueMs = SettingsQueue.ValueMs)
{
    internal const int ValueMs = 1000;

    /// <summary>Bytes per flush, 20 kB a second. One value may be larger: the next ones wait until it is paid off.</summary>
    internal const int RoomPerFlush = 2000;

    internal readonly record struct Key(long Grid, Vector3I Cell, byte Id);

    /// <summary>What is in one of the two queues.</summary>
    private readonly ConcurrentDictionary<Key, byte> m_due = new();
    private readonly ConcurrentQueue<Key> m_line = new();

    /// <summary>Sent too short a time ago: they get in line when that is over.</summary>
    private readonly PriorityQueue<Key, long> m_early = new();
    private readonly Dictionary<Key, long> m_sent = new();
    private int m_room;

    internal void Note(Key key)
    {
        if (!m_due.ContainsKey(key) && m_due.TryAdd(key, 0))
            m_line.Enqueue(key);
    }

    /// <param name="now">In ms.</param>
    /// <param name="send">Sends the value as it is now and returns its size.</param>
    internal void Flush(long now, Func<Key, int> send)
    {
        m_room = Math.Min(m_room + RoomPerFlush, RoomPerFlush);
        while (m_early.TryPeek(out Key next, out long due) && due <= now)
        {
            m_early.Dequeue();
            m_line.Enqueue(next);
        }
        while (m_room > 0 && m_line.TryDequeue(out Key key))
        {
            if (m_sent.TryGetValue(key, out long last) && now - last < valueMs)
            {
                m_early.Enqueue(key, last + valueMs);
                continue;
            }
            // First, so that a change during the send counts as a new one.
            m_due.TryRemove(key, out _);
            m_sent[key] = now;
            m_room -= send(key);
        }
    }

    /// <summary>What the grid sent since <paramref name="since"/> goes out once more.</summary>
    internal void Again(long grid, long since)
    {
        foreach ((Key key, long ms) in m_sent)
            if (key.Grid == grid && ms >= since)
                Note(key);
    }

    internal void Forget(long before)
    {
        foreach ((Key key, long ms) in m_sent)
            if (ms < before)
                m_sent.Remove(key);
    }

    internal void Clear()
    {
        // The line first: a value noted in between goes twice then, and not never.
        m_line.Clear();
        m_due.Clear();
        m_early.Clear();
        m_sent.Clear();
    }
}
