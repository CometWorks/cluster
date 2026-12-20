"""SE-2383: a running programmable block carries on after its partition goes offline and comes back, as after a
world save and reload.

    python Test/pb_offline_scenario.py     (with Test/'s virtualenv python, its host.env done)

WA + 2 regular nodes + one client (the station is placed 20 km above it). The station holds five probe PBs: Update1,
Update10, Update100, a self-scheduling Once loop and a disabled one. Each counts its runs (n), constructions (c) and
Save() calls (s) in Storage, and echoes them with the run count its constructor restored (r). The terminal argument and
custom data are set at spawn. Offline timers are seconds here (grace 3 s, no quiet distance, no rewake hold).

Two offline cycles, offline compensation on (the default) and off (as live), each woken on the other node. A cycle
passes when every enabled PB was constructed once more (c+1), restored at least the last run seen before the partition
went offline (r >= last n: Save() ran after the last run, none lost), runs again by itself at its UpdateFrequency and
keeps its enabled state, argument and custom data, while the disabled PB stays disabled and never runs Main (vanilla
constructs it all the same). Then a
clientless handover for the record (SE-856, not gating), and the reference: the same station on a stock dedicated
server, saved, reloaded and saved again, its Storage read from the two saves.

PB_WORKER=on (the default) runs it all with the Performance plugin's parallel PB phase (worker threads, the config
scenarios_pb_worker.py uses) and checks the woken scripts run through it; PB_WORKER=off with the hub plugin's defaults.
Prints the runs before, during and after each cycle, then PASS or FAIL.
"""

from __future__ import annotations

import json
import re
import shutil
import sys
import time
import xml.etree.ElementTree as ET
from datetime import datetime, timezone
from pathlib import Path

TEST_DIR = Path(__file__).resolve().parent
sys.path[:0] = [str(TEST_DIR), str(TEST_DIR.parent / "Cli")]

import bench as bench_module  # noqa: E402  (loads host.env, sets MAGNETAR_HOME)
from cluster import ClusterError  # noqa: E402
from scenarios_ai import _post_json  # noqa: E402
from scenarios_offline import _offline_row, _put_config  # noqa: E402
from scenarios_pb_worker import (
    CONFIG,
    MODE,
    NODES,
    ON,
    handover,
    partition_of,
    state,
)  # noqa: E402
from scenarios_planet import start_standalone  # noqa: E402
from scenarios_wa import _founder  # noqa: E402

PREFIX = "pbw-off-"
ARGUMENT = "se2383-arg"
HOLD_SECONDS = 15
SCRIPT = """
int n, c, s, r = -1;
public Program() {
  var p = Storage.Split(';');
  if (p.Length == 3) { int.TryParse(p[0], out n); int.TryParse(p[1], out c); int.TryParse(p[2], out s); r = n; }
  c++;
  Runtime.UpdateFrequency = UpdateFrequency.FREQ;
}
public void Save() { s++; Storage = n + ";" + c + ";" + s; }
public void Main(string argument, UpdateType t) {
  n++;
  AGAIN
  Echo("n=" + n + ";c=" + c + ";s=" + s + ";r=" + r + ";t=" + (int)t);
}
"""
PROBES = {
    "u1": ("Update1", ""),
    "u10": ("Update10", ""),
    "u100": ("Update100", ""),
    "once": ("Once", "Runtime.UpdateFrequency = UpdateFrequency.Once;"),
    "disabled": ("Update10", ""),
}
ENABLED = [PREFIX + key for key in PROBES if key != "disabled"]
FAST_OFFLINE = {
    "offline.graceSeconds": "3",
    "offline.minOnlineSeconds": "0",
    "offline.settleFrames": "0",
    "offline.quietMeters": "0",
    "offline.wakeMeters": "0",
    "offline.leadSeconds": "0",
    "offline.observeSeconds": "8",
    "offline.retrySeconds": "5",
    "offline.rewakeHoldSeconds": "0",
}
ECHO = re.compile(r"n=(\d+);c=(\d+);s=(\d+);r=(-?\d+)")


