using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Sandbox.Game.Entities;
using VRage.Game;
using VRage.ObjectBuilders;

namespace ClusterPlugin;

/// <summary>
/// SE-2942: a Closed node's final unit saves (Models/UnitSaves, <c>Send</c> with <c>CloseAtFinal</c>). Before the node
/// reports itself Empty (a clean stop or a drain), it takes the final state of every unit it simulates, closes the unit's
/// grids so nothing changes after that state, and writes it as the unit's auto-save until the Registry keeps it. A clean
/// stop completes only once every simulated unit has such a save (the Registry's shutdown manifest), so a stop loses
/// nothing of a unit, as it loses nothing of a partition.
/// </summary>
internal static partial class GhostGrids
{
    private sealed class FinalSave
    {
        public long Epoch;
        public MyObjectBuilder_CubeGrid[] Builders;

        /// <summary>SE-2939: the loose entities the unit adopted; only its save carries them.</summary>
        public MyObjectBuilder_EntityBase[] Loose;
        public long Stamp;
        public long Wall;
        public string PluginStates;

        /// <summary>The offline profiles: of the interval not credited yet, of a unit that was never built here (SE-2880), or
        /// taken with this state, so the next load credits what the unit produces meanwhile (SE-2849).</summary>
        public byte[] Profiles;

        /// <summary>0 not kept yet, 1 kept, 2 given up (the node no longer owns the unit at that epoch).</summary>
        public int Done;
        public int Writing;
    }

    private static readonly ConcurrentDictionary<long, FinalSave> FinalSaves = new();
    private static long m_finalsSinceMs;

    /// <summary>0 no pass yet, 1 a pass is posted or a unit waits for a save still out, 2 every unit's final state taken.</summary>
    private static int m_finalPass;
    internal static bool FinalPassStarted => Volatile.Read(ref m_finalPass) != 0;

    /// <summary>The longest a Closed node waits for its final unit saves before it reports Empty all the same; the
    /// Registry then names the units it misses in the stop's dirty list.</summary>
    private const long FinalSavesPatienceMs = 120_000;

    /// <summary>SE-2968: how long the final pass holds the final states back for a grid that is in no unit yet.</summary>
    private const long NewGridsPatienceMs = 30_000;

    /// <summary>SE-2849: the game-thread time the profiles of all final saves may take. The units left then miss the credit.</summary>
    private const long FinalProfilesBudgetMs = 10_000;

    // Game thread: a fresh accounting clock sample came in or can't be had; the time and count of the profiles.
    private static bool m_finalClockAsked;
    private static bool m_finalClockSettled;
    private static readonly System.Diagnostics.Stopwatch m_finalProfileTime = new();
    private static int m_finalProfiles;

    /// <summary>Any thread (the Closed node's registry loop): true once every unit this node simulated when it closed is
    /// saved with its final state and every unit it parks with its parked state, or the patience ran out. The first call
    /// starts the final saves.</summary>
    internal static bool FinalSavesWritten()
    {
        // A unit stopped for a flip whose target has not started yet: exiting now, the end marker might never go out.
        // The bound keeps a unit nobody starts from holding the node.
        if (
            StoppedUnits.Values.Any(stopped =>
                Volatile.Read(ref stopped.Started) == 0
                && Environment.TickCount64 - stopped.StoppedMs < 10_000
            )
        )
            return false;
        // SE-2944 (UnitSaves, ParkEmpty): a park can still wait for the accounting clock or its save. Read before Owned
        // below, which counts a parked unit once a refused offer has it simulated again.
        List<long> parking = UnitService.UnsavedParks();
        if (
            Volatile.Read(ref m_finalPass) == 0
            && UnitService.Owned().Count == 0
            && UnitService.NewGrids().Length == 0
            && parking.Count == 0
        )
            return true;
        if (Interlocked.CompareExchange(ref m_finalPass, 1, 0) == 0)
        {
            m_finalsSinceMs = WallMs;
            Post(FinalPass);
            return false;
        }
        bool done =
            Volatile.Read(ref m_finalPass) == 2
            && parking.Count == 0
            && FinalSaves.Values.All(x => Volatile.Read(ref x.Done) != 0);
        // SE-2943 (NodeLifecycle U-F1): a unit that became live here after the pass (a resume that started later, a
        // flip into this node that completed since) gets a pass of its own; the Registry refuses Empty until its
        // final save is in.
        // SE-2943: so does a unit whose final state was taken at an older epoch: the grant it was in lost its target,
        // and the Registry gave the unit back here at a new epoch, which needs a save of its own.
        if (
            done
            && UnitService
                .Owned()
                .Any(x =>
                    FinalUnitStep.Decide(
                        FinalSaves.TryGetValue(x.Unit, out FinalSave? taken) ? taken.Epoch : null,
                        x.Epoch,
                        UnitService.GridIdsOf(x.Unit).Length
                    ) != FinalUnitStep.Action.Keep
                )
            && Interlocked.CompareExchange(ref m_finalPass, 1, 2) == 2
        )
        {
            Post(FinalPass);
            return false;
        }
        if (!done && WallMs - m_finalsSinceMs > FinalSavesPatienceMs)
        {
            Log(
                "final unit saves: patience ran out, not saved: "
                    + string.Join(
                        ",",
                        FinalSaves
                            .Where(x => Volatile.Read(ref x.Value.Done) == 0)
                            .Select(x => x.Key)
                            .Concat(parking)
                    )
            );
            return true;
        }
        return done;
    }

