using System;
using System.Collections.Generic;
using ClusterPlugin;
using HarmonyLib;
using Havok;
using Sandbox.Engine.Physics;
using Sandbox.Game.Weapons;
using VRage.Utils;
using VRageMath;
using VRageMath.Spatial;
using QueryWorld = VRageMath.Spatial.MyClusterTree.MyClusterQueryResult;

namespace Shared.Patches;

// The spatial index can return several worlds even when only one owns the body.
[HarmonyPatch]
internal static class PartitionPhysicsQueryPatch
{
    [ThreadStatic]
    private static List<MyClusterTree.MyCluster> m_clusters;

    [ThreadStatic]
    private static List<HkHitInfo?> m_shapeHits;

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MyClusterTree), nameof(MyClusterTree.GetClusterForPosition))]
    private static bool GetClusterForPosition(
        MyClusterTree __instance,
        Vector3D pos,
        ref MyClusterTree.MyCluster __result
    )
    {
        if (!PartitionPhysics.HasOverlappingWorlds || __instance != MyPhysics.Clusters)
            return true;
        using (MyUtils.ReuseCollection(ref m_clusters))
        {
            var sphere = new BoundingSphereD(pos, 1);
            __instance.m_clusterTree.OverlapAllBoundingSphere(ref sphere, m_clusters);
            __result = null;
            var nearest = double.PositiveInfinity;
            foreach (var cluster in m_clusters)
            {
                double distance = Vector3D.DistanceSquared(pos, cluster.AABB.Center);
                if (
                    distance > nearest
                    || distance == nearest
                        && __result != null
                        && cluster.ClusterId >= __result.ClusterId
                )
                    continue;
                __result = cluster;
                nearest = distance;
            }
        }
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MyProjectile), "GetEntities")]
    private static bool GetProjectileEntities(
        ref LineD line,
        ref QueryWorld? ___m_hkWorld,
        List<MyPhysics.HitInfo> ___m_raycastResult
    )
    {
        if (!PartitionPhysics.HasOverlappingWorlds)
            return true;
        // The projectile's cached world may still contain the ray but omit a nearer hit in
        // another world. Discard the cache and use the game's multi-world collection path.
        ___m_hkWorld = null;
        MyPhysics.CastRay(
            line.From,
            line.To,
            ___m_raycastResult,
            MyPhysics.CollisionLayers.DefaultCollisionLayer
        );
        // Multiple native hit lists are appended in tree order.
        ___m_raycastResult.Sort(
            static (a, b) => a.HkHitInfo.HitFraction.CompareTo(b.HkHitInfo.HitFraction)
        );
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MyPhysics), "GetClusterLockless")]
    private static bool GetLocklessRayWorlds(ref Vector3D from, ref Vector3D to)
    {
        if (!PartitionPhysics.HasOverlappingWorlds)
            return true;
        // A prior ray may have found just one world even if the next ray in the same box
        // crosses a smaller world. Disjoint boxes are what makes the native cache safe.
        MyPhysics.m_resultWorlds.Clear();
        MyPhysics.Clusters.CastRay(from, to, MyPhysics.m_resultWorlds);
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(
        typeof(MyPhysics),
        "CastRayInternal",
        typeof(Vector3D),
        typeof(Vector3D),
        typeof(List<QueryWorld>),
        typeof(int)
    )]
    private static bool CastRayNearest(
        Vector3D from,
        Vector3D to,
        List<QueryWorld> worlds,
        int raycastFilterLayer,
        ref MyPhysics.HitInfo? __result
    )
    {
        if (!PartitionPhysics.HasOverlappingWorlds || worlds.Count < 2)
            return true;
        __result = null;
        foreach (var world in worlds)
        {
            var origin = world.AABB.Center;
            var hit = ((HkWorld)world.UserData).CastRay(
                (Vector3)(from - origin),
                (Vector3)(to - origin),
                raycastFilterLayer
            );
            if (hit is { } value && IsCloser(value.HitFraction, __result?.HkHitInfo.HitFraction))
                __result = new MyPhysics.HitInfo(value, value.Position + origin);
        }
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(
        typeof(MyPhysics),
        nameof(MyPhysics.CastRay),
        new[]
        {
            typeof(Vector3D),
            typeof(Vector3D),
            typeof(MyPhysics.HitInfo),
            typeof(uint),
            typeof(bool),
        },
        new[]
        {
            ArgumentType.Normal,
            ArgumentType.Normal,
            ArgumentType.Out,
            ArgumentType.Normal,
            ArgumentType.Normal,
        }
    )]
    private static bool CastFilteredRayNearest(
        Vector3D from,
        Vector3D to,
        ref MyPhysics.HitInfo hitInfo,
        uint raycastCollisionFilter,
        bool ignoreConvexShape,
        ref bool __result
    )
    {
        if (!PartitionPhysics.HasOverlappingWorlds)
            return true;
        using (MyUtils.ReuseCollection(ref MyPhysics.m_resultWorlds))
        {
            MyPhysics.Clusters.CastRay(from, to, MyPhysics.m_resultWorlds);
            hitInfo = default;
            __result = false;
            foreach (var world in MyPhysics.m_resultWorlds)
            {
                var origin = world.AABB.Center;
                HkHitInfo hit = default;
                if (
                    ((HkWorld)world.UserData).CastRay(
                        (Vector3)(from - origin),
                        (Vector3)(to - origin),
                        out hit,
                        raycastCollisionFilter,
                        ignoreConvexShape
                    ) && IsCloser(hit.HitFraction, __result ? hitInfo.HkHitInfo.HitFraction : null)
                )
                {
                    hitInfo = new MyPhysics.HitInfo(hit, hit.Position + origin);
                    __result = true;
                }
            }
        }
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MyPhysics), nameof(MyPhysics.CastShape))]
    private static bool CastShapeNearest(
        Vector3D to,
        HkShape shape,
        ref MatrixD transform,
        int filterLayer,
        float extraPenetration,
        ref float? __result
    )
    {
        if (!PartitionPhysics.HasOverlappingWorlds || !shape.IsValid)
            return true;
        using (MyPhysics.RaycastLock.Acquire())
        using (MyUtils.ReuseCollection(ref m_clusters))
        {
            QuerySweep(to, shape, ref transform);
            __result = FindClosest(to, shape, ref transform, filterLayer, extraPenetration, out _);
        }
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MyPhysics), nameof(MyPhysics.CastShapeInAllWorlds))]
    private static bool CastShapeAllWorlds(
        Vector3D to,
        HkShape shape,
        ref MatrixD transform,
        int filterLayer,
        float extraPenetration,
        ref float? __result
    ) => CastShapeNearest(to, shape, ref transform, filterLayer, extraPenetration, ref __result);

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MyPhysics), nameof(MyPhysics.CastShapeReturnPoint))]
    private static bool CastShapePointNearest(
        Vector3D to,
        HkShape shape,
        ref MatrixD transform,
        int filterLayer,
        float extraPenetration,
        ref Vector3D? __result
    )
    {
        if (!PartitionPhysics.HasOverlappingWorlds || !shape.IsValid)
            return true;
        using (MyPhysics.RaycastLock.Acquire())
        using (MyUtils.ReuseCollection(ref m_clusters))
        {
            QuerySweep(to, shape, ref transform);
            FindClosest(to, shape, ref transform, filterLayer, extraPenetration, out var closest);
            __result = null;
            if (closest != null)
            {
                var origin = closest.AABB.Center;
                var local = LocalMatrix(transform, origin);
                var contact = ((HkWorld)closest.UserData).CastShapeReturnPoint(
                    (Vector3)(to - origin),
                    shape,
                    ref local,
                    filterLayer,
                    extraPenetration
                );
                if (contact is { } position)
                    __result = position + origin;
            }
        }
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MyPhysics), nameof(MyPhysics.CastShapeReturnContact))]
    private static bool CastShapeContactNearest(
        Vector3D to,
        HkShape shape,
        ref MatrixD transform,
        int filterLayer,
        float extraPenetration,
        ref Vector3D worldTranslation,
        ref HkContactPoint? __result
    )
    {
        if (!PartitionPhysics.HasOverlappingWorlds || !shape.IsValid)
            return true;
        using (MyPhysics.RaycastLock.Acquire())
        using (MyUtils.ReuseCollection(ref m_clusters))
        {
            QuerySweep(to, shape, ref transform);
            FindClosest(to, shape, ref transform, filterLayer, extraPenetration, out var closest);
            __result = null;
            worldTranslation = Vector3D.Zero;
            if (closest != null)
            {
                // A contact contains a native pointer. Only obtain it after choosing the world.
                worldTranslation = closest.AABB.Center;
                var local = LocalMatrix(transform, worldTranslation);
                __result = ((HkWorld)closest.UserData).CastShapeReturnContact(
                    (Vector3)(to - worldTranslation),
                    shape,
                    ref local,
                    filterLayer,
                    extraPenetration
                );
            }
        }
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MyPhysics), nameof(MyPhysics.CastShapeReturnContactData))]
    private static bool CastShapeContactDataNearest(
        Vector3D to,
        HkShape shape,
        ref MatrixD transform,
        uint collisionFilter,
        float extraPenetration,
        ref HkContactPointData? __result
    )
    {
        if (!PartitionPhysics.HasOverlappingWorlds || !shape.IsValid)
            return true;
        using (MyPhysics.RaycastLock.Acquire())
        using (MyUtils.ReuseCollection(ref m_clusters))
        {
            QuerySweep(to, shape, ref transform);
            __result = null;
            foreach (var cluster in m_clusters)
            {
                var origin = cluster.AABB.Center;
                var local = LocalMatrix(transform, origin);
                var contact = ((HkWorld)cluster.UserData).CastShapeReturnContactData(
                    (Vector3)(to - origin),
                    shape,
                    ref local,
                    collisionFilter,
                    extraPenetration
                );
                if (
                    contact is { } value
                    && IsCloser(value.DistanceFraction, __result?.DistanceFraction)
                )
                {
                    value.HitPosition += origin;
                    __result = value;
                }
            }
        }
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MyPhysics), nameof(MyPhysics.CastShapeReturnContactBodyData))]
    private static bool CastShapeBodyNearest(
        Vector3D to,
        HkShape shape,
        ref MatrixD transform,
        uint collisionFilter,
        float extraPenetration,
        ref MyPhysics.HitInfo? __result
    )
    {
        if (!PartitionPhysics.HasOverlappingWorlds || !shape.IsValid)
            return true;
        using (MyPhysics.RaycastLock.Acquire())
        using (MyUtils.ReuseCollection(ref m_clusters))
        {
            QuerySweep(to, shape, ref transform);
            __result = null;
            foreach (var cluster in m_clusters)
            {
                var origin = cluster.AABB.Center;
                var local = LocalMatrix(transform, origin);
                var hit = ((HkWorld)cluster.UserData).CastShapeReturnContactBodyData(
                    (Vector3)(to - origin),
                    shape,
                    ref local,
                    collisionFilter,
                    extraPenetration
                );
                if (
                    hit is { } value
                    && IsCloser(value.HitFraction, __result?.HkHitInfo.HitFraction)
                )
                    __result = new MyPhysics.HitInfo(value, value.Position + origin);
            }
        }
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MyPhysics), nameof(MyPhysics.CastShapeReturnContactBodyDatas))]
    private static bool CastShapeAllBodies(
        Vector3D to,
        HkShape shape,
        ref MatrixD transform,
        uint collisionFilter,
        float extraPenetration,
        List<MyPhysics.HitInfo> result,
        ref bool __result
    )
    {
        if (!PartitionPhysics.HasOverlappingWorlds || !shape.IsValid)
            return true;
        using (MyPhysics.RaycastLock.Acquire())
        using (MyUtils.ReuseCollection(ref m_clusters))
        using (MyUtils.ReuseCollection(ref m_shapeHits))
        {
            QuerySweep(to, shape, ref transform);
            __result = false;
            foreach (var cluster in m_clusters)
            {
                var origin = cluster.AABB.Center;
                var local = LocalMatrix(transform, origin);
                if (
                    ((HkWorld)cluster.UserData).CastShapeReturnContactBodyDatas(
                        (Vector3)(to - origin),
                        shape,
                        ref local,
                        collisionFilter,
                        extraPenetration,
                        m_shapeHits
                    )
                )
                {
                    __result = true;
                    foreach (var hit in m_shapeHits)
                        if (hit is { } value)
                            result.Add(new MyPhysics.HitInfo(value, value.Position + origin));
                }
                m_shapeHits.Clear();
            }
        }
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(
        typeof(MyPhysics),
        nameof(MyPhysics.IsPenetratingShapeShape),
        new[]
        {
            typeof(HkShape),
            typeof(Vector3D),
            typeof(Quaternion),
            typeof(HkShape),
            typeof(Vector3D),
            typeof(Quaternion),
        },
        new[]
        {
            ArgumentType.Normal,
            ArgumentType.Ref,
            ArgumentType.Ref,
            ArgumentType.Normal,
            ArgumentType.Ref,
            ArgumentType.Ref,
        }
    )]
    private static bool TestShapePair(
        HkShape shape1,
        ref Vector3D translation1,
        ref Quaternion rotation1,
        HkShape shape2,
        ref Vector3D translation2,
        ref Quaternion rotation2,
        ref bool __result
    )
    {
        if (!PartitionPhysics.HasOverlappingWorlds)
            return true;
        using (MyPhysics.RaycastLock.Acquire())
            __result = AnyWorldPenetration(
                shape1,
                ref translation1,
                ref rotation1,
                shape2,
                ref translation2,
                ref rotation2
            );
        return false;
    }

    private static bool AnyWorldPenetration(
        HkShape shape1,
        ref Vector3D translation1,
        ref Quaternion rotation1,
        HkShape shape2,
        ref Vector3D translation2,
        ref Quaternion rotation2
    )
    {
        using (MyUtils.ReuseCollection(ref MyPhysics.m_resultWorlds))
        {
            MyPhysics.Clusters.Intersects(translation1, MyPhysics.m_resultWorlds);
            rotation1.Normalize();
            rotation2.Normalize();
            foreach (var world in MyPhysics.m_resultWorlds)
            {
                if (world.AABB.Contains(translation2) != ContainmentType.Contains)
                    continue;
                var origin = world.AABB.Center;
                var local1 = (Vector3)(translation1 - origin);
                var local2 = (Vector3)(translation2 - origin);
                // Both shapes are arguments, so no other world's contents can change the result.
                return ((HkWorld)world.UserData).IsPenetratingShapeShape(
                    shape1,
                    ref local1,
                    ref rotation1,
                    shape2,
                    ref local2,
                    ref rotation2
                );
            }
        }
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MyPhysics), nameof(MyPhysics.IsPenetratingShapeShapeInsideOfHavok))]
    private static bool TestShapePairInsideOfHavok(
        HkShape shape1,
        ref Vector3D translation1,
        ref Quaternion rotation1,
        HkShape shape2,
        ref Vector3D translation2,
        ref Quaternion rotation2,
        ref bool __result
    )
    {
        if (!PartitionPhysics.HasOverlappingWorlds)
            return true;
        __result = AnyWorldPenetration(
            shape1,
            ref translation1,
            ref rotation1,
            shape2,
            ref translation2,
            ref rotation2
        );
        return false;
    }

    private static void QuerySweep(Vector3D to, HkShape shape, ref MatrixD transform)
    {
        shape.GetLocalAABB(0, out Vector4 min, out Vector4 max);
        var bounds = new BoundingBoxD(
            new Vector3D(min.X, min.Y, min.Z),
            new Vector3D(max.X, max.Y, max.Z)
        ).TransformFast(ref transform);
        bounds.Include(bounds + (to - transform.Translation));
        bounds.Inflate(1.0);
        MyPhysics.Clusters.m_clusterTree.OverlapAllBoundingBox(ref bounds, m_clusters);
    }

    private static float? FindClosest(
        Vector3D to,
        HkShape shape,
        ref MatrixD transform,
        int filterLayer,
        float extraPenetration,
        out MyClusterTree.MyCluster closest
    )
    {
        closest = null;
        float? fraction = null;
        foreach (var cluster in m_clusters)
        {
            var origin = cluster.AABB.Center;
            var local = LocalMatrix(transform, origin);
            var hit = ((HkWorld)cluster.UserData).CastShape(
                (Vector3)(to - origin),
                shape,
                ref local,
                filterLayer,
                extraPenetration
            );
            if (hit is { } candidate && IsCloser(candidate, fraction))
            {
                closest = cluster;
                fraction = candidate;
            }
        }
        return fraction;
    }

    private static Matrix LocalMatrix(MatrixD transform, Vector3D origin)
    {
        transform.Translation -= origin;
        return transform;
    }

    private static bool IsCloser(float candidate, float? best) =>
        candidate < (best ?? float.PositiveInfinity);
}
