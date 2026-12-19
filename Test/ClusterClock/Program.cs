using ClusterPlugin;

// SE-2199 (P2-WA-00 under the region link): a node 220 ± 20 ms from the Registry follows the authority clock within
// 25 ms, so two such nodes and the WA stay within 50 ms of each other. Each node samples the authority clock once per
// second over its heartbeat (send and receive on its own clock, the authority's value stamped halfway), with each
// direction delayed 110 ± 10 ms independently, as tc netem does on the rig. The node's own clock runs at a skewed rate.

int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
    if (!ok)
        failures++;
}

double Follow(int seed, double oneWayMs, double jitterMs, double skew, double startOffsetMs)
{
    var random = new Random(seed);
    var clock = new ClusterClock();
    double worst = 0;
    // Real time t (ms); authority clock = t; node local clock = startOffset + t * (1 + skew).
    double Local(double t) => startOffsetMs + t * (1 + skew);
    for (int second = 0; second < 600; second++)
    {
        double sendT = second * 1000.0;
        double up = oneWayMs + (random.NextDouble() * 2 - 1) * jitterMs;
        double down = oneWayMs + (random.NextDouble() * 2 - 1) * jitterMs;
        double authority = sendT + up;
        double receiveT = sendT + up + down;
        clock.Sample(Local(sendT), Local(receiveT), authority);
        if (second >= 60)
        {
            double probeT = receiveT + 1;
            double error = Math.Abs(clock.Now(Local(probeT), 0) - probeT);
            worst = Math.Max(worst, error);
        }
    }
    return worst;
}

double lan = Follow(1, 0.5, 0.2, 0, 5000);
Check(lan < 5, $"LAN node follows the authority within 5 ms (worst {lan:F1} ms)");
double[] region = Enumerable
    .Range(2, 8)
    .Select(seed => Follow(seed, 110, 10, 20e-6, -3000))
    .ToArray();
Check(
    region.Max() < 25,
    $"node 220 ± 20 ms away follows the authority within 25 ms (worst {region.Max():F1} ms over 8 runs)"
);
double spike = Follow(11, 110, 10, 20e-6, 2000);
Check(
    spike < 25,
    $"a node starting 2 s off converges within the first minute (worst after it {spike:F1} ms)"
);
Console.WriteLine(
    failures == 0 ? "PASS cluster clock under region-link delay" : $"FAIL {failures} check(s)"
);
return failures == 0 ? 0 : 1;
