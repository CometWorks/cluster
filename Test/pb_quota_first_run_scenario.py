"""SE-2391: the Performance plugin's per-player PB quota must not turn a PB off for its first run after a handover,
a wake or a spawn.

    PBQ_PERFORMANCE=/path/Performance python Test/pb_quota_first_run_scenario.py   (Test/'s virtualenv, host.env done)

PBQ_PERFORMANCE is a local plugin folder (Performance.dll, its SixLabors.ImageSharp.dll and Performance.xml declaring the
hub id) that replaces the hub's Performance on every role. The nodes get the live Octahedron performance.cfg: the quota
on Enforce, soft 10 ms in 3 frames in a row, hard 100 ms, and the 100 ms run limit. Admins are not exempt, so the
founder's PBs count.

WA + 2 regular nodes + one client. One player owns two groups of probes, 6 km apart so they are separate partitions:
- heavy: one Update10 PB whose constructor and first run take about 60 and 80 ms each (a timed loop of array sorts,
  under the 100 ms run limit, plus generated methods the first run JITs), and well under 1 ms a run afterwards;
- drones: PBQ_DRONES (13, as the live fleet) Update1 PBs on stations of their own, each first run about 15 ms, with filler stations in
  between, so that their first runs after an arrival fall in consecutive frames.
Every probe counts its runs (n) and constructions (c), and echoes the time of its constructor (k) and of its first
run's Main body (f), both timed by the script, and its last run's LastRunTimeMs (l).

Events: the spawn, a steady window, a clientless handover of each group, both groups offline, then each woken on the
other node, and a last steady window. Before each event every probe is turned on again. A run passes when no probe is
turned off by the quota or stopped by the run limit in any event, while the first runs really were heavy (f) and the
steady runs cheap (l). Prints a row per event, then PASS or FAIL.
"""

from __future__ import annotations

import json
import os
import re
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

TEST_DIR = Path(__file__).resolve().parent
sys.path[:0] = [str(TEST_DIR), str(TEST_DIR.parent / "Cli")]

PERFORMANCE = os.environ.get("PBQ_PERFORMANCE")
if PERFORMANCE:
    # Before the bench reads them: the local build instead of the hub's Performance (the hub keeps Bugfixes)
    os.environ["CLUSTER_EXTRA_PLUGINS"] = ",".join(
        e
        for e in (
            os.environ.get("CLUSTER_EXTRA_PLUGINS", ""),
            str(Path(PERFORMANCE).expanduser()),
        )
        if e
    )
    os.environ["CLUSTER_HUB_PLUGINS"] = "bugfixes"

import bench as bench_module  # noqa: E402  (loads host.env, sets MAGNETAR_HOME)
from cluster import ClusterError  # noqa: E402
from pb_offline_scenario import set_offline  # noqa: E402
from scenarios_ai import _post_json  # noqa: E402
from scenarios_offline import _offline_row  # noqa: E402
from scenarios_pb_worker import (
    NODES,
    handover,
    log_text,
    partition_of,
    state,
)  # noqa: E402
from scenarios_wa import _founder  # noqa: E402

# The live Octahedron performance.cfg, with admins not exempt
CONFIG = """<?xml version="1.0" encoding="utf-8"?>
<PerformanceConfig>
  <CacheMods>true</CacheMods>
  <CacheScripts>true</CacheScripts>
  <FixAccess>true</FixAccess>
  <FixConveyor>true</FixConveyor>
  <FixProjection>true</FixProjection>
  <FixTextPanel>true</FixTextPanel>
  <FixScriptCounter>true</FixScriptCounter>
  <FixScriptScheduler>true</FixScriptScheduler>
  <FixScriptProxies>true</FixScriptProxies>
  <ScriptSoftLimitMs>10</ScriptSoftLimitMs>
  <ScriptRunLimitMs>100</ScriptRunLimitMs>
  <ScriptPlayerQuota>Enforce</ScriptPlayerQuota>
  <ScriptPlayerSoftLimitMs>10</ScriptPlayerSoftLimitMs>
  <ScriptPlayerHardLimitMs>100</ScriptPlayerHardLimitMs>
  <ScriptPlayerQuotaExemptAdmins>false</ScriptPlayerQuotaExemptAdmins>
  <SleepSupportedGrids>true</SleepSupportedGrids>
</PerformanceConfig>
"""

