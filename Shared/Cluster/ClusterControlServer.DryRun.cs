using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;

namespace ClusterPlugin;

/// <summary>
/// SE-2611: an import dry run. A partition body goes through a staged import (deserialise, build the copies on the
/// import workers, and with activate the activation frame's ActivateEntities) and through the handover gate (the
/// copies' builders against the source, ImportRoundTrip). Then the copies are closed. The round-trip sweep runs it
/// over every partition save of a world backup on a test node, so a residual the gate would refuse shows up offline
/// instead of as a frozen handover on live. The import warm-up runs it without activation on its canned grid.
///
/// Without activation the copies stay dormant, and every field the Add sets differs (PersistentFlags InScene,
/// IsNpcSpawnedGrid, use-object components, mod storage). With it the copies are in the scene for the one game-thread
/// call that reads their builders, so the ids must not exist on the node: a test node, never a node holding them.
/// There is no transfer, so no freeze; the source velocities stand in for the frozen state a handover re-applies.
/// </summary>
internal sealed partial class ClusterControlServer
{
    internal sealed class DryRunResult
    {
        public int Entities;
        public List<string> Residuals = new List<string>();
        public string ShapeHash = "";
        public List<string> Shape = new List<string>();
        public double DeserializeMs;
        public double StageMs;
        public double CollectMs;
        public double CompareMs;
        public double WallMs;

        /// <summary>The gate's list reached ImportRoundTrip.ResidualCap (with uncapped, Residuals is then the full walk).</summary>
        public bool Capped;

        /// <summary>The compared builders, kept only when asked for (the sweep dumps the first pair of a shape).</summary>
        public MyObjectBuilder_EntityBase[] Source;
        public MyObjectBuilder_EntityBase[] Imported;
    }

