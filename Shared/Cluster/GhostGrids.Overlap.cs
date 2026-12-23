using System;
using System.Collections.Generic;
using Havok;
using Sandbox.Definitions;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.Models;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3029: the shape test of a takeover, for a unit at rest next to a grid the target simulates. The cell test
/// (<see cref="UnitOverlap"/>) names the blocks of the arriving grid that share a cell with the other one. Each of them
/// is tested the way the game tests a block before it is placed (<c>MyCubeGrid.TestBlockPlacementArea</c>): its
/// model's collision shapes, or the hull of its armor shape, or its box, in a penetration query against the Havok world,
/// where the other grid's body is. Havok answers yes or no, also for shapes that only touch, so a block that is in
/// contact is tried again moved by the tolerance in 26 directions: one free place means it is no deeper than that.
/// A landing gear on a pad, a connector at a connector and a hull lying against a wall pass; a block half a meter
/// inside another does not.
///
/// One query per block that shares a cell, and up to 26 more for each one in contact; only for pairs at rest whose
/// cells overlap, at the announcement and at the end marker. The hulls come from the game's own
/// <c>MyCubeBlockCollector.AddConvexShape</c>, which EmptyPlacementHullPatch guards (SE-2906).
/// </summary>
internal static partial class GhostGrids
{
    private static readonly List<HkBodyCollision> ShapeHits = new();
    private static readonly List<HkShape> ShapeHulls = new();
    private static Vector3[] m_shifts;

    /// <summary>The 26 directions a block in contact is moved in, in the other grid's frame.</summary>
    private static Vector3[] Shifts()
    {
        if (m_shifts != null)
            return m_shifts;
        List<Vector3> shifts = new List<Vector3>();
        // The six axes first: a block on a floor or against a wall is free after one or two queries.
        for (int axes = 1; axes <= 3; axes++)
        for (int x = -1; x <= 1; x++)
        for (int y = -1; y <= 1; y++)
        for (int z = -1; z <= 1; z++)
            if (Math.Abs(x) + Math.Abs(y) + Math.Abs(z) == axes)
                shifts.Add(Vector3.Normalize(new Vector3(x, y, z)));
        return m_shifts = shifts.ToArray();
    }

    /// <summary>
    /// Game thread: how many of <paramref name="grid"/>'s blocks at <paramref name="cells"/> are inside
    /// <paramref name="other"/>'s body by more than <paramref name="tolerance"/> meters when the grid stands at
    /// <paramref name="world"/> (it stops at the first), how many touch it, and how many were tested.
    /// </summary>
    private static (int Deep, int Touching, int Tested) ShapeOverlap(
        MyCubeGrid grid,
        MatrixD world,
        MyCubeGrid other,
        IEnumerable<Vector3I> cells,
        float tolerance
    )
    {
        HashSet<MySlimBlock> blocks = new HashSet<MySlimBlock>();
        foreach (Vector3I cell in cells)
            if (grid.GetCubeBlock(cell) is { } block)
                blocks.Add(block);
        Quaternion gridRotation = Quaternion.CreateFromRotationMatrix(world);
        MatrixD frame = other.WorldMatrix;
        int touching = 0;
        foreach (MySlimBlock block in blocks)
        {
            HkShape shape = BlockShape(block, out Vector3 center, out Quaternion turn);
            try
            {
                Vector3D at = Vector3D.Transform((Vector3D)center, world);
                Quaternion rotation = gridRotation * turn;
                if (!Penetrates(shape, at, rotation, other))
                    continue;
                bool free = false;
                foreach (Vector3 shift in Shifts())
                    if (
                        !Penetrates(
                            shape,
                            at + Vector3D.TransformNormal((Vector3D)shift, frame) * tolerance,
                            rotation,
                            other
                        )
                    )
                    {
                        free = true;
                        break;
                    }
                if (!free)
                    return (1, touching, blocks.Count);
                touching++;
            }
            finally
            {
                // The list holds its own reference to each hull and gives it up with the list; the creator's one,
                // which the game leaves behind, goes here.
                shape.RemoveReference();
                foreach (HkShape hull in ShapeHulls)
                    hull.RemoveReference();
                ShapeHulls.Clear();
            }
        }
        return (0, touching, blocks.Count);
    }

    private static bool Penetrates(
        HkShape shape,
        Vector3D at,
        Quaternion rotation,
        MyCubeGrid other
    )
    {
        ShapeHits.Clear();
        MyPhysics.GetPenetrationsShape(
            shape,
            ref at,
            ref rotation,
            ShapeHits,
            MyPhysics.CollisionLayers.BlockPlacementTestCollisionLayer
        );
        foreach (HkBodyCollision hit in ShapeHits)
            if (hit.Body.GetEntity(0u) is MyEntity entity && entity.GetTopMostParent() == other)
                return true;
        return false;
    }

    /// <summary>
    /// The block's shape as the game's placement test builds it, with its center in the grid's frame and its turn
    /// against the grid. The caller releases the shape, and the hulls left in <see cref="ShapeHulls"/>.
    /// </summary>
    private static HkShape BlockShape(MySlimBlock block, out Vector3 center, out Quaternion turn)
    {
        MyCubeBlockDefinition definition = block.BlockDefinition;
        float size = block.CubeGrid.GridSize;
        center = (Vector3)(block.Min + block.Max) * 0.5f * size;
        turn = Quaternion.Identity;
        MyModel model = MyModels.GetModelOnlyData(definition.Model);
        if (model?.HavokCollisionShapes is { Length: > 0 } hulls)
        {
            block.Orientation.GetMatrix(out Matrix orientation);
            center += Vector3.TransformNormal(definition.ModelOffset, orientation);
            turn = Quaternion.CreateFromForwardUp(
                Base6Directions.GetVector(block.Orientation.Forward),
                Base6Directions.GetVector(block.Orientation.Up)
            );
            return new HkListShape(hulls, hulls.Length, HkReferencePolicy.None);
        }
        if (
            definition.CubeDefinition is { } cube
            && cube.CubeTopology != MyCubeTopology.StandaloneBox
        )
        {
            MyCubeBlockCollector.AddConvexShape(
                Vector3I.Zero,
                Vector3I.Zero,
                definition,
                block.Orientation,
                size,
                ShapeHulls
            );
            if (ShapeHulls.Count > 0)
            {
                HkShape[] built = ShapeHulls.ToArray();
                return new HkListShape(built, built.Length, HkReferencePolicy.None);
            }
        }
        // The game's margin for a box: what lets a block be placed against its neighbor.
        return new HkBoxShape((Vector3)(block.Max - block.Min + 1) * size / 2 - new Vector3(0.11f));
    }
}
