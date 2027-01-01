using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRageMath;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>SE-3228: a changed setting reaches the ghost, the newest value of each and no more than the link takes.
    /// </summary>
    private static void GhostSettingsRules()
    {
        // 200 lights that a script switches 10 times a second.
        SettingsQueue queue = new();
        Dictionary<SettingsQueue.Key, long> last = new();
        int sent = 0,
            most = 0;
        for (long now = 0; now < 10_000; now += 100)
        {
            for (int i = 0; i < 200; i++)
                queue.Note(new(1, new Vector3I(i, 0, 0), 3));
            int before = sent;
            queue.Flush(
                now,
                key =>
                {
                    Assert(
                        !last.TryGetValue(key, out long ms) || now - ms >= SettingsQueue.ValueMs,
                        "a value goes once a second at most"
                    );
                    last[key] = now;
                    sent++;
                    return 9;
                }
            );
            most = Math.Max(most, sent - before);
        }
        Assert(sent == 2000, $"each light goes once a second: {sent} in 10 s");

        // More than the link takes: every value has its turn, the longest waiting first.
        queue = new();
        last.Clear();
        sent = 0;
        for (long now = 0; now < 10_000; now += 100)
        {
            for (int i = 0; i < 5000; i++)
                queue.Note(new(1, new Vector3I(i, 0, 0), 3));
            queue.Flush(
                now,
                key =>
                {
                    last[key] = now;
                    sent += 20;
                    return 20;
                }
            );
        }
        Assert(sent == 100 * SettingsQueue.RoomPerFlush, $"{sent} bytes in 10 s");
        Assert(last.Count == 5000, $"{last.Count} of 5000 values had their turn");

        // With all that waiting, a flush costs the game thread no more than what it sends.
        queue = new();
        List<double> times = new();
        for (long now = 0; now < 10_000; now += 100)
        {
            for (int i = 0; i < 5000; i++)
                queue.Note(new(1, new Vector3I(i, 0, 0), 3));
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            queue.Flush(now, key => 20);
            times.Add(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        times.Sort();
        GhostGrids.Log(
            $"self-test ghost-settings: a flush with 5000 waiting takes {times[50]:0.000} ms, at most {times[^1]:0.000} ms"
        );
        Assert(times[50] < 0.5, $"a flush with 5000 waiting takes {times[50]:0.000} ms");

        // One large text holds up the others until it is paid off.
        queue = new();
        queue.Note(new(1, default, 255));
        queue.Note(new(1, default, 3));
        List<(long, byte)> order = new();
        for (long now = 0; now < 5000; now += 100)
            queue.Flush(
                now,
                key =>
                {
                    order.Add((now, key.Id));
                    return key.Id == 255 ? 10 * SettingsQueue.RoomPerFlush : 9;
                }
            );
        Assert(order.SequenceEqual([(0, (byte)255), (1000, (byte)3)]), string.Join(' ', order));
        queue.Again(1, since: 500);
        queue.Forget(before: 500);
        order.Clear();
        queue.Flush(
            6000,
            key =>
            {
                order.Add((6000, key.Id));
                return 9;
            }
        );
        Assert(
            order.SequenceEqual([(6000, (byte)3)]),
            "a new ghost gets what changed since, not what is older"
        );

        // A ghost misses settings while its source still answers for the last ones: they are asked for again.
        const long Missed = -3228;
        long[] asks = [];
        bool Asks(bool answers, bool missesMore)
        {
            GhostGrids.AskAnew(
                [Missed],
                anew =>
                {
                    asks = anew;
                    if (missesMore)
                        GhostGrids.BuiltAnew[Missed] = 0;
                    return answers;
                }
            );
            return asks.Length == 1;
        }
        try
        {
            GhostGrids.BuiltAnew[Missed] = 0;
            Assert(Asks(answers: false, missesMore: false), "it is asked for");
            Assert(Asks(answers: true, missesMore: true), "again without an answer");
            Assert(Asks(answers: true, missesMore: false), "and when it missed more meanwhile");
            Assert(!Asks(answers: true, missesMore: false), "but not once it is answered");
        }
        finally
        {
            GhostGrids.BuiltAnew.TryRemove(Missed, out _);
        }

        MyCubeGrid[] grids = new MyCubeGrid[2];
        try
        {
            for (int i = 0; i < 2; i++)
                grids[i] = SettingsGrid(i);
            GhostGrids.SettingsSelfTest(
                grids[0],
                grids[1],
                new Vector3I(1, 0, 0),
                new Vector3I(3, 0, 0)
            );
            GhostGrids.ContentsSelfTest(
                grids[0],
                grids[1],
                new Vector3I(5, 0, 0),
                new Vector3I(7, 0, 0)
            );
            var (stale, ended) = GhostGrids.AsksAnewSelfTest(grids[1]);
            Assert(stale, "a shadow that stops following asks once for the settings it missed");
            Assert(ended, "a shadow that ends without a start asks for the settings it missed");
        }
        finally
        {
            grids[0]?.Close();
            GhostGrids.EndSelfTest(grids[1]);
        }
    }

    private static MyCubeGrid SettingsGrid(int index)
    {
        var builder = new MyObjectBuilder_CubeGrid
        {
            EntityId = MyEntityIdentifier.AllocateId(),
            GridSizeEnum = MyCubeSize.Large,
            IsStatic = true,
            PersistentFlags = MyPersistentEntityFlags2.InScene,
            PositionAndOrientation = new MyPositionAndOrientation(
                new Vector3D(1000 * index, 0, -1.1e7),
                Vector3.Forward,
                Vector3.Up
            ),
        };
        for (int i = 0; i < 8; i++)
        {
            MyObjectBuilder_CubeBlock block = i switch
            {
                1 => new MyObjectBuilder_InteriorLight
                {
                    SubtypeName = "SmallLight",
                    Enabled = true,
                },
                3 => new MyObjectBuilder_Door { SubtypeName = "" },
                5 => new MyObjectBuilder_CargoContainer
                {
                    SubtypeName = "LargeBlockSmallContainer",
                },
                7 => new MyObjectBuilder_TextPanel { SubtypeName = "LargeLCDPanel" },
                _ => new MyObjectBuilder_CubeBlock { SubtypeName = "LargeBlockArmorBlock" },
            };
            block.Min = new Vector3I(i, 0, 0);
            if (i % 2 == 1)
                block.EntityId = MyEntityIdentifier.AllocateId();
            builder.CubeBlocks.Add(block);
        }
        var build = new SlicedBuild(builder);
        while (!build.Step(long.MaxValue)) { }
        MyCubeGrid grid = build.Register();
        Assert(grid?.BlocksCount == 8, $"{grid?.BlocksCount} of 8 blocks");
        return grid;
    }
}
