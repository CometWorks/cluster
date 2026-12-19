using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using VRage.Game;
using VRage.ObjectBuilders;

namespace ClusterPlugin;

/// <summary>
/// Players' research (progression: the blocks an identity has unlocked by welding them) kept by the World Authority.
/// <para>
/// Vanilla keeps research in each server's own session component, and a client's welder checks its own copy before it
/// welds a block or a projected one. In a cluster every regular node had its own research, never told the others,
/// and a node rotated away took it along: players found blocks locked again, and could not weld them.
/// </para>
/// <para>
/// A regular node now reports each change to the World Authority (request <see cref="Subsystem"/>), which applies it
/// to its own research, saves it with its world, and publishes the whole research whenever it changes. A node merges
/// the published research into its own and tells its clients about what was added (vanilla UnlockResearchDirect, no
/// notification). An unlock the World Authority has not confirmed yet stays and is sent again. Research a node held
/// before it first heard from the World Authority is reported as well, so nothing that was saved is lost.
/// </para>
/// </summary>
internal static class ResearchAuthority
{
    internal const string Subsystem = "research";
    private const double PublishMilliseconds = 2000;
    private const double SendMilliseconds = 1000;
    private const double ResendMilliseconds = 10000;

    private static readonly object Sync = new();
    private static string m_snapshot;
    private static string m_pendingSnapshot;
    private static double m_nextPublish;
    private static double m_nextSend;
    private static double m_lastSent;
    private static bool m_seeded;
    private static MySession m_session;

    [ThreadStatic]
    private static bool m_applying;

    // Regular node: unlocks the World Authority has not confirmed, and the ones not yet sent at all.
    private static readonly Dictionary<long, HashSet<MyDefinitionId>> m_unconfirmed = new();
    private static readonly HashSet<(long, MyDefinitionId)> m_unsent = new();

    public static void Install()
    {
        MySessionComponentResearchSeams.ClusterUnlocked = Unlocked;
        MySessionComponentResearchSeams.ClusterReset = identity =>
            Forward("reset|" + identity, identity);
        MySessionComponentResearchSeams.ClusterLocked = (identity, id) =>
            Forward("lock|" + identity + "|" + (MyDefinitionId)id, identity, id);
        MySessionComponentResearchSeams.ClusterResetAll = () => Forward("resetall", null);
        GlobalStateChannel.RegisterAuthorityHandler(Subsystem, ReceiveAtAuthority);
        GlobalStateChannel.RegisterReplicaHandler(Subsystem, Apply);
        GlobalStateChannel.RegisterSnapshot(Subsystem, CurrentSnapshot, Apply);
    }

    private static MySessionComponentResearch Research => MySessionComponentResearch.Static;

    private static bool Ready =>
        ClusterRuntime.IsClustered && MySession.Static?.Ready == true && Research != null;

    /// <summary>Game thread, every tick.</summary>
    public static void Update()
    {
        if (!Ready)
            return;
        if (m_session != MySession.Static)
        {
            m_session = MySession.Static;
            m_seeded = false;
            lock (Sync)
                m_snapshot = null;
            m_unconfirmed.Clear();
            m_unsent.Clear();
        }
        double now = ClusterRuntime.LocalMilliseconds;
        if (ClusterRuntime.IsWorldAuthority)
        {
            if (now < m_nextPublish)
                return;
            m_nextPublish = now + PublishMilliseconds;
            string snapshot = Serialize(Research.m_unlockedResearch);
            lock (Sync)
            {
                if (snapshot == m_snapshot)
                    return;
                m_snapshot = snapshot;
            }
            GlobalStateChannel.Publish(Subsystem, snapshot);
            Log("published bytes=" + snapshot.Length);
            return;
        }
        Seed();
        string pending;
        lock (Sync)
        {
            pending = m_pendingSnapshot;
            m_pendingSnapshot = null;
        }
        if (pending != null)
            Apply(pending);
        if (now < m_nextSend)
            return;
        m_nextSend = now + SendMilliseconds;
        bool resend = m_unconfirmed.Count > 0 && now - m_lastSent >= ResendMilliseconds;
        if (m_unsent.Count == 0 && !resend)
            return;
        var batch = resend
            ? m_unconfirmed.SelectMany(x => x.Value.Select(id => (x.Key, id)))
            : m_unsent;
        string payload = string.Join(
            "\n",
            batch
                .GroupBy(x => x.Item1)
                .Select(g =>
                    "add|" + g.Key + "|" + string.Join(";", g.Select(x => x.Item2.ToString()))
                )
        );
        if (GlobalStateChannel.SendRequest(Subsystem, payload))
        {
            m_unsent.Clear();
            m_lastSent = now;
        }
    }