    /// <summary>
    /// Any thread except the game thread. Throws when an entity fails to build: a real import fails the same way.
    /// </summary>
    internal static DryRunResult DryRunImport(
        byte[] body,
        int entityCount,
        ulong partition,
        int workers,
        bool activate,
        bool keepBuilders,
        bool uncapped = false,
        int stageTimeoutSeconds = 600
    )
    {
        Stopwatch wall = Stopwatch.StartNew();
        DryRunResult result = new DryRunResult { Entities = entityCount };
        MyObjectBuilder_EntityBase[] entities = PartitionSaveFile.DeserializeEntities(
            body,
            entityCount
        );
        // #1259: the source half comes from its own copy; a build may mutate the builder it was created from.
        MyObjectBuilder_EntityBase[] source = FrozenSourceCopy(body, entityCount);
        ImportRoundTrip.PreparedSource prepared = ImportRoundTrip.PrepareSource(source);
        result.DeserializeMs = wall.Elapsed.TotalMilliseconds;

        StagePlan plan = new StagePlan { Workers = Math.Max(1, workers) };
        foreach (MyObjectBuilder_EntityBase entity in entities)
            plan.Staged.Add(new StagedEntity { Builder = entity });
        plan.Pending = plan.Staged.Count;
        bool released = false;
        try
        {
            Invoke(() =>
            {
                ForceSerialUpdate(plan);
                return 0;
            });
            Stopwatch stage = Stopwatch.StartNew();
            if (plan.Pending == 0)
                plan.Done.Set();
            else
                StartBuilders(plan.Staged, plan);
            if (!plan.Done.Wait(TimeSpan.FromSeconds(stageTimeoutSeconds)))
            {
                plan.Abandoned = true;
                throw new TimeoutException(
                    "dry-run builders did not finish within " + stageTimeoutSeconds + " s"
                );
            }
            result.StageMs = stage.Elapsed.TotalMilliseconds;
            StagedEntity failed = plan.Staged.FirstOrDefault(slot => slot.Error != null);
            if (failed != null)
                throw new InvalidDataException(
                    "entity "
                        + failed.Builder.EntityId
                        + " ("
                        + failed.Builder.TypeId
                        + "/"
                        + failed.Builder.SubtypeName
                        + "): "
                        + failed.Error.Message,
                    failed.Error
                );

            // Game thread, one call: with activate, the copies are Added as the import's activation frame Adds them
            // (ActivateEntities; no transfer, so no freeze), their builders read as CollectImportedState reads them,
            // and they are closed again before a frame passes. Without, the dormant copies' builders are read.
            Stopwatch collect = Stopwatch.StartNew();
            MyObjectBuilder_EntityBase[] imported = Invoke(() =>
            {
                List<MyEntity> activated = new List<MyEntity>(plan.Staged.Count);
                try
                {
                    if (!activate)
                        return plan
                            .Staged.Select(
                                (slot, i) => WithVelocity(source[i], slot.Entity.GetObjectBuilder())
                            )
                            .ToArray();
                    ImportContext context = new ImportContext
                    {
                        PartitionId = partition,
                        Entities = entities,
                        Created = new HashSet<long>(),
                    };
                    bool suspended = VRage.MyEntityIdentifier.AllocationSuspended;
                    VRage.MyEntityIdentifier.AllocationSuspended = true;
                    try
                    {
                        ActivateEntities(context, plan.Staged, new HashSet<long>(), activated);
                    }
                    finally
                    {
                        VRage.MyEntityIdentifier.AllocationSuspended = suspended;
                    }
                    Dictionary<long, MyEntity> byId = activated.ToDictionary(e => e.EntityId);
                    return source
                        .Select(expected =>
                        {
                            MyEntity entity = byId[expected.EntityId];
                            entity.BeforeSave();
                            return WithVelocity(expected, entity.GetObjectBuilder());
                        })
                        .ToArray();
                }
                finally
                {
                    foreach (MyEntity entity in activated)
                        ClusterCloseScope.Run(entity.Close);
                    foreach (StagedEntity slot in plan.Staged)
                        DiscardDormant(slot);
                    ReleaseSerialUpdate(plan);
                    released = true;
                }
            });
            result.CollectMs = collect.Elapsed.TotalMilliseconds;

            Stopwatch compare = Stopwatch.StartNew();
            result.Residuals =
                prepared.Count == imported.Length
                    ? ImportRoundTrip.ResidualsAgainstPrepared(prepared, imported)
                    : ImportRoundTrip.Residuals(
                        FrozenSourceCopy(body, entityCount),
                        imported,
                        null
                    );
            // The gate stops at ImportRoundTrip.ResidualCap: enough to refuse an import, but a sweep looking for every
            // residual shape would see only the first entities' (SE-2611: the Moon's floating objects hid its block
            // group). Past the cap, the same walk per entity pair, uncapped.
            result.Capped = result.Residuals.Count >= ImportRoundTrip.ResidualCap;
            if (result.Capped && uncapped)
                result.Residuals = source
                    .Zip(imported, (left, right) => ImportRoundTrip.DiffPaths(left, right))
                    .SelectMany(paths => paths)
                    .ToList();
            result.CompareMs = compare.Elapsed.TotalMilliseconds;
            result.Shape = ImportRoundTrip.ResidualShape(result.Residuals, out result.ShapeHash);
            if (keepBuilders)
            {
                result.Source = FrozenSourceCopy(body, entityCount);
                result.Imported = imported;
            }
        }
        finally
        {
            if (!released)
                Invoke(() =>
                {
                    // Abandoned builders still own their slots; what they made is dropped unregistered.
                    if (plan.Pending == 0)
                        foreach (StagedEntity slot in plan.Staged)
                            DiscardDormant(slot);
                    ReleaseSerialUpdate(plan);
                    return 0;
                });
        }
        result.WallMs = wall.Elapsed.TotalMilliseconds;
        return result;
    }

    /// <summary>The handover re-applies the frozen velocities (ApplyVelocity); a dry-run copy is never simulated.</summary>
    private static MyObjectBuilder_EntityBase WithVelocity(
        MyObjectBuilder_EntityBase source,
        MyObjectBuilder_EntityBase imported
    )
    {
        if (
            source is MyObjectBuilder_CubeGrid sourceGrid
            && imported is MyObjectBuilder_CubeGrid grid
        )
        {
            grid.LinearVelocity = sourceGrid.LinearVelocity;
            grid.AngularVelocity = sourceGrid.AngularVelocity;
        }
        else if (
            source is MyObjectBuilder_Character sourceCharacter
            && imported is MyObjectBuilder_Character character
        )
            character.LinearVelocity = sourceCharacter.LinearVelocity;
        return imported;
    }

    // ---- the round-trip sweep (POST and GET /cluster/round-trip) ----

    private static readonly object s_sweepLock = new object();
    private static Thread s_sweepThread;
    private static string s_sweepStatus = "{\"state\":\"idle\"}";

    /// <summary>
    /// Starts a sweep of every *.mps under <paramref name="directory"/> on a background thread. It writes
    /// results.jsonl (one line per save), diffs/ (source and target XML of the first save of each residual shape)
    /// and, at the end, done.json into <paramref name="output"/>. False when a sweep is already running.
    /// </summary>
    internal static bool StartRoundTripSweep(string directory, string output, int workers)
    {
        lock (s_sweepLock)
        {
            if (s_sweepThread != null && s_sweepThread.IsAlive)
                return false;
            s_sweepStatus = "{\"state\":\"starting\"}";
            s_sweepThread = new Thread(() => RunRoundTripSweep(directory, output, workers))
            {
                IsBackground = true,
                Name = "ClusterRoundTripSweep",
            };
            s_sweepThread.Start();
            return true;
        }
    }

