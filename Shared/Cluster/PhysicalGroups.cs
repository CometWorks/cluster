using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using VRage.Game;
using VRage.ObjectBuilders;

namespace ClusterPlugin;

/// <summary>
/// The physical groups of a set of entity builders: entities that the builders say are physically joined, so the unit
/// converter (Tools/MagnetarWorld/ToUnits.cs) puts them in one unit. Pure function of the builders, so the self-test
/// (section <c>physical-groups</c>) checks it without a world. Links read from the builders (block ids resolve to the
/// grid that carries the block):
///
///  * mechanical connection base (rotor, advanced rotor, hinge, piston, suspension): TopBlockId
///  * attachable top (rotor/hinge head, piston top, wheel): ParentEntityId
///  * connector: ConnectedEntityId (another connector block)
///  * landing gear / magnetic plate: AttachedEntityId (a grid, or a block's id)
///
/// A merge block keeps nothing in its builder: merged grids ARE one grid. A seated pilot is inside its cockpit's
/// builder, so it moves with its grid. Ids that resolve to nothing in the input (a voxel, an entity not in the set)
/// link nothing.
/// </summary>
internal static class PhysicalGroups
{
    /// <summary>
    /// The physical groups as ascending index lists into <paramref name="builders"/>, in the order of
    /// their first member; every index exactly once.
    /// </summary>
    internal static List<List<int>> Of(IReadOnlyList<MyObjectBuilder_EntityBase> builders)
    {
        int count = builders.Count;
        int[] parent = new int[count];
        for (int i = 0; i < count; i++)
            parent[i] = i;
        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }
        void Union(int a, int b)
        {
            if (a < 0 || b < 0)
                return;
            a = Find(a);
            b = Find(b);
            if (a == b)
                return;
            // The smaller index is the root, so a group's root is its first member.
            if (a < b)
                parent[b] = a;
            else
                parent[a] = b;
        }

        Dictionary<long, int> owner = new Dictionary<long, int>();
        for (int i = 0; i < count; i++)
        {
            MyObjectBuilder_EntityBase builder = builders[i];
            if (builder == null)
                continue;
            if (builder.EntityId != 0)
                owner.TryAdd(builder.EntityId, i);
            if (builder is MyObjectBuilder_CubeGrid grid && grid.CubeBlocks != null)
                foreach (MyObjectBuilder_CubeBlock block in grid.CubeBlocks)
                    if (block != null && block.EntityId != 0)
                        owner.TryAdd(block.EntityId, i);
        }
        int Resolve(long id) => id != 0 && owner.TryGetValue(id, out int index) ? index : -1;

        for (int i = 0; i < count; i++)
        {
            if (builders[i] is not MyObjectBuilder_CubeGrid grid || grid.CubeBlocks == null)
                continue;
            foreach (MyObjectBuilder_CubeBlock block in grid.CubeBlocks)
            {
                switch (block)
                {
                    case MyObjectBuilder_MechanicalConnectionBlock mechanical
                        when mechanical.TopBlockId is long top:
                        Union(i, Resolve(top));
                        break;
                    case MyObjectBuilder_AttachableTopBlockBase head:
                        Union(i, Resolve(head.ParentEntityId));
                        break;
                    case MyObjectBuilder_ShipConnector connector:
                        Union(i, Resolve(connector.ConnectedEntityId));
                        break;
                    case MyObjectBuilder_LandingGear gear
                        when gear.AttachedEntityId is long attached:
                        Union(i, Resolve(attached));
                        break;
                }
            }
        }

        Dictionary<int, List<int>> groups = new Dictionary<int, List<int>>();
        List<int> roots = new List<int>();
        for (int i = 0; i < count; i++)
        {
            int root = Find(i);
            if (!groups.TryGetValue(root, out List<int> members))
            {
                groups[root] = members = new List<int>();
                roots.Add(root);
            }
            members.Add(i);
        }

        return roots.Select(root => groups[root]).ToList();
    }
}
