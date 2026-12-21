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

        /// <summary>0 not kept yet, 1 kept, 2 given up (the node no longer owns the unit at that epoch).</summary>
        public int Done;
        public int Writing;
    }

    private static readonly ConcurrentDictionary<long, FinalSave> FinalSaves = new();
    private static long m_finalsSinceMs;

    /// <summary>0 no pass yet, 1 a pass is posted or a unit waits for a save still out, 2 every unit's final state taken.</summary>
    private static int m_finalPass;

    /// <summary>The longest a Closed node waits for its final unit saves before it reports Empty all the same; the
    /// Registry then names the units it misses in the stop's dirty list.</summary>
    private const long FinalSavesPatienceMs = 120_000;

    /// <summary>Any thread (the Closed node's registry loop): true once every unit this node simulated when it closed is
    /// saved with its final state, or the patience ran out. The first call starts the final saves.</summary>
    internal static bool FinalSavesWritten()
    {
        if (Volatile.Read(ref m_finalPass) == 0 && UnitService.Owned().Count == 0)
            return true;
        if (Interlocked.CompareExchange(ref m_finalPass, 1, 0) == 0)
        {
            m_finalsSinceMs = WallMs;
            Post(FinalPass);
            return false;
        }
        bool done =
            Volatile.Read(ref m_finalPass) == 2
            && FinalSaves.Values.All(x => Volatile.Read(ref x.Done) != 0);
        // SE-2943 (NodeLifecycle U-F1): a unit that became live here after the pass (a resume that started later, a
        // flip into this node that completed since) gets a pass of its own; the Registry refuses Empty until its
        // final save is in.
        if (
            done
            && UnitService
                .Owned()
                .Any(x =>
                    !FinalSaves.ContainsKey(x.Unit) && UnitService.GridIdsOf(x.Unit).Length > 0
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
                    )
            );
            return true;
        }
        return done;
    }

    /// <summary>Game thread: takes the final state of every simulated unit not taken yet and (re)sends what is not kept.
    /// A unit with a save still out waits for the next pass, a second later, and so does every unit while a regroup is
    /// on its way: its merge or split changes which grids each unit holds (no new one starts once the pass began,
    /// <see cref="TickLifecycle"/>).</summary>
    private static void FinalPass()
    {
        bool waiting = Volatile.Read(ref m_regrouping) != 0;
        bool resuming = false;
        foreach ((long unit, long epoch) in UnitService.Owned())
        {
            if (waiting)
                break;
            if (FinalSaves.ContainsKey(unit))
                continue;
            // SE-2943 (NodeLifecycle U-F1): a unit still resuming has no grids yet; the pass waits for it. Reporting
            // Empty meanwhile left the resumed unit simulated here while the sweep gave it to another node.
            if (Resuming.Contains(unit))
            {
                resuming = true;
                continue;
            }
            if (!Saving.TryAdd(unit, true))
            {
                waiting = true;
                continue;
            }
            List<MyCubeGrid> grids = UnitGrids(unit);
            MyObjectBuilder_CubeGrid[] builders = CaptureUnit(unit, save: true);
            Saving.TryRemove(unit, out _);
            if (builders.Length == 0)
                continue;
            MyObjectBuilder_EntityBase[] loose = CaptureLoose(unit);
            CloseWithPilots(grids);
            CloseLoose(unit);
            UnitService.SetUnitGrids(unit, Array.Empty<long>());
            FinalSaves[unit] = new FinalSave
            {
                Epoch = epoch,
                Builders = builders,
                Loose = loose,
                Stamp = NextStamp(),
                Wall = DateTime.UtcNow.Ticks,
            };
            Log("final state of unit " + unit + " taken at epoch " + epoch + ", its grids closed");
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
            loose: final.Loose
        );
    }
}