def specs() -> list[dict]:
    return [
        {
            "name": PREFIX + key,
            "program": SCRIPT.replace("FREQ", frequency).replace("AGAIN", again),
            "enabled": key != "disabled",
            "argument": ARGUMENT,
            "customData": "se2383-cd-" + key,
        }
        for key, (frequency, again) in PROBES.items()
    ]


def spawn(bench, node: str, owner: int) -> int:
    body = {
        "name": "pbw-off-station",
        "owner": owner,
        "lateral": 3000.0,
        "length": 16,
        "pbs": specs(),
    }
    # The node's list of player positions can be empty for a moment, and the station is placed from it
    deadline = time.time() + 30
    while True:
        status, answer = _post_json(bench, node, "/pb-test-spawn", body, timeout=120)
        if status == 200:
            return answer["grid"]
        if "No cluster player position" not in str(answer) or time.time() > deadline:
            raise ClusterError(f"spawn on {node}: {status} {answer}")
        time.sleep(1)


def probes(bench) -> dict[str, dict]:
    """name -> the PB's state and its echoed counters, on whichever node holds it"""
    found = {}
    for node in NODES:
        for pb in state(bench, node)["pbs"]:
            if pb["name"].startswith(PREFIX):
                echo = ECHO.search(pb.get("info") or "")
                counters = dict(zip("ncsr", map(int, echo.groups()))) if echo else {}
                found[pb["name"]] = pb | counters | {"node": node}
    return found


def summary(pbs: dict) -> dict:
    keys = ("node", "n", "c", "s", "r", "enabled", "frequency", "termination")
    return {name: {k: pb.get(k) for k in keys} for name, pb in sorted(pbs.items())}


def set_offline(bench, enabled: bool, compensate: bool = True) -> None:
    values = FAST_OFFLINE | {
        "offline.enabled": str(enabled).lower(),
        "offline.compensate": str(compensate).lower(),
    }
    for node in NODES:
        _put_config(bench, node, values if enabled else {"offline.enabled": "false"})


