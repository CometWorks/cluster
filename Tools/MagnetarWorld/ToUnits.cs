using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClusterPlugin;
using Sandbox.Common.ObjectBuilders;
using VRage.Game;
using VRage.Game.ObjectBuilders;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

/// <summary>
/// The grid half of the offline unit converter (Docs/GhostGrids.md, "Converting a world"). SE-2882 wrote unit format 1
/// (grid groups without a pilot); SE-2944 writes unit format 2, which leaves nothing in a partition. It reads the plan
/// <c>ClusterRegistry --convert-units plan</c> wrote (the current save of every live partition and, on a format 1 world,
/// the units already converted) and writes:
///
/// - <c>units.jsonl</c>: one offline unit per grid group, seated pilots included (a pilot stays in its cockpit's
///   builder). Each line has the unit id (the group's lowest grid id), its sphere, its auto-save body (gzip of the
///   entity stream: the grids, then the loose entities that ride with it), its offline profiles and its respawn points.
///   A format 1 unit that gains loose entities is written again whole, with <c>replace</c> set.
/// - <c>characters.jsonl</c>: every living body found: its entity, identity and the unit that carries it (seated or
///   aboard), or, for a body alone, its builder and save time (SE-2940's row and CharacterSaves).
/// - <c>result.json</c>: the saves read and the counts; a dry run writes only this.
///
/// Floating objects and bags follow the runtime unit pass (SE-2939, GhostGrids.AdoptLoose): each rides the unit whose
/// sphere center is nearest. A body follows SE-2940's CarrierOf: it is aboard a unit when it sits in one of its seats or
/// stands inside one of its grids' boxes grown by <see cref="StandMeters"/>; any other body is alone when a client names
/// it, and is dropped (counted) when none does. Meteors and missiles are dropped. The source saves are only read.
/// </summary>
internal static class ToUnits
{
    private sealed record PlanSave(
        string Id,
        ulong Partition,
        long Generation,
        long Sequence,
        bool Offline,
        string[] Locations,
        string Checksum,
        long CreatedMs
    );

    /// <summary>A client's character home: its identity and the body entity it names.</summary>
    private sealed record PlanHome(long Identity, long Entity);

    /// <summary>A unit of a format 1 world: its sphere, and its auto-save body for when it gains loose entities.</summary>
    private sealed record PlanUnit(long Unit, double[] Sphere, string Body, int Entities);

    /// <summary>The plan: the saves, the units already there, the clients' bodies, and the cluster's
    /// <c>unit.looseMeters</c> (SE-2939's reach of a unit for floating objects).</summary>
    private sealed record Plan(
        PlanSave[] Saves,
        string UnitsFile,
        PlanHome[] Homes,
        double LooseMeters = 1000
    );

    private sealed class UnitOut
    {
        public long Id;
        public ulong Partition;
        public List<MyObjectBuilder_EntityBase> Builders = [];

        /// <summary>SE-2939's far riders: where its bags and bodies beyond its sphere plus looseMeters are.</summary>
        public List<Vector3D> Riders = [];
        public MyObjectBuilder_CubeGrid[] Grids = [];
        public BoundingSphereD Sphere;
        public JsonArray Profiles;

        /// <summary>A format 1 unit, or one owned at the stop: written only when it gains loose entities or had no
        /// sphere (an owned unit's save may have none; placement needs it).</summary>
        public bool Existing;
        public bool Gained;
    }