    /// <summary>Game thread: takes the final state of every simulated unit not taken yet and (re)sends what is not kept.
    /// A unit with a save still out waits for the next pass, a second later, and so does every unit while a regroup is
    /// on its way: its merge or split changes which grids each unit holds (<see cref="TickLifecycle"/> starts none
    /// once this began; only this does, for a grid that has no unit yet).</summary>
    private static void FinalPass()
    {
        try
        {
            TakeFinals();
        }
        catch (Exception exception)
        {
            // SE-2947: the pass posts its own next run at its end. One that threw before that left the node Closed with
            // no pass ahead, until the patience ran out and it reported Empty without its saves.
            Log("final pass failed, it runs again: " + exception);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(1000);
                Post(FinalPass);
            });
        }
    }

    private static void TakeFinals()
    {
        bool waiting = Volatile.Read(ref m_regrouping) != 0;
        // SE-2968: a grid pasted or split off since the last unit pass is in no unit, so no save has it. The pass runs
        // once more and stores its unit and save together, before the grid its blocks came from is saved without them.
        long[] unplaced = waiting
            ? []
            : UnitService.NewGrids().Where(id => LiveGrid(id) != null).ToArray();
        if (unplaced.Length > 0)
        {
            if (WallMs - m_finalsSinceMs < NewGridsPatienceMs)
            {
                waiting = true;
                try
                {
                    Regroup(WallMs);
                }
                catch (Exception exception)
                {
                    // Must not keep the other units from their final save.
                    Log("final pass: unit pass failed: " + exception);
                }
            }
            else
                Log("final pass: grids in no unit are not saved: " + string.Join(",", unplaced));
        }
        // SE-2849: the credit counts from the accounting clock's sample, so one is asked for before the first state is
        // taken. Without an answer the last one that came with a heartbeat has to do.
        if (!waiting && !m_finalClockSettled)
        {
            Action answered = m_finalClockAsked ? null : () => m_finalClockSettled = true;
            m_finalClockAsked = true;
            m_finalClockSettled =
                !ClusterConfig.GetBool("offline.compensate")
                || AccountingClock.EnsureFresh(arrived: answered);
            waiting = !m_finalClockSettled;
        }
        int profiled = m_finalProfiles;
        bool resuming = false;
        List<long> ended = new();
        foreach ((long unit, long epoch) in UnitService.Owned())
        {
            if (waiting)
                break;
            if (FinalSaves.TryGetValue(unit, out FinalSave? taken))
            {
                FinalUnitStep.Action step = FinalUnitStep.Decide(
                    taken.Epoch,
                    epoch,
                    UnitService.GridIdsOf(unit).Length
                );
                if (step == FinalUnitStep.Action.Keep)
                    continue;
                if (step == FinalUnitStep.Action.Resend)
                {
                    // Its grids are closed since the state was taken and no node simulated it since (the grant never
                    // committed): that state is the unit's state at the new epoch too. It goes again once the send
                    // still out is answered (that one may have landed at the old epoch), with a new stamp, as the
                    // Registry keeps only a newer save.
                    if (Volatile.Read(ref taken.Done) != 0 && Volatile.Read(ref taken.Writing) == 0)
                    {
                        taken.Epoch = epoch;
                        taken.Stamp = NextStamp();
                        Volatile.Write(ref taken.Done, 0);
                        Log(
                            "final state of unit " + unit + " sent again at its new epoch " + epoch
                        );
                    }
                    continue;
                }
                FinalSaves.TryRemove(unit, out _);
            }
            // SE-2943 (NodeLifecycle U-F1): a unit still resuming has no grids yet; the pass waits for it. Reporting
            // Empty meanwhile left the resumed unit simulated here while the sweep gave it to another node.
            if (Resuming.Contains(unit))
            {
                // One that waits for the rock around it may wait for hours, one that waits for its offline credit a
                // minute, and nothing has changed it since its copy was taken: that copy is its final state. The wait
                // ends, and nothing is built.
                if (
                    FenceWaits.TryGetValue(unit, out var wait)
                    && wait.Epoch == epoch
                    && wait.Final() is { } copy
                )
                {
                    copy.Stamp = NextStamp();
                    FinalSaves[unit] = copy;
                    Held[unit] = epoch;
                    Log(
                        "final state of unit "
                            + unit
                            + " is the copy it was to be built from: it still waited for the voxel edits around it or for its offline credit"
                    );
                }
                else
                    resuming = true;
                continue;
            }
            if (!Saving.TryAdd(unit, true))
            {
                waiting = true;
                continue;
            }
            bool held = LifecycleOn && Held.TryGetValue(unit, out long at) && at == epoch;
            List<MyCubeGrid> grids = held ? LastGrids(unit) : UnitGrids(unit);
            MyObjectBuilder_CubeGrid[] builders;
            try
            {
                builders = CaptureGrids(grids, save: true);
            }
            finally
            {
                Saving.TryRemove(unit, out _);
            }
            if (builders.Length == 0)
            {
                if (held && UnitService.GridIdsOf(unit).Length > 0)
                    ended.Add(unit);
                continue;
            }
            byte[] profiles = null;
            if (m_finalProfileTime.ElapsedMilliseconds < FinalProfilesBudgetMs)
            {
                m_finalProfileTime.Start();
                profiles = OfflineCompensation.CaptureForFinal(unit, grids);
                m_finalProfileTime.Stop();
                if (profiles != null)
                    m_finalProfiles++;
            }
            // With the bodies players still control: nothing else saves those here (Models/UnitSaves StopBody).
            MyObjectBuilder_EntityBase[] loose = CaptureLoose(unit);
            CharacterUnits.AtFinal(unit, grids, loose);
            var gridIds = PluginHandoverService.Grids(grids);
            string pluginStates = PluginHandoverService.Leaving(gridIds);
            // SE-2947: the state is taken, so a close that throws (a vanilla delete fault, as in #1295 and SE-1964) costs
            // neither this unit its final save nor the units after it theirs. The node stops once they are kept.
            foreach (
                Action close in new Action[]
                {
                    () => CloseWithPilots(grids),
                    () => PluginHandoverService.Left(gridIds),
                    () => CloseLoose(unit),
                }
            )
                try
                {
                    close();
                }
                catch (Exception exception)
                {
                    Log(
                        "final pass: closing unit "
                            + unit
                            + " failed, its final state is saved all the same: "
                            + exception
                    );
                }
            UnitService.SetUnitGrids(unit, Array.Empty<long>());
            FinalSaves[unit] = new FinalSave
            {
                Epoch = epoch,
                Builders = builders,
                PluginStates = pluginStates,
                Profiles = profiles,
                Loose = loose,
                Stamp = NextStamp(),
                Wall = DateTime.UtcNow.Ticks,
            };
            Log("final state of unit " + unit + " taken at epoch " + epoch + ", its grids closed");
        }
        if (m_finalProfiles != profiled)
            Log(
                "final pass: offline profiles of "
                    + m_finalProfiles
                    + " units captured in "
                    + m_finalProfileTime.ElapsedMilliseconds
                    + " ms"
            );
        if (ended.Count > 0)
        {
            SubmitRegroup(
                new UnitRegroupPlanner.Plan(
                    new Dictionary<long, long[]>(),
                    [],
                    [],
                    ended.ToArray()
                ),
                new(),
                new(),
                WallMs
            );
            waiting = true;
        }
        foreach (KeyValuePair<long, FinalSave> pair in FinalSaves)
            if (Volatile.Read(ref pair.Value.Done) == 0)
                SendFinal(pair.Key, pair.Value);
        Volatile.Write(ref m_finalPass, waiting || resuming ? 1 : 2);
        if (waiting || resuming || FinalSaves.Values.Any(x => Volatile.Read(ref x.Done) == 0))
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(1000);
                Post(FinalPass);
            });
    }

    /// <summary>Game thread: <see cref="UnitGrids"/>, or what is left of the unit when its root grid is gone.</summary>
    private static List<MyCubeGrid> LastGrids(long unit) =>
        UnitRegroupPlanner.LastGrids(UnitGrids(unit), UnitService.GridIdsOf(unit), LiveGrid);

    private static void SendFinal(long unit, FinalSave final)
    {
        if (Interlocked.Exchange(ref final.Writing, 1) == 1)
            return;
        if (!Saving.TryAdd(unit, true))
        {
            Volatile.Write(ref final.Writing, 0);
            return;
        }
        WriteUnitSave(
            unit,
            final.Builders,
            final.Stamp,
            final.Wall,
            kept =>
            {
                if (kept)
                {
                    Volatile.Write(ref final.Done, 1);
                    Log("final state of unit " + unit + " saved (stamp " + final.Stamp + ")");
                }
                // The Registry refuses a node that neither owns the unit nor owned it before the last flip: nothing
                // here is the unit's state any more.
                else if (!UnitService.Owned().Contains((unit, final.Epoch)))
                    Volatile.Write(ref final.Done, 2);
                Volatile.Write(ref final.Writing, 0);
            },
            profiles: final.Profiles,
            loose: final.Loose,
            pluginStates: final.PluginStates ?? "{}"
        );
    }
}
