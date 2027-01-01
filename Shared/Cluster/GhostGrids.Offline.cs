using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Sandbox.Game.Entities;
using VRage.Game;
using VRage.ObjectBuilders;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2880: offline units (Docs/GhostGrids.md, "Offline units"), the GhostFlip model's OnUnload, ParkSave, Offer and
/// OnRefuse on the owner. Placement unloads a unit nobody is near: the owner parks it (takes the final state with the
/// offline profiles, closes its grids), writes it as the unit's auto-save and offers the unit in its heartbeat until the
/// Registry takes it offline or refuses. A refusal thaws it; offline, the parked copy is dropped. A node the Registry
/// later names owner resumes from the auto-save and credits the offline interval before the grids are built.
/// </summary>
internal static partial class GhostGrids
{
    /// <summary>A unit the Registry asked to unload, profiled until its offline profile is complete before it parks
    /// (as a partition's grace does), or until <c>offline.observeSeconds</c> plus a minute have passed: it then parks
    /// with what is known, the way a drained partition does.</summary>
    private sealed class PrepareState
    {
        public long Unload;
        public long SinceMs;
        public volatile bool Complete;
        public volatile bool Ready;
    }

    private static readonly ConcurrentDictionary<long, PrepareState> Preparing = new();
    private static long m_nextPrepareMs;

    /// <summary>Any thread (heartbeat): the owner may park the unit for <paramref name="unload"/> now. The first ask
    /// starts the profiling.</summary>
    internal static bool ReadyToPark(long unit, long unload)
    {
        // SE-2939: a unit docked to another unit's grids, or with a regroup on its way, parks once the unit pass has
        // merged them: a park closes only the grids the unit counts.
        if (LifecycleOn && Regrouping.ContainsKey(unit))
            return false;
        if (!ClusterConfig.GetBool("offline.compensate"))
            return true;
        PrepareState state = Preparing.AddOrUpdate(
            unit,
            _ => new PrepareState { Unload = unload, SinceMs = WallMs },
            (_, old) =>
                old.Unload == unload ? old : new PrepareState { Unload = unload, SinceMs = WallMs }
        );
        return state.Ready;
    }

    /// <summary>Any thread (heartbeat), SE-2969: the Registry repeats a pending unload in every answer, and
    /// <paramref name="asked"/> are the units of this one. A unit that waits to park and is no longer asked for stays
    /// loaded: a player came back and placement keeps it, or a grant dropped the unload. Its profiling ends here and it
    /// simulates on; a later unload starts over.</summary>
    internal static void StopPreparing(ICollection<long> asked)
    {
        foreach (long unit in Preparing.Keys)
            if (!asked.Contains(unit) && Preparing.TryRemove(unit, out PrepareState state))
                Log(
                    "unit "
                        + unit
                        + " stays loaded: the Registry no longer asks for unload "
                        + state.Unload
                );
    }

    /// <summary>Game thread, once a second: one profiling step of each unit waiting to park.</summary>
    private static void TickPreparing(long nowMs)
    {
        if (Preparing.IsEmpty || nowMs < m_nextPrepareMs)
            return;
        m_nextPrepareMs = nowMs + 1000;
        long limitMs = (ClusterConfig.GetInt("offline.observeSeconds") + 60) * 1000L;
        foreach (KeyValuePair<long, PrepareState> pair in Preparing)
        {
            if (UnitService.StateOf(pair.Key).Role != UnitNodeState.Sim)
            {
                // Parked (ParkUnit takes the entry), refused by a grant, or gone.
                if (UnitService.StateOf(pair.Key).Role != UnitNodeState.Parked)
                    Preparing.TryRemove(pair.Key, out _);
                continue;
            }
            PrepareState state = pair.Value;
            // SE-3005: nothing to park while the unit has no grid here (the game closed them and the unit pass has yet
            // to end it, or its resume is still on its way): the park is held back, as for an unfinished profile.
            if (LastGrids(pair.Key).Count == 0)
            {
                state.Ready = false;
                continue;
            }
            try
            {
                if (OfflineCompensation.PrepareUnit(pair.Key, UnitGrids(pair.Key)))
                    state.Complete = true;
            }
            catch (Exception exception)
            {
                Log("offline profile of unit " + pair.Key + " not prepared: " + exception.Message);
            }
            if (!state.Ready && !state.Complete && WallMs - state.SinceMs > limitMs)
                LogUnfinished(pair.Key, WallMs - state.SinceMs);
            if (state.Complete || WallMs - state.SinceMs > limitMs)
                state.Ready = true;
        }
    }

