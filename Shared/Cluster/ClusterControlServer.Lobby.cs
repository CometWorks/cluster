using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Xml;
using Sandbox;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterPlugin;

internal sealed partial class ClusterControlServer
{
    private sealed record LobbyRequest(
        string Mode,
        string Node,
        long Epoch,
        long GridEntityId,
        ulong Partition,
        double X = double.NaN,
        double Y = double.NaN,
        double Z = double.NaN,
        byte[] Blueprint = null,
        long Generation = 0,
        // lobbyPartition=v1: candidate sites [x, y, z] in the Gateway's order, used when no explicit position is given.
        double[][] Sites = null,
        // lobbyPartition=v1: report ready only once the station is the only member of its partition.
        bool Dedicated = false,
        long Character = 0,
        long Identity = 0,
        // lobbyUnit=v1, move: the unit the Gateway located the grid in and its unit epoch then.
        long Unit = 0,
        long UnitEpoch = 0
    );

    private sealed record LobbyResult(
        string Status,
        string Reason,
        long GridEntityId = 0,
        ulong Partition = 0,
        uint Generation = 0,
        string Name = null,
        double X = 0,
        double Y = 0,
        double Z = 0,
        // locate: the grid is a station already, so a move does not convert it.
        bool Static = false,
        // lobbySpawn=v1, ready: which respawn block guests would land at, so setting the lobby reports it.
        LobbySpawnState Spawn = null,
        // lobbyUnit=v1: the grid's unit and its epoch here (0 for a partition member), and the stamp taken when this
        // node placed the station, which the unit's save must be newer than before the Gateway accepts it.
        long Unit = 0,
        long UnitEpoch = 0,
        long MoveStamp = 0
    );

    /// <summary>Game thread: the stamp taken when this node last created or moved each lobby station.</summary>
    private static readonly Dictionary<long, long> m_lobbyPlaced = new();

    private static readonly JsonSerializerOptions LobbyJson = new(JsonSerializerDefaults.Web);
    private const int MaximumBlueprintBytes = 1024 * 1024;

    // The Registry reserves this much clearance around the requested station pivot on every node.
    private const double MaximumStationRadiusMetres = 1000;

    private static void HandleLobbyAnchor(HttpListenerContext context)
    {
        // The Gateway sends a known-length JSON request with at most one base64-encoded bp.sbc.
        if (
            context.Request.ContentLength64 <= 0
            || context.Request.ContentLength64 > 2 * MaximumBlueprintBytes
        )
        {
            WriteText(context, 413, "Lobby request requires a bounded content length.");
            return;
        }
        LobbyRequest request;
        try
        {
            request = JsonSerializer.Deserialize<LobbyRequest>(
                ClusterProtocol.HttpListenerBodyRead.ReadAll(context),
                LobbyJson
            );
        }
        catch (JsonException)
        {
            WriteText(context, 400, "Invalid lobby request.");
            return;
        }

        var result = Invoke(() => ApplyLobbyAnchor(request));
        Write(
            context,
            200,
            "application/json",
            JsonSerializer.SerializeToUtf8Bytes(result, LobbyJson)
        );
    }

    private static LobbyResult ProbeGuestHome(LobbyRequest request)
    {
        ulong partition = request.Partition;
        bool partitionSettled =
            partition != 0
            && request.Generation > 0
            && m_persistence.OwnedGeneration(partition) == request.Generation
            && !m_persistence.ClaimPending(partition)
            && !m_persistence.Offlining(partition)
            && !m_partitions.IsStartupFenced(partition)
            && !m_partitions.HoldTopology;
        // lobbyUnit=v1: a body in a character unit has no partition. Aboard a unit, this node simulates that unit.
        bool carrierSettled =
            request.Unit != 0
            && SimulatesSettled(request.Unit)
            && UnitService.StateOf(request.Unit).Epoch == request.UnitEpoch;
        if (
            LobbyStationRules.GuestHomeHold(
                request.Character,
                request.Identity,
                partition,
                request.Generation,
                partitionSettled,
                request.Unit,
                carrierSettled
            ) is
            { } hold
        )
            return new(hold.Status, hold.Reason);
        if (partition != 0)
        {
            var layout = m_partitions.Peek(partition);
            if (layout.HasPending || layout.Members.Any(ClusterRuntime.IsFrozen))
                return new("pending", "Character home is loading or moving.");
        }

        // FindCharacter also checks cockpit pilots, which may be outside the scene entity set.
        static bool Living(MyCharacter body) =>
            body is { IsDead: false, Closed: false, MarkedForClose: false };
        if (
            Living(PlayerStateService.FindCharacter(request.Character))
            || MySession.Static.Players.TryGetIdentity(request.Identity) is { } identity
                && (
                    Living(identity.Character)
                    || identity.SavedCharacters.Any(id =>
                        id != request.Character && Living(PlayerStateService.FindCharacter(id))
                    )
                )
        )
            return new("living", null);
        // A live instance reported elsewhere, or still converging after a move, is not absence.
        if (
            CharacterRegistryService.LiveBodyOfIdentity(request.Identity) != null
            || CharacterRegistryService.LiveInstanceOf(request.Character)
                is { OwningNode: { } other }
                && other != request.Node
        )
            return new("pending", "The character registry still reports a living body.");
        return new("absent", null);
    }