PREFIX = "pbw-q-"
HEAVY_CTOR_MS = float(os.environ.get("PBQ_HEAVY_CTOR_MS", "60"))
HEAVY_FIRST_MS = float(os.environ.get("PBQ_HEAVY_FIRST_MS", "80"))
DRONE_FIRST_MS = float(os.environ.get("PBQ_DRONE_FIRST_MS", "15"))
DRONES = int(os.environ.get("PBQ_DRONES", "13"))
FILLERS = int(os.environ.get("PBQ_FILLERS", "24"))
JIT_METHODS = int(os.environ.get("PBQ_JIT_METHODS", "40"))
JIT_LINES = int(os.environ.get("PBQ_JIT_LINES", "30"))
WINDOW = float(os.environ.get("PBQ_WINDOW_SECONDS", "20"))
STEADY = float(os.environ.get("PBQ_STEADY_SECONDS", "30"))
HEAVY_LATERAL, DRONE_LATERAL, SPACING = 3000.0, -3000.0, 60.0

# The one-off cost of a first run: a timed loop of BCL sorts (few counted instructions, so the instruction limit does
# not end it first) and generated methods the JIT compiles on their first call.
SCRIPT = """
int n, c; double k = -1, f = -1, l = -1, at = -1;
int[] buf = new int[2048];
public Program() {
  int.TryParse(Storage, out c);
  c++;
  var start = DateTime.UtcNow;
  Spin(CTOR_MS);
  k = (DateTime.UtcNow - start).TotalMilliseconds;
  Runtime.UpdateFrequency = UpdateFrequency.FREQ;
}
public void Save() { Storage = c.ToString(); }
void Spin(double ms) {
  var start = DateTime.UtcNow;
  while ((DateTime.UtcNow - start).TotalMilliseconds < ms) { Array.Reverse(buf); Array.Sort(buf); }
}
public void Main(string argument, UpdateType t) {
  n++;
  if (n == 1) {
    var start = DateTime.UtcNow;
    at = start.TimeOfDay.TotalMilliseconds;
    Spin(FIRST_MS);
    Jit();
    f = (DateTime.UtcNow - start).TotalMilliseconds;
  }
  else l = Runtime.LastRunTimeMs;
  Echo("n=" + n + ";c=" + c + ";k=" + k.ToString("0.0") + ";f=" + f.ToString("0.0") + ";l=" + l.ToString("0.000") + ";at=" + at.ToString("0"));
}
"""
ECHO = re.compile(r"n=(\d+);c=(\d+);k=(-?[\d.]+);f=(-?[\d.]+);l=(-?[\d.]+);at=(-?\d+)")
TURNED_OFF = re.compile(
    r'PB player quota turned off PB "('
    + re.escape(PREFIX)
    + r'[^"]+)".*?this PB ([\d.]+) ms'
)
STOPPED = re.compile(r"ran longer than this server")


def jit_ballast(methods: int, lines: int) -> str:
    """Methods the first run calls once each, so the JIT compiles them in that run"""
    body = []
    for m in range(methods):
        statements = "\n".join(
            f"  a = a * 1.{m:03d}{i:03d} + b; b = b - a * 0.{i + 1:03d}; c = (a + b) * c + {i};"
            for i in range(lines)
        )
        body.append(
            f"double J{m}(double x) {{\n  double a = x, b = x + {m}, c = 1;\n{statements}\n  return a + b + c;\n}}"
        )
    calls = " + ".join(f"J{m}({m})" for m in range(methods)) or "0"
    return (
        "\n".join(body) + f"\nvoid Jit() {{ Me.CustomData = ({calls}).ToString(); }}\n"
    )


