using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using SpaceEngineers.Game.Entities.Blocks.SafeZone;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.Utils;
using VRageMath;

namespace ClusterPlugin;

// Cluster owns admission/scheduling, authority time, Final persistence and apply
// rights. Concealment owns the only profile/model/capture implementation. The
// versioned seam also supports Magnetar's source-compiled assembly names.
internal static class OfflineCompensation
{
    internal static readonly JsonSerializerOptions Json = new() { IncludeFields = true };
    private static Type api;

    internal static object Call(string method, params object[] args)
    {
        if (api == null)
        {
            var candidates = AppDomain
                .CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("Concealment.Accounting.AccountingApi", false))
                .Where(t => t != null)
                .ToArray();
            if (
                candidates.Length != 1
                || (int)candidates[0].GetField("Contract").GetRawConstantValue() != 3
            )
                throw new InvalidOperationException(
                    "One compatible Concealment accounting plugin is required (contract 3)."
                );
            var selected = candidates[0];
            var callbacks = new Dictionary<string, object>
            {
                ["clockFrameSeconds"] = 1.0 / 60,
                ["clock"] = (Func<double>)(() => AccountingClock.NativeMilliseconds),
                ["nativeFrame"] = (Func<long>)(() => AccountingClock.NativeFrame),
                ["nativeEpoch"] = (Func<string>)(() => AccountingClock.NativeEpoch),
                ["authorityClock"] =
                    (Func<(string Epoch, long Frame, long Generation, long SunTicks)>)(
                        () => s_final ? AccountingClock.Read() : AccountingClock.ReadFresh()
                    ),
                ["sunPath"] = (Func<string, string, long, long, byte[]>)AccountingClock.SunPath,
                ["sunClock"] = (Func<long>)(() => AccountingClock.SunTicks(MySession.Static)),
                ["setting"] = (Func<string, string>)ClusterConfig.Get,
                ["admit"] =
                    (Func<ulong, uint, bool>)(
                        (scope, generation) =>
                            !ClusterRuntime.IsClustered
                            || AccountingClock.Ready
                                && UnitService.IsUnitScope(scope)
                                && UnitService.CanProfile(scope, generation)
                    ),
                ["generation"] =
                    (Func<ulong, uint>)(
                        scope => UnitService.IsUnitScope(scope) ? UnitService.Generation(scope) : 0
                    ),
                ["observe"] =
                    (Func<bool>)(
                        () =>
                            ClusterRuntime.IsClustered
                            && !ClusterRuntime.IsWorldAuthority
                            && ClusterRuntime.IsServing
                    ),
                // SE-2996: no production measurement starts on a grid this node does not act on.
                ["frozen"] = (Func<long, bool>)UnitService.Frozen,
                ["measure"] =
                    (Func<MyCubeGrid[], bool>)(
                        grids =>
                            !RemoteUse.BlocksProfiling(grids.Select(g => g.EntityId))
                            && !PositionRegistryService.Players.Any(p =>
                                grids.Any(g =>
                                {
                                    var v = g.PositionComp.GetPosition();
                                    double d = ClusterConfig.GetInt("offline.quietMeters");
                                    return p.IsWithinDistance(v.X, v.Y, v.Z, d * d);
                                })
                            )
                    ),
                ["zonePending"] = (Func<MySafeZoneBlock, bool>)BlockSafeZones.AwaitingPower,
            };
            Invoke(selected, "Configure", "Cluster", callbacks);
            api = selected;
        }
        return Invoke(api, method, args);
    }

    private static object Invoke(Type type, string method, params object[] args)
    {
        try
        {
            return type.GetMethod(method, BindingFlags.Public | BindingFlags.Static)
                .Invoke(null, args);
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    internal static bool ContentReady => (bool)Call("ContentReady");

    private static readonly System.Diagnostics.Stopwatch s_contentTime = new();
    private static bool s_contentDone;

    /// <summary>Game thread, every update: starts the hash over the world's mod files once the session is up, and logs how
    /// long it took. The credit of an offline interval needs it. Only its first use started it before, so the first
    /// parked unit a node loaded lost its credit, however long the node had been up.</summary>
    internal static void PrepareContent()
    {
        if (
            s_contentDone
            || !ClusterRuntime.IsClustered
            || ClusterRuntime.IsWorldAuthority
            || MySession.Static?.Ready != true
            || !ClusterConfig.GetBool("offline.compensate")
        )
            return;
        string result;
        try
        {
            s_contentTime.Start();
            if (!ContentReady)
                return;
            result = "done after " + s_contentTime.ElapsedMilliseconds + " ms";
        }
        catch (Exception exception)
        {
            result = "not started: " + exception.Message;
        }
        s_contentDone = true;
        MyLog.Default?.WriteLineAndConsole(
            "[ClusterPlugin] offline compensation: content hash of "
                + MySession.Static.Mods.Count
                + " mods "
                + result
        );
    }

    /// <summary>Game thread: what an offline interval's credit still lacks on a node that just started; null once
    /// nothing.</summary>
    internal static string CreditLacks() =>
        !ClusterRuntime.HasAuthorityClock || !AccountingClock.Ready ? "the accounting clock"
        : SessionClockPatch.AppliedOffsetMilliseconds != TimeOfDayService.OffsetMilliseconds
            ? "the time of day"
        : !ContentReady ? "the hash of the mod files"
        : null;

    /// <summary>The profiles hold an interval to credit.</summary>
    internal static bool HasInterval(byte[] profiles) =>
        profiles != null
        && ClusterConfig.GetBool("offline.compensate")
        && Call("FrozenFrame", profiles) != null;

    /// <summary>Game thread, after <see cref="Apply(IDictionary{long, MyObjectBuilder_EntityBase}, IEnumerable{ValueTuple{byte[], HashSet{long}}}, object)"/>
    /// of these profiles: how many of their grid groups were credited, and why the others were not.</summary>
    internal static (int Credited, int Groups, string Reasons) Outcome(byte[] profiles)
    {
        JsonElement read = JsonSerializer.SerializeToElement(
            Call("AdminRead", Array.Empty<long>(), profiles),
            Json
        );
        HashSet<long> groups = read.GetProperty("groups")
            .EnumerateArray()
            .Select(group => group.GetProperty("group").GetInt64())
            .ToHashSet();
        string[] skipped = read.GetProperty("results")
            .EnumerateArray()
            .Where(result => groups.Contains(result.GetProperty("Group").GetInt64()))
            .Select(result => result.GetProperty("Skipped").GetString())
            .ToArray();
        return (
            skipped.Count(reason => reason == null),
            skipped.Length,
            string.Join("; ", skipped.Where(reason => reason != null).Distinct())
        );
    }

    internal static string Readiness(MyCubeGrid grid) => (string)Call("Readiness", grid);

    /// <summary>SE-2880: the offline profiles of a parked unit, scope = the unit id (its epoch is the generation the
    /// admit callback checks). Game thread.</summary>
    internal static byte[] CaptureForUnit(long unit, List<MyCubeGrid> grids, bool quick)
    {
        if (!ClusterConfig.GetBool("offline.compensate") || grids.Count == 0)
            return null;
        (MyCubeGrid[][] groups, MyCubeGrid[] occluders) = UnitGroups(grids);
        return (byte[])Call("Capture", (ulong)unit, groups, occluders, quick);
    }

    // Game thread: a capture for the final save uses the last sample that came in. A read for each unit would be a round
    // trip to the World Authority on the game thread, for hundreds of units, while the node stops.
    private static bool s_final;

    /// <summary>SE-2849: the profiles of a unit in its final save, so that what it produces over a restart or a change of
    /// node is credited at its next load. Null without a profile: the unit then only misses that. Game thread.</summary>
    internal static byte[] CaptureForFinal(long unit, List<MyCubeGrid> grids)
    {
        s_final = true;
        try
        {
            return AccountingClock.Ready ? CaptureForUnit(unit, grids, quick: true) : null;
        }
        catch (Exception exception)
        {
            Console.WriteLine(
                "[ClusterPlugin] offline profiles of unit "
                    + unit
                    + " not captured for its final save: "
                    + exception.Message
            );
            return null;
        }
        finally
        {
            s_final = false;
        }
    }

    /// <summary>SE-2880: one profiling step of a unit about to park; true once every group's profile is complete. Game
    /// thread.</summary>
    internal static bool PrepareUnit(long unit, List<MyCubeGrid> grids)
    {
        if (!ClusterConfig.GetBool("offline.compensate") || grids.Count == 0)
            return true;
        (MyCubeGrid[][] groups, MyCubeGrid[] occluders) = UnitGroups(grids);
        return (bool)Call("Prepare", (ulong)unit, groups, occluders, false);
    }

    /// <summary>The unit's logical groups; a unit holds whole physical groups.</summary>
    private static (MyCubeGrid[][] Groups, MyCubeGrid[] Occluders) UnitGroups(
        List<MyCubeGrid> grids
    )
    {
        MyCubeGrid[] occluders = grids.OrderBy(g => g.EntityId).ToArray();
        MyCubeGrid[][] groups = occluders
            .GroupBy(g =>
                MyCubeGridGroups.Static.Logical.GetGroup(g) is { } logical
                    ? logical.Nodes.Min(n => n.NodeData.EntityId)
                    : g.EntityId
            )
            .Select(group => group.ToArray())
            .ToArray();
        return (groups, occluders);
    }

    internal static void Apply(
        IDictionary<long, MyObjectBuilder_EntityBase> entities,
        IEnumerable<(byte[] Profiles, HashSet<long> Members)> sections
    )
    {
        if (!ClusterConfig.GetBool("offline.compensate"))
            return;
        var entries = sections.ToArray();
        Call(
            "Apply",
            entities,
            entries.Select(e => e.Profiles).ToArray(),
            entries.Select(e => e.Members.ToArray()).ToArray()
        );
    }

    // SE-1096: a wake's models run on a worker thread; LoadRecovery keeps the claim queued until they are ready.
    internal static object BeginWake(IEnumerable<byte[]> sections) =>
        !ClusterConfig.GetBool("offline.compensate")
            ? null
            : Call("BeginApply", (object)sections.ToArray());

    internal static bool WakeReady(object wake) => (bool)Call("WakeReady", wake);

    internal static void Apply(
        IDictionary<long, MyObjectBuilder_EntityBase> entities,
        IEnumerable<(byte[] Profiles, HashSet<long> Members)> sections,
        object wake
    )
    {
        if (wake == null)
        {
            Apply(entities, sections);
            return;
        }
        var entries = sections.ToArray();
        Call(
            "ApplyWake",
            entities,
            entries.Select(e => e.Profiles).ToArray(),
            entries.Select(e => e.Members.ToArray()).ToArray(),
            wake
        );
    }

    internal static object Status() => Call("Status");

    internal static void UpdateObservations() => Call("UpdateObservations");

    internal static object BeginMeasurement(MyProductionBlock block, uint frames) =>
        Call("BeginMeasurement", block, frames);

    internal static void FinishMeasurement(object state, bool succeeded) =>
        Call("FinishMeasurement", state, succeeded);

    internal static Action ObserveReactorFuel(MyReactor reactor, float milliseconds) =>
        (Action)Call("ObserveReactorFuel", reactor, milliseconds);

    internal static Vector3D SolarPivot(Vector3 pivot, MatrixD matrix) =>
        (Vector3D)Call("SolarPivot", pivot, matrix);

    internal static bool CanMeasureAssembler(bool repeat, bool disassemble, double progress) =>
        (bool)Call("CanMeasureAssembler", repeat, disassemble, progress);

    internal static long ObservationClockFrames(int seconds) =>
        (long)Call("ObservationClockFrames", seconds);
}
