using System;
using ClusterPlugin;

int failed = 0;
NodeLinkHoldChecks.Run(
    (ok, what) =>
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
        if (!ok)
            failed++;
    }
);
Console.WriteLine(failed == 0 ? "node-link-hold: all passed" : $"node-link-hold: {failed} failed");
return failed == 0 ? 0 : 1;
