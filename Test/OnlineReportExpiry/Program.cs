using System;
using ClusterPlugin;

int failed = 0;
OnlineReportExpiryChecks.Run(
    (ok, what) =>
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
        if (!ok)
            failed++;
    }
);
Console.WriteLine(
    failed == 0 ? "online-report-expiry: all passed" : $"online-report-expiry: {failed} failed"
);
return failed == 0 ? 0 : 1;
