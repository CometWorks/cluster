"""SE-2835: what a handover of a large grid costs the game threads of the two nodes, with the staged builds in serial
mode (as before) or inside the Performance plugin's init gate (BackgroundGridInit + import.stageInitGate).

    HHB_PERFORMANCE=/path/Performance HHB_ARM=serial|gate python Test/grid_handover_hitch_scenario.py

HHB_PERFORMANCE is a local plugin folder (Performance.dll, its SixLabors.ImageSharp.dll and Performance.xml declaring
the hub id) with BackgroundGridInit, which replaces the hub's Performance on every role. The arm sets the option in
every process's Performance.cfg (it applies at startup) and import.stageInitGate on the nodes.

WA + 2 regular nodes, no client, automatic balancing paused. Each node gets a load of its own: HHB_LOAD_SHIPS vanilla
cargo ships rewritten as blueprints, in a partition far from the rest, so the entity update has work to do in parallel.
Then the vanilla Pirate Base (12k blocks, LegacyContent, a static grid) is spawned on node-1 and its partition is
handed over clientless node-1 -> node-2 -> node-1, HHB_ROUNDS times. Every game-thread frame over 1 ms is recorded
(hitch.thresholdMs=1). For each handover the rig prints the target's and the source's frames in the handover window:
the longest, the mean, the time over 16.7 ms, the activation frames, and the target's staging wall time from its
handover_import line. A quiet window on each node before the first handover gives the frame time under the load
alone. Results also go to the bench's result folder.

HHB_STAGE_GATE=0 runs against a cluster without import.stageInitGate (before SE-2835): the arm then sets only
BackgroundGridInit. HHB_SPAWN=parallel spawns the base through MyEntities.CreateFromObjectBuilderParallel, as the cube
builder and mods do, so BackgroundGridInit builds it when on; the rig then also reports node-1's frames from the spawn
until the base is in a partition. Each node's exception lines over the run are counted either way.
"""

from __future__ import annotations

import json
import os
import re
import statistics
import sys
import threading
import time
from datetime import datetime, timezone
from pathlib import Path
from urllib.parse import quote

TEST_DIR = Path(__file__).resolve().parent
sys.path[:0] = [str(TEST_DIR), str(TEST_DIR.parent / "Cli")]

PERFORMANCE = os.environ.get("HHB_PERFORMANCE")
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
from bench import HOST  # noqa: E402
from cluster import ClusterError, wait_until  # noqa: E402
from scenarios_core import _handover_url, _lines  # noqa: E402

ARM = os.environ.get("HHB_ARM", "gate")
STAGE_GATE = os.environ.get("HHB_STAGE_GATE", "1") != "0"
SPAWN_PARALLEL = os.environ.get("HHB_SPAWN", "add") == "parallel"
ROUNDS = int(os.environ.get("HHB_ROUNDS", "3"))
LOAD_SHIPS = int(os.environ.get("HHB_LOAD_SHIPS", "24"))
QUIET = float(os.environ.get("HHB_QUIET_SECONDS", "10"))
SETTLE = float(os.environ.get("HHB_SETTLE_SECONDS", "15"))
PREFAB = os.environ.get("HHB_PREFAB", "LegacyContent/Pirate_Base_Large_mk.2")
SHIPS = [
    "CargoShips/C30_Military_Escort",
    "CargoShips/C22_Trade_Merchant",
    "CargoShips/C23_Trade_SolarBarge",
    "CargoShips/C40_Pirate_Vulture",
    "CargoShips/C00_Builder_Hauler",
]
NODES = ("node-1", "node-2")
BIG_AT = (1_400_000.0, 0.0, 0.0)
LOAD_AT = {"node-1": (-1_400_000.0, 0.0, 0.0), "node-2": (0.0, 1_400_000.0, 0.0)}
BUDGET_MS = 1000 / 60

CONFIG = """<?xml version="1.0" encoding="utf-8"?>
<PerformanceConfig>
  <BackgroundGridInit>{on}</BackgroundGridInit>
</PerformanceConfig>
"""


def blueprint(bench, prefab: str) -> Path:
    """A vanilla prefab rewritten as a ship blueprint, for /blueprint-test-spawn."""
    text = (HOST.server / "Content/Data/Prefabs" / f"{prefab}.sbc").read_text(
        encoding="utf-8-sig"
    )
    for old, new in (
        ("<Prefabs>", "<ShipBlueprints>"),
        ("</Prefabs>", "</ShipBlueprints>"),
        ("<Prefab ", "<ShipBlueprint "),
        ("<Prefab>", "<ShipBlueprint>"),
        ("</Prefab>", "</ShipBlueprint>"),
        ("MyObjectBuilder_PrefabDefinition", "MyObjectBuilder_ShipBlueprintDefinition"),
    ):
        text = text.replace(old, new)
    # The pirate base's update trigger deletes the grid while no player is within its range
    text = re.sub(
        r"\s*<ComponentData>\s*<TypeId>MyUpdateTriggerComponent</TypeId>.*?</ComponentData>",
        "",
        text,
        flags=re.S,
    )
    path = bench.cluster.config.root / f"se2835-{Path(prefab).name}.sbc"
    path.write_text(text, encoding="utf-8")
    return path


