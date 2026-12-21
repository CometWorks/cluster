using System;
using System.Collections.Generic;
using System.Linq;

namespace ClusterPlugin;

/// <summary>
/// SE-2483: the members that hold an overloaded partition together. Pure geometry over
/// <see cref="PartitionMembership.Member"/> rows, no game types, so it runs offline in Test/PartitionBridges.
///
/// The partition is a graph at the cut distance that applies to it: members are linked when their gap is at
/// most that distance, and the members of one atomic group (attached grids) form one vertex, as they move and
/// split together. A bridge set is a minimum vertex cut between the two heaviest cores: the heaviest vertex
/// (<c>s</c>) against each of the <see cref="Candidates"/> heaviest vertices out of its reach (<c>t</c>), by
/// max flow with weighted vertex capacities, given up past <see cref="MaxCut"/> vertices. Of the cuts found, the
/// one that sheds the most per removed vertex wins: the lighter side of the split, in members for an
/// oversized partition (the member cap is what keeps it whole) and in measured cost otherwise. That keeps a
/// one-grid cut that frees four scraps from beating the two drones that free a whole second base (SE-2456,
/// Moon partition 153666: CCP LRD 5 and CCP LRD 11 at 4000 m).
///
/// SE-2484: the cut is kind-aware. Each vertex is <see cref="CutKind.Remove"/> (abandoned, ownerless and NPC grids the
/// cleanup may remove), <see cref="CutKind.MoveUnpowered"/> or <see cref="CutKind.Move"/> (player ships for Hangar), or
/// <see cref="CutKind.Fixed"/> (kept, seated, controlled, mid-handover, a player near: never cut); a group takes its
/// strictest member's kind. Try removals alone, then allow unpowered player ships, then allow all movable ships.
/// Each search considers at most MaxCut groups per cut. Both kinds of player ships go to the Hangar.
/// Without a kind function every vertex is Remove: the SE-2483 search.
///
/// Cost: O(N^2) gap tests to build the graph and up to three bounded flow searches per candidate.
/// PartitionManager runs it only for overloaded partitions and at most every partition.bridgeSeconds.
/// </summary>
internal static class PartitionBridges
{
    /// <summary>SE-2484: what the cleanup under load may do with a member, strictest last.</summary>
    internal enum CutKind
    {
        Remove,
        MoveUnpowered,
        Move,
        Fixed,
    }

    /// <summary>How many far heavy vertices are tried as the second core.</summary>
    internal const int Candidates = 8;

    /// <summary>The largest cut reported, in vertices (atomic groups). A partition held together by more
    /// is not a bridge problem.</summary>
    internal const int MaxCut = 8;

    /// <param name="Members">The members of the cut vertices (every member of an atomic group), sorted; empty
    /// when no cut of at most <see cref="MaxCut"/> vertices was found (Keep and Shed are then zero), or the
    /// partition is not connected at the cut distance (it splits without removals; Keep and Shed then
    /// describe that split).</param>
    /// <param name="Cores">The heaviest member of the two cores the cut separates; empty without a cut.</param>
    /// <param name="Keep">Members and summed cost of the heaviest core's side after the removal.</param>
    /// <param name="Shed">Members and summed cost of everything else outside the cut.</param>
    /// <param name="Move">SE-2484: the members of <paramref name="Members"/> bound for Hangar, powered or unpowered,
    /// sorted; the rest of the cut is Remove. Empty when the cut needs no player's grid.</param>
    /// <param name="Unpowered">The subset of Move to offer first when Hangar takes one group per pass.</param>
    internal sealed record Result(
        long[] Members,
        long[] Cores,
        (int Members, double CostUs) Keep,
        (int Members, double CostUs) Shed,
        long[] Move,
        long[] Unpowered
    );