    private sealed record CharacterOut(
        long Entity,
        long Identity,
        long Unit,
        string Kind,
        long Seat,
        double[] At,
        string Body = null,
        long BodyAt = 0
    );

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>A body stands on a grid inside its box grown by this much (SE-2940's CharacterUnits.StandMeters).</summary>
    private const double StandMeters = 3;

    internal static int Run(string planPath, string output, bool dryRun)
    {
        Plan plan =
            JsonSerializer.Deserialize<Plan>(File.ReadAllText(planPath), Json)
            ?? throw new InvalidDataException("Empty plan " + planPath);
        Directory.CreateDirectory(output);
        var problems = new List<string>();
        var saves = new List<object>();
        var units = new List<UnitOut>();
        var characters = new List<CharacterOut>();
        var loose = new List<(MyObjectBuilder_EntityBase Entity, PlanSave Save)>();
        var dropped = new SortedDictionary<string, long>(StringComparer.Ordinal);
        var ridingGap = new SortedDictionary<string, long>(StringComparer.Ordinal);
        long started = Environment.TickCount64;
        int unresolved = CompatPatches.UnresolvedHashes,
            unnamed = 0;
        long profilesSplit = 0,
            profilesUnmatched = 0;

        // Format 1: the units converted before. They take loose entities like the new ones.
        string unitsFile =
            plan.UnitsFile == null
                ? null
                : Path.Combine(Path.GetDirectoryName(planPath)!, plan.UnitsFile);
        var existing = new Dictionary<long, PlanUnit>();
        if (unitsFile != null)
            foreach (string line in File.ReadLines(unitsFile))
            {
                PlanUnit unit =
                    JsonSerializer.Deserialize<PlanUnit>(line, Json)
                    ?? throw new InvalidDataException("Empty unit line in " + unitsFile);
                existing[unit.Unit] = unit;
                MyObjectBuilder_EntityBase[] body = PartitionSaveFile.DeserializeEntities(
                    Unzip(Convert.FromBase64String(unit.Body)),
                    unit.Entities
                );
                MyObjectBuilder_CubeGrid[] held = body.OfType<MyObjectBuilder_CubeGrid>().ToArray();
                units.Add(
                    new UnitOut
                    {
                        Id = unit.Unit,
                        Existing = true,
                        Gained = unit.Sphere is not { Length: 4 },
                        Builders = [.. body],
                        Grids = held,
                        Sphere = unit.Sphere is { Length: 4 }
                            ? new BoundingSphereD(
                                new Vector3D(unit.Sphere[0], unit.Sphere[1], unit.Sphere[2]),
                                unit.Sphere[3]
                            )
                            : held.Select(Sphere).Aggregate(BoundingSphereD.CreateMerged),
                    }
                );
            }

        foreach (PlanSave save in plan.Saves)
        {
            string path = save.Locations.FirstOrDefault(File.Exists);
            if (path == null)
            {
                problems.Add(save.Id + ": no location exists");
                continue;
            }
            PartitionSaveFile.Parsed parsed = PartitionSaveFile.ReadFile(path);
            if (
                !string.Equals(
                    parsed.BodyChecksum.ToString("X16"),
                    save.Checksum,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                problems.Add(save.Id + ": checksum differs from the catalogue (" + path + ")");
                continue;
            }
            MyObjectBuilder_EntityBase[] entities = PartitionSaveFile.DeserializeEntities(
                parsed.Body,
                parsed.EntityCount
            );
            // A subtype read back as empty would be written as empty: the block is gone on load.
            if (CompatPatches.UnresolvedHashes != unresolved)
            {
                unresolved = CompatPatches.UnresolvedHashes;
                unnamed++;
                if (!dryRun)
                {
                    problems.Add(
                        save.Id
                            + ": subtypes not in the content (set MAGNETAR_WORLD_MODS to the world's mods)"
                    );
                    continue;
                }
            }
            var made = new List<UnitOut>();
            foreach (List<int> group in ImportActivateSlices.Groups(entities))
            {
                MyObjectBuilder_EntityBase[] members = group.Select(i => entities[i]).ToArray();
                MyObjectBuilder_CubeGrid[] grids = members
                    .OfType<MyObjectBuilder_CubeGrid>()
                    .OrderBy(grid => grid.EntityId)
                    .ToArray();
                // A landing gear locked to a floating object puts it in the group: it rides with the grids.
                loose.AddRange(
                    members
                        .Where(member => member is not MyObjectBuilder_CubeGrid)
                        .Select(member => (member, save))
                );
                if (grids.Length == 0)
                    continue;
                var unit = new UnitOut
                {
                    Id = grids[0].EntityId,
                    Partition = save.Partition,
                    Grids = grids,
                    Builders = [.. grids],
                    Sphere = grids.Select(Sphere).Aggregate(BoundingSphereD.CreateMerged),
                };
                // SE-2940: a seated body stays in its cockpit's builder; the character row names the unit.
                foreach (MyObjectBuilder_CubeGrid grid in grids)
                foreach (
                    MyObjectBuilder_Cockpit seat in grid.CubeBlocks.OfType<MyObjectBuilder_Cockpit>()
                )
                    if (seat.Pilot != null)
                        characters.Add(
                            new CharacterOut(
                                seat.Pilot.EntityId,
                                seat.Pilot.OwningPlayerIdentityId ?? 0,
                                unit.Id,
                                "seated",
                                seat.EntityId,
                                At(
                                    seat.Pilot.PositionAndOrientation?.Position
                                        ?? unit.Sphere.Center
                                )
                            )
                        );
                made.Add(unit);
            }
            (long split, long unmatched) = SplitProfiles(parsed.Profiles, made);
            profilesSplit += split;
            profilesUnmatched += unmatched;
            units.AddRange(made);
            saves.Add(
                new
                {
                    id = save.Id,
                    partition = save.Partition,
                    entities = entities.Length,
                }
            );
        }

        // Block safe zones ride with their block's unit.
        var blockUnit = new Dictionary<long, UnitOut>();
        foreach (UnitOut unit in units)
        foreach (MyObjectBuilder_CubeGrid grid in unit.Grids)
        foreach (MyObjectBuilder_CubeBlock block in grid.CubeBlocks)
            blockUnit.TryAdd(block.EntityId, unit);
        // SE-2940: a living body far from every unit keeps its own row only when a client's home names it.
        var homeEntities = (plan.Homes ?? []).Select(home => home.Entity).ToHashSet();
        var homeIdentities = (plan.Homes ?? []).Select(home => home.Identity).ToHashSet();
        // SE-2940's CarrierOf: a body stands on a unit inside one of its grids' boxes grown by StandMeters.
        var standOn = units
            .SelectMany(unit => unit.Grids.Select(grid => (Unit: unit, Box: WorldBox(grid))))
            .ToList();
        long riding = 0;
        foreach ((MyObjectBuilder_EntityBase entity, PlanSave save) in loose)
        {
            ulong partition = save.Partition;
            string type = entity.TypeId.ToString().Replace("MyObjectBuilder_", "");
            Vector3D at = entity.PositionAndOrientation?.Position ?? Vector3D.Zero;
            UnitOut carrier;
            switch (entity)
            {
                case MyObjectBuilder_Meteor or MyObjectBuilder_Missile:
                    Count(dropped, type);
                    continue;
                case MyObjectBuilder_SafeZone zone:
                    if (
                        zone.SafeZoneBlockId == 0
                        || !blockUnit.TryGetValue(zone.SafeZoneBlockId, out carrier)
                    )
                    {
                        problems.Add(
                            $"safe zone {zone.EntityId} (block {zone.SafeZoneBlockId}) of partition {partition}: no unit holds its block"
                        );
                        continue;
                    }
                    break;
                case MyObjectBuilder_Character body
                    when body.MovementState != MyCharacterMovementEnum.Died:
                    long identity = body.OwningPlayerIdentityId ?? 0;
                    carrier = standOn
                        .FirstOrDefault(x => x.Box.Contains(at) == ContainmentType.Contains)
                        .Unit;
                    if (carrier != null)
                    {
                        characters.Add(
                            new CharacterOut(
                                body.EntityId,
                                identity,
                                carrier.Id,
                                "aboard",
                                0,
                                At(at)
                            )
                        );
                        break;
                    }
                    if (homeEntities.Contains(body.EntityId) || homeIdentities.Contains(identity))
                    {
                        // SE-2940: a body alone is no unit; its character row holds its builder.
                        using var xml = new MemoryStream();
                        if (!MyObjectBuilderSerializerKeen.SerializeXML(xml, body))
                        {
                            problems.Add(
                                $"character {body.EntityId} of partition {partition}: no XML"
                            );
                            continue;
                        }
                        characters.Add(
                            new CharacterOut(
                                body.EntityId,
                                identity,
                                0,
                                "lone",
                                0,
                                At(at),
                                Convert.ToBase64String(xml.ToArray()),
                                save.CreatedMs
                            )
                        );
                        continue;
                    }
                    // No client can claim it, and a body off a unit's grids must not ride in its save (SE-2940).
                    Count(dropped, "Character (no client)");
                    continue;
                // The game doesn't save a dead body (MyCharacter.OnDeath clears Save); a modded save's would ride.
                case MyObjectBuilder_Character:
                case MyObjectBuilder_FloatingObject:
                case MyObjectBuilder_InventoryBagEntity:
                    // SE-2939's UnitRegroupPlanner.Ride: the nearest unit by sphere center. Within its sphere plus
                    // looseMeters everything rides; further out a bag rides as a far rider, and a floating object,
                    // which the runtime holds unsaved there, is dropped.
                    carrier = Nearest(units, at);
                    if (carrier == null)
                    {
                        Count(dropped, entity is MyObjectBuilder_Character ? "Corpse" : type);
                        continue;
                    }
                    if (Gap(carrier, at) > plan.LooseMeters)
                    {
                        if (entity is MyObjectBuilder_FloatingObject)
                        {
                            Count(dropped, type + " (beyond unit.looseMeters)");
                            continue;
                        }
                        carrier.Riders.Add(at);
                    }
                    Count(ridingGap, Band(Gap(carrier, at)));
                    break;
                default:
                    problems.Add(
                        $"{type} {entity.EntityId} of partition {partition}: no rule for this type"
                    );
                    continue;
            }
            carrier.Builders.Add(entity);
            carrier.Gained = true;
            riding++;
        }

        long written = 0,
            gridCount = 0,
            unitBytes = 0,
            biggest = 0,
            extended = 0;
        using StreamWriter unitLines = dryRun
            ? StreamWriter.Null
            : new StreamWriter(Path.Combine(output, "units.jsonl"));
        foreach (UnitOut unit in units)
        {
            if (unit.Existing && !unit.Gained)
                continue;
            // The grids first, then what rides with them; UnitSave.Grids counts every entity (SE-2939).
            List<MyObjectBuilder_EntityBase> builders =
            [
                .. unit.Builders.OfType<MyObjectBuilder_CubeGrid>(),
                .. unit.Builders.Where(entity => entity is not MyObjectBuilder_CubeGrid),
            ];
            if (unit.Existing)
                extended++;
            byte[] body = Zip(PartitionSaveFile.SerializeEntities(builders));
            written++;
            gridCount += unit.Grids.Length;
            unitBytes += body.Length;
            biggest = Math.Max(biggest, body.Length);
            if (dryRun)
                continue;
            unitLines.WriteLine(
                JsonSerializer.Serialize(
                    new
                    {
                        unit = unit.Id,
                        partition = unit.Partition,
                        replace = unit.Existing,
                        grids = builders
                            .OfType<MyObjectBuilder_CubeGrid>()
                            .Select(grid => grid.EntityId)
                            .ToArray(),
                        members = builders.Select(entity => entity.EntityId).ToArray(),
                        entities = builders.Count,
                        sphere = new[]
                        {
                            unit.Sphere.Center.X,
                            unit.Sphere.Center.Y,
                            unit.Sphere.Center.Z,
                            unit.Sphere.Radius,
                        },
                        body = Convert.ToBase64String(body),
                        profiles = unit.Profiles == null
                            ? null
                            : Convert.ToBase64String(
                                JsonSerializer.SerializeToUtf8Bytes(unit.Profiles)
                            ),
                        // SE-2911: the respawn screen lists the unit's medical rooms while it is offline.
                        respawns = unit.Existing ? null : RespawnPoints(unit.Grids, unit.Partition),
                        // SE-2939's UnitRegroupPlanner.FarRiders: a decimeter, sorted.
                        riders = unit
                            .Riders.Select(p =>
                                new[] { Math.Round(p.X, 1), Math.Round(p.Y, 1), Math.Round(p.Z, 1) }
                            )
                            .OrderBy(p => p[0])
                            .ThenBy(p => p[1])
                            .ThenBy(p => p[2])
                            .ToArray(),
                    }
                )
            );
        }
        if (!dryRun)
            File.WriteAllLines(
                Path.Combine(output, "characters.jsonl"),
                characters.Select(character => JsonSerializer.Serialize(character))
            );
        var result = new
        {
            dryRun,
            format = 2,
            saves,
            problems,
            counts = new
            {
                saves = plan.Saves.Length,
                units = written,
                gridUnits = written - extended,
                format1UnitsExtended = extended,
                format1Units = existing.Count,
                grids = gridCount,
                seatedGroups = characters
                    .Where(x => x.Kind == "seated")
                    .Select(x => x.Unit)
                    .Distinct()
                    .Count(),
                charactersSeated = characters.Count(x => x.Kind == "seated"),
                charactersAboard = characters.Count(x => x.Kind == "aboard"),
                charactersLone = characters.Count(x => x.Kind == "lone"),
                looseRiding = riding,
                dropped,
                looseRidingGap = ridingGap,
                profilesSplit,
                profilesUnmatched,
                unitBytes,
                biggestUnitBytes = biggest,
                savesWithUnnamedSubtypes = unnamed,
                seconds = (Environment.TickCount64 - started) / 1000.0,
            },
        };
        File.WriteAllText(
            Path.Combine(output, "result.json"),
            JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true })
        );
        Console.WriteLine(JsonSerializer.Serialize(result.counts));
        foreach (string problem in problems)
            Console.Error.WriteLine("problem: " + problem);
        return problems.Count == 0 ? 0 : 1;
    }

