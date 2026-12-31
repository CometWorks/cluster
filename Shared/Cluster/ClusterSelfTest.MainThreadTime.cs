using System;
using System.Collections.Generic;
using System.Linq;
using Part = ClusterPlugin.MainThreadTime.Part;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>SE-3363: the parts of the game thread's time exclude each other and add up to the wall time.</summary>
    private static void MainThreadTimeRules()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("main-thread-time: " + message);
        }
        var parts = new MainThreadTime.Parts(100);
        parts.Enter(Part.Other, 110); // 10 idle
        Part outer = parts.Enter(Part.Entities, 115); // 5 other
        Part inner = parts.Enter(Part.Scripts, 135); // 20 entities
        Check(outer == Part.Other && inner == Part.Entities, "a part returns the one around it");
        parts.Enter(inner, 165); // 30 scripts
        parts.Enter(outer, 170); // 5 entities
        parts.Enter(Part.Idle, 177); // 7 other
        long Of(Part part) => parts.Ticks[(int)part];
        Check(
            Of(Part.Entities) == 25,
            "a script's time is not the entities': " + Of(Part.Entities)
        );
        Check(
            Of(Part.Idle) == 10 && Of(Part.Other) == 12 && Of(Part.Scripts) == 30,
            "each part holds its own time"
        );
        Check(parts.Ticks.Sum() == 77, "the parts add up to the wall time");
        var table = new Dictionary<int, long>
        {
            [1] = 5,
            [2] = 70,
            [3] = 6,
            [4] = 9,
            [5] = 8,
            [6] = 7,
        };
        Check(
            MainThreadTime.TopOf(table, 2, id => "g" + id) == "g2:140,g4:18,g5:16,g6:14,g3:12",
            "the five largest, largest first"
        );
        Check(MainThreadTime.TopOf(new Dictionary<int, long>(), 1, _ => "") == "-", "empty");
    }
}
