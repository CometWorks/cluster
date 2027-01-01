"""SE-3435: recording a base with thousands of conveyor blocks for its absence must not freeze the node.

    python Test/offline_capture_scenario.py [--limit SECONDS] [--longest SECONDS]

WA + node-1 + node-2, no client. A made-up base of two blocks of conveyors with air vents, one-way sorters between them, and
refineries, reactors and batteries is unloaded from node-1 and loaded on node-2 with the accounting clock 2 h ahead. Then it is
unloaded and loaded the other way, and the cluster is stopped normally with the base loaded and started again. The game
threads may not stand still for longer than --longest. With --limit the recording is cut off by OfflineRecordingMaxSeconds
instead: the base comes back whole and gets nothing for its absence.
"""

import argparse
import json
import shutil
import sys
import threading
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from flip_scenario import CONFIG, N1, N2, node, row

FRAMES_AN_HOUR = 225000
HOURS = 2


class Stall(threading.Thread):
    """The longest time that a node's game thread did not answer."""

    def __init__(self, bench, name: str):
        super().__init__(daemon=True)
        self.bench, self.node, self.longest = bench, name, 0.0
        self.ended = threading.Event()

    def run(self) -> None:
        while not self.ended.wait(0.05):
            at = time.time()
            try:
                node(self.bench, self.node, "/factory-state?grid=1", timeout=600)
            except Exception:  # noqa: BLE001 - counts as no answer
                pass
            self.longest = max(self.longest, time.time() - at)

    def end(self) -> float:
        self.ended.set()
        self.join()
        return round(self.longest, 2)