    private static void Count(SortedDictionary<string, long> counts, string key) =>
        counts[key] = counts.GetValueOrDefault(key) + 1;

    /// <summary>How far a loose entity is from the unit it rides, as a band for the counts.</summary>
    private static string Band(double gap) =>
        gap switch
        {
            < 100 => "a: under 100 m",
            < 1000 => "b: 100 m-1 km",
            < 10000 => "c: 1-10 km",
            _ => "d: over 10 km",
        };

    private static double Gap(UnitOut unit, Vector3D at) =>
        Math.Max(0, Vector3D.Distance(unit.Sphere.Center, at) - unit.Sphere.Radius);

    private static double[] At(Vector3D at) => [at.X, at.Y, at.Z];

    /// <summary>The grid unit whose sphere center is nearest to <paramref name="at"/>; null when there is none.</summary>
    private static UnitOut Nearest(List<UnitOut> units, Vector3D at)
    {
        UnitOut best = null;
        double distance = double.MaxValue;
        foreach (UnitOut unit in units)
            if (
                Vector3D.DistanceSquared(unit.Sphere.Center, at) is var squared
                && squared < distance
            )
                (best, distance) = (unit, squared);
        return best;
    }

    /// <summary>
    /// SE-2944: an offline Final's profiles (Concealment's OfflineProfile[] JSON, one per physical group with its
    /// <c>Members</c>) go to the units of their members, so a unit's first load credits the offline interval. Returns
    /// the profiles placed and those whose members are in no unit.
    /// </summary>
    private static (long Split, long Unmatched) SplitProfiles(byte[] profiles, List<UnitOut> units)
    {
        if (profiles == null || JsonNode.Parse(profiles) is not JsonArray all)
            return (0, 0);
        var byGrid = new Dictionary<long, UnitOut>();
        foreach (UnitOut unit in units)
        foreach (MyObjectBuilder_CubeGrid grid in unit.Grids)
            byGrid[grid.EntityId] = unit;
        long split = 0,
            unmatched = 0;
        foreach (JsonNode profile in all.ToArray())
        {
            UnitOut unit = (profile?["Members"] as JsonArray ?? [])
                .Select(member => member?.GetValue<long>() ?? 0)
                .Select(member => byGrid.GetValueOrDefault(member))
                .FirstOrDefault(found => found != null);
            if (unit == null)
            {
                unmatched++;
                continue;
            }
            all.Remove(profile);
            (unit.Profiles ??= []).Add(profile);
            split++;
        }
        return (split, unmatched);
    }