    /// <summary>SE-3463: a unit parks after the whole wait with its offline profile unfinished: says what its grids
    /// were doing, as a grid in motion or under control has no profile.</summary>
    private static void LogUnfinished(long unit, long waitedMs)
    {
        string reasons;
        try
        {
            reasons = string.Join(
                ", ",
                UnitGrids(unit)
                    .GroupBy(grid => OfflineCompensation.Readiness(grid) ?? "ready")
                    .Select(group => group.Key + " " + group.Count())
            );
        }
        catch (Exception exception)
        {
            reasons = exception.Message;
        }
        Log(
            "unit "
                + unit
                + " parks with an unfinished offline profile after "
                + waitedMs / 1000
                + " s, grids: "
                + reasons
        );
    }

    private sealed class ParkedUnit
    {
        public long Unit;
        public long Unload;
        public MyObjectBuilder_CubeGrid[] Builders;

        /// <summary>SE-2939: the loose entities the unit adopted, closed with its grids.</summary>
        public VRage.ObjectBuilders.MyObjectBuilder_EntityBase[] Loose;
        public byte[] Profiles;
        public string PluginStates;
        public BoundingSphereD Sphere;

        /// <summary>SE-2943: its box and rest flags when parked, for the offline row (placement's rest neighbors).</summary>
        public UnitRest? Rest;

        /// <summary>SE-2945: its grids' rows for the offline grid lists, reported once the save is kept.</summary>
        public object[] GridRows;
        public UnitKeep Keep;
        public MesUnits.Facts Npc;

        /// <summary>SE-3263: sends its ledger with the parked positions, before the unit is offered.</summary>
        public Action SendLedger;
        public long Stamp;
        public long WallTicks;
        public int Saved;
    }

    private static readonly ConcurrentDictionary<long, ParkedUnit> ParkedUnits = new();
    private static long m_unitParks;
    private static long m_unitThaws;
    private static long m_unitOffline;
    private static long m_unitCredits;

    /// <summary>Any thread: the parked final state of <paramref name="unit"/> is saved, so it may be dropped.</summary>
    internal static bool ParkedSaved(long unit) =>
        ParkedUnits.TryGetValue(unit, out ParkedUnit parked)
        && Volatile.Read(ref parked.Saved) == 1;

    /// <summary>Game thread: OnUnload took the unload <paramref name="number"/>: park the unit.</summary>
    internal static void ParkUnit(long unit, long number, bool clockFailed = false)
    {
        if (!UnitService.IsParking(unit, number) || ParkedUnits.ContainsKey(unit))
            return;
        // SE-3005: a park with no grid saved an empty state over the unit's last save and took the unit offline for
        // good: nothing ended it, and its ledger kept charging the owner's block limit. The unit simulates on
        // instead: the unit pass ends it when its grids are gone (asked for now), and one whose resume had not built
        // them yet parks for the next unload.
        if (LastGrids(unit).Count == 0)
        {
            if (UnitService.Unpark(unit, number))
            {
                Log(
                    "unit "
                        + unit
                        + " has no grid to park for unload "
                        + number
                        + ": it stays loaded"
                );
                RequestUnitPass();
            }
            return;
        }
        if (
            !clockFailed
            && ClusterConfig.GetBool("offline.compensate")
            && !AccountingClock.EnsureFresh(arrived: () =>
                ParkUnit(unit, number, AccountingClock.FreshFailed || !AccountingClock.Ready)
            )
        )
            return;
        List<MyCubeGrid> grids = LastGrids(unit);
        MyObjectBuilder_CubeGrid[] builders = CaptureGrids(grids, save: true);
        byte[] profiles = null;
        bool complete = Preparing.TryRemove(unit, out PrepareState prepare) && prepare.Complete;
        try
        {
            if (clockFailed)
                Log("offline profiles of unit " + unit + " skipped: accounting clock unavailable");
            else
                profiles = OfflineCompensation.CaptureForUnit(unit, grids, quick: !complete);
        }
        catch (Exception exception)
        {
            // The unit then only misses compensation, as a drained partition does (SE-1091).
            Log("offline profiles of unit " + unit + " not captured: " + exception.Message);
        }
        object[] rows = null;
        UnitKeep keep = null;
        MesUnits.Facts npc = null;
        MyObjectBuilder_EntityBase[] loose = CaptureLoose(unit, controlled: false);
        try
        {
            rows = OfflineGridRows.Rows(grids);
            keep = KeepOf(grids);
            npc = MesUnits.Of(builders, loose);
        }
        catch (Exception exception)
        {
            // A node reads them from the save instead (OfflineUnitGrids' backfill).
            Log("offline grid rows of unit " + unit + " not captured: " + exception.Message);
        }
        Action sendLedger = null;
        try
        {
            sendLedger = OfflineUnitService.Final(unit, grids);
        }
        catch (Exception exception)
        {
            // The last regular report stays, up to a minute old.
            Log("ledger of unit " + unit + " not captured: " + exception.Message);
        }
        BoundingSphereD sphere =
            grids.Count == 0
                ? default
                : grids
                    .Select(grid => grid.PositionComp.WorldVolume)
                    .Aggregate(BoundingSphereD.CreateMerged);
        ParkedUnit parked = new ParkedUnit
        {
            Unit = unit,
            Unload = number,
            Builders = builders,
            Loose = loose,
            Profiles = profiles,
            PluginStates = ScriptMemory.Leaving(
                grids,
                PluginHandoverService.Leaving(PluginHandoverService.Grids(grids)) ?? "{}"
            ),
            Sphere = sphere,
            Rest = RestOf(grids),
            GridRows = rows,
            Keep = keep,
            Npc = npc,
            SendLedger = sendLedger,
            Stamp = NextStamp(),
            WallTicks = DateTime.UtcNow.Ticks,
        };
        CloseWithPilots(grids);
        CloseLoose(unit);
        UnitService.SetUnitGrids(unit, Array.Empty<long>());
        ParkedUnits[unit] = parked;
        Interlocked.Increment(ref m_unitParks);
        Log(
            "unit "
                + unit
                + " parked for unload "
                + number
                + " ("
                + builders.Length
                + " grids, final stamp "
                + parked.Stamp
                + ", profiles "
                + (profiles?.Length ?? 0)
                + " bytes)"
        );
        SaveParked(parked);
    }

