using System.IO.Compression;
using System.Text.Json;
using ClusterPlugin;
using Sandbox.Common.ObjectBuilders;
using VRage.Game;
using VRage.ObjectBuilders;
using VRageMath;

/// <summary>
/// SE-2882: the grid half of the offline unit converter (Docs/GhostGrids.md, "Converting a world"). It reads the
/// plan <c>ClusterRegistry --convert-units plan</c> wrote (the current save of every partition), splits each save into
/// its physical groups, and writes:
///
/// - <c>units.jsonl</c>: one offline unit per grid group, its body as the node's unit auto-save (gzip of the entity
///   stream), its bounding sphere and its grids;
/// - <c>saves/</c>: each partition's save again without those grids (characters, floating objects, and groups that
///   keep a seated pilot), under the same id, for the Registry half to put in place;
/// - <c>result.json</c>: the rewritten saves (checksum, size, remaining members) and the counts.
///
/// The source saves are only read. With <c>--dry-run</c> nothing but <c>result.json</c> is written.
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
        string Checksum
    );

    private sealed record Plan(PlanSave[] Saves);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    internal static int Run(string planPath, string output, bool dryRun)
    {
        Plan plan =
            JsonSerializer.Deserialize<Plan>(File.ReadAllText(planPath), Json)
            ?? throw new InvalidDataException("Empty plan " + planPath);
        Directory.CreateDirectory(output);
        string savesOut = Path.Combine(output, "saves");
        if (!dryRun)
            Directory.CreateDirectory(savesOut);
        using StreamWriter units = dryRun
            ? StreamWriter.Null
            : new StreamWriter(Path.Combine(output, "units.jsonl"));
        var saves = new List<object>();
        var problems = new List<string>();
        long unitCount = 0,
            gridCount = 0,
            unitBytes = 0,
            keptGroups = 0,
            seatedGroups = 0,
            keptEntities = 0,
            emptied = 0,
            biggest = 0;
        long started = Environment.TickCount64;
        int unresolved = CompatPatches.UnresolvedHashes,
            unnamed = 0;
        foreach (PlanSave save in plan.Saves)
        {
            string? path = save.Locations.FirstOrDefault(File.Exists);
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
            var kept = new List<MyObjectBuilder_EntityBase>();
            foreach (List<int> group in ImportActivateSlices.Groups(entities))
            {
                MyObjectBuilder_EntityBase[] members = group.Select(i => entities[i]).ToArray();
                if (members.Any(member => member is not MyObjectBuilder_CubeGrid))
                {
                    kept.AddRange(members);
                    continue;
                }
                MyObjectBuilder_CubeGrid[] grids = members
                    .Cast<MyObjectBuilder_CubeGrid>()
                    .OrderBy(grid => grid.EntityId)
                    .ToArray();
                // A unit's resume doesn't move a seated character's client yet (SE-2861): the group stays.
                if (
                    grids.Any(grid =>
                        grid.CubeBlocks.OfType<MyObjectBuilder_Cockpit>()
                            .Any(seat => seat.Pilot != null)
                    )
                )
                {
                    seatedGroups++;
                    keptGroups++;
                    kept.AddRange(members);
                    continue;
                }
                byte[] body = Zip(PartitionSaveFile.SerializeEntities(grids));
                BoundingSphereD sphere = grids
                    .Select(Sphere)
                    .Aggregate(BoundingSphereD.CreateMerged);
                unitCount++;
                gridCount += grids.Length;
                unitBytes += body.Length;
                biggest = Math.Max(biggest, body.Length);
                if (!dryRun)
                {
                    units.WriteLine(
                        JsonSerializer.Serialize(
                            new
                            {
                                unit = grids[0].EntityId,
                                partition = save.Partition,
                                grids = grids.Select(grid => grid.EntityId).ToArray(),
                                sphere = new[]
                                {
                                    sphere.Center.X,
                                    sphere.Center.Y,
                                    sphere.Center.Z,
                                    sphere.Radius,
                                },
                                body = Convert.ToBase64String(body),
                                // SE-2911: the respawn screen lists the unit's medical rooms while it is offline.
                                respawns = RespawnPoints(grids, save.Partition),
                            }
                        )
                    );
                }
            }
            keptEntities += kept.Count;
            if (kept.Count == 0)
                emptied++;
            byte[] newBody = PartitionSaveFile.SerializeEntities(kept);
            byte[] file = PartitionSaveFile.Write(
                save.Partition,
                parsed.Generation,
                parsed.Sequence,
                parsed.Kind,
                parsed.Sphere,
                parsed.Anchored,
                kept.Count,
                newBody,
                parsed.ClusterTime
            );
            string name = save.Id.Replace(':', '-') + ".mps";
            if (!dryRun)
                File.WriteAllBytes(Path.Combine(savesOut, name), file);
            saves.Add(
                new
                {
                    id = save.Id,
                    file = name,
                    checksum = PartitionSaveFile.ReadHeader(file).BodyChecksum.ToString("X16"),
                    size = file.LongLength,
                    entities = kept.Count,
                    members = kept.Select(entity => entity.EntityId).ToArray(),
                    memberSpheres = kept.Select(MemberSphere).ToArray(),
                }
            );
        }
        var result = new
        {
            dryRun,
            saves,
            problems,
            counts = new
            {
                saves = plan.Saves.Length,
                units = unitCount,
                grids = gridCount,
                unitBytes,
                biggestUnitBytes = biggest,
                keptGroups,
                seatedGroups,
                keptEntities,
                emptiedSaves = emptied,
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

    /// <summary>
    /// SE-2911: the medical rooms and survival kits of a unit's grids, as ClusterRespawnPoint[] JSON (null for none). A
    /// save doesn't say whether a block has power or oxygen, so each enabled one counts as working with full oxygen until
    /// the node that loads the unit reports what it finds; the Registry half prefers the points the offline partition
    /// captured, which do.
    /// </summary>
    private static string? RespawnPoints(MyObjectBuilder_CubeGrid[] grids, ulong partition)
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

    private static double[] MemberSphere(MyObjectBuilder_EntityBase entity)
    {
        if (entity is MyObjectBuilder_CubeGrid grid)
        {
            BoundingSphereD sphere = Sphere(grid);
            return [sphere.Center.X, sphere.Center.Y, sphere.Center.Z, sphere.Radius];
        }
        Vector3D at = entity.PositionAndOrientation?.Position ?? Vector3D.Zero;
        return [at.X, at.Y, at.Z, 2];
    }

    internal static byte[] Zip(byte[] data)
    {
        using MemoryStream output = new();
        using (GZipStream zip = new(output, CompressionLevel.Fastest, leaveOpen: true))
            zip.Write(data, 0, data.Length);
        return output.ToArray();
    }
}
