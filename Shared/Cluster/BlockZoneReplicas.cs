using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Replication;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks.SafeZone;
using VRage;
using VRage.Network;
using VRageMath;

namespace ClusterPlugin;

/// <summary>The owner's block alone pays upkeep. Other nodes enforce its settings with local, unsaved zones.</summary>
internal static class BlockZoneReplicas
{
    internal sealed record Image(
        long Block,
        long Epoch,
        double X,
        double Y,
        double Z,
        double Radius,
        string Xml
    );

    private sealed record Copy(MySafeZone Entity, Image Source, long Zone);

    private static readonly Dictionary<long, Copy> Copies = new();
    private static readonly Dictionary<long, (string Settings, Image Image)> Published = new();

    /// <summary>SE-3072: the entity id of a copy here, and the id its zone has on the owner. The clients know the zone by
    /// the owner's id wherever they are, so they keep it when they change nodes (<see cref="KeptView"/>).</summary>
    private static readonly ConcurrentDictionary<long, long> OwnersIds = new();
    private static volatile Image[] received = Array.Empty<Image>();
    private static Image[] applied;
    private static double nextCheck;
    internal static volatile bool Changed;

    /// <summary>Vanilla marks a zone as saved and announces it while it is created, before the copy can be told apart.</summary>
    private static bool creating;

    internal static void Install()
    {
        // The publicized server assembly exposes the events and their backing fields under the same names.
        var zones = typeof(MySessionComponentSafeZones);
        zones.GetEvent("OnAddSafeZone").AddEventHandler(null, (EventHandler)ZoneChanged);
        zones.GetEvent("OnRemoveSafeZone").AddEventHandler(null, (EventHandler)ZoneChanged);
        zones.GetEvent("OnSafeZoneUpdated").AddEventHandler(null, (Action<MySafeZone>)Updated);
    }

    private static void ZoneChanged(object sender, EventArgs args) => Updated(sender as MySafeZone);

    private static void Updated(MySafeZone zone)
    {
        if (!creating && zone != null && zone.SafeZoneBlockId != 0 && zone.Save)
            Changed = true;
    }

    /// <summary>
    /// Settings the owner accepted earlier, put on a zone that may overlap another one. Vanilla's UpdateSafeZone drops
    /// them there without a word, on the server and again on every client that gets the broadcast. So the server sets
    /// them itself, and a client builds an overlapping zone anew.
    /// </summary>
    internal static void Apply(MySafeZone zone, MyObjectBuilder_SafeZone builder)
    {
        zone.InitInternal(builder);
        if (zone.Save)
            Changed = true;
        builder.EntityId = ZoneId(zone);
        Announce(zone, builder);
    }

    /// <summary>The id every client knows the zone by.</summary>
    internal static long ZoneId(MySafeZone zone) =>
        zone == null ? 0
        : OwnersIds.TryGetValue(zone.EntityId, out long owners) ? owners
        : zone.EntityId;

    /// <summary>Game thread: the zone is another node's, and only its copy is here. A client's change would reach the
    /// other clients and not the owner.</summary>
    internal static bool IsCopied(long zone) => Copies.Values.Any(copy => copy.Zone == zone);

    /// <summary>The zone's settings as a number that a double holds exactly.</summary>
    internal static double SettingsOf(MyObjectBuilder_SafeZone zone) =>
        StableNetworkIds.HashOf(zone.Enabled + ";" + BlockSafeZones.Settings(zone)) >> 11;

    /// <summary>Vanilla leaves a zone's settings alone, on the server and on every client, while it overlaps another
    /// one.</summary>
    internal static bool Overlaps(MySafeZone zone, MyObjectBuilder_SafeZone builder) =>
        MySessionComponentSafeZones.IsSafeZoneColliding(
            zone.EntityId,
            zone.PositionComp.WorldMatrixRef,
            builder.Shape,
            builder.Radius,
            builder.Size
        );

    internal static void Announce(MySafeZone zone, MyObjectBuilder_SafeZone builder)
    {
        if (Overlaps(zone, builder) && MyExternalReplicable.FindByObject(zone) is { } replica)
            MyMultiplayer.GetReplicationServer()?.ResetForClients(replica);
        else
            MyMultiplayer.RaiseStaticEvent(
                (IMyEventOwner x) => MySessionComponentSafeZones.UpdateSafeZone_Broadcast,
                builder
            );
    }