def program(frequency: str, ctor_ms: float, first_ms: float, methods: int) -> str:
    return SCRIPT.replace("FREQ", frequency).replace("CTOR_MS", f"{ctor_ms}").replace(
        "FIRST_MS", f"{first_ms}"
    ) + jit_ballast(methods, JIT_LINES)


def spawn(bench, owner: int, name: str, lateral: float, pbs: list[dict]) -> int:
    body = {"name": name, "owner": owner, "lateral": lateral, "length": 10, "pbs": pbs}
    deadline = time.time() + 30
    while True:
        status, answer = _post_json(
            bench, "node-1", "/pb-test-spawn", body, timeout=120
        )
        if status == 200:
            return answer["grid"]
        if "No cluster player position" not in str(answer) or time.time() > deadline:
            raise ClusterError(f"spawn {name}: {status} {answer}")
        time.sleep(1)


def probes(bench) -> dict[str, dict]:
    """name -> the probe's state and echoed numbers, on whichever node holds it"""
    found = {}
    for node in NODES:
        for pb in state(bench, node)["pbs"]:
            if pb["name"].startswith(PREFIX):
                echo = ECHO.search(pb.get("info") or "")
                numbers = (
                    dict(
                        zip(("n", "c", "k", "f", "l", "at"), map(float, echo.groups()))
                    )
                    if echo
                    else {}
                )
                found[pb["name"]] = pb | numbers | {"node": node}
    return found


def offences(bench) -> list[tuple[str, float]]:
    """Every quota turn-off of a probe in the node logs so far: (PB, its ms)"""
    found = []
    for node in NODES:
        found += [
            (m.group(1), float(m.group(2)))
            for m in TURNED_OFF.finditer(log_text(bench, node))
        ]
    return found


def spread(at: dict) -> dict:
    known = [v for v in at.values() if v is not None and v >= 0]
    return {
        n: None if v is None or v < 0 else round(v - min(known))
        for n, v in sorted(at.items(), key=lambda x: x[1] or 0)
    }


def summary(pbs: dict) -> dict:
    keys = ("node", "n", "c", "k", "f", "l", "enabled", "termination")
    return {name: {k: pb.get(k) for k in keys} for name, pb in sorted(pbs.items())}