    // ---- regular node ----

    /// <summary>Research this node held before it first heard from the World Authority goes there too.</summary>
    private static void Seed()
    {
        if (m_seeded)
            return;
        m_seeded = true;
        int count = 0;
        foreach (var (identity, ids) in Research.m_unlockedResearch)
        foreach (MyDefinitionId id in ids)
        {
            Remember(identity, id);
            count++;
        }
        if (count > 0)
            Log("seeded unlocks=" + count);
    }

    private static void Remember(long identity, MyDefinitionId id)
    {
        if (!m_unconfirmed.TryGetValue(identity, out var ids))
            m_unconfirmed[identity] = ids = new HashSet<MyDefinitionId>();
        if (ids.Add(id))
            m_unsent.Add((identity, id));
    }

    private static void Unlocked(long identity, MyDefinitionId id)
    {
        if (m_applying || !Ready || ClusterRuntime.IsWorldAuthority)
            return;
        Remember(identity, id);
    }

    private static void Forward(string payload, long? identity, MyDefinitionId? id = null)
    {
        if (m_applying || !Ready || ClusterRuntime.IsWorldAuthority)
            return;
        if (identity == null)
        {
            m_unconfirmed.Clear();
            m_unsent.Clear();
        }
        else if (m_unconfirmed.TryGetValue(identity.Value, out var ids))
        {
            if (id == null)
                ids.Clear();
            else
                ids.Remove(id.Value);
            m_unsent.RemoveWhere(x =>
                x.Item1 == identity.Value && (id == null || x.Item2 == id.Value)
            );
        }
        GlobalStateChannel.SendRequest(Subsystem, payload);
    }

    /// <summary>Regular node, game thread: merges the World Authority's research into this node's.</summary>
    private static void Apply(string payload)
    {
        if (!ClusterRuntime.IsClustered || ClusterRuntime.IsWorldAuthority || payload == null)
            return;
        if (!Ready)
        {
            lock (Sync)
                m_pendingSnapshot = payload;
            return;
        }
        Seed();
        Dictionary<long, HashSet<MyDefinitionId>> wanted = Parse(payload);
        MySessionComponentResearch research = Research;
        int added = 0,
            removed = 0;
        m_applying = true;
        try
        {
            foreach (var (identity, ids) in wanted)
            {
                research.m_unlockedResearch.TryGetValue(identity, out var local);
                foreach (MyDefinitionId id in ids)
                    if (local == null || !local.Contains(id))
                    {
                        // Broadcast to this node's clients too; runs UnlockBlocks here.
                        research.UnlockResearchDirect(identity, id);
                        added++;
                    }
                if (m_unconfirmed.TryGetValue(identity, out var mine))
                {
                    mine.ExceptWith(ids);
                    m_unsent.RemoveWhere(x => x.Item1 == identity && ids.Contains(x.Item2));
                }
            }
            foreach (var (identity, local) in research.m_unlockedResearch.ToList())
            {
                wanted.TryGetValue(identity, out var keep);
                m_unconfirmed.TryGetValue(identity, out var mine);
                var drop = local
                    .Where(id =>
                        (keep == null || !keep.Contains(id)) && (mine == null || !mine.Contains(id))
                    )
                    .ToList();
                if (drop.Count == 0)
                    continue;
                local.ExceptWith(drop);
                Rebuild(research, identity);
                removed += drop.Count;
            }
        }
        finally
        {
            m_applying = false;
        }
        foreach (
            long identity in m_unconfirmed
                .Where(x => x.Value.Count == 0)
                .Select(x => x.Key)
                .ToList()
        )
            m_unconfirmed.Remove(identity);
        if (added > 0 || removed > 0)
            Log("applied added=" + added + " removed=" + removed + " identities=" + wanted.Count);
    }