    /// <summary>Game thread: the zones that are on here, at most <paramref name="limit"/>.</summary>
    internal static Image[] Capture(int limit)
    {
        var images = new List<Image>();
        var active = new HashSet<long>();
        foreach (MySafeZone zone in MySessionComponentSafeZones.SafeZones)
        {
            if (images.Count >= limit)
                break;
            if (
                !zone.Enabled
                || zone.MarkedForClose
                || zone.SafeZoneBlockId == 0
                || !MyEntities.TryGetEntityById(
                    zone.SafeZoneBlockId,
                    out MySafeZoneBlock block,
                    false
                )
                || block.m_safeZoneManager?.SafeZoneEntityId != zone.EntityId
                || GhostGrids.IsGhost(block.CubeGrid)
            )
                continue;
            var state = UnitService.StateOf(UnitService.UnitOf(block.CubeGrid.EntityId));
            if (state.Role != UnitNodeState.Sim)
                continue;
            BoundingSphereD sphere = zone.PositionComp.WorldVolume;
            // The other nodes can't enforce such a zone, and the report has no form for its numbers
            if (!sphere.Center.IsValid() || !double.IsFinite(sphere.Radius))
                continue;
            try
            {
                var builder = (MyObjectBuilder_SafeZone)zone.GetObjectBuilder();
                string settings = BlockSafeZones.Settings(builder);
                if (
                    !Published.TryGetValue(zone.EntityId, out var previous)
                    || previous.Settings != settings
                    || previous.Image.Epoch != state.Epoch
                    || previous.Image.Block != block.EntityId
                    || previous.Image.X != sphere.Center.X
                    || previous.Image.Y != sphere.Center.Y
                    || previous.Image.Z != sphere.Center.Z
                )
                    Published[zone.EntityId] = (
                        settings,
                        new Image(
                            block.EntityId,
                            state.Epoch,
                            sphere.Center.X,
                            sphere.Center.Y,
                            sphere.Center.Z,
                            sphere.Radius,
                            AdminSafeZones.ToXml(builder)
                        )
                    );
                images.Add(Published[zone.EntityId].Image);
                active.Add(zone.EntityId);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(
                    $"[ClusterPlugin] safe zone capture of block {block.EntityId} failed: {error.Message}"
                );
            }
        }
        if (Published.Count != images.Count)
        {
            foreach (long id in Published.Keys.Where(id => !active.Contains(id)).ToArray())
                Published.Remove(id);
        }
        return images.ToArray();
    }

    internal static void Receive(IEnumerable<Image> images) =>
        received = images
            .GroupBy(image => image.Block)
            .Select(g => g.OrderByDescending(x => x.Epoch).First())
            .ToArray();

    /// <param name="returns">The block's own zone is about to be here: the clients keep theirs until then.</param>
    internal static void Forget(long block, bool returns = false)
    {
        if (!Copies.Remove(block, out var copy))
            return;
        if (!copy.Entity.MarkedForClose)
        {
            if (returns)
                KeptView.HoldWhole(copy.Entity);
            copy.Entity.Close();
        }
        OwnersIds.TryRemove(copy.Entity.EntityId, out _);
    }

    internal static void Update()
    {
        Image[] current = received;
        double now = ClusterRuntime.LocalMilliseconds;
        if (current == applied && now < nextCheck)
            return;
        nextCheck = now + 500;
        applied = current;
        if (current.Length == 0 && Copies.Count == 0)
            return;
        var keep = new HashSet<long>();
        foreach (Image image in current)
        {
            if (
                MyEntities.TryGetEntityById(image.Block, out MySafeZoneBlock local, false)
                && !GhostGrids.IsGhost(local.CubeGrid)
            )
                continue;
            if (
                !GhostGrids.NearZone(
                    new BoundingSphereD(new Vector3D(image.X, image.Y, image.Z), image.Radius)
                )
            )
                continue;
            try
            {
                Copies.TryGetValue(image.Block, out var copy);
                if (copy != null && copy.Source == image && !copy.Entity.MarkedForClose)
                {
                    keep.Add(image.Block);
                    continue;
                }
                var builder = AdminSafeZones.FromXml(image.Xml);
                if (
                    builder.SafeZoneBlockId != image.Block
                    || !builder.Enabled
                    || builder.PositionAndOrientation == null
                )
                    continue;

                long zone = builder.EntityId;
                // The block's zone was switched off and on: it is another one.
                if (copy != null && copy.Zone != zone)
                {
                    Forget(image.Block);
                    copy = null;
                }

                // A shadow may use the owner's real zone id before promotion. Its teardown must never remove the copy.
                if (copy == null || copy.Entity.MarkedForClose)
                {
                    builder.EntityId = MyEntityIdentifier.AllocateId();
                    // Before it exists: its network id is given while it is created.
                    OwnersIds[builder.EntityId] = zone;
                    creating = true;
                    try
                    {
                        var entity = (MySafeZone)
                            MyEntities.CreateFromObjectBuilderAndAdd(builder, fadeIn: false);
                        entity.Save = false;
                        Copies[image.Block] = new Copy(entity, image, zone);
                    }
                    finally
                    {
                        creating = false;
                    }
                }
                else
                {
                    builder.EntityId = copy.Entity.EntityId;
                    // The vanilla request path could also write the settings into a shadow.
                    Apply(copy.Entity, builder);
                    Copies[image.Block] = new Copy(copy.Entity, image, zone);
                }
                keep.Add(image.Block);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(
                    $"[ClusterPlugin] safe zone replica of block {image.Block} failed: {error.Message}"
                );
            }
        }
        foreach (long block in Copies.Keys.Where(block => !keep.Contains(block)).ToArray())
            Forget(block);
    }
}
