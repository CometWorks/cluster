using System;
using ClusterPlugin;

int failed = 0;
VoxelJournalWireChecks.Run(
    (ok, what) =>
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
        if (!ok)
            failed++;
    }
);
Console.WriteLine(
    failed == 0 ? "voxel-journal-wire: all passed" : $"voxel-journal-wire: {failed} failed"
);
return failed == 0 ? 0 : 1;