def cycle(bench, label: str, grid: int, compensate: bool) -> dict:
    """One offline/online round trip; returns the numbers"""
    source, partition = partition_of(bench, grid)
    target = next(node for node in NODES if node != source)
    before = probes(bench)
    print(f"[{label}] before on {source}: {json.dumps(summary(before))}", flush=True)
    bench.check(
        f"{label}: every enabled probe runs before",
        all(before.get(n, {}).get("n", 0) > 0 for n in ENABLED),
        json.dumps(summary(before)),
    )

    # Until the partition is offline: the last count seen of each probe
    last = {name: pb.get("n", 0) for name, pb in before.items()}
    set_offline(bench, True, compensate)
    asked = time.monotonic()
    went = None
    while time.monotonic() - asked < 120:
        now = probes(bench)
        for name, pb in now.items():
            last[name] = max(last.get(name, 0), pb.get("n", 0))
        if not now and _offline_row(bench, partition):
            went = time.monotonic() - asked
            break
        time.sleep(0.3)
    set_offline(bench, False)
    bench.check(
        f"{label}: the partition went offline",
        went is not None,
        f"partition {partition}",
    )
    if went is None:
        raise ClusterError(f"{label}: partition {partition} did not go offline")
    print(
        f"[{label}] offline {went:.1f} s after the switch, last runs seen {json.dumps(last)}",
        flush=True,
    )

    # Offline: no node holds a probe, so nothing runs
    during = []
    hold = time.monotonic()
    while time.monotonic() - hold < HOLD_SECONDS:
        during.append(len(probes(bench)))
        time.sleep(1)
    bench.check(
        f"{label}: no probe on any node while offline ({HOLD_SECONDS} s)",
        not any(during),
        str(during),
    )

    # Wake on the other node, the way a player's demand does: asked again every 10 s until it is back
    def resumed(pbs: dict) -> bool:
        return all(
            pbs.get(n, {}).get("c", 0) > before.get(n, {}).get("c", 0)
            and pbs[n]["n"] > pbs[n]["r"]
            for n in ENABLED
        )

    woke = time.monotonic()
    requested = -10.0
    after = {}
    while time.monotonic() - woke < 180:
        if time.monotonic() - requested >= 10:
            requested = time.monotonic()
            try:
                bench.cluster.post(
                    f"/registry/partitions/offline/load?partition={partition}&node={target}&reason=se-2383"
                )
            except ClusterError as error:
                print(f"[{label}] load request: {error}", flush=True)
        after = probes(bench)
        if resumed(after):
            break
        time.sleep(0.3)
    back = time.monotonic() - woke
    bench.check(
        f"{label}: every enabled probe runs again by itself after the wake",
        resumed(after),
        json.dumps(summary(after)),
    )
    print(f"[{label}] running again {back:.1f} s after the wake request", flush=True)
    time.sleep(5)
    after = probes(bench)
    print(f"[{label}] after on {target}: {json.dumps(summary(after))}", flush=True)
    bench.record(
        label,
        {
            "before": before,
            "lastSeen": last,
            "during": during,
            "after": after,
            "offlineSeconds": went,
            "resumeSeconds": back,
            "source": source,
            "target": target,
        },
    )

    for name in ENABLED:
        b, a = before.get(name, {}), after.get(name, {})
        bench.check(
            f"{label}: {name} constructed once on wake (c {b.get('c')} -> {a.get('c')})",
            a.get("c") == (b.get("c") or 0) + 1,
        )
        bench.check(
            f"{label}: {name} restored its last run (r {a.get('r')} >= last seen {last.get(name)})",
            a.get("r", -1) >= last.get(name, 0),
        )
        bench.check(
            f"{label}: {name} keeps running ({a.get('n')} > r {a.get('r')})",
            a.get("n", 0) > a.get("r", 0),
        )
        # A Once loop reads None between its run and the re-arm in Main; its runs after the wake show it re-armed
        wanted = PROBES[name[len(PREFIX) :]][0]
        seen = a.get("frequency")
        bench.check(
            f"{label}: {name} UpdateFrequency {wanted} set again by the constructor",
            seen == wanted or (wanted == "Once" and seen == "None"),
            f"{b.get('frequency')} -> {seen}",
        )
    for name, b in before.items():
        a = after.get(name, {})
        kept = [
            (x.get("enabled"), x.get("argument"), x.get("customData")) for x in (b, a)
        ]
        bench.check(
            f"{label}: {name} keeps enabled, argument and custom data",
            kept[0] == kept[1],
            json.dumps(kept),
        )
    disabled = after.get(PREFIX + "disabled", {})
    # Vanilla constructs a disabled PB's program too (see the reference), it only never runs Main
    bench.check(
        f"{label}: the disabled probe stays disabled and never ran",
        disabled.get("enabled") is False and "n" not in disabled,
        json.dumps(summary({"d": disabled})),
    )
    bench.check(
        f"{label}: woken on {target}",
        bool(after) and all(pb["node"] == target for pb in after.values()),
        json.dumps(summary(after)),
    )
    scheduler = bench.cluster.node(target, "/pb-test-scheduler", timeout=60)
    bench.record(f"{label}-scheduler", scheduler)
    if ON:
        # The counters reset once a minute; the woken scripts are the only ones running on the target
        bench.check(
            f"{label}: the woken scripts run through the parallel phase on {target}",
            scheduler.get("parallel") is True
            and (scheduler.get("parallelRuns") or 0) > 0,
            json.dumps(scheduler),
        )
    return {
        "compensate": compensate,
        "partition": partition,
        "from": source,
        "to": target,
        "offlineAfterSeconds": round(went, 1),
        "resumedAfterSeconds": round(back, 1),
        "performanceParallelPhase": scheduler.get("parallel"),
        "parallelRuns": scheduler.get("parallelRuns"),
        "runs": {
            name: {
                "before": before.get(name, {}).get("n"),
                "lastSeen": last.get(name),
                "during": 0,
                "restored": after.get(name, {}).get("r"),
                "after": after.get(name, {}).get("n"),
                "constructed": [
                    before.get(name, {}).get("c"),
                    after.get(name, {}).get("c"),
                ],
                "saves": [before.get(name, {}).get("s"), after.get(name, {}).get("s")],
            }
            for name in ENABLED
        },
    }