def scenario(bench, limit: float | None, longest: float) -> None:
    c = bench.cluster
    world = bench.run_root.parent / f"{bench.run_root.name}-templates" / "survival"
    shutil.rmtree(world, ignore_errors=True)
    shutil.copytree(bench_module.HOST.package / "examples/Cluster-Simple", world)
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        text = (world / name).read_text()
        (world / name).write_text(text.replace("<GameMode>Creative<", "<GameMode>Survival<"))
    c.config.world_template = world
    c.kill()
    c.prepare(wipe=True)
    for name in (N1, N2) if limit else ():
        folder = bench.run_root / f"{name}-data"
        folder.mkdir(exist_ok=True)
        (folder / "Concealment.cfg").write_text(
            f"<Settings><OfflineRecordingMaxSeconds>{limit}</OfflineRecordingMaxSeconds></Settings>"
        )
    c.start([N1, N2, "wa-1"])
    c.wait_ready(nodes=[N1, N2, "wa-1"])
    c.handover_config(CONFIG)
    time.sleep(45)  # a node that has just started credits nothing (SE-3156)
    for seed in range(1, 13):
        small = seed % 2 == 1
        mix = node(
            bench,
            N1,
            f"/conveyor-mix?x={2000 * seed}&y=-300000&z=0&seed={seed}&size={1 if small else 2}",
            "POST",
        )
        time.sleep(6)  # power, and the game's own conveyor update
        same = node(bench, N1, f"/conveyor-compare?grid={mix['grid']}&seed={seed}&count=20000")
        bench.check(
            f"random {'small' if small else 'large'} grid {seed}: the same answers as the game's search",
            same["wrong"] == same["circuitsWrong"] == 0
            and min(same[k] for k in ("yes", "oneWay", "byItem", "byOwner")) > 0
            and (not small or same["smallLines"] > 0),
            json.dumps(same),
        )
    made = node(bench, N1, "/conveyor-spawn?x=0&y=300000&z=0", "POST")
    print("  base", json.dumps({k: v for k, v in made.items() if k != "grid"}), flush=True)
    unit = made["grid"]
    time.sleep(3)
    try:
        c.post(f"/registry/units/create?unit={unit}&node={N1}")
    except Exception as exception:  # noqa: BLE001 - the unit pass was faster
        if "already has an owner row" not in str(exception):
            raise
    wait_until(lambda: row(bench, unit)["Owner"]["Node"] == N1, 60, "node-1 owns the base")
    time.sleep(20)

    def state(name: str) -> dict:
        return node(bench, name, f"/factory-state?grid={unit}")

    def lines(name: str, size: int, text: str) -> list[str]:
        log = (bench.run_root / f"{name}.log").read_bytes()[size:].decode(errors="replace")
        return [x for x in log.splitlines() if text in x]

    def size(name: str) -> int:
        return (bench.run_root / f"{name}.log").stat().st_size

    def credited(label: str, target: str, at: int, before: dict) -> None:
        after = state(target)
        bench.check(
            f"{label}: all blocks are back",
            [after[k] for k in ("blocks", "fat", "physics")]
            == [before[k] for k in ("blocks", "fat", "physics")],
            [after["blocks"], after["fat"]],
        )
        found = lines(target, at, "offline compensation {")
        ore = "MyObjectBuilder_Ore/Cobalt"
        used = round(before["items"].get(ore, 0) - after["items"].get(ore, 0))
        if limit:
            bench.check(f"{label}: nothing was credited", not found, [len(found), used])
            return
        bench.check(f"{label}: one group was credited", len(found) == 1, len(found))
        result = json.loads(found[0][found[0].index("{") :])
        due = -float(result["ItemDelta"].get("Ore/Cobalt", result["ItemDelta"].get(ore, 0)))
        bench.check(
            f"{label}: the refineries worked through the absence",
            0 < due <= used + 1,
            [round(due), used, result["Frames"]],
        )

    shift = 0

    def away(label: str, source: str, target: str) -> None:
        nonlocal shift
        before, at, goal = state(source), size(source), size(target)
        stall, began = Stall(bench, source), time.time()
        stall.start()
        c.post(f"/registry/units/unload?unit={unit}")
        wait_until(lambda: row(bench, unit)["Offline"], 600, f"{label}: offline", 0.2)
        took, stood = round(time.time() - began, 1), stall.end()
        bench.check(
            f"{label}: the node goes on while it unloads", stood < longest, [stood, "of", took]
        )
        over = lines(source, at, "gets no offline credit")
        bench.check(
            f"{label}: the time limit {'ends' if limit else 'does not end'} the recording",
            len(over) == (1 if limit else 0),
            [x[-110:] for x in over],
        )
        shift += HOURS * FRAMES_AN_HOUR
        for name in (N1, N2):
            node(bench, name, f"/accounting-clock-shift?frames={shift}", "POST")
        c.post(f"/registry/units/load?unit={unit}&node={target}")
        wait_until(lambda: state(target).get("physics"), 300, f"{label}: loaded", 0.2)
        credited(label, target, goal, before)
        time.sleep(20)

    away("first absence", N1, N2)
    away("second absence", N2, N1)
    before, at = state(N1), size(N1)
    began = time.time()
    stopped = c.stop(grace=600)
    print(f"  stop: {stopped} in {time.time() - began:.1f} s", flush=True)
    bench.check(
        "the cluster stops normally", time.time() - began < 90, round(time.time() - began, 1)
    )
    print("  node-1 at the stop:", [x[-160:] for x in lines(N1, at, str(unit))][-6:], flush=True)
    c.start([N1, N2, "wa-1"])
    c.wait_ready(nodes=[N1, N2, "wa-1"])
    if row(bench, unit)["Offline"]:
        c.post(f"/registry/units/load?unit={unit}&node={N1}")

    def there() -> bool:
        name = row(bench, unit)["Owner"]["Node"]
        return bool(name) and bool(state(name).get("physics"))

    wait_until(there, 300, "the base is back after the restart", 1)
    after = state(row(bench, unit)["Owner"]["Node"])
    bench.check(
        "all blocks are back after the restart",
        [after[k] for k in ("blocks", "fat")] == [before[k] for k in ("blocks", "fat")],
        [after["blocks"], after["fat"]],
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--limit", type=float)
    parser.add_argument("--longest", type=float, default=2)
    args = parser.parse_args()

    def run(bench):
        scenario(bench, args.limit, args.longest)

    run.regular_nodes = 2
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime(
        "%Y%m%d-%H%M%SZ-capture"
    )
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run, "P2-OFFLINE-CAPTURE", "SE-3435: recording a large base is quick", "2", results
    )
    for item in outcome.checks:
        print(("PASS " if item.passed else "FAILED ") + f"{item.label} - {str(item.detail)[:500]}")
    print("PASS" if outcome.passed else f"FAIL {outcome.error or ''}")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