    private static LobbyResult ApplyLobbyAnchor(LobbyRequest request)
    {
        if (
            request == null
            || request.Mode
                is not ("inspect" or "create" or "move" or "locate" or "probe" or "guest-home")
        )
            return new("invalid", "Unknown lobby request mode.");
        if (
            request.Epoch <= 0
            || request.Epoch != ClusterRuntime.RegistryNodeEpoch
            || request.Node != Environment.GetEnvironmentVariable("CLUSTER_NODE_ID")
            || !ClusterRuntime.IsServing
            || ClusterRuntime.IsWorldAuthority
            || m_persistence.RegistryHeld
        )
            return new("conflict", "The selected node incarnation is no longer serving.");
        if (request.Mode == "guest-home")
            return ProbeGuestHome(request);
        if (request.Mode == "probe")
            return ProbeLobbySites(request);
        if (request.Mode == "locate")
            return LocateLobbyGrid(request);
        if (request.GridEntityId < 0 || (request.GridEntityId == 0 && request.Partition == 0))
            return new("invalid", "Specify a grid or an observed partition.");

        MyCubeGrid grid;
        if (request.Mode == "create")
        {
            if (
                request.GridEntityId == 0
                || request.Blueprint is not { Length: > 0 and <= MaximumBlueprintBytes }
                || (
                    request.Sites == null
                    && (
                        !double.IsFinite(request.X)
                        || !double.IsFinite(request.Y)
                        || !double.IsFinite(request.Z)
                    )
                )
            )
                return new(
                    "invalid",
                    "Creation requires a reserved grid ID, a finite position or candidate sites and a blueprint up to 1 MiB."
                );
            if (
                !MyEntities.TryGetEntityById(
                    request.GridEntityId,
                    out MyEntity existing,
                    allowClosed: true
                )
            )
            {
                if (request.Sites != null)
                {
                    if (FirstFreeSite(request.Sites, null) is not { } site)
                        return new("invalid", NoFreeSite);
                    request = request with { X = site.X, Y = site.Y, Z = site.Z };
                }
                try
                {
                    grid = CreateLobbyStation(request);
                    m_lobbyPlaced[grid.EntityId] = GhostGrids.NextStamp();
                }
                catch (Exception invalid) when (invalid is InvalidDataException or XmlException)
                {
                    return new("invalid", invalid.Message);
                }
            }
            else if (existing is MyCubeGrid present)
            {
                grid = present;
                if (!AtRequestedSite(grid.PositionComp.GetPosition(), request))
                    return new("conflict", "The reserved grid is at a different position.");
            }
            else
                return new("conflict", "The reserved identity belongs to another entity.");
        }
        else if (request.GridEntityId > 0)
        {
            if (!MyEntities.TryGetEntityById(request.GridEntityId, out grid))
                return new("missing", "The selected grid is absent on this node.");
        }
        else if (request.Mode == "move")
            return new("invalid", "Moving a station requires its grid entity ID.");
        else
        {
            var candidates = MyEntities
                .GetEntities()
                .OfType<MyCubeGrid>()
                .Where(x =>
                    x.IsStatic
                    && !x.MarkedForClose
                    && m_partitions.Holder(x.EntityId) == request.Partition
                )
                .Take(2)
                .ToArray();
            if (candidates.Length == 0)
                return new("missing", "No station found in this partition.");
            if (candidates.Length != 1)
                return new("invalid", "Multiple stations are present. Select an explicit grid.");
            grid = candidates[0];
        }

        if (grid == null || grid.Closed || grid.MarkedForClose || grid.GetTopMostParent() != grid)
            return new("invalid", "The anchor must be a live, top-level grid.");
        // A move converts a ship to a station itself; every other mode needs a station already.
        if (!grid.IsStatic && request.Mode != "move")
            return new("invalid", "The anchor must be a live, static station grid.");
        var position = grid.PositionComp.GetPosition();
        switch (LobbyPathOf(grid))
        {
            // lobbyUnit=v1: a grid of a unit takes the unit path.
            case LobbyStationRules.Path.Unit:
                return ApplyUnitLobby(grid, UnitService.UnitOf(grid.EntityId), request);
            case LobbyStationRules.Path.Foreign:
                return new("missing", "The grid is not on this node.");
            case LobbyStationRules.Path.WaitForUnit:
                var (waiting, why) = LobbyStationRules.Waiting(request.Mode);
                return new(
                    waiting,
                    why,
                    grid.EntityId,
                    0,
                    0,
                    grid.DisplayName,
                    position.X,
                    position.Y,
                    position.Z
                );
        }
        ulong partition = m_partitions.Holder(grid.EntityId);
        if (request.Partition != 0 && partition != request.Partition)
            return new("conflict", "The station no longer belongs to the observed partition.");
        uint generation = m_persistence.OwnedGeneration(partition);
        bool stableOwner =
            generation != 0
            && !m_persistence.ClaimPending(partition)
            && !m_persistence.Offlining(partition)
            && !ClusterRuntime.IsFrozen(grid.EntityId);
        if (request.Mode == "move")
        {
            if (
                !stableOwner
                || request.Partition == 0
                || request.Generation != generation
                || m_partitions.HoldTopology
                || m_partitions.Peek(partition).HasPending
            )
                return new(
                    "conflict",
                    "The station needs a stable, owned partition before moving."
                );
            return MoveLobbyStation(grid, request);
        }
        string status = "pending",
            reason = "Waiting for the station's owned partition and registered save.";
        // A dedicated lobby partition holds the station alone: the membership pass splits it off after a move.
        if (
            stableOwner
            && request.Dedicated
            && m_partitions.Peek(partition).Members.Any(member => member != grid.EntityId)
        )
            reason = "Waiting for the station to split into its own partition.";
        else if (
            stableOwner
            && m_persistence.LobbyAnchorSaved(grid.EntityId, partition, generation, position)
        )
        {
            status = "ready";
            reason = null;
        }
        return new(
            status,
            reason,
            grid.EntityId,
            partition,
            generation,
            grid.DisplayName,
            position.X,
            position.Y,
            position.Z,
            Spawn: status == "ready" ? AdminSafeZones.EvaluateLobbySpawn(grid) : null
        );
    }