class Rig:
    def __init__(self, bench, owner: int):
        self.bench = bench
        self.owner = owner
        self.names = {
            "heavy": [PREFIX + "heavy"],
            "drones": [f"{PREFIX}drone-{i}" for i in range(DRONES)],
        }
        self.grids: dict[str, list[int]] = {"heavy": [], "drones": []}
        self.sources: dict[str, dict[int, str]] = {}
        self.rows = []

    def spawn_all(self) -> dict:
        heavy = program("Update10", HEAVY_CTOR_MS, HEAVY_FIRST_MS, JIT_METHODS)
        name = self.names["heavy"][0]
        self.grids["heavy"].append(
            spawn(
                self.bench,
                self.owner,
                name + "-station",
                HEAVY_LATERAL,
                [{"name": name, "program": heavy}],
            )
        )
        drone = program("Update1", 0, DRONE_FIRST_MS, 4)
        at = DRONE_LATERAL
        for i, name in enumerate(self.names["drones"]):
            self.grids["drones"].append(
                spawn(
                    self.bench,
                    self.owner,
                    name + "-station",
                    at,
                    [{"name": name, "program": drone}],
                )
            )
            at += SPACING
            # Filler stations between the drones, so an import activates the drones over several frames
            for _ in range(FILLERS // DRONES + (1 if i < FILLERS % DRONES else 0)):
                self.grids["drones"].append(
                    spawn(
                        self.bench,
                        self.owner,
                        f"{PREFIX}filler-{len(self.grids['drones'])}",
                        at,
                        [],
                    )
                )
                at += SPACING
        return {group: len(grids) for group, grids in self.grids.items()}

    def enable_all(self) -> None:
        for grid in self.grids["heavy"] + self.grids["drones"]:
            where = partition_of(self.bench, grid)
            if where:
                status, answer = _post_json(
                    self.bench, where[0], f"/pb-test-op?grid={grid}&op=enable", {}
                )
                # The registry still lists an offline partition for a while
                if status != 200 and "No grid" not in str(answer):
                    raise ClusterError(f"enable {grid}: {status} {answer}")

    def partitions(self, group: str) -> dict[int, str]:
        """partition -> the node holding it, for the group's grids"""
        found = {}
        for grid in self.grids[group]:
            where = partition_of(self.bench, grid)
            if where:
                found[where[1]] = where[0]
        return found

    def event(self, label: str, group: str | None, action) -> dict:
        """Turn every probe on, run ``action``, wait for the group's probes to run, then watch the window"""
        self.enable_all()
        before = probes(self.bench)
        seen = len(offences(self.bench))
        started = time.monotonic()
        detail = action()
        names = (
            self.names[group] if group else self.names["heavy"] + self.names["drones"]
        )

        def ran(pbs: dict) -> bool:
            # Each probe constructed anew (a move) or simply running on (spawn, steady), twice at least, or turned off
            for name in names:
                pb, old = pbs.get(name), before.get(name)
                if pb and pb.get("enabled") is False:
                    continue
                if (
                    not pb
                    or pb.get("n", 0) < 2
                    or (group and old and pb.get("c") == old.get("c"))
                ):
                    return False
            return True

        deadline = time.monotonic() + 240
        while not ran(probes(self.bench)):
            if time.monotonic() > deadline:
                raise ClusterError(
                    f"{label}: the probes did not run: {json.dumps(summary(probes(self.bench)))}"
                )
            time.sleep(1)
        time.sleep(WINDOW)
        after = probes(self.bench)
        row = {
            "event": label,
            "seconds": round(time.monotonic() - started, 1),
            "detail": detail,
            "turnedOff": offences(self.bench)[seen:],
            "disabled": sorted(
                n for n, pb in after.items() if pb.get("enabled") is False
            ),
            "stopped": {
                n: pb["termination"]
                for n, pb in after.items()
                if pb.get("termination") not in (None, "None")
            },
            "constructor": {n: after[n].get("k") for n in names if n in after},
            "firstRun": {n: after[n].get("f") for n in names if n in after},
            "lastRun": {n: after[n].get("l") for n in names if n in after},
            # When each first run started, in ms after the earliest (a frame is 16.7 ms)
            "firstRunAt": spread({n: after[n].get("at") for n in names if n in after}),
        }
        self.rows.append(row)
        print(f"[{label}] {json.dumps(row)}", flush=True)
        return row

    def handover(self, group: str) -> dict:
        moved = {}
        for partition, node in self.partitions(group).items():
            grid = next(
                g
                for g in self.grids[group]
                if (partition_of(self.bench, g) or (0, 0))[1] == partition
            )
            target, seconds = handover(self.bench, grid)
            moved[partition] = {
                "from": node,
                "to": target,
                "seconds": round(seconds, 1),
            }
        return moved

    def offline(self) -> dict:
        """Both groups' partitions offline; remembers where each was"""
        self.sources = {group: self.partitions(group) for group in self.grids}
        wanted = [p for parts in self.sources.values() for p in parts]
        set_offline(self.bench, True, False)
        deadline = time.monotonic() + 180
        try:
            while not all(_offline_row(self.bench, p) for p in wanted):
                if time.monotonic() > deadline:
                    raise ClusterError(f"partitions {wanted} did not go offline")
                time.sleep(1)
        finally:
            set_offline(self.bench, False)
        return self.sources

    def wake(self, group: str) -> dict:
        """Load the group's partitions on the other node, as a player's demand does: asked again every 10 s"""
        loaded = {
            p: next(n for n in NODES if n != source)
            for p, source in self.sources[group].items()
        }
        deadline = time.monotonic() + 180
        while True:
            for partition, target in loaded.items():
                if _offline_row(self.bench, partition):
                    self.bench.cluster.post(
                        f"/registry/partitions/offline/load?partition={partition}&node={target}&reason=se-2391"
                    )
            if all(name in probes(self.bench) for name in self.names[group]):
                return {"loaded": loaded}
            if time.monotonic() > deadline:
                raise ClusterError(f"wake {group}: the probes did not come back")
            time.sleep(10)


def performance_config(bench) -> None:
    prepare = bench.cluster.prepare

    def with_config(*args, **kwargs):
        prepare(*args, **kwargs)
        for process in (*NODES, "wa-1"):
            folder = bench.run_root / f"{process}-data"
            folder.mkdir(parents=True, exist_ok=True)
            (folder / "Performance.cfg").write_text(CONFIG, encoding="utf-8")

    bench.cluster.prepare = with_config


def run(bench) -> None:
    performance_config(bench)
    ctx = _founder(bench)
    for node in NODES:
        scheduler = bench.cluster.node(node, "/pb-test-scheduler")
        bench.check(
            f"{node}: Performance's PB counter is per thread",
            scheduler.get("perThread") is True,
            json.dumps(scheduler),
        )
    set_offline(bench, False)
    rig = Rig(bench, ctx.binding_identity)

    rig.event("spawn", None, rig.spawn_all)
    rig.event("steady", None, lambda: time.sleep(STEADY) or {"seconds": STEADY})
    for group in ("heavy", "drones"):
        rig.event(f"handover-{group}", group, lambda g=group: rig.handover(g))
    # The founder pauses the automatic loop, and the gateway admits an offline offer only on that loop's fresh reports
    bench.cluster.post("/automatic/resume")
    sources = rig.offline()
    print(f"[offline] {json.dumps(sources)}", flush=True)
    for group in ("heavy", "drones"):
        rig.event(f"wake-{group}", group, lambda g=group: rig.wake(g))
    bench.cluster.post("/automatic/pause")
    rig.event("steady-after", None, lambda: time.sleep(STEADY) or {"seconds": STEADY})

    final = probes(bench)
    bench.record("se2391-events", rig.rows)
    bench.record("se2391-final", summary(final))
    print("[final] " + json.dumps(summary(final)), flush=True)
    stops = {node: len(STOPPED.findall(log_text(bench, node))) for node in NODES}

    for row in rig.rows:
        bench.check(
            f"{row['event']}: no probe turned off by the quota",
            not row["turnedOff"],
            json.dumps(row["turnedOff"]),
        )
        bench.check(
            f"{row['event']}: no probe stopped by the run limit",
            not row["stopped"],
            json.dumps(row["stopped"]),
        )
    bench.check(
        "no run limit line in the node logs", not any(stops.values()), json.dumps(stops)
    )
    for group, wanted in (("heavy", HEAVY_FIRST_MS), ("drones", DRONE_FIRST_MS)):
        # A probe the quota turned off shows the reason instead of its numbers
        firsts = [
            f
            for row in rig.rows
            if row["event"] in ("spawn", f"handover-{group}", f"wake-{group}")
            for n, f in row["firstRun"].items()
            if n in rig.names[group] and n not in row["disabled"]
        ]
        bench.check(
            f"the {group} first runs were heavy (f >= {wanted * 0.9:.1f} ms)",
            bool(firsts) and all(f is not None and f >= wanted * 0.9 for f in firsts),
            json.dumps(firsts),
        )
    steady = {
        n: pb.get("l") for n, pb in final.items() if pb.get("enabled") is not False
    }
    bench.check(
        "every probe's steady run is under 1 ms",
        all(v is not None and 0 <= v < 1 for v in steady.values()),
        json.dumps(steady),
    )


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-pb-quota-first-run")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-PB-QUOTA-FIRST-RUN",
        "SE-2391: the PB player quota does not turn a PB off for its first run after a handover, wake or spawn",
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
