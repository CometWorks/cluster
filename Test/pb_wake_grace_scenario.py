"""SE-2665: the Performance plugin's run limit for the first runs of a script the server loaded (ScriptWakeRunLimitMs).
A script that sets itself up over its first runs must survive a handover and a wake under a run limit lower than its
setup runs, a player's recompile must not get that grace, and many such scripts woken together must not stack their
heavy runs into one frame.

    PBQ_PERFORMANCE=/path/Performance python Test/pb_wake_grace_scenario.py   (Test/'s virtualenv, host.env done)

PBQ_PERFORMANCE is a local plugin folder as for pb_quota_first_run_scenario.py, whose rig this one reuses. The nodes get
the live Octahedron performance.cfg (run limit 100 ms, quota on Enforce at 10 ms soft and 100 ms hard, the scheduler on)
plus ScriptWakeRunLimitMs at 500 ms.

WA + 2 regular nodes + one client. One player owns:
- setup: one Update10 PB whose first SETUP_RUNS (3) runs each take RUN_MS (150 ms), then well under 1 ms;
- fleet: PBQ_FLEET (20) Update1 PBs of the same script on stations 60 m apart, one partition, woken together;
- steady: one Update10 PB whose every run takes RUN_MS.

Events: the spawn of setup and fleet, the steady probe, a clientless handover of setup, both groups offline, each woken
on the other node, then a recompile of the setup probe through the PB test route (Recompile(true), as the player's
button). Passes when no setup or fleet probe is stopped by the run limit or turned off by the quota in any event, their
setup runs really took RUN_MS, no node ran more than one grace run over 100 ms in a tick while the fleet woke, the
steady probe is stopped after its grace runs, the recompiled probe is stopped in its first setup run without grace,
and every stop is logged.
"""

from __future__ import annotations

import json
import os
import re
import sys
import time
from collections import Counter
from datetime import datetime, timezone
from pathlib import Path

TEST_DIR = Path(__file__).resolve().parent
sys.path[:0] = [str(TEST_DIR), str(TEST_DIR.parent / "Cli")]

import pb_quota_first_run_scenario as pbq  # noqa: E402  (sets CLUSTER_EXTRA_PLUGINS from PBQ_PERFORMANCE)
import bench as bench_module  # noqa: E402
from cluster import ClusterError  # noqa: E402
from pb_offline_scenario import set_offline  # noqa: E402
from scenarios_ai import _post_json  # noqa: E402
from scenarios_pb_worker import NODES, partition_of  # noqa: E402
from scenarios_wa import _founder  # noqa: E402

pbq.CONFIG = pbq.CONFIG.replace(
    "  <ScriptRunLimitMs>100</ScriptRunLimitMs>\n",
    "  <ScriptRunLimitMs>100</ScriptRunLimitMs>\n  <ScriptWakeRunLimitMs>500</ScriptWakeRunLimitMs>\n",
)
assert "ScriptWakeRunLimitMs" in pbq.CONFIG

PREFIX = "pbw-g-"
pbq.PREFIX = PREFIX
pbq.TURNED_OFF = re.compile(
    r'PB player quota turned off PB "('
    + re.escape(PREFIX)
    + r'[^"]+)".*?this PB ([\d.]+) ms'
)
RUN_MS = float(os.environ.get("PBG_RUN_MS", "150"))
SETUP_RUNS = int(os.environ.get("PBG_SETUP_RUNS", "3"))
FLEET = int(os.environ.get("PBQ_FLEET", "20"))
GRACE_RUNS = 10
LIMIT_MS = 100

# Echoes the fields pb_quota_first_run_scenario reads: n runs of this instance, c constructions, f the longest setup
# run's Main body. A timed loop of BCL sorts of a large array: few counted instructions, so the instruction limit does
# not end a run first.
SCRIPT = """
int n, c; double k = 0, f = -1, l = -1, at = -1;
int[] buf = new int[16384];
public Program() {
  int.TryParse(Storage, out c);
  c++;
  Runtime.UpdateFrequency = UpdateFrequency.FREQ;
}
public void Save() { Storage = c.ToString(); }
public void Main(string argument, UpdateType t) {
  n++;
  if (n <= HEAVY) {
    var start = DateTime.UtcNow;
    if (n == 1) at = start.TimeOfDay.TotalMilliseconds;
    while ((DateTime.UtcNow - start).TotalMilliseconds < RUN_MS) { Array.Reverse(buf); Array.Sort(buf); }
    f = Math.Max(f, (DateTime.UtcNow - start).TotalMilliseconds);
  }
  else l = Runtime.LastRunTimeMs;
  Echo("n=" + n + ";c=" + c + ";k=" + k.ToString("0.0") + ";f=" + f.ToString("0.0") + ";l=" + l.ToString("0.000") + ";at=" + at.ToString("0"));
}
"""
GRACE = re.compile(
    r'PB grace run of "('
    + re.escape(PREFIX)
    + r'[^"]+)".*?: ([\d.]+) ms, over .*\(tick (\d+)\)'
)
STOP = re.compile(
    r'PB run limit stopped PB "('
    + re.escape(PREFIX)
    + r'[^"]+)".*?over the ([\d.]+) ms limit per run(.*)'
)


