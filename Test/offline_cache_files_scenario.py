"""SE-3157: a parked station gets its offline production on any node with the same mods (P2-OFFLINE-CACHE-FILES).

    python Test/offline_cache_files_scenario.py   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client, a survival world with one mod. unit.placement is off, so that only this script parks and
loads units. A station refines iron ore, and its use of ore is measured against the cluster's accounting clock.

  copy     the game saves a copy with the ending B5 next to a prefab's file once it has loaded it. The station is parked
           on node-1, node-2 starts with such a copy in its mod folder and loads the station: it is credited.
  changed  a file of node-1's mod changes, and node-1 starts anew: the station is skipped there, and the log names the mod
           files.
  old      the cluster stops while the station is parked on node-1, and its stored content hash is replaced by one of the
           format before SE-3157. Node-2 has other mod files and still credits it, because the two formats can't be
           compared.
  once     node-2 parks the station again and node-1 loads it: skipped, so the exception didn't outlive that one load.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import base64
import gzip
import json
import re
import sqlite3
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import ClusterHttpError, wait_until
from flip_scenario import restart
from scenarios_blocks import _identity
from scenarios_core import _lines
from scenarios_offline import _survival_template
from unit_lifecycle_scenario import N1, N2, node, rows, state

ORE = "MyObjectBuilder_Ore/Iron"
MOD = 9990031
#: How long the live rate is measured, and how long the station stays parked.
MEASURE_SECONDS = 20
PARKED_SECONDS = 30
OLD_HASH = "0123456789ABCDEF" * 4


def data_folder(bench, process: str):
    return bench.run_root / f"{process}-data" / "Mods" / f"{MOD}.sbm" / "Data"


def world(bench) -> None:
    """A survival world that lists the mod, staged in every process's own folder."""
    _survival_template(bench)
    item = (
        f'<ModItem FriendlyName="Cache files"><Name>{MOD}.sbm</Name><PublishedFileId>{MOD}</PublishedFileId>'
        "<PublishedServiceName>Steam</PublishedServiceName></ModItem>"
    )
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = bench.cluster.config.world_template / name
        text, count = re.subn(r"<Mods\s*/>", f"<Mods>{item}</Mods>", path.read_text(), count=1)
        if count != 1:
            raise AssertionError(f"{name}: no empty <Mods /> to replace")
        path.write_text(text)
    bench.cluster.kill()
    bench.cluster.prepare(wipe=True)
    for process in ("wa-1", N1, N2):
        folder = data_folder(bench, process)
        folder.mkdir(parents=True, exist_ok=True)
        # Not an .sbc file, so the game itself leaves it and its copy alone.
        (folder / "Prefab.txt").write_text("prefab")


def reading(bench, name: str, grid: int) -> dict | None:
    """The station's ore and the accounting clock's frame at that moment; None while the node doesn't simulate it."""
    if not state(bench, [grid], name)[grid].get("exists"):
        return None
    before = node(bench, name, "/offline-test-observed")["authorityFrame"]
    try:
        (row,) = node(bench, name, f"/offline-test-state?grid={grid}")
    except ClusterHttpError:
        if state(bench, [grid], name)[grid].get("exists"):
            raise
        return None  # parked since the question above
    after = node(bench, name, "/offline-test-observed")["authorityFrame"]
    ore = sum(
        float(item["amount"])
        for block in row["blocks"]
        for inventory in block["inventories"]
        for item in inventory["items"]
        if item["type"] == ORE
    )
    return {"ore": ore, "frame": (before + after) / 2}


def park(bench, unit: int, grid: int, name: str) -> dict:
    """Parks the unit and returns the last reading before it."""
    before = reading(bench, name, grid)
    bench.cluster.post(f"/registry/units/unload?unit={unit}")

    def parked():
        nonlocal before
        if rows(bench)[unit].get("Offline"):
            return True
        before = reading(bench, name, grid) or before
        return None

    wait_until(parked, 120, "the station is parked")
    return before


def load(bench, label: str, unit: int, grid: int, name: str, before: dict, rate: float, expect: bool) -> list[str]:
    """Loads the parked station on a node that has hashed its mods, and checks its credit. Returns the log's new lines."""
    time.sleep(PARKED_SECONDS)
    said = len(_lines(bench, name, "offline compensation"))
    bench.cluster.post(f"/registry/units/load?unit={unit}&node={name}")
    after = wait_until(lambda: reading(bench, name, grid), 90, f"the station is on {name}", 0.2)
    used = before["ore"] - after["ore"]
    share = used / (rate * (after["frame"] - before["frame"]))
    bench.check(
        f"{label}: the station has {'its' if expect else 'no'} offline production",
        0.9 <= share <= 1.1 if expect else share < 0.3,
        f"{used:.1f} ore, {share:.0%} of the live rate",
    )
    lines = _lines(bench, name, "offline compensation")[said:]
    return [line.split("offline compensation", 1)[1].strip()[:200] for line in lines]