    /// <summary>
    /// SE-2911: the medical rooms and survival kits of a unit's grids, as ClusterRespawnPoint[] JSON (null for none). A
    /// save doesn't say whether a block has power or oxygen, so each enabled one counts as working with full oxygen until
    /// the node that loads the unit reports what it finds; the Registry half prefers the points the offline partition
    /// captured, which do.
    /// </summary>
    private static string RespawnPoints(MyObjectBuilder_CubeGrid[] grids, ulong partition)
    {
        var points = new List<object>();
        foreach (MyObjectBuilder_CubeGrid grid in grids)
        {
            double size = grid.GridSizeEnum == MyCubeSize.Large ? 2.5 : 0.5;
            MatrixD matrix = grid.PositionAndOrientation?.GetMatrix() ?? MatrixD.Identity;
            foreach (MyObjectBuilder_CubeBlock block in grid.CubeBlocks)
            {
                if (
                    block.TypeId.ToString()
                        is not ("MyObjectBuilder_MedicalRoom" or "MyObjectBuilder_SurvivalKit")
                    // A refill station is a medical room without respawn: the client would crash picking it.
                    || !RespawnRooms.Allows(block.SubtypeName)
                )
                    continue;
                Vector3D at = Vector3D.Transform(
                    new Vector3D(block.Min.X, block.Min.Y, block.Min.Z) * size,
                    matrix
                );
                points.Add(
                    new
                    {
                        Origin = "converter",
                        RespawnEntityId = block.EntityId,
                        GridEntityId = grid.EntityId,
                        PartitionId = partition,
                        Generation = 1,
                        Name = (block as MyObjectBuilder_TerminalBlock)?.CustomName
                            ?? block.SubtypeName,
                        OwnerIdentityId = block.Owner,
                        ShareMode = (int)block.ShareMode,
                        Working = (block as MyObjectBuilder_FunctionalBlock)?.Enabled ?? true,
                        SpawnWithoutOxygen = true,
                        SetFactionToSpawnee = false,
                        OxygenLevel = 1f,
                        at.X,
                        at.Y,
                        at.Z,
                    }
                );
            }
        }
        return points.Count == 0 ? null : JsonSerializer.Serialize(points);
    }