def program(frequency: str, heavy: str) -> str:
    return (
        SCRIPT.replace("FREQ", frequency)
        .replace("HEAVY", heavy)
        .replace("RUN_MS", f"{RUN_MS}")
    )


class GraceRig(pbq.Rig):
    def __init__(self, bench, owner: int):
        super().__init__(bench, owner)
        self.names = {
            "heavy": [PREFIX + "setup"],
            "drones": [f"{PREFIX}fleet-{i}" for i in range(FLEET)],
        }
        self.steady_grid = 0

    def spawn_all(self) -> dict:
        setup = program("Update10", str(SETUP_RUNS))
        name = self.names["heavy"][0]
        self.grids["heavy"].append(
            pbq.spawn(
                self.bench,
                self.owner,
                name + "-station",
                pbq.HEAVY_LATERAL,
                [{"name": name, "program": setup}],
            )
        )
        fleet = program("Update1", str(SETUP_RUNS))
        at = pbq.DRONE_LATERAL
        for name in self.names["drones"]:
            self.grids["drones"].append(
                pbq.spawn(
                    self.bench,
                    self.owner,
                    name + "-station",
                    at,
                    [{"name": name, "program": fleet}],
                )
            )
            at += pbq.SPACING
        return {group: len(grids) for group, grids in self.grids.items()}


class Logs:
    """What the nodes logged since the last mark, file by file (the files log_text reads)"""

    def __init__(self, bench):
        self.bench = bench
        self.mark()

    def files(self, node: str) -> list[Path]:
        root = self.bench.run_root
        return [
            *(root / f"{node}-data").glob("SpaceEngineersDedicated_*.log"),
            root / f"{node}.log",
        ]

    def mark(self) -> None:
        self.start = {
            path: path.stat().st_size
            for node in NODES
            for path in self.files(node)
            if path.is_file()
        }

    def since(self) -> dict[str, str]:
        texts = {}
        for node in NODES:
            texts[node] = ""
            for path in self.files(node):
                if path.is_file():
                    with open(path, "rb") as f:
                        f.seek(self.start.get(path, 0))
                        texts[node] += f.read().decode(errors="replace")
        return texts


def grace_runs(texts: dict[str, str]) -> dict[str, list[tuple[str, float, int]]]:
    return {
        node: [(m[1], float(m[2]), int(m[3])) for m in GRACE.finditer(text)]
        for node, text in texts.items()
    }


def stops(texts: dict[str, str]) -> list[tuple[str, str, bool]]:
    """(PB, limit, during grace) of every logged run limit stop"""
    return [
        (m[1], m[2], "loaded script" in m[3])
        for text in texts.values()
        for m in STOP.finditer(text)
    ]


def probe(bench, name: str) -> dict:
    return pbq.probes(bench).get(name) or {}


def wait_for(what: str, test, seconds: float = 180):
    deadline = time.monotonic() + seconds
    while True:
        value = test()
        if value:
            return value
        if time.monotonic() > deadline:
            raise ClusterError(f"timeout: {what}")
        time.sleep(2)


def logged_stop(logs: Logs, name: str) -> dict[str, str]:
    """The node logs since the mark, once they show the PB's stop (the node writes its log a little later)"""
    return wait_for(
        f"the stop of {name} logged",
        lambda: (lambda t: t if any(s[0] == name for s in stops(t)) else None)(
            logs.since()
        ),
        60,
    )


def state_pb(bench, name: str) -> tuple[str, dict]:
    for node in NODES:
        for pb in bench.cluster.node(node, "/pb-test-state", timeout=120)["pbs"]:
            if pb["name"] == name:
                return node, pb
    return "", {}


