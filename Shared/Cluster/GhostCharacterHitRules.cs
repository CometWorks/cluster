using System;
using System.Collections.Generic;
using System.Linq;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3032: the rules of the damage relay of ghost characters (GhostCharacters.Hits.cs) that need no game: which
/// damage types cross nodes, how a relayed hit is checked on the node that simulates the victim, and the rate cap.
/// Checked by Test/GhostGrids.
/// </summary>
internal static class GhostCharacterHitRules
{
    internal const string Explosion = "Explosion";
    internal const string Environment = "Environment";

    /// <summary>The game's contact threshold: a slower contact does no damage (MyCharacter's contact callback).</summary>
    internal const float RamSpeed = 3;

    /// <summary>What a ship tool, a hand drill or a welder does to a character per call; the hand grinder does 4.</summary>
    internal const float ToolDamage = 20;

    /// <summary>One call per hit: sent with the next frame's batch.</summary>
    private static readonly HashSet<string> Single = new() { "Bullet", "Bolt", "Rocket" };

    /// <summary>Called every frame or every few frames while it lasts: summed for a few frames.</summary>
    private static readonly HashSet<string> Steady = new()
    {
        "Grind",
        "Weld",
        "Drill",
        "Thruster",
        Environment,
        "Wolf",
        "Spider",
    };

    /// <summary>
    /// The damage types that have their cause on the node that shows the ghost. Everything else is taken off the
    /// ghost and goes nowhere: a blast (the explosion relay brings it to the victim's node, which applies it), and
    /// what a body does to itself or its surroundings do to it (suffocation, temperature, a fall), which its own node
    /// sees.
    /// </summary>
    internal static bool Relayed(string type) => Single.Contains(type) || Steady.Contains(type);

    internal static bool IsSteady(string type) => Steady.Contains(type);

    /// <summary>The most one call of a tool can do, 0 for a type with no fixed figure.</summary>
    internal static float ToolCap(string type) =>
        type is "Grind" or "Weld" or "Drill" ? ToolDamage : 0;

    /// <summary>
    /// How old the picture a ghost gives of its last sample is, in seconds, and the moment it shows, in the clock the
    /// sample was measured with. <paramref name="sinceReceipt"/> is measured here, so only one clock is in each figure and
    /// the clocks of the two hosts may differ. The sample's way here is missing: a ghost shows its body that much later,
    /// and says so in the moment it names.
    /// </summary>
    internal static (double Age, long WallTicks) Shown(
        long measuredTicks,
        double sinceReceipt,
        double maxAge
    )
    {
        double age = Math.Clamp(sinceReceipt, 0, maxAge);
        return (age, measuredTicks + (long)(age * TimeSpan.TicksPerSecond));
    }

    /// <summary>
    /// How far the attacker may be from the victim, in meters. A projectile flies <paramref name="trajectory"/>
    /// meters at <paramref name="speed"/>; both ends may move at <paramref name="maxSpeed"/> while it flies. Tools,
    /// contacts and bites reach a few meters; the attacker's place is the nearest point of its box.
    /// </summary>
    internal static double Reach(string type, double trajectory, double speed, double maxSpeed) =>
        type switch
        {
            "Bullet" or "Bolt" or "Rocket" => trajectory <= 0
                ? double.PositiveInfinity
                : trajectory + (speed > 0 ? trajectory / speed * 2 * maxSpeed : 0),
            "Thruster" => 50,
            _ => 25,
        };

    /// <summary>
    /// Why the simulating node does not apply a relayed hit, null when it may. <paramref name="cap"/> is the most
    /// one call can do (0: no figure), <paramref name="from"/> the attacker's place (null: unknown),
    /// <paramref name="shown"/> where the sender showed the victim and <paramref name="truth"/> where it was then.
    /// A <paramref name="tolerance"/> of 0 switches the rewind check off.
    /// </summary>
    internal static string Refusal(
        float damage,
        int count,
        float cap,
        Vector3D? from,
        Vector3D shown,
        Vector3D truth,
        double reach,
        double tolerance
    )
    {
        if (!(damage > 0) || float.IsInfinity(damage) || count < 1)
            return "malformed";
        if (cap > 0 && damage > cap * count * 1.001f)
            return "damage above the weapon's";
        if (from is { } place && Vector3D.Distance(place, truth) > reach)
            return "out of range";
        if (tolerance > 0 && !(Vector3D.Distance(shown, truth) <= tolerance))
            return "beyond the tolerance";
        return null;
    }