    /// <summary>A grid's bounding sphere from its blocks' positions (cube cells, so slightly generous).</summary>
    /// <summary>
    /// A grid's world box grown by <see cref="StandMeters"/>, from its blocks' cells (a block's Min cell, half a cell
    /// around it: a block bigger than one cell at the edge is cut short, as in <see cref="Sphere"/>).
    /// </summary>
    private static BoundingBoxD WorldBox(MyObjectBuilder_CubeGrid grid)
    {
        double size = grid.GridSizeEnum == MyCubeSize.Large ? 2.5 : 0.5;
        MatrixD matrix = grid.PositionAndOrientation?.GetMatrix() ?? MatrixD.Identity;
        Vector3D min = new(double.MaxValue),
            max = new(double.MinValue);
        foreach (MyObjectBuilder_CubeBlock block in grid.CubeBlocks)
        {
            Vector3D at = new Vector3D(block.Min.X, block.Min.Y, block.Min.Z);
            min = Vector3D.Min(min, at);
            max = Vector3D.Max(max, at);
        }
        if (grid.CubeBlocks.Count == 0)
            min = max = Vector3D.Zero;
        return new BoundingBoxD((min - 0.5) * size, (max + 0.5) * size)
            .TransformFast(ref matrix)
            .GetInflated(StandMeters);
    }