def spawn(
    bench,
    node: str,
    path: Path,
    at: tuple[float, float, float],
    static: bool,
    parallel: bool = False,
) -> dict:
    x, y, z = at
    return bench.cluster.node(
        node,
        f"/blueprint-test-spawn?path={quote(str(path))}&x={x}&y={y}&z={z}"
        f"&static={str(static).lower()}&parallel={str(parallel).lower()}",
        "POST",
        timeout=300,
    )


def where(bench, grid: int) -> tuple[str, int] | None:
    for node in NODES:
        partition = bench.cluster.node(node, f"/partition-of?entity={grid}").get(
            "partition"
        )
        if partition:
            return node, int(partition)
    return None


class Frames:
    """Polls every node's hitch ring (512 frames, under 9 s at 60 fps) every 2 s, so no frame of a window is lost."""

    def __init__(self, bench):
        self.bench = bench
        self.seen = {node: {} for node in NODES}
        self.stop = threading.Event()
        self.thread = threading.Thread(target=self.poll, daemon=True)
        self.thread.start()

    def poll(self) -> None:
        while not self.stop.wait(2):
            self.fetch()

    def fetch(self) -> None:
        for node in NODES:
            try:
                rows = self.bench.cluster.node(node, "/hitches", timeout=10)["hitches"]
            except ClusterError:
                continue
            for row in rows:
                at = datetime.fromisoformat(str(row["Utc"]).replace("Z", "+00:00"))
                if at.tzinfo is None:
                    at = at.replace(tzinfo=timezone.utc)
                self.seen[node][(at, row["Ms"])] = row | {"at": at}

    def window(self, node: str, start: datetime, end: datetime) -> list[dict]:
        self.fetch()
        return [row for row in self.seen[node].values() if start <= row["at"] <= end]


def summary(rows: list[dict], seconds: float) -> dict:
    ms = [float(r["Ms"]) for r in rows]
    activate = [
        float(r["Ms"])
        for r in rows
        if str(r.get("Phase") or "").startswith("import_activate")
    ]
    other = [
        float(r["Ms"])
        for r in rows
        if not str(r.get("Phase") or "").startswith("import")
    ]
    return {
        "frames": len(ms),
        "maxMs": round(max(ms), 1) if ms else 0,
        "meanMs": round(statistics.fmean(ms), 2) if ms else 0,
        "overBudgetMs": round(sum(max(0.0, m - BUDGET_MS) for m in ms), 1),
        "activateFrames": len(activate),
        "activateMaxMs": round(max(activate), 1) if activate else 0,
        "otherMeanMs": round(statistics.fmean(other), 2) if other else 0,
        "otherMaxMs": round(max(other), 1) if other else 0,
        "seconds": round(seconds, 1),
    }


def number(line: str, key: str) -> str | None:
    match = re.search(rf"\b{key}=(\"[^\"]*\"|\S+)", line)
    return match.group(1).strip('"') if match else None