    /// <summary>At most N hits a second per key, counted in windows of one second.</summary>
    internal sealed class Rate
    {
        private readonly Dictionary<string, (long Start, int Used)> m_windows = new();

        /// <summary>True when <paramref name="count"/> more hits fit; a cap of 0 or less admits everything.</summary>
        internal bool Take(string key, int count, long nowMs, int perSecond)
        {
            if (perSecond <= 0)
                return true;
            if (!m_windows.TryGetValue(key, out (long Start, int Used) window))
                window = (nowMs, 0);
            if (nowMs - window.Start >= 1000)
                window = (nowMs, 0);
            if (window.Used + (long)count > perSecond)
                return false;
            m_windows[key] = (window.Start, window.Used + count);
            return true;
        }

        /// <summary>Drops the windows that ended, so the table does not grow with every victim ever hit.</summary>
        internal void Trim(long nowMs)
        {
            List<string> old = null;
            foreach ((string key, (long start, int _)) in m_windows)
                if (nowMs - start >= 1000)
                    (old ??= new List<string>()).Add(key);
            foreach (string key in old ?? (IEnumerable<string>)Array.Empty<string>())
                m_windows.Remove(key);
        }
    }

    /// <summary>
    /// Which contact calls of a ram count. On one node the ship throws the body off, and the contact is over after two
    /// simulation frames. A ghost stays where its body is, so the ship hits it again in every frame it takes to pass. So
    /// only the calls of a contact's first <c>frames</c> count, and the contact lasts until <c>quietMs</c> passed
    /// without a call.
    /// </summary>
    internal sealed class Contacts<TKey>(long quietMs, int frames)
    {
        private readonly Dictionary<TKey, (long StartFrame, long LastMs)> m_open = new();

        internal bool Counts(TKey key, long nowMs, long frame)
        {
            bool known = m_open.TryGetValue(key, out (long StartFrame, long LastMs) contact);
            if (!known)
                foreach (TKey old in m_open.Keys.ToArray())
                    if (nowMs - m_open[old].LastMs >= quietMs)
                        m_open.Remove(old);
            long start = known && nowMs - contact.LastMs < quietMs ? contact.StartFrame : frame;
            m_open[key] = (start, nowMs);
            return frame - start < frames;
        }
    }

    /// <summary>
    /// The sender's sums: the calls of one cause on one victim become one record. <typeparamref name="TKey"/> is
    /// (victim, attacker, type, ammunition).
    /// </summary>
    internal sealed class Sums<TKey, TRecord>
    {
        private readonly Dictionary<TKey, (TRecord Record, long DueMs)> m_pending = new();

        internal int Count => m_pending.Count;

        /// <summary>Adds a call. The first of a key makes its record, due after <paramref name="holdMs"/>; a later
        /// one is merged into it and leaves the due time alone. True for a new record.</summary>
        internal bool Add(
            TKey key,
            long nowMs,
            long holdMs,
            Func<TRecord> create,
            Action<TRecord> merge
        )
        {
            if (m_pending.TryGetValue(key, out (TRecord Record, long DueMs) entry))
            {
                merge(entry.Record);
                return false;
            }
            m_pending[key] = (create(), nowMs + holdMs);
            return true;
        }

        /// <summary>Takes out the records that are due.</summary>
        internal List<TRecord> Due(long nowMs)
        {
            List<TRecord> due = new();
            List<TKey> keys = new();
            foreach ((TKey key, (TRecord record, long dueMs)) in m_pending)
                if (dueMs <= nowMs)
                {
                    due.Add(record);
                    keys.Add(key);
                }
            foreach (TKey key in keys)
                m_pending.Remove(key);
            return due;
        }
    }
}