def handover_record(bench, grid: int) -> dict:
    """SE-856 for the record: the same PBs across a clientless handover"""
    before = probes(bench)
    target, seconds = handover(bench, grid)
    time.sleep(5)
    after = probes(bench)
    rows = {
        name: {
            "n": [before[name].get("n"), after.get(name, {}).get("n")],
            "c": [before[name].get("c"), after.get(name, {}).get("c")],
            "r": after.get(name, {}).get("r"),
            "frequency": after.get(name, {}).get("frequency"),
        }
        for name in before
    }
    resumed = all(
        after.get(name, {}).get("n", 0) > (before[name].get("n") or 0)
        and after.get(name, {}).get("r", -1) >= (before[name].get("n") or 0)
        for name in ENABLED
    )
    return {
        "target": target,
        "seconds": round(seconds, 1),
        "resumed": resumed,
        "probes": rows,
    }


def sector_pbs(path: Path) -> dict[str, dict]:
    """The probes in a stock server's saved sector, with their saved fields"""
    found = {}
    for block in ET.parse(path).getroot().iter("MyObjectBuilder_CubeBlock"):
        name = block.findtext("CustomName") or ""
        if not name.startswith(PREFIX):
            continue
        storage = block.findtext("Storage") or ""
        parts = storage.split(";")
        counters = dict(zip("ncs", map(int, parts))) if len(parts) == 3 else {}
        found[name] = counters | {
            "storage": storage,
            "enabled": block.findtext("Enabled"),
            "argument": block.findtext("DefaultRunArgument"),
            # Vanilla keeps custom data in the block's mod storage component
            "customData": next(
                (
                    e.text
                    for e in block.iter("Value")
                    if (e.text or "").startswith("se2383-cd-")
                ),
                None,
            ),
        }
    return found


def stock_save(bench, world: Path, name: str, seconds: float) -> tuple[Path, dict]:
    """Run ``world`` on a stock server for ``seconds`` and save it through the vanilla Remote API: the saved world"""
    server = start_standalone(
        bench, world, name=name, ready=("Session loaded", "Game ready")
    )
    try:
        time.sleep(seconds)
        saved_dir = server.data / "Saves" / world.name
        saved_file = saved_dir / "SANDBOX_0_0_0_.sbs"
        requested = time.time()
        server.remote_call("PATCH", "/v1/session")
        deadline = time.time() + 120
        while not (saved_file.is_file() and saved_file.stat().st_mtime >= requested):
            if time.time() > deadline:
                raise ClusterError(f"{name}: no save at {saved_file}")
            time.sleep(1)
        time.sleep(3)
        copy = bench.run_root / f"{name}-saved" / world.name
        shutil.rmtree(copy.parent, ignore_errors=True)
        shutil.copytree(saved_dir, copy)
        return copy, sector_pbs(copy / "SANDBOX_0_0_0_.sbs")
    finally:
        server.stop()


