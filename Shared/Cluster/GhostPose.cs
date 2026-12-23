using System;
using System.IO;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2849: one movement record of a ghosted grid, as the simulating node sends it, and the rigid body prediction the
/// displaying node runs from it. The record carries the state at its wall time and the inputs that change it: the
/// acceleration of the thrust (with dampeners) plus gravity, and the angular acceleration of the gyros. The position is
/// the center of mass, which is what a rigid body moves; <see cref="ComLocal"/> turns it back into the grid's origin.
/// </summary>
internal readonly record struct GhostPose(
    long Grid,
    long WallTicks,
    Vector3D Com,
    Quaternion Rotation,
    Vector3 ComLocal,
    Vector3 LinearVelocity,
    Vector3 AngularVelocity,
    Vector3 LinearAcceleration,
    Vector3 AngularAcceleration
)
{
    /// <summary>Bytes of one record on the wire.</summary>
    internal const int Size = 8 + 8 + 24 + 16 + 12 * 5;

    internal bool AtRest =>
        LinearVelocity.LengthSquared() < 1e-4f
        && AngularVelocity.LengthSquared() < 1e-6f
        && LinearAcceleration.LengthSquared() < 1e-4f
        && AngularAcceleration.LengthSquared() < 1e-6f;

    /// <summary>
    /// SE-3033: the grid gains or loses speed at more than 5 m/s², the acceleration from which the game sends a
    /// simulated grid's movement at high priority. At the speed cap the thrust still pushes and the speed no longer
    /// changes, so pushing on at <paramref name="maxSpeed"/> (0: no cap) does not count.
    /// </summary>
    internal bool SpeedsUp(float maxSpeed) =>
        LinearAcceleration.LengthSquared() > 25f
        && (
            maxSpeed <= 0
            || LinearVelocity.LengthSquared() < 0.98f * maxSpeed * maxSpeed
            || Vector3.Dot(LinearVelocity, LinearAcceleration) < 0
        );

    /// <summary>
    /// SE-3033: <see cref="SpeedsUp(float)"/>, checked against the record <paramref name="before"/> this one. The
    /// acceleration of a record is thrust plus gravity, without the forces of contacts and joints: a rover on a planet,
    /// or a ship's rotor head, carries the full gravity for as long as it moves. When the record before pushed as well
    /// and the speed did not follow (5 m/s² over the time between the two), the push does not count.
    /// </summary>
    internal bool SpeedsUp(float maxSpeed, in GhostPose before)
    {
        if (!SpeedsUp(maxSpeed))
            return false;
        float seconds = (float)((WallTicks - before.WallTicks) / (double)TimeSpan.TicksPerSecond);
        return !before.SpeedsUp(maxSpeed)
            || (LinearVelocity - before.LinearVelocity).LengthSquared() > 25f * seconds * seconds;
    }

    /// <summary>
    /// SE-3004: the record of a grid that does not move, from its world matrix alone. <paramref name="comLocal"/> is the
    /// center of mass in the grid's frame. The rigid body's own world position must not be used here: the game moves it
    /// only while the body is in the Havok world, so a body out of it (physics off) reads as the identity, and the
    /// record put the grid at the world's center.
    /// </summary>
    internal static GhostPose Resting(
        long grid,
        long wallTicks,
        in MatrixD world,
        Vector3 comLocal
    ) =>
        new(
            grid,
            wallTicks,
            Vector3D.Transform((Vector3D)comLocal, world),
            Quaternion.CreateFromRotationMatrix(world),
            comLocal,
            Vector3.Zero,
            Vector3.Zero,
            Vector3.Zero,
            Vector3.Zero
        );

    internal void Write(BinaryWriter writer)
    {
        writer.Write(Grid);
        writer.Write(WallTicks);
        writer.Write(Com.X);
        writer.Write(Com.Y);
        writer.Write(Com.Z);
        writer.Write(Rotation.X);
        writer.Write(Rotation.Y);
        writer.Write(Rotation.Z);
        writer.Write(Rotation.W);
        Write(writer, ComLocal);
        Write(writer, LinearVelocity);
        Write(writer, AngularVelocity);
        Write(writer, LinearAcceleration);
        Write(writer, AngularAcceleration);
    }

    internal static GhostPose Read(BinaryReader reader) =>
        new(
            reader.ReadInt64(),
            reader.ReadInt64(),
            new Vector3D(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble()),
            new Quaternion(
                reader.ReadSingle(),
                reader.ReadSingle(),
                reader.ReadSingle(),
                reader.ReadSingle()
            ),
            ReadVector(reader),
            ReadVector(reader),
            ReadVector(reader),
            ReadVector(reader),
            ReadVector(reader)
        );

    private static void Write(BinaryWriter writer, Vector3 value)
    {
        writer.Write(value.X);
        writer.Write(value.Y);
        writer.Write(value.Z);
    }

    private static Vector3 ReadVector(BinaryReader reader) =>
        new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

    /// <summary>
    /// The predicted state <paramref name="seconds"/> after the record: constant thrust acceleration until the speed
    /// reaches <paramref name="maxSpeed"/> (the game caps a ship's speed while the thrust keeps pushing), constant
    /// angular acceleration. Returns the grid's world matrix (origin, not center of mass) and the velocities then.
    /// </summary>
    internal MatrixD Predict(
        double seconds,
        float maxSpeed,
        out Vector3 velocity,
        out Vector3 angular
    )
    {
        float t = (float)Math.Max(0, seconds);
        Vector3D com = Com;
        velocity = LinearVelocity;
        // Speed under the cap: the time until |v + a t| reaches it, then coast at the cap along the final direction.
        float reach = TimeToSpeed(LinearVelocity, LinearAcceleration, maxSpeed, t);
        com += (Vector3D)(LinearVelocity * reach + 0.5f * LinearAcceleration * reach * reach);
        velocity = LinearVelocity + LinearAcceleration * reach;
        if (reach < t)
        {
            if (velocity.LengthSquared() > maxSpeed * maxSpeed)
                velocity = Vector3.Normalize(velocity) * maxSpeed;
            com += (Vector3D)(velocity * (t - reach));
        }
        angular = AngularVelocity + AngularAcceleration * t;
        Vector3 turn = AngularVelocity * t + 0.5f * AngularAcceleration * t * t;
        Quaternion rotation = Rotation;
        float angle = turn.Length();
        if (angle > 1e-6f)
            rotation = Quaternion.Concatenate(
                Rotation,
                Quaternion.CreateFromAxisAngle(turn / angle, angle)
            );
        rotation.Normalize();
        MatrixD matrix = MatrixD.CreateFromQuaternion(rotation);
        matrix.Translation = com - Vector3D.TransformNormal((Vector3D)ComLocal, matrix);
        return matrix;
    }

    /// <summary>The time in [0, limit] at which |v + a t| first reaches <paramref name="maxSpeed"/>, or limit.</summary>
    internal static float TimeToSpeed(Vector3 v, Vector3 a, float maxSpeed, float limit)
    {
        // |v + a t|^2 = max^2  ->  (a.a) t^2 + 2 (v.a) t + (v.v - max^2) = 0
        float aa = a.LengthSquared();
        if (aa < 1e-8f || maxSpeed <= 0)
            return limit;
        float va = Vector3.Dot(v, a);
        float c = v.LengthSquared() - maxSpeed * maxSpeed;
        if (c >= 0 && va >= 0)
            return 0; // already at the cap and pushing on
        float disc = va * va - aa * c;
        if (disc < 0)
            return limit;
        float root = (-va + (float)Math.Sqrt(disc)) / aa;
        return root < 0 ? limit : Math.Min(limit, root);
    }

    /// <summary>Distance between the origins two world matrices put the grid at, and the angle between them.</summary>
    internal static (double Meters, double Radians) Difference(in MatrixD a, in MatrixD b)
    {
        double meters = Vector3D.Distance(a.Translation, b.Translation);
        Quaternion qa = Quaternion.CreateFromRotationMatrix(a);
        Quaternion qb = Quaternion.CreateFromRotationMatrix(b);
        float dot = Math.Min(1f, Math.Abs(Quaternion.Dot(qa, qb)));
        return (meters, 2 * Math.Acos(dot));
    }
}
