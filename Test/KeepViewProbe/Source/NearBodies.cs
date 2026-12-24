using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using Havok;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Character.Components;
using Sandbox.Game.World;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.Entity.UseObject;
using VRage.Game.Models;
using VRage.Utils;
using VRageMath;
using VRageMath.Spatial;

namespace KeepViewProbe;

/// <summary>
/// What is solid near a place, as JSON, read from Havok's own lists: a body whose entity is closed or left the scene is
/// listed too. Compiled into the client's probe and into the test plugin of the nodes, so both sides answer alike.
/// </summary>
public static class NearBodies
{
    /// <summary>Game thread. <paramref name="to"/>: also everything a ray from the first character to there hits.</summary>
    public static string List(Vector3D at, double radius, Vector3D? to = null)
    {
        var rows = new List<string>();
        foreach (MyClusterTree.MyCluster cluster in MyPhysics.Clusters.GetClusters())
        {
            if (cluster.UserData is not HkWorld world)
                continue;
            foreach (HkRigidBody body in world.RigidBodies)
                Row(rows, "rigid", body, body.Position, body.Layer, cluster, at, radius);
            foreach (HkCharacterRigidBody body in world.CharacterRigidBodies)
                Row(rows, "character", body.GetRigidBody(), body.Position, -1, cluster, at, radius);
        }
        // The other half: an entity that is there without a body, or with one elsewhere.
        foreach (MyEntity entity in MyEntities.GetEntities())
            if (Vector3D.Distance(entity.PositionComp.GetPosition(), at) < radius)
                rows.Add(
                    $"{{\"kind\":\"entity\",{Of(entity)},\"physics\":{Bool(entity.Physics != null)},\"inWorld\":{Bool(entity.Physics?.IsInWorld == true)},\"enabled\":{Bool(entity.Physics?.Enabled == true)}{Of(entity as MyCharacter)}}}"
                );
        if (to is { } end)
            foreach (MyPhysics.HitInfo hit in MyPhysics.CastRay_AllHits(at, end))
                rows.Add(
                    $"{{\"kind\":\"ray\",{Of(hit.HkHitInfo.GetHitEntity() as MyEntity)},\"layer\":{hit.HkHitInfo.Body?.Layer ?? -1},\"at\":{Of(Vector3D.Distance(hit.Position, at))}}}"
                );
        if (MySession.Static.LocalCharacter is { } self && MySector.MainCamera is { } camera)
            Use(rows, self, camera.WorldMatrix);
        if (to is { } seat)
            Usable(rows, seat);
        return "[" + string.Join(",", rows) + "]";
    }

    /// <summary>What the player's use key would act on, and the search behind it, as the game's detector does it.</summary>
    private static void Use(List<string> rows, MyCharacter self, MatrixD camera)
    {
        MatrixD head = self.GetHeadMatrix(includeY: false);
        Vector3D eye = head.Translation - head.Forward * 0.3;
        Vector3D from = MyUtils.LinePlaneIntersection(
            eye,
            camera.Forward,
            camera.Translation,
            camera.Forward
        );
        var line = new LineD(
            from,
            from + camera.Forward * MyConstants.DEFAULT_INTERACTIVE_DISTANCE
        );
        MyIntersectionResultLineTriangleEx? hit = MyEntities.GetIntersectionWithLine(
            ref line,
            self,
            null,
            ignoreChildren: false,
            ignoreFloatingObjects: false
        );
        var detector = self.Components.Get<MyCharacterDetectorComponent>();
        rows.Add(
            $"{{\"kind\":\"use\",\"object\":\"{detector?.UseObject?.GetType().Name}\",\"controlled\":\"{MySession.Static.ControlledEntity?.GetType().Name}\",\"self\":{Bool(ReferenceEquals(MySession.Static.ControlledEntity, self))},\"cameraMode\":\"{MySession.Static.GetCameraControllerEnum()}\",\"firstPerson\":{Bool(self.IsInFirstPersonView)},\"headForward\":{Of(head.Forward)},\"camera\":{Of(camera.Translation)},\"cameraForward\":{Of(camera.Forward)},\"from\":{Of(from)},\"detectorFrom\":{Of(detector?.StartPosition ?? Vector3D.Zero)},\"hit\":\"{hit?.Entity?.GetType().Name}\",\"hitId\":{(hit?.Entity as MyEntity)?.EntityId ?? 0},\"hitAt\":{Of(hit is { } h ? Vector3D.Distance(from, h.IntersectionPointInWorldSpace) : -1)}}}"
        );
    }

