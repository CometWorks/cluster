using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Replication;
using Sandbox.Game.Replication.StateGroups;
using VRage.Game.Entity;
using VRage.Network;
using VRage.Replication;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// SE-3199: a grid has its calculated ids whatever blocks are registered before it. The pair is from a test world:
    /// with one range for all, the root of the grid and the first state group of the block got the id 1382176193.
    /// </summary>
    private static void NetworkIdClash()
    {
        const long grid = 72057594088278942,
            block = 72057594088269108;

        static MyReplicationServer NewServer() =>
            new(
                DispatchProxy.Create<IReplicationServerCallback, SentMessages>(),
                new EndpointId(1),
                Thread.CurrentThread
            );
        // As the game does it: the object, then its state groups. What gets no calculated id here gets one from the
        // Registry on a node.
        static IMyReplicable Register<TReplicable, TEntity>(
            MyReplicationServer server,
            long id,
            int groups
        )
            where TReplicable : MyExternalReplicable<TEntity>, new()
            where TEntity : MyEntity
        {
            var entity = (TEntity)RuntimeHelpers.GetUninitializedObject(typeof(TEntity));
            AccessTools.Field(typeof(MyEntity), "m_entityId").SetValue(entity, id);
            var replicable = new TReplicable();
            AccessTools
                .Property(typeof(MyExternalReplicable<TEntity>), "Instance")
                .SetValue(replicable, entity);
            List<IMyStateGroup> all = Enumerable
                .Range(0, groups)
                .Select(_ =>
                    (IMyStateGroup)
                        new MyStreamingEntityStateGroup<MyCubeGridReplicable>(default, replicable)
                )
                .ToList();
            server.m_replicableGroups[replicable] = all;
            StableNetworkIds.Register(server, replicable);
            foreach (IMyStateGroup group in all)
                StableNetworkIds.Register(server, group);
            return replicable;
        }
        static bool Has(MyReplicationServer server, IMyReplicable one) =>
            StableNetworkIds.Has(server, one, StableNetworkIds.KeyOf(one));

        foreach (bool blockFirst in new[] { true, false })
        {
            MyReplicationServer server = NewServer();
            IMyReplicable first = null;
            if (blockFirst)
                first = Register<MyTerminalReplicable, MySyncedBlock>(server, block, 1);
            IMyReplicable ship = Register<MyCubeGridReplicable, MyCubeGrid>(server, grid, 3);
            first ??= Register<MyTerminalReplicable, MySyncedBlock>(server, block, 1);
            string order = blockFirst ? "the block first" : "the grid first";
            Assert(Has(server, ship), "the grid has its ids, " + order);
            Assert(Has(server, first), "the block has its ids, " + order);
        }

        // No id of the one kind can be one of the other.
        static IEnumerable<uint> IdsOf(ulong key) =>
            Enumerable
                .Range(0, 5)
                .Select(i => StableNetworkIds.IdOf(StableNetworkIds.GroupKey(key, i)))
                .Prepend(StableNetworkIds.IdOf(key));
        MyReplicationServer many = NewServer();
        for (int i = 1; i <= 2000; i++)
        {
            ulong[] own =
            [
                StableNetworkIds.KeyOfGrid(i),
                StableNetworkIds.KeyOf(Register<MyCubeGridReplicable, MyCubeGrid>(many, i, 0)),
                StableNetworkIds.KeyOf(Register<MyCharacterReplicable, MyCharacter>(many, i, 0)),
                StableNetworkIds.KeyOf(Register<MySafeZoneReplicable, MySafeZone>(many, i, 0)),
            ];
            Assert(own[0] == own[1], "a grid's key by its entity id");
            Assert(
                own.SelectMany(IdsOf).All(id => id is >= (3u << 30) and < uint.MaxValue),
                "grids, bodies and safe zones have the top quarter"
            );
            Assert(
                IdsOf(
                        StableNetworkIds.KeyOf(
                            Register<MyTerminalReplicable, MySyncedBlock>(many, i, 0)
                        )
                    )
                    .All(id => id is >= (1u << 28) and < (3u << 30)),
                "blocks stay below it"
            );
        }

        // Two objects with one key: the second lacks all of its ids and is counted once.
        MyReplicationServer twice = NewServer();
        IMyReplicable here = Register<MyCubeGridReplicable, MyCubeGrid>(twice, grid, 3);
        long before = StableNetworkIds.TakenRoots;
        IMyReplicable again = Register<MyCubeGridReplicable, MyCubeGrid>(twice, grid, 3);
        Assert(Has(twice, here) && !Has(twice, again), "the first one keeps the ids");
        Assert(StableNetworkIds.TakenRoots == before + 1, "a grid without its ids is counted once");
        Register<MyTerminalReplicable, MySyncedBlock>(twice, block, 1);
        Register<MyTerminalReplicable, MySyncedBlock>(twice, block, 1);
        Assert(StableNetworkIds.TakenRoots == before + 1, "a block is not counted as a grid");
        StableNetworkIds.ForgetTakenRoot(); // the node's own count, which P2-KEEP-VIEW reads
    }
}
