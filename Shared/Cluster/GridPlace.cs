using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using VRage.Game.Entity;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3032: where a body aboard a unit is on its ship at T, in the axes of the grid it stands on, and how fast it moves
/// against that grid. The unit flies on while the body waits for the Gateway: put back at its place in the world, the
/// body of a player on a ship at 30 m/s came up to 30 m behind it. The place goes with the body's builder, in an XML
/// comment at its end that a node without this class skips. The node the body leaves decides
/// (<c>character.keepPlaceOnGrid</c>). Game thread only.
/// </summary>
internal sealed record GridPlace(long Grid, MatrixD Pose, Vector3 Velocity)
{
    private const string Open = "<!--gridplace ";
    private const string Close = "-->";

    /// <summary>A body in the air next to the grid or inside it goes along when it is slower than this against it.</summary>
    internal const float AlongMps = 5;

    /// <summary>What a body on foot stands on; nothing for one in the air or on a ladder, whose proxy still lists what
    /// it stood on before.</summary>
    internal static List<MyEntity> Floors(MyCharacter body)
    {
        List<MyEntity> floors = new();
        if (
            !body.JetpackRunning
            && !body.IsOnLadder
            && body.Physics?.CharacterProxy is { Supported: true } proxy
        )
            proxy.GetSupportingEntities(floors);
        return floors;
    }

    /// <summary>The body's place among the unit's <paramref name="grids"/>; null: it keeps its place in the world.</summary>
    internal static GridPlace Of(MyCharacter body, List<MyCubeGrid> grids, double reach)
    {
        if (!ClusterConfig.GetBool("character.keepPlaceOnGrid") || body.Physics == null)
            return null;
        Vector3D at = body.PositionComp.GetPosition();
        float Speed(MyCubeGrid grid) =>
            (body.Physics.LinearVelocity - VelocityAt(grid, at)).Length();
        List<MyEntity> floors = Floors(body);
        MyCubeGrid under = floors.OfType<MyCubeGrid>().FirstOrDefault(grids.Contains);
        // On the ground or on a station next to the ship: it stays there when the ship leaves.
        if (
            under == null
            && floors.Any(floor => floor is MyVoxelBase or MyCubeGrid { IsStatic: true })
        )
            return null;
        under ??= grids
            .Where(grid =>
                grid.PositionComp.WorldAABB.GetInflated(reach).Contains(at)
                    == ContainmentType.Contains
                && Speed(grid) < AlongMps
            )
            // Not MinBy(Speed): for a float the compiler takes the game's own, which throws on an empty list (SE-3372).
            .OrderBy(Speed)
            .FirstOrDefault();
        if (under == null)
            return null;
        return On(under, body.WorldMatrix, body.Physics.LinearVelocity);
    }

    /// <summary>The place on <paramref name="grid"/> of a body at <paramref name="pose"/> in the world.</summary>
    internal static GridPlace On(MyCubeGrid grid, MatrixD pose, Vector3 velocity)
    {
        MatrixD inverse = grid.PositionComp.WorldMatrixNormalizedInv;
        return new GridPlace(
            grid.EntityId,
            pose * inverse,
            Vector3.TransformNormal(velocity - VelocityAt(grid, pose.Translation), inverse)
        );
    }

    /// <summary>The place in the world now. False: this node has no such grid.</summary>
    internal bool TryNow(out MatrixD pose, out Vector3 velocity)
    {
        pose = default;
        velocity = default;
        if (
            !MyEntities.TryGetEntityById(Grid, out MyEntity entity)
            || entity is not MyCubeGrid { MarkedForClose: false, Closed: false } grid
        )
            return false;
        MatrixD world = MatrixD.Normalize(grid.WorldMatrix);
        pose = Pose * world;
        velocity = VelocityAt(grid, pose.Translation) + Vector3.TransformNormal(Velocity, world);
        return true;
    }

    internal static Vector3 VelocityAt(MyCubeGrid grid, Vector3D at)
    {
        // A ghost's own physics is at rest.
        if (GhostGrids.MotionOf(grid.EntityId) is { } motion)
        {
            motion.Predict(out Vector3 linear, out _);
            return linear;
        }
        return grid.Physics?.GetVelocityAtPoint(at) ?? Vector3.Zero;
    }

    internal string Comment() =>
        Open
        + Grid.ToString(CultureInfo.InvariantCulture)
        + " "
        + string.Join(
            ' ',
            new[] { Pose.Translation, Pose.Forward, Pose.Up, (Vector3D)Velocity }
                .SelectMany(v => new[] { v.X, v.Y, v.Z })
                .Select(value => value.ToString("R", CultureInfo.InvariantCulture))
        )
        + Close;

    /// <summary>The place that came behind a body's builder; null when there is none.</summary>
    internal static GridPlace Read(string xml)
    {
        int at = xml.LastIndexOf(Open, StringComparison.Ordinal);
        if (at < 0)
            return null;
        at += Open.Length;
        string[] parts = xml.Substring(at, xml.IndexOf(Close, at, StringComparison.Ordinal) - at)
            .Split(' ');
        double[] n = parts
            .Skip(1)
            .Select(part => double.Parse(part, CultureInfo.InvariantCulture))
            .ToArray();
        Vector3D V(int i) => new(n[i], n[i + 1], n[i + 2]);
        return new GridPlace(
            long.Parse(parts[0], CultureInfo.InvariantCulture),
            MatrixD.CreateWorld(V(0), V(3), V(6)),
            (Vector3)V(9)
        );
    }
}