def warm_up(bench, name: str) -> None:
    """The first unit a node loads only starts the hash of the mod files (SE-3156): a station of its own takes that."""
    grid = node(bench, name, "/shadow-test-spawn?x=200000&y=0&z=0&owner=0&pb=0&static=1&name=warm-up", "POST")["grid"]
    wait_until(lambda: state(bench, [grid], name)[grid]["unit"] in rows(bench), 60, "the warm-up station is a unit")
    park_any(bench, state(bench, [grid], name)[grid]["unit"])
    time.sleep(5)


def park_any(bench, unit: int) -> None:
    bench.cluster.post(f"/registry/units/unload?unit={unit}")
    wait_until(lambda: rows(bench)[unit].get("Offline"), 120, f"unit {unit} is parked")


def age_hash(bench, unit: int) -> int:
    """Gives the unit's stored profiles a content hash of the old format. The cluster is stopped."""
    db = sqlite3.connect(bench.cluster.config.root / "gateway-registry" / "registry.db")
    try:
        key, value = db.execute("select k, v from UnitSaves where k = ?", (str(unit),)).fetchone()
        save = json.loads(value)
        raw = base64.b64decode(save["Profiles"])
        packed = raw[:2] == b"\x1f\x8b"
        profiles = json.loads(gzip.decompress(raw) if packed else raw)
        for profile in profiles:
            profile["ContentHash"] = OLD_HASH
        raw = json.dumps(profiles).encode()
        save["Profiles"] = base64.b64encode(gzip.compress(raw) if packed else raw).decode()
        db.execute("update UnitSaves set v = ? where k = ?", (json.dumps(save).encode(), key))
        db.commit()
        db.execute("pragma wal_checkpoint(truncate)")
        return len(profiles)
    finally:
        db.close()


def run(bench) -> None:
    world(bench)
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    bench.cluster.handover_config({"unit.placement": "false", "offline.observeSeconds": "5"})
    owner = _identity(bench, "offline-cache-files")
    grid = node(bench, N1, f"/offline-test-owned-fixture?owner={owner}", "POST")["grid"]
    unit = wait_until(
        lambda: ((entry := state(bench, [grid])[grid])["unit"] in rows(bench) and entry["unit"]) or None,
        60,
        "the station is a unit",
    )
    time.sleep(10)
    start = reading(bench, N1, grid)
    time.sleep(MEASURE_SECONDS)
    end = reading(bench, N1, grid)
    rate = (start["ore"] - end["ore"]) / (end["frame"] - start["frame"])
    if not bench.check("the station refines ore", rate > 0, f"{rate:.5f} ore per clock frame"):
        return
    warm_up(bench, N1)

    # copy
    before = park(bench, unit, grid, N1)
    (data_folder(bench, N2) / "Prefab.txtB5").write_text("the game's copy")
    restart(bench, N2)
    warm_up(bench, N2)
    said = load(bench, "copy", unit, grid, N2, before, rate, True)
    bench.check("copy: no mismatch in the log", not any("mismatch" in line for line in said), str(said))

    # changed
    before = park(bench, unit, grid, N2)
    (data_folder(bench, N1) / "Prefab.txt").write_text("an update")
    restart(bench, N1)
    warm_up(bench, N1)
    said = load(bench, "changed", unit, grid, N1, before, rate, False)
    bench.check(
        "changed: the log names the mod files", any("content mismatch (mod files)" in line for line in said), str(said)
    )

    # old
    before = park(bench, unit, grid, N1)
    bench.check("the cluster stops cleanly", bench.cluster.stop(grace=240))
    bench.record("profiles with an old hash", age_hash(bench, unit))
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    bench.cluster.handover_config({"unit.placement": "false", "offline.observeSeconds": "5"})
    warm_up(bench, N1)
    warm_up(bench, N2)
    said = load(bench, "old", unit, grid, N2, before, rate, True)
    bench.check("old: the log says why", any("old format" in line for line in said), str(said))

    # once
    before = park(bench, unit, grid, N2)
    said = load(bench, "once", unit, grid, N1, before, rate, False)
    bench.check(
        "once: the next load is compared again", any("content mismatch (mod files)" in line for line in said), str(said)
    )


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-offline-cache-files")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    run.regular_nodes = 2
    outcome = bench_module.run_scenario(
        run,
        "P2-OFFLINE-CACHE-FILES",
        "SE-3157: a parked station gets its offline production on any node with the same mods",
        "2",
        results,
    )
    for item in outcome.checks:
        print(("ok     " if item.passed else "FAILED ") + item.label + (f" - {item.detail}" if item.detail else ""))
    print("PASS" if outcome.passed else f"FAIL {outcome.error or ''}")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