    /// <param name="members">The partition's present members.</param>
    /// <param name="costUs">Measured cost of a member, us/s; 0 when unknown.</param>
    /// <param name="byMembers">Score the split by member counts (oversized partition) instead of cost.</param>
    /// <param name="kindOf">SE-2484: what may be done with a member; null = every member is Remove.</param>
    internal static Result Find(
        IReadOnlyList<PartitionMembership.Member> members,
        Func<long, double> costUs,
        double cutDistance,
        bool byMembers,
        Func<long, CutKind> kindOf = null
    )
    {
        // Vertices: one per atomic group, or per member outside any.
        Dictionary<long, int> vertexOfGroup = new Dictionary<long, int>();
        int[] vertexOf = new int[members.Count];
        List<List<int>> groups = new List<List<int>>();
        for (int i = 0; i < members.Count; i++)
        {
            long group = members[i].AtomicGroup;
            if (group == 0 || !vertexOfGroup.TryGetValue(group, out int v))
            {
                v = groups.Count;
                groups.Add(new List<int>());
                if (group != 0)
                    vertexOfGroup[group] = v;
            }
            vertexOf[i] = v;
            groups[v].Add(i);
        }
        int count = groups.Count;
        CutKind[] kind = new CutKind[count];
        if (kindOf != null)
            for (int v = 0; v < count; v++)
                foreach (int i in groups[v])
                {
                    CutKind k = kindOf(members[i].Id);
                    if (k > kind[v])
                        kind[v] = k;
                }
        double[] cost = new double[count];
        int[] size = new int[count];
        long[] heaviestMember = new long[count];
        for (int v = 0; v < count; v++)
        {
            double top = -1;
            foreach (int i in groups[v])
            {
                double c = Math.Max(0, costUs(members[i].Id));
                cost[v] += c;
                if (c > top || c == top && members[i].Id < heaviestMember[v])
                {
                    top = c;
                    heaviestMember[v] = members[i].Id;
                }
            }
            size[v] = groups[v].Count;
        }
        // Without measured cost (sampling off), the largest group is the heaviest.
        double[] weight = cost.Sum() > 0 ? cost : size.Select(x => (double)x).ToArray();

        HashSet<int>[] adjacent = new HashSet<int>[count];
        for (int v = 0; v < count; v++)
            adjacent[v] = new HashSet<int>();
        for (int i = 0; i < members.Count; i++)
        for (int j = i + 1; j < members.Count; j++)
        {
            int a = vertexOf[i],
                b = vertexOf[j];
            if (a != b && !adjacent[a].Contains(b) && Gap(members[i], members[j]) <= cutDistance)
            {
                adjacent[a].Add(b);
                adjacent[b].Add(a);
            }
        }

        Result Split(HashSet<int> cut, int s, int t)
        {
            HashSet<int> keep = Reach(s, cut, adjacent);
            (int Members, double CostUs) kept = (keep.Sum(v => size[v]), keep.Sum(v => cost[v]));
            (int Members, double CostUs) shed = (
                members.Count - kept.Members - cut.Sum(v => size[v]),
                cost.Sum() - kept.CostUs - cut.Sum(v => cost[v])
            );
            long[] Ids(IEnumerable<int> vertices) =>
                vertices
                    .SelectMany(v => groups[v])
                    .Select(i => members[i].Id)
                    .OrderBy(x => x)
                    .ToArray();
            return new Result(
                Ids(cut),
                t < 0 ? Array.Empty<long>() : new[] { heaviestMember[s], heaviestMember[t] },
                kept,
                shed,
                Ids(cut.Where(v => kind[v] is CutKind.MoveUnpowered or CutKind.Move)),
                Ids(cut.Where(v => kind[v] == CutKind.MoveUnpowered))
            );
        }

        Result none = new Result(
            Array.Empty<long>(),
            Array.Empty<long>(),
            (0, 0),
            (0, 0),
            Array.Empty<long>(),
            Array.Empty<long>()
        );
        if (count == 0)
            return none;
        // Equal weights (no cost measured): the vertex with the most neighbours is the denser core.
        int[] byWeight = Enumerable
            .Range(0, count)
            .OrderByDescending(v => weight[v])
            .ThenByDescending(v => adjacent[v].Count)
            .ThenBy(v => heaviestMember[v])
            .ToArray();
        int source = byWeight[0];
        if (Reach(source, new HashSet<int>(), adjacent).Count != count)
            return Split(new HashSet<int>(), source, -1); // not connected: it splits as it is
        // SE-2484: a vertex next to every other one is no core, as nothing lies beyond it; it may be the cut itself (a
        // scrap grid between two bases, heaviest for a moment after it appeared). The heaviest vertex with something
        // out of its reach is the core.
        source = Array.Find(byWeight, v => adjacent[v].Count < count - 1);
        if (adjacent[source].Count == count - 1)
            return none; // every vertex next to every other one

        // Search all core pairs before relaxing the power requirement. A smaller cut
        // through a powered ship can otherwise hide a viable cut through several wrecks.
        FlowGraph graph = null;
        return Best(CutKind.Remove) ?? Best(CutKind.MoveUnpowered) ?? Best(CutKind.Move) ?? none;

        Result Best(CutKind allowed)
        {
            if (!kind.Contains(allowed))
                return null;
            // For a core pair the three base-P digits count groups, powered moves
            // and unpowered moves. No digit can carry within the group limit.
            const int P = MaxCut + 1;
            const int unit = P * P;
            const int limit = MaxCut * (unit + P);
            int[] capacity = kind.Select(k =>
                    k > allowed
                        ? Unbounded
                        : k switch
                        {
                            CutKind.Remove => unit,
                            CutKind.MoveUnpowered => unit + 1,
                            CutKind.Move => unit + P,
                            _ => Unbounded,
                        }
                )
                .ToArray();
            Result best = null;
            double bestScore = 0;
            int bestPowered = 0;
            foreach (
                int sink in byWeight
                    .Where(v => v != source && !adjacent[source].Contains(v))
                    .Take(Candidates)
            )
            {
                graph ??= new FlowGraph(adjacent);
                HashSet<int> cut = graph.MinCut(source, sink, capacity, limit);
                if (cut == null || cut.Count > MaxCut)
                    continue;
                Result found = Split(cut, source, sink);
                double score =
                    (
                        byMembers
                            ? Math.Min(found.Keep.Members, found.Shed.Members)
                            : Math.Min(found.Keep.CostUs, found.Shed.CostUs)
                    ) / cut.Count;
                int powered = cut.Count(v => kind[v] == CutKind.Move);
                if (
                    best == null
                    || score > bestScore
                    || score == bestScore
                        && (
                            powered < bestPowered
                            || powered == bestPowered && found.Members.Length < best.Members.Length
                        )
                )
                {
                    best = found;
                    bestScore = score;
                    bestPowered = powered;
                }
            }
            return best;
        }
    }