    /// <summary>
    /// lobbyUnit=v1: the station is a grid of <paramref name="unit"/>. This node owns it while it simulates the unit and
    /// has taken no flip grant. A move needs the unit at the epoch the Gateway located it at. The station is ready once
    /// it is the only grid of its unit; the Gateway then waits for a save of the unit newer than
    /// <see cref="LobbyResult.MoveStamp"/>.
    /// </summary>
    private static LobbyResult ApplyUnitLobby(MyCubeGrid grid, long unit, LobbyRequest request)
    {
        long epoch = UnitService.StateOf(unit).Epoch;
        bool settled = SimulatesSettled(unit);
        if (request.Mode == "move")
        {
            if (!settled || request.Unit != unit || request.UnitEpoch != epoch)
                return new(
                    "conflict",
                    "The station needs its unit simulated on this node, at the located epoch, before moving."
                );
            return MoveLobbyStation(grid, request);
        }
        string status = "pending",
            reason = "Waiting for the station's unit to settle on this node.";
        if (settled && request.Dedicated && !AloneInUnit(grid, unit))
            reason = "Waiting for the station to be the only grid of its unit.";
        else if (settled)
        {
            status = "ready";
            reason = null;
        }
        var position = grid.PositionComp.GetPosition();
        return new(
            status,
            reason,
            grid.EntityId,
            0,
            0,
            grid.DisplayName,
            position.X,
            position.Y,
            position.Z,
            Spawn: status == "ready" ? AdminSafeZones.EvaluateLobbySpawn(grid) : null,
            Unit: unit,
            UnitEpoch: epoch,
            MoveStamp: m_lobbyPlaced.GetValueOrDefault(grid.EntityId)
        );
    }