def run(bench) -> None:
    pbq.performance_config(bench)
    ctx = _founder(bench)
    for node in NODES:
        scheduler = bench.cluster.node(node, "/pb-test-scheduler")
        bench.check(
            f"{node}: Performance's PB counter is per thread",
            scheduler.get("perThread") is True,
            json.dumps(scheduler),
        )
    set_offline(bench, False)
    rig = GraceRig(bench, ctx.binding_identity)
    logs = Logs(bench)
    graces: dict[str, dict] = {}

    def event(label: str, group: str | None, action) -> dict:
        logs.mark()
        row = rig.event(label, group, action)
        texts = logs.since()
        runs = grace_runs(texts)
        per_tick = {
            node: max(Counter(t for _, _, t in found).values(), default=0)
            for node, found in runs.items()
        }
        graces[label] = {
            "runs": {n: len(r) for n, r in runs.items()},
            "maxPerTick": per_tick,
            "stops": stops(texts),
        }
        print(f"[{label}] grace {json.dumps(graces[label])}", flush=True)
        return row

    event("spawn", None, rig.spawn_all)

    # The steady probe: every run over the limit, stopped once its grace runs are used up
    logs.mark()
    steady = PREFIX + "steady"
    rig.steady_grid = pbq.spawn(
        bench,
        rig.owner,
        steady + "-station",
        9000.0,
        [{"name": steady, "program": program("Update10", "int.MaxValue")}],
    )
    node, pb = wait_for(
        "the steady probe stopped",
        lambda: (
            lambda found: (
                found if found[1].get("termination") not in (None, "None") else None
            )
        )(state_pb(bench, steady)),
    )
    texts = logged_stop(logs, steady)
    steady_graces = [
        r for found in grace_runs(texts).values() for r in found if r[0] == steady
    ]
    steady_stops = [s for s in stops(texts) if s[0] == steady]
    print(
        f"[steady] {node} {pb.get('termination')} grace runs {len(steady_graces)} stops {steady_stops}",
        flush=True,
    )
    bench.check(
        "steady: stopped after its grace runs",
        2 <= len(steady_graces) <= GRACE_RUNS - 1,
        f"{len(steady_graces)} grace runs over {LIMIT_MS} ms",
    )
    bench.check(
        "steady: the stop is logged at the 100 ms limit, after the grace",
        steady_stops == [(steady, str(LIMIT_MS), False)],
        json.dumps(steady_stops),
    )

    event("handover-heavy", "heavy", lambda: rig.handover("heavy"))
    bench.cluster.post("/automatic/resume")
    sources = rig.offline()
    print(f"[offline] {json.dumps(sources)}", flush=True)
    for group in ("heavy", "drones"):
        event(f"wake-{group}", group, lambda g=group: rig.wake(g))
    bench.cluster.post("/automatic/pause")

    # A recompile, as the player's button: a new instance without grace, stopped in its first setup run
    logs.mark()
    setup = rig.names["heavy"][0]
    node, pb = state_pb(bench, setup)
    status, answer = _post_json(
        bench,
        node,
        f"/pb-test-program?block={pb['id']}",
        program("Update10", str(SETUP_RUNS)),
    )
    bench.check("recompile: the program route answered", status == 200, str(answer))
    node, pb = wait_for(
        "the recompiled probe stopped",
        lambda: (
            lambda found: (
                found if found[1].get("termination") not in (None, "None") else None
            )
        )(state_pb(bench, setup)),
        120,
    )
    texts = logged_stop(logs, setup)
    recompile_stops = [s for s in stops(texts) if s[0] == setup]
    recompile_graces = [
        r for found in grace_runs(texts).values() for r in found if r[0] == setup
    ]
    print(
        f"[recompile] {node} {pb.get('termination')} stops {recompile_stops} graces {recompile_graces}",
        flush=True,
    )
    bench.check(
        "recompile: stopped at the 100 ms limit without grace",
        recompile_stops == [(setup, str(LIMIT_MS), False)] and not recompile_graces,
        json.dumps({"stops": recompile_stops, "graces": recompile_graces}),
    )

    bench.record("se2665-events", rig.rows)
    bench.record("se2665-grace", graces)
    print("[final] " + json.dumps(pbq.summary(pbq.probes(bench))), flush=True)

    probes_names = set(rig.names["heavy"] + rig.names["drones"])
    for row in rig.rows:
        label = row["event"]
        bench.check(
            f"{label}: no probe turned off by the quota",
            not row["turnedOff"],
            json.dumps(row["turnedOff"]),
        )
        stopped = {n: t for n, t in row["stopped"].items() if n in probes_names}
        bench.check(
            f"{label}: no probe stopped by the run limit",
            not stopped,
            json.dumps(stopped),
        )
        own = [s for s in graces[label]["stops"] if s[0] in probes_names]
        bench.check(
            f"{label}: no run limit line for the probes", not own, json.dumps(own)
        )
        firsts = [f for n, f in row["firstRun"].items() if n not in row["disabled"]]
        bench.check(
            f"{label}: the setup runs were heavy (f >= {RUN_MS * 0.9:.0f} ms)",
            bool(firsts) and all(f is not None and f >= RUN_MS * 0.9 for f in firsts),
            json.dumps(firsts),
        )
    wake = graces["wake-drones"]
    bench.check(
        "wake-drones: the fleet's setup runs ran on grace",
        sum(wake["runs"].values()) >= FLEET * SETUP_RUNS * 0.9,
        json.dumps(wake["runs"]),
    )
    bench.check(
        "wake-drones: at most one grace run over the limit per tick on each node",
        max(wake["maxPerTick"].values(), default=0) <= 1,
        json.dumps(wake["maxPerTick"]),
    )


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-pb-wake-grace")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-PB-WAKE-GRACE",
        "SE-2665: a PB script's setup runs after a handover or wake get the grace limit, a recompile does not",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    for item in outcome.checks:
        print(
            ("ok     " if item.passed else "FAILED ")
            + item.label
            + (f" - {item.detail}" if item.detail else "")
        )
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