    /// <summary>The vertices reachable from <paramref name="start"/> without entering <paramref name="removed"/>.</summary>
    private static HashSet<int> Reach(int start, HashSet<int> removed, HashSet<int>[] adjacent)
    {
        HashSet<int> seen = new HashSet<int> { start };
        Queue<int> queue = new Queue<int>();
        queue.Enqueue(start);
        while (queue.Count != 0)
            foreach (int next in adjacent[queue.Dequeue()])
                if (!removed.Contains(next) && seen.Add(next))
                    queue.Enqueue(next);
        return seen;
    }

    private const int Unbounded = int.MaxValue / 2;

    // One network per Find. Every sink and eligibility pass uses the same edge order.
    private sealed class FlowGraph
    {
        private readonly List<int>[] edges;
        private readonly int[] to;
        private readonly int[] vertexEdge;
        private readonly int[] capacity;
        private readonly int[] via;
        private readonly Queue<int> queue;

        internal FlowGraph(HashSet<int>[] adjacent)
        {
            int nodes = adjacent.Length * 2;
            edges = new List<int>[nodes];
            for (int n = 0; n < nodes; n++)
                edges[n] = new List<int>(adjacent[n / 2].Count + 1);
            to = new int[2 * (adjacent.Length + adjacent.Sum(set => set.Count))];
            capacity = new int[to.Length];
            vertexEdge = new int[adjacent.Length];
            via = new int[nodes];
            queue = new Queue<int>(nodes);

            int next = 0;
            void Edge(int from, int into)
            {
                edges[from].Add(next);
                to[next++] = into;
                edges[into].Add(next);
                to[next++] = from;
            }
            for (int v = 0; v < adjacent.Length; v++)
            {
                vertexEdge[v] = next;
                Edge(2 * v, 2 * v + 1);
                foreach (int w in adjacent[v])
                    Edge(2 * v + 1, 2 * w);
            }
        }

        /// <summary>
        /// Minimum-capacity vertex cut between two non-adjacent vertices, null when its capacity is over
        /// <paramref name="limit"/>. Each vertex v is split into in (2v) and out (2v+1) joined by its capacity (s and t
        /// unbounded); links are out-to-in both ways with unbounded capacity. Every BFS augmentation (Edmonds-Karp)
        /// carries at least 1, so it stops after at most limit + 1 searches; a path through uncuttable vertices only
        /// carries an unbounded amount and ends it at once.
        /// </summary>
        internal HashSet<int> MinCut(int s, int t, int[] vertexCapacity, long limit)
        {
            // Reset both directions even after an over-limit search returned early.
            for (int e = 0; e < capacity.Length; e += 2)
            {
                capacity[e] = Unbounded;
                capacity[e + 1] = 0;
            }
            for (int v = 0; v < vertexEdge.Length; v++)
                capacity[vertexEdge[v]] = v == s || v == t ? Unbounded : vertexCapacity[v];
            int source = 2 * s + 1,
                sink = 2 * t;
            long flow = 0;
            while (true)
            {
                for (int n = 0; n < via.Length; n++)
                    via[n] = -1;
                via[source] = -2;
                queue.Clear();
                queue.Enqueue(source);
                while (queue.Count != 0 && via[sink] == -1)
                {
                    int n = queue.Dequeue();
                    foreach (int e in edges[n])
                        if (capacity[e] > 0 && via[to[e]] == -1)
                        {
                            via[to[e]] = e;
                            queue.Enqueue(to[e]);
                        }
                }
                if (via[sink] == -1)
                    break;
                int bottleneck = Unbounded;
                for (int n = sink; n != source; n = to[via[n] ^ 1])
                    bottleneck = Math.Min(bottleneck, capacity[via[n]]);
                flow += bottleneck;
                if (flow > limit)
                    return null;
                for (int n = sink; n != source; n = to[via[n] ^ 1])
                {
                    capacity[via[n]] -= bottleneck;
                    capacity[via[n] ^ 1] += bottleneck;
                }
            }
            // The cut: vertices whose in-node the residual graph reaches from the source and whose out-node it does not.
            HashSet<int> cut = new HashSet<int>();
            for (int v = 0; v < vertexEdge.Length; v++)
                if (via[2 * v] != -1 && via[2 * v + 1] == -1)
                    cut.Add(v);
            return cut;
        }
    }

    private static double Gap(PartitionMembership.Member a, PartitionMembership.Member b)
    {
        double x = a.X - b.X,
            y = a.Y - b.Y,
            z = a.Z - b.Z;
        return Math.Sqrt(x * x + y * y + z * z) - a.Radius - b.Radius;
    }
}