    private static BoundingSphereD Sphere(MyObjectBuilder_CubeGrid grid)
    {
        double size = grid.GridSizeEnum == MyCubeSize.Large ? 2.5 : 0.5;
        MatrixD matrix = grid.PositionAndOrientation?.GetMatrix() ?? MatrixD.Identity;
        if (grid.CubeBlocks.Count == 0)
            return new BoundingSphereD(matrix.Translation, size);
        Vector3D min = new(double.MaxValue),
            max = new(double.MinValue);
        foreach (MyObjectBuilder_CubeBlock block in grid.CubeBlocks)
        {
            Vector3D at = new Vector3D(block.Min.X, block.Min.Y, block.Min.Z);
            min = Vector3D.Min(min, at);
            max = Vector3D.Max(max, at);
        }
        Vector3D center = Vector3D.Transform((min + max) * 0.5 * size, matrix);
        return new BoundingSphereD(center, ((max - min) * size).Length() * 0.5 + size * 2);
    }

    internal static byte[] Zip(byte[] data)
    {
        using MemoryStream output = new();
        using (GZipStream zip = new(output, CompressionLevel.Fastest, leaveOpen: true))
            zip.Write(data, 0, data.Length);
        return output.ToArray();
    }

    private static byte[] Unzip(byte[] data)
    {
        using MemoryStream output = new();
        using (GZipStream zip = new(new MemoryStream(data), CompressionMode.Decompress))
            zip.CopyTo(output);
        return output.ToArray();
    }
}