    /// <summary>
    /// SE-2945: the path the station takes on this node (<see cref="LobbyStationRules.Of"/>). With partitions off,
    /// a grid outside the units is in nothing: it goes to the unit pass as a new grid, which makes it a unit of its
    /// own.
    /// </summary>
    private static LobbyStationRules.Path LobbyPathOf(MyCubeGrid grid)
    {
        long id = grid.EntityId;
        bool waiting = UnitService.IsUnitGrid(id);
        var path = LobbyStationRules.Of(
            UnitService.UnitOf(id),
            waiting,
            GhostGrids.IsGhost(grid),
            PartitionManager.On
        );
        if (path == LobbyStationRules.Path.WaitForUnit && !waiting && grid.Save)
            UnitService.MarkNew(id);
        return path;
    }

    /// <summary>lobbyUnit=v1: this node simulates <paramref name="unit"/> and is not handing it over.</summary>
    internal static bool SimulatesSettled(long unit) =>
        UnitService.StateOf(unit) is (UnitNodeState.Sim, > 0)
        && UnitService.FlipOf(unit).Grant == 0;

    /// <summary>The station is the only grid of its unit, and nothing is docked or attached to it.</summary>
    private static bool AloneInUnit(MyCubeGrid grid, long unit) =>
        UnitService.GridCountOf(unit) == 1
        && MyCubeGridGroups.Static.Physical.GetGroupNodes(grid).All(linked => linked == grid);

    /// <summary>Game thread: this node owns the lobby station and it is not moving: it simulates the station's unit
    /// (lobbyUnit=v1), or owns the station's partition and the station is not frozen for a handover.</summary>
    internal static bool OwnsLobbyStation(MyCubeGrid grid) =>
        UnitService.UnitOf(grid.EntityId) is var unit and not 0
            ? SimulatesSettled(unit)
            : !ClusterRuntime.IsFrozen(grid.EntityId)
                && OwnedGeneration(StandingPartitionOfEntity(grid.EntityId)) != 0;

    // Leave room for characters standing on the station or flying alongside it.
    private const double MoveClearanceMetres = 250;

