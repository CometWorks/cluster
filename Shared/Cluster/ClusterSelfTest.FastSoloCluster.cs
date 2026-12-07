using System;
using System.Collections.Generic;
using System.Linq;
using VRageMath;
using VRageMath.Spatial;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    private sealed class CountingHandler : MyClusterTree.IMyActivationHandler
    {
        public int Activations;
        public bool IsStaticForCluster => false;

        public void Activate(object userData, ulong clusterObjectId) => Activations++;

        public void Deactivate(object userData) { }

        public void ActivateBatch(object userData, ulong clusterObjectId) => Activations++;

        public void DeactivateBatch(object userData) { }

        public void FinishAddBatch() { }

        public void FinishRemoveBatch(object userData) { }
    }

    /// <summary>
    /// SE-2505 (physics.fastSoloCluster, FastClusterMove): a private MyClusterTree with a crowd of 60 bodies inside 15 km
    /// of the origin (the Moon node's ~270 grids, scaled down) and a ship at 16 km. The ship and a subpart body of it
    /// fly out at 10 km/s for 10 s, one MoveObject per frame. Vanilla (known positive): the crowd is removed and re-added
    /// (woken) by reorders. Solo: no crowd body is touched, the crowd keeps its cluster, the subpart rides in the ship's
    /// cluster. Arrival (flying the other way, the crowd ahead): solo declines, vanilla merges the ship into the crowd's
    /// cluster. A body that is not fast: solo declines. Game-free, no HkWorld (the cluster tree's own callbacks only).
    /// </summary>
    private static void FastSoloCluster()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("fast-solo-cluster: " + message);
        }
        const long ShipId = 1000,
            SubpartId = 1001;
        Func<long, bool> fast = id => id == ShipId || id == SubpartId;

        (
            int CrowdMoves,
            bool CrowdKeptCluster,
            bool SubpartWithShip,
            bool ShipWithCrowd,
            int Solo
        ) Fly(bool solo, Vector3D start, Vector3D direction)
        {
            MyClusterTree tree = new(null, false)
            {
                OnClusterCreated = (id, box) => new object(),
                OnClusterRemoved = (data, id) => { },
                OnFinishBatch = data => { },
            };
            Random random = new(2505);
            List<(ulong Id, CountingHandler Handler)> crowd = new();
            for (int i = 0; i < 60; i++)
            {
                Vector3D at =
                    new Vector3D(
                        random.NextDouble() - 0.5,
                        random.NextDouble() - 0.5,
                        random.NextDouble() - 0.5
                    ) * 30000;
                if (at.Length() > 15000)
                    at *= 15000 / at.Length();
                CountingHandler handler = new();
                crowd.Add(
                    (
                        tree.AddObject(
                            new BoundingBoxD(at - 20, at + 20),
                            handler,
                            null,
                            "crowd",
                            i,
                            false
                        ),
                        handler
                    )
                );
            }
            Vector3D half = new(15);
            ulong ship = tree.AddObject(
                new BoundingBoxD(start - half, start + half),
                new CountingHandler(),
                null,
                "ship",
                ShipId,
                false
            );
            ulong subpart = tree.AddObject(
                new BoundingBoxD(start - half, start + half),
                new CountingHandler(),
                null,
                "subpart",
                SubpartId,
                false
            );
            MyClusterTree.MyCluster crowdCluster = tree.m_objectsData[crowd[0].Id].Cluster;
            int before = crowd.Sum(x => x.Handler.Activations);
            long movesBefore = FastClusterMove.Moves;
            Vector3 velocity = (Vector3)(direction * 10000);
            for (int frame = 1; frame <= 600; frame++)
            {
                Vector3D at = start + direction * 10000 * frame / 60.0;
                BoundingBoxD box = new(at - half, at + half);
                foreach (ulong id in new[] { ship, subpart })
                    if (!(solo && FastClusterMove.TryMoveAlone(tree, id, box, fast, out _)))
                        tree.MoveObject(id, box, velocity);
            }
            MyClusterTree.MyCluster shipCluster = tree.m_objectsData[ship].Cluster;
            return (
                crowd.Sum(x => x.Handler.Activations) - before,
                crowd.All(x => tree.m_objectsData[x.Id].Cluster == crowdCluster),
                tree.m_objectsData[subpart].Cluster == shipCluster,
                crowd.Any(x => tree.m_objectsData[x.Id].Cluster == shipCluster),
                (int)(FastClusterMove.Moves - movesBefore)
            );
        }

        Vector3D outward = new(1, 0, 0);
        var vanilla = Fly(false, new Vector3D(16000, 0, 0), outward);
        Check(
            vanilla.CrowdMoves > 0,
            "known positive: vanilla must re-add crowd bodies on the way out (got 0)"
        );
        var departure = Fly(true, new Vector3D(16000, 0, 0), outward);
        Check(
            departure.CrowdMoves == 0,
            $"solo departure re-added {departure.CrowdMoves} crowd bodies (vanilla {vanilla.CrowdMoves})"
        );
        Check(departure.CrowdKeptCluster, "the crowd must keep its cluster");
        Check(departure.SubpartWithShip, "the ship's subpart body must ride in the ship's cluster");
        Check(
            !departure.ShipWithCrowd && departure.Solo > 0,
            $"the ship must end in a cluster of its own (solo moves {departure.Solo})"
        );

        var arrival = Fly(true, new Vector3D(116000, 0, 0), -outward);
        Check(
            arrival.ShipWithCrowd,
            "arrival: the ship must join the crowd's cluster (vanilla reorder, collisions there)"
        );

        MyClusterTree slowTree = new(null, false)
        {
            OnClusterCreated = (id, box) => new object(),
            OnClusterRemoved = (data, id) => { },
            OnFinishBatch = data => { },
        };
        ulong slow = slowTree.AddObject(
            new BoundingBoxD(new Vector3D(-15), new Vector3D(15)),
            new CountingHandler(),
            null,
            "slow",
            7,
            false
        );
        Check(
            !FastClusterMove.TryMoveAlone(
                slowTree,
                slow,
                new BoundingBoxD(new Vector3D(30000), new Vector3D(30030)),
                fast,
                out _
            ),
            "a body that is not fast must be left to vanilla"
        );
        Check(
            ClusterConfig.DefaultOf("physics.fastSoloCluster") == "true",
            "physics.fastSoloCluster defaults to true"
        );
    }
}