    /// <summary>An identity's unlocked blocks, from its research (vanilla only ever adds to them).</summary>
    private static void Rebuild(MySessionComponentResearch research, long identity)
    {
        var blocks = new HashSet<MyDefinitionId>();
        if (research.m_unlockedResearch.TryGetValue(identity, out var ids))
            foreach (MyDefinitionId id in ids)
                if (research.m_unlocks.TryGetValue(id, out var unlocked))
                    blocks.UnionWith(unlocked);
        research.m_unlockedBlocks[identity] = blocks;
    }

    // ---- World Authority ----

    private static void ReceiveAtAuthority(string origin, string payload)
    {
        if (!Ready)
            return;
        MySessionComponentResearch research = Research;
        foreach (string line in (payload ?? "").Split('\n'))
        {
            string[] parts = line.Split('|');
            if (parts[0] == "resetall")
            {
                research.m_unlockedResearch.Clear();
                research.m_unlockedBlocks.Clear();
                Log("reset_all node=" + origin);
                continue;
            }
            if (
                parts.Length < 2
                || !long.TryParse(
                    parts[1],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long identity
                )
            )
                continue;
            switch (parts[0])
            {
                case "add" when parts.Length == 3:
                    foreach (string text in parts[2].Split(';'))
                        if (MyDefinitionId.TryParse(text, out MyDefinitionId id))
                            research.UnlockBlocks(identity, id);
                    break;
                case "reset":
                    if (research.m_unlockedResearch.TryGetValue(identity, out var all))
                        all.Clear();
                    Rebuild(research, identity);
                    Log("reset identity=" + identity + " node=" + origin);
                    break;
                case "lock" when parts.Length == 3:
                    if (
                        MyDefinitionId.TryParse(parts[2], out MyDefinitionId locked)
                        && research.m_unlockedResearch.TryGetValue(identity, out var ids)
                    )
                    {
                        ids.Remove(locked);
                        Rebuild(research, identity);
                    }
                    break;
            }
        }
    }

    private static string CurrentSnapshot()
    {
        lock (Sync)
            return m_snapshot;
    }

    // ---- format: one "identity=type/subtype;type/subtype" line per identity, sorted ----

    internal static string Serialize(Dictionary<long, HashSet<MyDefinitionId>> research)
    {
        var text = new StringBuilder();
        foreach (var (identity, ids) in research.Where(x => x.Value.Count > 0).OrderBy(x => x.Key))
            text.Append(identity.ToString(CultureInfo.InvariantCulture))
                .Append('=')
                .Append(
                    string.Join(
                        ";",
                        ids.Select(id => id.ToString()).OrderBy(x => x, StringComparer.Ordinal)
                    )
                )
                .Append('\n');
        return text.ToString();
    }

    internal static Dictionary<long, HashSet<MyDefinitionId>> Parse(string payload)
    {
        var result = new Dictionary<long, HashSet<MyDefinitionId>>();
        foreach (string line in payload.Split('\n'))
        {
            int split = line.IndexOf('=');
            if (
                split <= 0
                || !long.TryParse(
                    line.Substring(0, split),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long identity
                )
            )
                continue;
            var ids = new HashSet<MyDefinitionId>();
            foreach (string text in line.Substring(split + 1).Split(';'))
                if (MyDefinitionId.TryParse(text, out MyDefinitionId id))
                    ids.Add(id);
            result[identity] = ids;
        }
        return result;
    }

    private static void Log(string message) =>
        Console.WriteLine("[ClusterPlugin] research " + message);
}
