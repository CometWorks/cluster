using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Engine.Physics;
using VRageMath;
using VRageMath.Spatial;

string dedicated64 = typeof(PartitionPhysicsChecks)
    .Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
    .First(attribute => attribute.Key == "Dedicated64Dir")
    .Value;
AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
{
    string path = Path.Combine(dedicated64, new AssemblyName(args.Name).Name + ".dll");
    return File.Exists(path) ? Assembly.LoadFrom(path) : null;
};
return PartitionPhysicsChecks.Run();

static class PartitionPhysicsChecks
{
    private const int CrowdSize = 120;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Run()
    {
        var assembly = typeof(ClusterRuntime).Assembly;
        var physics = assembly.GetType("ClusterPlugin.PartitionPhysics", throwOnError: true);
        var harmony = new Harmony("CometWorks.Cluster.PartitionPhysicsChecks");
        foreach (
            string patch in new[]
            {
                "Placement",
                "Reorder",
                "Create",
                "RemoveWorld",
                "AddBody",
                "RemoveBody",
                "Ensure",
                "Query",
            }
        )
            harmony
                .CreateClassProcessor(
                    assembly.GetType(
                        $"Shared.Patches.PartitionPhysics{patch}Patch",
                        throwOnError: true
                    )
                )
                .Patch();
        AccessTools
            .Method(
                assembly.GetType(
                    "Shared.Patches.PartitionPhysicsPlacementPatch",
                    throwOnError: true
                ),
                "InstallReorderScope"
            )
            .Invoke(null, null);

        // The fixture has no scene or voxels. Its native cluster tree still runs the
        // production placement patches and churns the activation handlers on a reorder.
        harmony.Patch(
            AccessTools.Method(
                assembly.GetType("ClusterPlugin.PartitionPhysicsTerrain", throwOnError: true),
                "CanUseSeparateWorld"
            ),
            prefix: new HarmonyMethod(
                AccessTools.Method(typeof(PartitionPhysicsChecks), nameof(NoTerrain))
            )
        );

        var predictive = AccessTools.Method(
            assembly.GetType("Shared.Patches.PartitionPhysicsEnsurePatch", throwOnError: true),
            "Ensure"
        );
        var tree = new MyClusterTree(null, false) { OnClusterCreated = (_, _) => new object() };
        MyPhysics.Clusters = tree;
        var enabled = AccessTools.Field(physics, "enabled");
        enabled.SetValue(null, true);
        AccessTools.Field(physics, "physicsTree").SetValue(null, tree);

        var crowd = new Counter();
        ulong first = tree.AddObject(BoxAt(0), crowd, null, "Crowd", 100, false);
        for (int i = 1; i < CrowdSize; i++)
            tree.AddObject(BoxAt(i * 5), crowd, null, "Crowd", 100 + i, false);
        var crowdWorld = WorldOf(tree, first);

        var realm = Activator.CreateInstance(AccessTools.Inner(physics, "Realm"), (ulong)8, true);
        var entered = AccessTools.Method(physics, "Enter").Invoke(null, [realm, null]);
        var shuttle = new Counter();
        BoundingBoxD shuttleBox = BoxAt(10_050);
        ulong flyer;
        try
        {
            var fastBounds = new BoundingBoxD(
                shuttleBox.Center - new Vector3D(10_000),
                shuttleBox.Center + new Vector3D(10_000)
            );
            AccessTools.Method(typeof(MyClusterTree), "CreateCluster").Invoke(tree, [fastBounds]);
            flyer = tree.AddObject(shuttleBox, shuttle, null, "Shuttle", 1000, false);
        }
        finally
        {
            AccessTools.Method(physics, "Leave").Invoke(null, [entered]);
        }
        var shuttleWorld = WorldOf(tree, flyer);
        Require(
            crowdWorld != shuttleWorld
                && WorldOf(tree, first) == crowdWorld
                && crowdWorld.AABB.Intersects(shuttleWorld.AABB),
            "fixture has two overlapping Havok boxes"
        );
        Require(
            tree.GetClusterForPosition(new Vector3D(9000, 0, 0)) == shuttleWorld,
            "overlapping point lookup returns the nearer world"
        );

        Vector3 velocity = Vector3.Right * 10;
        int originalCrowdActivations = crowd.Activations;
        int originalShuttleActivations = shuttle.Activations;
        var body = RuntimeHelpers.GetUninitializedObject(typeof(MyPhysicsBody));
        AccessTools.Field(typeof(MyPhysicsBody), "m_clusterObjectID").SetValue(body, flyer);
        predictive.Invoke(null, [tree, body, shuttleBox, velocity]);
        Require(
            WorldOf(tree, first) == crowdWorld && crowd.Activations == originalCrowdActivations,
            $"body-aware prediction keeps the crowd world and adds {crowd.Activations - originalCrowdActivations} activations"
        );
        Require(
            WorldOf(tree, flyer) == shuttleWorld
                && shuttle.Activations == originalShuttleActivations,
            "body-aware prediction also retains the shuttle world"
        );

        // This is the native predictive call with no body scope. Its temporary object falls
        // inside the reorder halo of the crowd once ordinary placement excludes the fast world.
        tree.EnsureClusterSpace(MyClusterTree.AdjustAABBByVelocity(shuttleBox, velocity));
        Require(
            WorldOf(tree, first) != crowdWorld
                && crowd.Activations - originalCrowdActivations == CrowdSize,
            $"unscoped prediction replaces the crowd world and adds {crowd.Activations - originalCrowdActivations} activations"
        );

        var normalBeforeDisabled = WorldOf(tree, first);
        int activationsBeforeDisabled = crowd.Activations;
        tree.RemoveObject(flyer);
        entered = AccessTools.Method(physics, "Enter").Invoke(null, [realm, null]);
        try
        {
            tree.EnsureClusterSpace(MyClusterTree.AdjustAABBByVelocity(shuttleBox, velocity));
            flyer = tree.AddObject(shuttleBox, shuttle, null, "Shuttle", 1000, false);
        }
        finally
        {
            AccessTools.Method(physics, "Leave").Invoke(null, [entered]);
        }
        shuttleWorld = WorldOf(tree, flyer);
        Require(
            WorldOf(tree, first) == normalBeforeDisabled
                && shuttleWorld != normalBeforeDisabled
                && crowd.Activations == activationsBeforeDisabled,
            "teleport preserves an untagged crowd after removing the last tagged world"
        );

        enabled.SetValue(null, false);
        var overlap = normalBeforeDisabled.AABB.Intersect(shuttleWorld.AABB);
        tree.EnsureClusterSpace(
            new BoundingBoxD(overlap.Center - Vector3D.One, overlap.Center + Vector3D.One)
        );
        Require(
            WorldOf(tree, first) != normalBeforeDisabled
                && WorldOf(tree, flyer) != shuttleWorld
                && crowd.Activations > activationsBeforeDisabled,
            "disabled placement lets vanilla reorder across both worlds"
        );
        return 0;
    }

    private static bool NoTerrain(ref bool __result)
    {
        __result = true;
        return false;
    }

    private static MyClusterTree.MyCluster WorldOf(MyClusterTree tree, ulong id) =>
        tree.GetClusters().Single(world => world.Objects.Contains(id));

    private static BoundingBoxD BoxAt(double x)
    {
        var center = new Vector3D(x, 0, 0);
        return new BoundingBoxD(center - Vector3D.One, center + Vector3D.One);
    }

    private static void Require(bool passed, string message)
    {
        if (!passed)
            throw new InvalidOperationException(message);
        Console.WriteLine($"PASS: {message}");
    }

    private sealed class Counter : MyClusterTree.IMyActivationHandler
    {
        public int Activations { get; private set; }

        public bool IsStaticForCluster => false;

        public void Activate(object userData, ulong clusterObjectID) => Activations++;

        public void ActivateBatch(object userData, ulong clusterObjectID) => Activations++;

        public void Deactivate(object userData) { }

        public void DeactivateBatch(object userData) { }

        public void FinishAddBatch() { }

        public void FinishRemoveBatch(object userData) { }
    }
}