    /// <summary>
    /// Teleports an existing station to the requested site on the game thread, or explains why it stays put.
    /// The Gateway checks remote clearance before it dispatches. The Gateway inspects the result on subsequent passes.
    /// </summary>
    private static LobbyResult MoveLobbyStation(MyCubeGrid grid, LobbyRequest request)
    {
        if (request.Sites == null && !new Vector3D(request.X, request.Y, request.Z).IsValid())
            return new("invalid", "Moving a station requires a finite position.");
        var group = MyCubeGridGroups.Static.Physical.GetGroup(grid);
        if (group == null || group.Nodes.Count != 1)
            return new(
                "invalid",
                "Undock or detach every grid connected to the selected grid, including subgrids, before moving it."
            );
        if (
            grid.GetFatBlocks<MyLandingGear>()
                .Any(gear => ((SpaceEngineers.Game.ModAPI.Ingame.IMyLandingGear)gear).IsLocked)
        )
            return new("invalid", "Unlock the grid's landing gear before moving it.");
        if (grid.GetFatBlocks<MyCockpit>().Any(seat => seat.Pilot != null))
            return new("invalid", "A player is seated on the grid. Clear its seats first.");
        if (!grid.IsStatic && grid.Physics == null)
            return new("invalid", "The grid has no physics and cannot become a station.");

        // The Gateway's 101 km site clearance assumes the same 1 km station radius as a blueprint upload.
        BoundingBoxD local = grid.PositionComp.LocalAABB;
        for (int corner = 0; corner < 8; corner++)
            if (
                local.GetCorner(corner).LengthSquared()
                > MaximumStationRadiusMetres * MaximumStationRadiusMetres
            )
                return new("invalid", "All grid blocks must fit within 1 km of the grid origin.");
        BoundingBoxD here = grid.PositionComp.WorldAABB;
        var nearby = new List<MyEntity>();
        BoundingBoxD around = here.GetInflated(MoveClearanceMetres);
        MyEntities.GetTopMostEntitiesInBox(ref around, nearby);
        if (nearby.Any(entity => entity is MyCharacter { IsDead: false }))
            return new(
                "invalid",
                "Players are on or near the grid. Move them away before relocating it."
            );

        Vector3D target;
        if (request.Sites != null)
        {
            // Each candidate's 1 km cube contains the grid's bounds wherever its origin lands.
            if (FirstFreeSite(request.Sites, grid) is not { } site)
                return new("invalid", NoFreeSite);
            target = site;
        }
        else
        {
            target = new Vector3D(request.X, request.Y, request.Z);
            BoundingBoxD there = here.Translate(target - grid.PositionComp.GetPosition());
            if (!MySession.IsInsideWorld(there.Min) || !MySession.IsInsideWorld(there.Max))
                return new("invalid", "The station would extend beyond the world boundary.");
            nearby.Clear();
            MyEntities.GetTopMostEntitiesInBox(ref there, nearby);
            if (nearby.Any(entity => entity != grid))
                return new(
                    "invalid",
                    "The station's bounds at the new site intersect an existing world entity."
                );
        }

        if (!grid.IsStatic)
        {
            // Vanilla converts only a grid at rest. The broadcast event converts it here and on every client;
            // IsUnsupportedStation, which it sets, keeps it a station without voxel support.
            grid.Physics.LinearVelocity = Vector3.Zero;
            grid.Physics.AngularVelocity = Vector3.Zero;
            MyMultiplayer.RaiseEvent(grid, x => x.ConvertToStatic);
            if (!grid.IsStatic)
                return new("conflict", "The grid could not be converted to a station.");
        }
        MatrixD matrix = grid.WorldMatrix;
        matrix.Translation = target;
        grid.Teleport(matrix);
        if (Vector3D.DistanceSquared(grid.PositionComp.GetPosition(), target) > 1)
            return new("conflict", "The station did not reach the requested position.");
        // A unit save captured after this stamp holds the station at its new site.
        m_lobbyPlaced[grid.EntityId] = GhostGrids.NextStamp();
        return new("pending", "Waiting for a registered save at the new location.");
    }

    private const string NoFreeSite =
        "No candidate site is inside the world boundary and free of world entities.";

    private static bool AtRequestedSite(Vector3D position, LobbyRequest request) =>
        request.Sites != null
            ? request.Sites.Any(site =>
                site is { Length: 3 }
                && Vector3D.DistanceSquared(position, new(site[0], site[1], site[2])) <= 1
            )
            : Vector3D.DistanceSquared(position, new(request.X, request.Y, request.Z)) <= 1;

    /// <summary>
    /// The first of the Gateway's candidates (already clear of every partition by 101 km) whose 1 km cube is inside the
    /// world and holds no world entity but <paramref name="moving"/>. The cube does not depend on the grid, so a preview
    /// and the write choose the same site while the world is unchanged.
    /// </summary>
    private static Vector3D? FirstFreeSite(double[][] sites, MyEntity moving)
    {
        var nearby = new List<MyEntity>();
        foreach (var site in sites)
        {
            if (site is not { Length: 3 })
                continue;
            var center = new Vector3D(site[0], site[1], site[2]);
            if (!center.IsValid())
                continue;
            var half = new Vector3D(MaximumStationRadiusMetres);
            var cube = new BoundingBoxD(center - half, center + half);
            if (!MySession.IsInsideWorld(cube.Min) || !MySession.IsInsideWorld(cube.Max))
                continue;
            nearby.Clear();
            MyEntities.GetTopMostEntitiesInBox(ref cube, nearby);
            if (nearby.All(entity => entity == moving))
                return center;
        }
        return null;
    }

    private static LobbyResult ProbeLobbySites(LobbyRequest request) =>
        request.Sites == null ? new("invalid", "Probing requires candidate sites.")
        : FirstFreeSite(request.Sites, null) is { } site
            ? new("ready", null, X: site.X, Y: site.Y, Z: site.Z)
        : new("missing", NoFreeSite);