    internal static string RoundTripSweepStatus()
    {
        lock (s_sweepLock)
            return s_sweepStatus;
    }

    private static void RunRoundTripSweep(string directory, string output, int workers)
    {
        Stopwatch wall = Stopwatch.StartNew();
        int total = 0,
            done = 0,
            red = 0,
            errors = 0;
        string fatal = null;
        try
        {
            string diffs = Path.Combine(output, "diffs");
            Directory.CreateDirectory(diffs);
            string[] files = Directory
                .GetFiles(directory, "*.mps", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            total = files.Length;
            HashSet<string> dumped = new HashSet<string>();
            using StreamWriter results = new StreamWriter(
                Path.Combine(output, "results.jsonl"),
                append: false
            );
            foreach (string file in files)
            {
                Dictionary<string, object> line = new Dictionary<string, object>
                {
                    ["file"] = Path.GetRelativePath(directory, file),
                };
                try
                {
                    PartitionSaveFile.Parsed save = PartitionSaveFile.ReadFile(file);
                    line["partition"] = save.PartitionId;
                    line["generation"] = save.Generation;
                    line["sequence"] = save.Sequence;
                    line["kind"] = save.Kind;
                    line["bodyBytes"] = save.Body.Length;
                    DryRunResult result = DryRunImport(
                        save.Body,
                        save.EntityCount,
                        save.PartitionId,
                        workers,
                        activate: true,
                        keepBuilders: true,
                        uncapped: true
                    );
                    line["entities"] = result.Entities;
                    line["residuals"] = result.Residuals.Count;
                    line["gateCapped"] = result.Capped;
                    line["shape"] = result.Residuals.Count == 0 ? "" : result.ShapeHash;
                    line["fields"] = result.Shape;
                    line["residualLines"] = result.Residuals.Take(200).ToList();
                    line["entityIds"] = ResidualEntities(result.Residuals).Trim();
                    line["deserializeMs"] = Math.Round(result.DeserializeMs, 1);
                    line["stageMs"] = Math.Round(result.StageMs, 1);
                    line["collectMs"] = Math.Round(result.CollectMs, 1);
                    line["compareMs"] = Math.Round(result.CompareMs, 1);
                    line["wallMs"] = Math.Round(result.WallMs, 1);
                    if (result.Residuals.Count > 0)
                    {
                        red++;
                        if (dumped.Add(result.ShapeHash))
                        {
                            string prefix = Path.Combine(
                                diffs,
                                result.ShapeHash + "-" + save.PartitionId
                            );
                            MyObjectBuilderSerializerKeen.SerializeXML(
                                prefix + "-source.xml.gz",
                                true,
                                new MyObjectBuilder_Sector
                                {
                                    SectorObjects = result.Source.ToList(),
                                }
                            );
                            MyObjectBuilderSerializerKeen.SerializeXML(
                                prefix + "-target.xml.gz",
                                true,
                                new MyObjectBuilder_Sector
                                {
                                    SectorObjects = result.Imported.ToList(),
                                }
                            );
                            line["diff"] = Path.GetFileName(prefix);
                        }
                    }
                }
                catch (Exception e)
                {
                    errors++;
                    line["error"] = e.GetType().Name + ": " + e.Message;
                }
                results.WriteLine(JsonSerializer.Serialize(line));
                results.Flush();
                done++;
                lock (s_sweepLock)
                    s_sweepStatus = JsonSerializer.Serialize(
                        new
                        {
                            state = "running",
                            total,
                            done,
                            red,
                            errors,
                            seconds = Math.Round(wall.Elapsed.TotalSeconds, 1),
                        }
                    );
            }
        }
        catch (Exception e)
        {
            fatal = e.ToString();
        }
        string final = JsonSerializer.Serialize(
            new
            {
                state = fatal == null ? "done" : "failed",
                total,
                done,
                red,
                errors,
                seconds = Math.Round(wall.Elapsed.TotalSeconds, 1),
                error = fatal,
            }
        );
        try
        {
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, "done.json"), final);
        }
        catch (Exception e)
        {
            Log("round-trip sweep could not write done.json: " + e.Message);
        }
        Log(
            "round-trip sweep "
                + (fatal == null ? "done" : "failed")
                + " files="
                + done
                + "/"
                + total
                + " red="
                + red
                + " errors="
                + errors
                + " seconds="
                + wall.Elapsed.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture)
        );
        lock (s_sweepLock)
            s_sweepStatus = final;
    }
}