    /// <summary>The blocks around a place in every grid, with what makes them usable: detector, its shape and use objects.</summary>
    private static void Usable(List<string> rows, Vector3D at)
    {
        foreach (MyCubeGrid grid in MyEntities.GetEntities().OfType<MyCubeGrid>())
        foreach (MyCubeBlock block in grid.GetFatBlocks())
        {
            if (Vector3D.Distance(block.PositionComp.GetPosition(), at) > 2)
                continue;
            var use = block.Components.Get<MyUseObjectsComponentBase>();
            var objects = new List<IMyUseObject>();
            use?.GetInteractiveObjects(objects);
            rows.Add(
                $"{{\"kind\":\"usable\",\"grid\":{grid.EntityId},\"preview\":{Bool(grid.IsPreview)},{Of(block)},\"component\":{Bool(use != null)},\"objects\":\"{string.Join(" ", objects.Select(each => each.GetType().Name))}\",\"shape\":{Bool(use?.DetectorPhysics?.RigidBody != null)},\"shapeInWorld\":{Bool(use?.DetectorPhysics?.IsInWorld == true)},\"working\":{Bool(block.IsFunctional)},\"model\":{Bool(block.ModelCollision != null)},\"pilot\":{(block as MyShipController)?.Pilot?.EntityId ?? 0}}}"
            );
        }
    }

    private static void Row(
        List<string> rows,
        string kind,
        HkEntity body,
        Vector3 position,
        int layer,
        MyClusterTree.MyCluster cluster,
        Vector3D at,
        double radius
    )
    {
        Vector3D world = cluster.AABB.Center + position;
        if (Vector3D.Distance(world, at) > radius)
            return;
        var entity = body.GetEntity(0u) as MyEntity;
        double off =
            entity == null ? -1 : Vector3D.Distance(world, entity.PositionComp.GetPosition());
        rows.Add(
            $"{{\"kind\":\"{kind}\",{Of(entity)},\"layer\":{layer},\"body\":{Of(world)},\"fromEntity\":{Of(off)}}}"
        );
    }

    private static string Of(MyEntity entity) =>
        entity == null
            ? "\"id\":0"
            : $"\"id\":{entity.EntityId},\"obj\":{RuntimeHelpers.GetHashCode(entity)},\"type\":\"{entity.GetType().Name}\",\"closed\":{Bool(entity.Closed || entity.MarkedForClose)},\"inScene\":{Bool(entity.InScene)},\"position\":{Of(entity.PositionComp.GetPosition())}";

    private static string Of(MyCharacter character) =>
        character == null
            ? ""
            : $",\"identity\":{character.GetPlayerIdentityId()},\"dead\":{Bool(character.IsDead)},\"state\":\"{character.CurrentMovementState}\",\"jetpack\":{Bool(character.JetpackRunning)},\"dampeners\":{Bool(character.JetpackComp?.DampenersTurnedOn == true)},\"velocity\":{Of((Vector3D)(character.Physics?.LinearVelocity ?? Vector3.Zero))},\"up\":{Of(character.WorldMatrix.Up)},\"forward\":{Of(character.WorldMatrix.Forward)}";

    private static string Of(Vector3D v) => $"[{Of(v.X)},{Of(v.Y)},{Of(v.Z)}]";

    private static string Of(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static string Bool(bool value) => value ? "true" : "false";
}