    /// <summary>Whether this node owns <paramref name="request"/>'s grid, so the Gateway can find it without a partition.</summary>
    private static LobbyResult LocateLobbyGrid(LobbyRequest request)
    {
        if (request.GridEntityId <= 0)
            return new("invalid", "Locating requires a grid ID.");
        if (
            !MyEntities.TryGetEntityById(request.GridEntityId, out MyEntity entity)
            || entity is not MyCubeGrid grid
            || grid.Closed
            || grid.MarkedForClose
        )
            return new("missing", "The grid is not on this node.");
        var path = LobbyPathOf(grid);
        if (path == LobbyStationRules.Path.Foreign)
            return new("missing", "The grid is not on this node.");
        if (path == LobbyStationRules.Path.WaitForUnit)
        {
            // SE-2945: the Gateway looks again once the unit pass gave the grid its unit.
            var (waiting, why) = LobbyStationRules.Waiting(request.Mode);
            var here = grid.PositionComp.GetPosition();
            return new(
                waiting,
                why,
                grid.EntityId,
                0,
                0,
                grid.DisplayName,
                here.X,
                here.Y,
                here.Z,
                grid.IsStatic
            );
        }
        if (path == LobbyStationRules.Path.Unit)
        {
            long unit = UnitService.UnitOf(grid.EntityId);
            // lobbyUnit=v1: the node that simulates the grid's unit owns it.
            var at = grid.PositionComp.GetPosition();
            bool settled = SimulatesSettled(unit);
            return new(
                settled ? "owned" : "busy",
                settled ? null : "The grid's unit is changing owner.",
                grid.EntityId,
                0,
                0,
                grid.DisplayName,
                at.X,
                at.Y,
                at.Z,
                grid.IsStatic,
                Unit: unit,
                UnitEpoch: UnitService.StateOf(unit).Epoch
            );
        }
        ulong partition = m_partitions.Holder(grid.EntityId);
        uint generation = partition == 0 ? 0 : m_persistence.OwnedGeneration(partition);
        if (generation == 0)
            return new("missing", "This node does not own the grid.");
        var position = grid.PositionComp.GetPosition();
        bool busy =
            m_persistence.ClaimPending(partition)
            || m_persistence.Offlining(partition)
            || ClusterRuntime.IsFrozen(grid.EntityId);
        return new(
            busy ? "busy" : "owned",
            busy ? "The grid's partition is changing owner." : null,
            grid.EntityId,
            partition,
            generation,
            grid.DisplayName,
            position.X,
            position.Y,
            position.Z,
            grid.IsStatic
        );
    }

    private static MyCubeGrid CreateLobbyStation(LobbyRequest request)
    {
        using var input = new MemoryStream(request.Blueprint, writable: false);
        // Keen accepts gzipped serializers too. Only the validated, bounded XML document is an input here.
        using (
            var reader = XmlReader.Create(
                input,
                new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = MaximumBlueprintBytes,
                }
            )
        )
        {
            reader.MoveToContent();
            if (reader.LocalName != "Definitions")
                throw new InvalidDataException("Expected a Space Engineers grid blueprint.");
            while (reader.Read())
                if (reader.Depth > 128)
                    throw new InvalidDataException("Blueprint XML is too deeply nested.");
        }
        input.Position = 0;
        if (
            !MyObjectBuilderSerializerKeen.DeserializeXML(
                input,
                out MyObjectBuilder_Definitions definitions
            )
            || definitions?.ShipBlueprints is not { Length: 1 }
            || definitions.ShipBlueprints[0]?.CubeGrids is not { Length: 1 } grids
        )
            throw new InvalidDataException("The blueprint must contain a single station grid.");
        var builder = grids[0];
        if (builder == null || !builder.IsStatic || builder.CubeBlocks is not { Count: > 0 })
            throw new InvalidDataException("The blueprint must contain a nonempty static grid.");
        foreach (var block in builder.CubeBlocks)
        {
            if (
                block == null
                || !MyDefinitionManager.Static.TryGetCubeBlockDefinition(block.GetId(), out _)
            )
                throw new InvalidDataException(
                    "The cluster is missing a blueprint block definition: " + block?.GetId()
                );
            if (block is MyObjectBuilder_Cockpit { Pilot: not null })
                throw new InvalidDataException(
                    "The station blueprint contains a seated character."
                );
        }