    private static void SaveParked(ParkedUnit parked)
    {
        if (!Saving.TryAdd(parked.Unit, true))
            return;
        WriteUnitSave(
            parked.Unit,
            parked.Builders,
            parked.Stamp,
            parked.WallTicks,
            kept =>
            {
                if (!kept)
                    return;
                Volatile.Write(ref parked.Saved, 1);
                OfflineUnitGrids.Report(
                    parked.Unit,
                    parked.Stamp,
                    parked.GridRows,
                    OfflineGridRows.Bags(parked.Loose),
                    parked.Keep,
                    parked.Npc
                );
                parked.SendLedger?.Invoke();
                UnitService.OnParkSaved(parked.Unit, parked.Unload, parked.Stamp);
                Log("parked state of unit " + parked.Unit + " saved: offered to the Registry");
            },
            parked.Profiles,
            parked.Sphere,
            loose: parked.Loose,
            rest: parked.Rest,
            pluginStates: parked.PluginStates ?? "{}"
        );
    }

    /// <summary>Game thread, from <see cref="TickFlips"/>: a parked state whose save failed is written again.</summary>
    private static void TickParked()
    {
        EachUnit(
            "parked unit",
            ParkedUnits.Values,
            parked => parked.Unit,
            parked =>
            {
                if (Volatile.Read(ref parked.Saved) == 0 && !Saving.ContainsKey(parked.Unit))
                    SaveParked(parked);
            }
        );
    }

    /// <summary>Game thread: OnRefuse: the Registry refused the offer, the parked state is simulated again.</summary>
    internal static void ThawUnit(long unit)
    {
        if (!ParkedUnits.TryRemove(unit, out ParkedUnit parked))
            return;
        ScriptMemory.Arrived(parked.PluginStates, parked.Builders);
        Materialize(
            unit,
            parked.Builders,
            parked.Stamp,
            "its parked state (the offer was refused)"
        );
        BuildLoose(unit, parked.Loose);
        PluginHandoverService.Stayed(parked.Builders.Select(grid => grid.EntityId));
        Interlocked.Increment(ref m_unitThaws);
    }

    /// <summary>Game thread: the unit is offline or owned elsewhere: the parked copy goes (its state is saved).</summary>
    private static void DropParked(long unit, string why)
    {
        if (!ParkedUnits.TryRemove(unit, out ParkedUnit parked))
            return;
        PluginHandoverService.Left(parked.Builders.Select(grid => grid.EntityId));
        Interlocked.Increment(ref m_unitOffline);
        Log("unit " + unit + ": the parked state is dropped, " + why);
    }

    /// <summary>The parked copy as a resume source: its stamp, 0 without one.</summary>
    private static long ParkedStamp(long unit) =>
        ParkedUnits.TryGetValue(unit, out ParkedUnit parked) ? parked.Stamp : 0;

    private static MyObjectBuilder_CubeGrid[] TakeParked(
        long unit,
        out VRage.ObjectBuilders.MyObjectBuilder_EntityBase[] loose
    )
    {
        loose = null;
        if (!ParkedUnits.TryRemove(unit, out ParkedUnit parked))
            return null;
        loose = parked.Loose;
        return parked.Builders;
    }

    internal static object OfflineStatus() =>
        new
        {
            parks = Interlocked.Read(ref m_unitParks),
            thaws = Interlocked.Read(ref m_unitThaws),
            offline = Interlocked.Read(ref m_unitOffline),
            credits = Interlocked.Read(ref m_unitCredits),
            parked = ParkedUnits
                .Values.Select(parked => new
                {
                    unit = parked.Unit,
                    unload = parked.Unload,
                    stamp = parked.Stamp,
                    saved = Volatile.Read(ref parked.Saved) == 1,
                    grids = parked.Builders.Length,
                })
                .ToArray(),
        };
}
