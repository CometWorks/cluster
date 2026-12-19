namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2660: a World Authority slot that stopped (Empty, its lease lapsed) and waits as the standby has no process that
    /// serves files, and its row keeps the endpoints of its last registration. A node on its host is handed the parked
    /// slot's catalogued file to read from disk, never the endpoint; a node on another host is handed no copy it cannot
    /// make, so its queue moves on. Red before SE-2660: both nodes were sent to the parked slot's endpoint, and on the nas
    /// rehearsal they retried it about once a second for over an hour.
    /// </summary>
    private static void TestParkedWorldAuthorityHolder()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("wa-parked-holder: " + what);
        }
        string directory = Path.Combine(Path.GetTempPath(), "cluster-wa-parked-" + Guid.NewGuid());
        DateTimeOffset now = DateTimeOffset.UnixEpoch;
        try
        {
            using var registry = new GatewayRegistry(
                directory,
                Admission,
                () => now,
                TimeSpan.FromSeconds(10)
            );
            NodeRegistration Node(string node, string host, NodeRole role = NodeRole.Regular) =>
                registry.RegisterNode(
                    Join(node, node + ":28000", Guid.NewGuid()) with
                    {
                        Role = role,
                        Host = host,
                        ControlEndpoint = "http://" + node + ":29000",
                    }
                );
            NodeRegistration parked = Node("wa-1", "polaris", NodeRole.WA);
            NodeRegistration local = Node("node-1", "polaris"),
                remote = Node("node-2", "ai");
            var old = new GlobalSaveId(parked.AuthorityGeneration, 1);
            registry.RegisterGlobalSave(
                old,
                parked.Node,
                parked.Epoch,
                SaveKind.Final,
                100,
                "c1",
                1,
                "/run/wa-1-data/cluster/saves/GLOBAL/1.mps",
                parked.ControlEndpoint!
            );
            registry.CloseNode(parked.Node, parked.Epoch);
            registry.MarkEmpty(parked.Node, parked.Epoch);
            NodeRegistration serving = Node("wa-2", "polaris", NodeRole.WA);
            var current = new GlobalSaveId(serving.AuthorityGeneration, 1);
            registry.RegisterGlobalSave(
                current,
                serving.Node,
                serving.Epoch,
                SaveKind.Periodic,
                100,
                "c2",
                2,
                "/run/wa-2-data/cluster/saves/GLOBAL/1.mps",
                serving.ControlEndpoint!
            );
            // The parked slot's lease lapses while the others beat.
            for (int second = 0; second < 15; second++)
            {
                now += TimeSpan.FromSeconds(1);
                foreach (NodeRegistration row in new[] { local, remote, serving })
                    registry.Heartbeat(row.Node, row.Epoch, [], liveness: true);
            }

            ReplicaDirective[] first = registry.ReplicaWork(remote.Node, remote.Epoch);
            Check(
                first is [{ Global: true } copy] && copy.SaveId.Generation == current.Generation,
                "the other host copies the serving World Authority's newest global first"
            );
            registry.RegisterGlobalHolder(
                current,
                remote.Node,
                remote.Epoch,
                100,
                "c2",
                "/run/node-2-data/cluster/saves/GLOBAL/2.mps",
                "http://node-2:29000"
            );
            now += TimeSpan.FromSeconds(31); // past the reservation and the byte budget
            foreach (NodeRegistration row in new[] { local, remote, serving })
                registry.Heartbeat(row.Node, row.Epoch, [], liveness: true);
            ReplicaDirective[] other = registry.ReplicaWork(remote.Node, remote.Epoch);
            Check(
                !other.Any(x =>
                    x.Global && x.Sources.Any(source => source.Endpoint == parked.ControlEndpoint)
                ),
                "a node on another host is never sent to the parked slot's endpoint"
            );
            Check(
                !other.Any(x => x.Global && x.SaveId.Generation == old.Generation),
                "a node on another host is handed no copy of the parked slot's global it cannot make"
            );
            ReplicaDirective[] same = registry.ReplicaWork(local.Node, local.Epoch);
            ReplicaDirective? fetch = same.FirstOrDefault(x =>
                x.Global && x.SaveId.Generation == old.Generation
            );
            Check(
                fetch != null
                    && fetch.Sources is [var source]
                    && source.Holder == parked.Node
                    && source.Location == "/run/wa-1-data/cluster/saves/GLOBAL/1.mps"
                    && source.Endpoint != parked.ControlEndpoint,
                "a node on the parked slot's host reads its catalogued file: "
                    + string.Join(
                        ";",
                        same.SelectMany(x => x.Sources)
                            .Select(x => $"{x.Holder} {x.Endpoint} {x.Location}")
                    )
            );
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }
}