def reference(bench, node: str) -> dict:
    """The same station on a stock dedicated server: start, save, reload, save"""
    status, answer = _post_json(
        bench,
        node,
        "/pb-test-builder",
        {"name": "pbw-ref", "owner": 0, "lateral": 0, "length": 16, "pbs": specs()},
    )
    if status != 200:
        raise ClusterError(f"/pb-test-builder: {status} {answer}")
    grid = re.sub(r"^﻿?<\?xml[^>]*>\s*", "", answer["xml"])
    grid = re.sub(
        r"^<MyObjectBuilder_CubeGrid[^>]*>",
        '<MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_CubeGrid">',
        grid,
    )
    grid = grid.replace("</MyObjectBuilder_CubeGrid>", "</MyObjectBuilder_EntityBase>")
    world = bench.run_root / "pb-reference" / "PbReference"
    shutil.rmtree(world.parent, ignore_errors=True)
    shutil.copytree(bench.cluster.config.world_template, world)
    (world / "SANDBOX_0_0_0_.sbsB5").unlink(missing_ok=True)
    sector = world / "SANDBOX_0_0_0_.sbs"
    text = sector.read_text(encoding="utf-8-sig")
    if "</SectorObjects>" not in text:
        raise ClusterError("the reference world has no SectorObjects")
    sector.write_text(
        text.replace("</SectorObjects>", grid + "\n</SectorObjects>", 1),
        encoding="utf-8",
    )

    first_world, first = stock_save(bench, world, "pbref-1", 30)
    _, second = stock_save(bench, first_world, "pbref-2", 30)
    rows = {
        name: {"first": first.get(name), "second": second.get(name)}
        for name in sorted(set(first) | set(second))
    }
    print("[reference] " + json.dumps(rows), flush=True)
    bench.check(
        "reference: every probe in both stock saves",
        len(first) == len(second) == len(PROBES),
        json.dumps(rows),
    )
    for name in ENABLED:
        a, b = first.get(name) or {}, second.get(name) or {}
        bench.check(
            f"reference: {name} ran, was constructed again on reload and ran on",
            a.get("n", 0) > 0
            and b.get("c") == a.get("c", 0) + 1
            and b.get("n", 0) > a.get("n", 0),
            json.dumps([a, b]),
        )
    for name in rows:
        a, b = first.get(name) or {}, second.get(name) or {}
        bench.check(
            f"reference: {name} keeps enabled, argument and custom data",
            all(a.get(k) == b.get(k) for k in ("enabled", "argument", "customData")),
            json.dumps([a, b]),
        )
    disabled = [
        first.get(PREFIX + "disabled") or {},
        second.get(PREFIX + "disabled") or {},
    ]
    bench.check(
        "reference: the disabled probe is constructed on each load and never runs",
        [d.get("n") for d in disabled] == [0, 0]
        and [d.get("c") for d in disabled] == [1, 2],
        json.dumps(disabled),
    )
    return rows


def performance_config(bench) -> None:
    """PB_WORKER=on (the default) gives every role the Performance plugin's parallel PB phase, as scenarios_pb_worker"""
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
            f"{node}: the Performance plugin's parallel PB phase is {MODE}",
            scheduler.get("parallel") is ON,
            json.dumps(scheduler),
        )
    # The founder pauses the automatic loop, and the gateway admits an offline offer only on that loop's fresh reports
    bench.cluster.post("/automatic/resume")
    set_offline(bench, False)
    grid = spawn(bench, "node-1", ctx.binding_identity)
    deadline = time.time() + 120
    while not all((probes(bench).get(n) or {}).get("n", 0) > 0 for n in ENABLED):
        if time.time() > deadline:
            raise ClusterError(
                f"the probes did not start: {json.dumps(summary(probes(bench)))}"
            )
        time.sleep(1)
    time.sleep(10)
    results = {
        "grid": grid,
        "cycles": [
            cycle(bench, "compensate-on", grid, True),
            cycle(bench, "compensate-off", grid, False),
        ],
    }
    bench.cluster.post("/automatic/pause")
    results["handover"] = handover_record(bench, grid)
    print("[handover] " + json.dumps(results["handover"]), flush=True)
    results["reference"] = reference(bench, "node-1")
    bench.record("se2383-summary", results)
    print("[summary] " + json.dumps(results, indent=1), flush=True)


def main() -> int:
    label = datetime.now(timezone.utc).strftime(f"%Y%m%d-%H%M%SZ-pb-offline-{MODE}")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-PB-OFFLINE",
        "SE-2383: a running PB resumes after its partition goes offline and comes back",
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