def run(bench) -> None:
    on = "true" if ARM == "gate" else "false"
    prepare = bench.cluster.prepare

    def with_config(*args, **kwargs):
        prepare(*args, **kwargs)
        for process in (*NODES, "wa-1"):
            folder = bench.run_root / f"{process}-data"
            folder.mkdir(parents=True, exist_ok=True)
            (folder / "Performance.cfg").write_text(
                CONFIG.format(on=on), encoding="utf-8"
            )

    bench.cluster.prepare = with_config
    bench.start_cluster()
    bench.cluster.post("/automatic/pause")
    exceptions = {node: len(_lines(bench, node, "Exception")) for node in NODES}
    # Far grids with nobody near would go offline at once
    config = {"offline.enabled": "false", "hitch.thresholdMs": "1"}
    if STAGE_GATE:
        config["import.stageInitGate"] = on
    bench.cluster.handover_config(config)
    for node in NODES if STAGE_GATE else ():
        wait_until(
            lambda n=node: bench.cluster.node(n, "/config")["values"].get(
                "import.stageInitGate"
            )
            == on
            or None,
            60,
            f"{node} has the arm's config",
        )

    ships = [blueprint(bench, ship) for ship in SHIPS]
    for node in NODES:
        x, y, z = LOAD_AT[node]
        for index in range(LOAD_SHIPS):
            spawn(
                bench,
                node,
                ships[index % len(ships)],
                (x + (index % 6) * 120, y + (index // 6) * 120, z),
                False,
            )
    path = blueprint(bench, PREFAB)
    collector = Frames(bench)
    time.sleep(SETTLE)
    start = datetime.now(timezone.utc)
    base = spawn(bench, "node-1", path, BIG_AT, True, SPAWN_PARALLEL)
    grid = int(base["grids"][0])
    bench.record("base", base)
    home = wait_until(
        lambda: (where(bench, grid) or (None,))[0] == "node-1" and where(bench, grid),
        120,
        "the base in a node-1 partition",
    )
    end = datetime.now(timezone.utc)
    spawned = summary(
        collector.window("node-1", start, end), (end - start).total_seconds()
    )
    bench.record("spawn", spawned)
    print(f"[spawn] {json.dumps(spawned)}", flush=True)
    partition = home[1]
    time.sleep(SETTLE)

    quiet = {}
    start = datetime.now(timezone.utc)
    time.sleep(QUIET)
    for node in NODES:
        quiet[node] = summary(
            collector.window(node, start, datetime.now(timezone.utc)), QUIET
        )
    bench.record("quiet", quiet)
    print(f"[quiet] {json.dumps(quiet)}", flush=True)

    rows = []
    source, target = "node-1", "node-2"
    for leg in range(2 * ROUNDS):
        imports_before = len(
            _lines(bench, target, rf"handover_import .*partition={partition} ")
        )
        start = datetime.now(timezone.utc)
        began = time.monotonic()
        bench.cluster.post(
            _handover_url(
                bench, partition, clientless=True, source=source, target=target
            ),
            timeout=600,
        )
        wait_until(
            lambda: (where(bench, grid) or (None,))[0] == target or None,
            120,
            f"the base on {target}",
        )
        route = time.monotonic() - began
        time.sleep(3)
        end = datetime.now(timezone.utc)
        seconds = (end - start).total_seconds()
        imports = _lines(bench, target, rf"handover_import .*partition={partition} ")[
            imports_before:
        ]
        line = imports[-1] if imports else ""
        row = {
            "leg": leg + 1,
            "from": source,
            "to": target,
            "routeSeconds": round(route, 1),
            "stageInitGate": number(line, "stageInitGate"),
            "stageWallMs": number(line, "stageWallMs"),
            "stageInitMsMax": number(line, "stageInitMsMax"),
            "activateSlices": number(line, "activateSlices"),
            "target": summary(collector.window(target, start, end), seconds),
            "source": summary(collector.window(source, start, end), seconds),
        }
        rows.append(row)
        print(f"[leg {leg + 1}] {json.dumps(row)}", flush=True)
        source, target = target, source
        time.sleep(SETTLE)

    collector.stop.set()
    bench.record("legs", rows)
    bench.check(
        "every handover arrived and logged its handover_import line",
        all(r["stageWallMs"] for r in rows),
        json.dumps(rows)[:600],
    )
    gated = {r["stageInitGate"] for r in rows}
    if STAGE_GATE:
        bench.check(
            f"the staged builds ran in the {ARM} arm's mode",
            gated == ({"on"} if ARM == "gate" else {"off"}),
            json.dumps(sorted(map(str, gated))),
        )
    exceptions = {
        node: _lines(bench, node, "Exception")[exceptions[node] :] for node in NODES
    }
    bench.record("exceptions", exceptions)
    for node, lines in exceptions.items():
        print(f"[exceptions] {node} {len(lines)}", flush=True)
        for line in lines[:20]:
            print(f"[exception] {node} {line[:300]}", flush=True)
    later = rows[2:] or rows  # the first leg each way pays the JIT
    table = {
        "arm": ARM,
        "spawnMaxMs": spawned["maxMs"],
        "spawnOverBudgetMs": spawned["overBudgetMs"],
        "exceptions": sum(len(lines) for lines in exceptions.values()),
        "quietMeanMs": {n: quiet[n]["meanMs"] for n in NODES},
        "targetMaxMs": statistics.median(r["target"]["maxMs"] for r in later),
        "targetActivateMaxMs": statistics.median(
            r["target"]["activateMaxMs"] for r in later
        ),
        "targetOtherMeanMs": statistics.median(
            r["target"]["otherMeanMs"] for r in later
        ),
        "targetOtherMaxMs": statistics.median(r["target"]["otherMaxMs"] for r in later),
        "targetOverBudgetMs": statistics.median(
            r["target"]["overBudgetMs"] for r in later
        ),
        "sourceMaxMs": statistics.median(r["source"]["maxMs"] for r in later),
        "stageWallMs": statistics.median(
            float(r["stageWallMs"]) for r in later if r["stageWallMs"]
        ),
    }
    bench.record("summary", table)
    print(f"[summary] {json.dumps(table)}", flush=True)
    bench.exercised(**{k: v for k, v in table.items() if not isinstance(v, dict)})


def main() -> int:
    label = datetime.now(timezone.utc).strftime(
        f"%Y%m%d-%H%M%SZ-grid-handover-hitch-{ARM}"
    )
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P3-HND-HITCH",
        "SE-2835: game-thread frames of a 12k-block grid handover, staged builds serial or in the init gate",
        "3",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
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
