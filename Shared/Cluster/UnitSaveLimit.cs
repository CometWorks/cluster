namespace ClusterPlugin;

/// <summary>
/// SE-3088: how long a unit's save may take to reach the Registry. The Registry calls' 10 s were too short for a big ship on a
/// slow link between two hosts: each try started again from its first byte, and the save grew minutes old. So an upload
/// gets 30 s, but still 10 s from its start when something waits for it: a maintenance pause (every node's game thread
/// holds until the writes are in), or a periodic save on a node that stops or no longer simulates the unit, whose final
/// save goes out after this one. A periodic save also needs a slow slot (<see cref="UnitSaveSlots"/>) from then on.
/// </summary>
internal static class UnitSaveLimit
{
    internal const long UploadMs = 30_000;
    internal const long WaitedForMs = 10_000;

    /// <summary>A periodic save that takes longer moves to a slow slot, or ends at <see cref="WaitedForMs"/> when none
    /// is free.</summary>
    internal const long SlowMs = 2_000;

    /// <summary>A failed periodic save is due again this much later, not a whole save period.</summary>
    internal const long RetryMs = 10_000;

    internal static bool Over(
        long elapsedMs,
        bool pauseRequested,
        bool periodic,
        bool stopping,
        bool simulates,
        bool room = true
    ) =>
        elapsedMs
        >= (
            pauseRequested || periodic && (stopping || !simulates || !room) ? WaitedForMs : UploadMs
        );
}

/// <summary>
/// SE-3088: the periodic unit saves on their way, a few at a time. A save starts in a normal slot and moves to a slow
/// one after <see cref="UnitSaveLimit.SlowMs"/>. A save that failed is tried again only in a slow slot, so a unit whose
/// saves don't get through takes a normal slot from the others once, for 10 s at most.
/// </summary>
internal sealed class UnitSaveSlots
{
    internal const int PerKind = 4;

    private int m_normal;
    private int m_slow;

    internal int InFlight
    {
        get
        {
            lock (this)
                return m_normal + m_slow;
        }
    }

    /// <summary>Null when no slot of the kind is free.</summary>
    internal Slot TryTake(bool retry)
    {
        lock (this)
        {
            if ((retry ? m_slow : m_normal) >= PerKind)
                return null;
            if (retry)
                m_slow++;
            else
                m_normal++;
            return new Slot(this, retry);
        }
    }

    internal sealed class Slot
    {
        private readonly UnitSaveSlots m_slots;
        private bool m_isSlow;

        internal Slot(UnitSaveSlots slots, bool slow)
        {
            m_slots = slots;
            m_isSlow = slow;
        }

        /// <summary>Gives the normal slot back for a slow one; false when none is free.</summary>
        internal bool Slow()
        {
            lock (m_slots)
            {
                if (m_isSlow)
                    return true;
                if (m_slots.m_slow >= PerKind)
                    return false;
                m_slots.m_normal--;
                m_slots.m_slow++;
                return m_isSlow = true;
            }
        }

        internal void Release()
        {
            lock (m_slots)
            {
                if (m_isSlow)
                    m_slots.m_slow--;
                else
                    m_slots.m_normal--;
            }
        }
    }
}