        var position = new Vector3D(request.X, request.Y, request.Z);
        var pose =
            builder.PositionAndOrientation
            ?? new MyPositionAndOrientation(position, Vector3.Forward, Vector3.Up);
        pose.Position = position;
        var world = pose.GetMatrix();
        if (!world.IsValid() || !world.GetOrientation().IsRotation())
            throw new InvalidDataException("Invalid station orientation.");
        BoundingBoxD local = builder.CalculateBoundingBox();
        for (int corner = 0; corner < 8; corner++)
        {
            var offset = local.GetCorner(corner);
            if (
                !offset.IsValid()
                || offset.LengthSquared() > MaximumStationRadiusMetres * MaximumStationRadiusMetres
            )
                throw new InvalidDataException(
                    "All station blocks must fit within 1 km of the grid origin."
                );
        }
        var bounds = BoundingBoxD.CreateInvalid();
        local.TransformFast(ref world, ref bounds);
        if (
            !bounds.Min.IsValid()
            || !bounds.Max.IsValid()
            || !MySession.IsInsideWorld(bounds.Min)
            || !MySession.IsInsideWorld(bounds.Max)
        )
            throw new InvalidDataException("The station extends beyond the world boundary.");
        var nearby = new List<MyEntity>();
        MyEntities.GetTopMostEntitiesInBox(ref bounds, nearby);
        if (nearby.Count != 0)
            throw new InvalidDataException(
                "The station's bounds intersect an existing world entity."
            );

        // Preserve all internal block references using the same cluster-aware ID remapper as a grid paste.
        var remapper = new MyEntityIdRemapHelper();
        if (builder.EntityId != 0)
            remapper.GetRemapInfo().Add(builder.EntityId, request.GridEntityId);
        builder.Remap(remapper);
        builder.EntityId = request.GridEntityId;
        builder.PositionAndOrientation = pose;
        builder.LocalPositionAndOrientation = null;
        builder.LinearVelocity = Vector3.Zero;
        builder.AngularVelocity = Vector3.Zero;
        builder.CreatePhysics = true;
        builder.PersistentFlags |= MyPersistentEntityFlags2.InScene;
        var grid = MyEntities.CreateFromObjectBuilder(builder, fadeIn: false) as MyCubeGrid;
        if (
            grid == null
            || grid.BlocksCount != builder.CubeBlocks.Count
            || grid.EntityId != request.GridEntityId
        )
        {
            grid?.Close();
            throw new InvalidDataException("The server could not build the complete station.");
        }
        // SE-2945: added as every new grid is, so the unit pass makes the station a unit of its own (SE-2939).
        MyEntities.Add(grid);
        return grid;
    }
}

internal sealed partial class PartitionPersistence
{
    // One mutation can be outstanding per cluster. Hold its Final until the writer confirms catalog registration.
    private PendingSave m_lobbySave;
    private (long Grid, ulong Partition, uint Generation, Vector3D Position) m_lobbySaveKey;
    private bool m_lobbySaveConfirmed;

    internal bool LobbyAnchorSaved(long grid, ulong partition, uint generation, Vector3D position)
    {
        // A lone relocated station can retain both its partition and its ownership generation.
        var key = (grid, partition, generation, position);
        if (m_lobbySaveKey != key)
        {
            m_lobbySave = null;
            m_lobbySaveKey = key;
            m_lobbySaveConfirmed = false;
        }
        if (m_lobbySaveConfirmed)
            return true;
        if (m_lobbySave != null)
        {
            if (!m_lobbySave.Completed.IsSet)
                return false;
            m_lobbySaveConfirmed = m_lobbySave.Succeeded && !m_lobbySave.LocalOnly;
            m_lobbySave = null;
            if (m_lobbySaveConfirmed)
                return true;
        }
        var station = m_partitions.Peek(partition);
        if (!station.HasPending && !m_fenced && !m_localStop && !GetState(partition).Pending)
            m_lobbySave = QueueCapture(station, "Final", waitForSlot: false);
        return false;
    }
}
