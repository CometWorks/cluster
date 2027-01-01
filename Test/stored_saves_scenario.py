"""SE-3427: the saves of offline and ended units, whose bodies only registry.db has, on a running cluster (P2-STORED-SAVES).

    python Test/stored_saves_scenario.py [--rounds 8] [--seed 3427]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client. Ships of 300 and 4,500 armor blocks with many kinds of functional blocks. A ship counts
as the same when every field of its object builder is (the handover gate's comparison).

  load    every ship is parked and loaded on the other node, one of them after the Gateway was killed and started again,
          so its save was never in that process's memory
  kept    two loaded ships are deleted before their new owner saved them, so the Registry keeps their last saves. One is
          restored at once, the other after a restart of the Gateway; both load and are the same ship
  backup  an online backup, the admin API's registry copy and then the run root, while the ships are being saved, with
          offline ships, loaded ones and a kept save in it. The cluster plays on and stops. It starts on the backup: each
          ship is there as it was, the kept save can be restored and the ship built later is gone
  crash   ROUNDS times the Gateway is killed while ships change, get saved, park and load. Each time the stored saves are
          read from a copy of registry.db (integrity, checksum of each body). Two ships stay offline through all of it
          and are the same afterwards, no unit is lost, and the cluster stops cleanly and starts Warm

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import base64
import hashlib
import json
import os
import random
import re
import shutil
import sqlite3
import subprocess
import sys
import time
import uuid
from datetime import datetime, timezone
from urllib.parse import urlencode

import bench as bench_module
from cluster import ClusterError, wait_until
from old_build_return_scenario import runs_on
from scenarios_blocks import grid_diffs, partitions_of, states
from scenarios_recovery import _kill_gateway
from scenarios_saves import capture_units

N1, N2 = "node-1", "node-2"
CONFIG = {
    "offline.enabled": "false",
    "dormant.enabled": "false",
    # A ship that changes is profiled for this long and a minute more before it parks (180 in production).
    "offline.observeSeconds": "1",
    # The test moves, loads and unloads the units itself.
    "unit.placement": "false",
    "unit.saveSeconds": "2",
    "unit.saveMaxSeconds": "2",
    "npc.sweepSeconds": "0",
    "gridDelete.linkSettleSeconds": "0",
}
#: The game sets these when it builds a grid: a creative world's tank is full, a production queue is numbered again.
REBUILT = re.compile(r"/(FilledRatio|NextItemId|Queue/Item(\[\d+\])?/ItemId): ")
BAD_LOG = re.compile(
    r"can't be read back|can't be read from|doesn't hold the save|changed without being recorded|node_state=Failed|Unhandled exception"
)


def other(name: str) -> str:
    return N2 if name == N1 else N1


class Ships:
    def __init__(self, bench):
        self.bench = bench
        self.grids: dict[str, int] = {}
        self.units: dict[str, int] = {}
        self.before: dict[str, dict] = {}

    def node(self, name: str, path: str, method: str = "GET"):
        return self.bench.cluster.node(name, path, method, timeout=120)

    def rows(self) -> dict[int, dict]:
        return {row["Unit"]: row for row in self.bench.cluster.get("/registry/units")}

    def spawn(self, key: str, x: int, armor: int = 300, on: str = N1) -> None:
        self.grids[key] = self.node(
            on, f"/changes-ship?x={x}&y=50000&z=0&armor={armor}", "POST"
        )["grid"]

        def unit():
            found = partitions_of(self.bench, [self.grids[key]]).get(self.grids[key])
            return found[1] if found and found[1] in self.rows() else None

        self.units[key] = wait_until(unit, 60, f"{key} is a unit")

    def quiet(self, key: str) -> None:
        """Turns every block of the ship off: a refinery or a tank would go on between two looks."""
        grid, name = self.grids[key], self.holder(key)
        for block in states(self.bench, [grid], ob=False)[name][grid]["fat"]:
            if block["facts"].get("enabled"):
                self.node(
                    name,
                    f"/block-test-act?block={block['entityId']}&action=toggle",
                    "POST",
                )

    def holder(self, key: str) -> str | None:
        row = self.rows().get(self.units[key]) or {}
        if row.get("Offline"):
            return None
        name = (row.get("Owner") or {}).get("Node")
        unit = self.bench.node_units(name).get(self.units[key], {}) if name else {}
        return name if unit.get("role") == "sim" else None

    def look(self, keys) -> dict[str, dict]:
        """key -> the ship's state with its object builder, on the one node that simulates it."""
        grids = [self.grids[key] for key in keys]
        seen = states(self.bench, grids)
        found = {}
        for key in keys:
            rows = [r[self.grids[key]] for r in seen.values() if self.grids[key] in r]
            if len(rows) == 1 and rows[0].get("sector"):
                found[key] = rows[0]
        return found

    def park(self, keys) -> None:
        for key in keys:
            self.bench.cluster.post(f"/registry/units/unload?unit={self.units[key]}")
        wait_until(
            lambda: all(
                (self.rows().get(self.units[k]) or {}).get("Offline") for k in keys
            ),
            120,
            f"{', '.join(keys)} offline",
        )

    def load(self, key: str, on: str) -> None:
        self.bench.cluster.post(
            f"/registry/units/load?unit={self.units[key]}&node={on}"
        )
        wait_until(lambda: self.holder(key) == on, 120, f"{key} runs on {on}")

    def same(self, label: str, keys) -> None:
        """Each ship is on one node and equal to what ``before`` has of it."""
        keys = list(keys)
        try:
            after = wait_until(
                lambda: f if len(f := self.look(keys)) == len(keys) else None,
                60,
                "the ships are built",
            )
        except ClusterError:
            after = self.look(keys)
        both = [k for k in keys if k in after]
        diffs = grid_diffs(
            self.bench,
            [(self.before[k]["sector"], after[k]["sector"]) for k in both],
            both,
        )
        differs = {
            k: kept
            for k, d in zip(both, diffs)
            if (kept := [e for e in d if not (runs_on(e) or REBUILT.search(e))])
        }
        missing = sorted(set(keys) - set(after))
        self.bench.record(f"same-{label.replace(' ', '-')}", differs)
        self.bench.check(
            f"{label}: {len(keys)} ships are there and equal field by field",
            not missing and not differs,
            f"blocks {[after[k]['blocks'] for k in both]}, missing {missing}, {json.dumps(differs)[:900]}",
        )


def config(bench) -> None:
    bench.cluster.handover_config(CONFIG)
    for name in ("wa-1", N1, N2):
        bench.cluster.node(name, "/contract-test-trash?enabled=0", "POST")


def stored(bench) -> dict:
    """What registry.db and its WAL hold, read from a copy as a start after a crash would: its integrity and every save."""
    source = bench.cluster.config.root / "gateway-registry"
    copy = bench.cluster.config.root / "stored-copy"
    shutil.rmtree(copy, ignore_errors=True)
    copy.mkdir()
    for file in source.glob("registry.db*"):
        if not file.name.endswith("-shm"):
            shutil.copy2(file, copy / file.name)
    db = sqlite3.connect(copy / "registry.db")
    try:
        integrity = db.execute("PRAGMA integrity_check").fetchone()[0]
        saves, bad, newest = {}, [], 0.0
        for table in ("UnitSaves", "UnitSavesKept"):
            for key, value in db.execute(f'SELECT k, v FROM "{table}"'):
                row = json.loads(value)
                save = row["Save"] if table == "UnitSavesKept" else row
                body = base64.b64decode(save["Body"])
                if hashlib.sha256(body).hexdigest() != save["Sha256"].lower():
                    bad.append(f"{table}[{key}]")
                saves[f"{table}[{save['Unit']}]"] = (save["Stamp"], save["Sha256"])
                received = re.sub(r"(\.\d{6})\d*", r"\1", save["Received"])
                newest = max(newest, datetime.fromisoformat(received).timestamp())
        return {"integrity": integrity, "saves": saves, "bad": bad, "newest": newest}
    finally:
        db.close()
        shutil.rmtree(copy, ignore_errors=True)


def part_load(bench, ships: Ships) -> None:
    keys = ["small-1", "small-2", "big-1", "big-2"]
    homes = {k: ships.holder(k) for k in keys}
    ships.before.update(ships.look(keys))
    ships.park(keys)
    for key in keys[:3]:
        ships.load(key, other(homes[key]))
    _kill_gateway(bench)
    ships.load("big-2", other(homes["big-2"]))
    bench.check(
        "load: each ship runs on the other node",
        all(ships.holder(k) == other(homes[k]) for k in keys),
        json.dumps({k: [homes[k], ships.holder(k)] for k in keys}),
    )
    ships.same("load", keys)


def lose(bench, ships: Ships, key: str) -> None:
    """The ship is loaded and deleted before its new owner's first save, so the Registry keeps the save it was loaded
    from."""
    unit, grid = ships.units[key], ships.grids[key]
    home = ships.holder(key)
    ships.before.update(ships.look([key]))
    name = ships.node(home, f"/fast-test-velocity?entity={grid}")["name"]
    ships.park([key])
    bench.cluster.handover_config(
        {"unit.saveSeconds": "60", "unit.saveMaxSeconds": "60"}
    )
    try:
        ships.load(key, other(home))
        query = urlencode({"entityId": grid, "name": name})
        wait_until(
            lambda: ships.node(other(home), f"/grid-delete?{query}", "POST").get(
                "deleted"
            ),
            30,
            f"{key} is deleted",
            0.05,
        )
        wait_until(lambda: unit not in ships.rows(), 60, f"{key}'s row ends")
    finally:
        bench.cluster.handover_config(
            {k: CONFIG[k] for k in ("unit.saveSeconds", "unit.saveMaxSeconds")}
        )
    bench.check(
        f"kept: the Registry keeps the last save of {key}",
        f"UnitSavesKept[{unit}]" in stored(bench)["saves"],
        str(unit),
    )


def restore(bench, ships: Ships, key: str, label: str) -> None:
    bench.cluster.post(f"/registry/units/restore?unit={ships.units[key]}")
    ships.load(key, N2)
    ships.same(label, [key])


def part_kept(bench, ships: Ships) -> None:
    lose(bench, ships, "small-1")
    lose(bench, ships, "big-1")
    restore(bench, ships, "small-1", "kept, restored at once")
    _kill_gateway(bench)
    restore(bench, ships, "big-1", "kept, restored after a restart")


def online_backup(bench, target) -> None:
    """As Quasar does it: the registry's copy first, then the run root with the node data."""
    config_ = bench.cluster.config
    control = config_.gateway_control
    request = lambda method, path, **more: bench.cluster._request(  # noqa: E731
        method, path, control, 120, **more
    )["data"]
    operation = request(
        "POST",
        "/admin/v1/registry-backups",
        body={"ttlHours": 1},
        headers={"Idempotency-Key": str(uuid.uuid4())},
    )
    done = wait_until(
        lambda: (
            d
            if (
                d := request("GET", f"/admin/v1/operations/{operation['operationId']}")
            )["state"]
            in ("Succeeded", "Failed")
            else None
        ),
        120,
        "the registry backup",
    )
    bench.record("registry-backup", done)
    artifact = f"registry-{operation['operationId']}"
    copies = list((config_.root / "exports").glob(f"{artifact}/registry.db"))
    bench.check(
        "backup: the registry copy is made",
        done["state"] == "Succeeded" and copies,
        str(copies),
    )
    shutil.rmtree(target, ignore_errors=True)
    # A file that is written or removed meanwhile makes cp complain; the backup has what a crash would leave.
    subprocess.run(
        ["cp", "-a", str(config_.root), str(target)],
        check=False,
        stderr=subprocess.DEVNULL,
    )
    registry = target / "gateway-registry"
    for file in registry.glob("registry.db*"):
        file.unlink()
    shutil.copy2(copies[0], registry / "registry.db")


def part_backup(bench, ships: Ships) -> None:
    lose(bench, ships, "small-2")
    loaded, parked = ["small-1", "big-1"], ["big-2", "still-1", "still-2"]
    ships.before.update(ships.look([*loaded, *parked]))
    ships.park(parked)
    for name in (N1, N2):
        units = [ships.units[k] for k in loaded if ships.holder(k) == name]
        if units:
            capture_units(bench, name, units)
    # This one keeps the saves coming while the copy is made; nobody compares it.
    busy = ships.grids["busy"]
    ships.node(
        ships.holder("busy"),
        f"/changes-run?grid={busy}&mode=values&every=5&seed=1",
        "POST",
    )
    root = bench.cluster.config.root
    backup = root.with_name(root.name + "-backup")
    online_backup(bench, backup)
    ships.node(ships.holder("busy"), f"/changes-stop?grid={busy}", "POST")

    ships.load("still-1", N1)
    ships.spawn("later", 900000)
    later = ships.units.pop("later")
    bench.check(
        "backup: the cluster stops cleanly", bool(bench.cluster.stop(grace=300))
    )
    shutil.rmtree(root)
    backup.rename(root)
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    status = bench.cluster.get("/registry/status").get("lifecycle") or {}
    bench.record("startup-backup", status)
    config(bench)
    rows = wait_until(ships.rows, 60, "the units")
    bench.check(
        "backup: the ship built after it is gone", later not in rows, str(later)
    )
    bench.check(
        "backup: the parked ships are offline again",
        all(rows.get(ships.units[k], {}).get("Offline") for k in parked),
        json.dumps(
            {k: bool(rows.get(ships.units[k], {}).get("Offline")) for k in parked}
        ),
    )
    for key in parked:
        ships.load(key, N1)
    for key in loaded:
        if (ships.rows().get(ships.units[key]) or {}).get("Offline"):
            ships.load(key, N1)
    ships.same("backup", [*loaded, *parked])
    restore(bench, ships, "small-2", "backup, its kept save restored")


def part_crash(bench, ships: Ships, rounds: int, dice: random.Random) -> None:
    still, moving = ["still-1", "still-2"], ["small-1", "small-2", "big-1", "big-2"]
    for key in [*still, *moving]:
        if not ships.holder(key):
            ships.load(key, N1)
    ships.before.update(ships.look(still))
    ships.park(still)
    bench.cluster.handover_config({"unit.saveSeconds": "1", "unit.saveMaxSeconds": "1"})
    offline = {
        ships.units[k]: stored(bench)["saves"][f"UnitSaves[{ships.units[k]}]"]
        for k in still
    }
    units = {ships.units[k] for k in [*still, *moving]}
    facts = []
    for number in range(rounds):
        for key in moving:
            if name := ships.holder(key):
                ships.node(
                    name,
                    f"/changes-run?grid={ships.grids[key]}&mode=values&every=5&seed={dice.randrange(1 << 20)}",
                    "POST",
                )
        # The saves go on, one ship parks and one that parked in the round before loads.
        key = moving[number % len(moving)]
        rows = ships.rows()
        for parked in moving:
            if (rows.get(ships.units[parked]) or {}).get("Offline"):
                bench.cluster.post(
                    f"/registry/units/load?unit={ships.units[parked]}&node={dice.choice([N1, N2])}"
                )
        if name := ships.holder(key):
            ships.node(name, f"/changes-stop?grid={ships.grids[key]}", "POST")
            bench.cluster.post(f"/registry/units/unload?unit={ships.units[key]}")
        time.sleep(dice.uniform(0.3, 6))
        pids = bench.cluster._pgrep(
            f"ClusterRegistry.*{re.escape(str(bench.cluster.config.root))}/gateway-registry"
        )
        for pid in pids:
            os.kill(pid, 9)
        killed = time.time()
        time.sleep(0.5)
        db = stored(bench)
        facts.append(
            {
                "round": number + 1,
                "saves": len(db["saves"]),
                "newestSaveAgeAtKill": round(killed - db["newest"], 2),
                "integrity": db["integrity"],
                "bad": db["bad"],
                "stillThere": all(
                    db["saves"].get(f"UnitSaves[{u}]") == s for u, s in offline.items()
                ),
            }
        )
        print("  round " + json.dumps(facts[-1]), flush=True)
        bench.cluster.start(nodes=[])
        bench.cluster.wait_node_log("gateway", "Gateway listening", timeout=120)
        rows = wait_until(lambda: _rows(ships), 60, "the restarted Registry")
        lost = units - set(rows)
        bench.check(f"crash {number + 1}: no unit is lost", not lost, str(sorted(lost)))

        def settled():
            now = _rows(ships) or {}
            return all(
                now.get(ships.units[k], {}).get("Offline") or ships.holder(k)
                for k in moving
            ) and not any(r.get("Unload") for r in now.values())

        try:
            wait_until(settled, 120, "the ships settle")
        except ClusterError as error:
            bench.check(f"crash {number + 1}: the ships settle", False, str(error))
    bench.record("crashes", facts)
    bench.check(
        f"crash: registry.db is whole after each of {rounds} kills, every body matches its checksum",
        all(f["integrity"] == "ok" and not f["bad"] for f in facts),
    )
    bench.check(
        "crash: the offline ships' saves stayed as they were",
        all(f["stillThere"] for f in facts),
    )
    ages = [f["newestSaveAgeAtKill"] for f in facts]
    bench.check(
        "crash: saves were coming in at the kills",
        min(ages) < 1.5,
        f"seconds since the last one: {ages}",
    )

    for key in moving:
        if name := ships.holder(key):
            ships.node(name, f"/changes-stop?grid={ships.grids[key]}", "POST")
        else:
            ships.load(key, N1)
            ships.node(N1, f"/changes-stop?grid={ships.grids[key]}", "POST")
    for key in still:
        ships.load(key, N2)
    ships.same("crash, offline all the time", still)
    for key in moving:
        ships.quiet(key)
    time.sleep(5)
    ships.before.update(ships.look(moving))
    homes = {k: ships.holder(k) for k in moving}
    ships.park(moving)
    bench.check("crash: the cluster stops cleanly", bool(bench.cluster.stop(grace=300)))
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    status = bench.cluster.get("/registry/status").get("lifecycle") or {}
    bench.check(
        "crash: the cluster starts Warm after it",
        status.get("Startup") == 0,
        json.dumps(status)[:300],
    )
    config(bench)
    for key in moving:
        ships.load(key, other(homes[key] or N1))
    ships.same("crash, parked and loaded after it", moving)


def _rows(ships: Ships):
    try:
        return ships.rows()
    except (ClusterError, OSError):
        return None


def scenario(bench, rounds: int, seed: int) -> None:
    cluster = bench.cluster
    cluster.config.gateway_args += [
        "--export-root",
        str(cluster.config.root / "exports"),
    ]
    bench.start_cluster()
    config(bench)
    ships = Ships(bench)
    for index, (key, armor) in enumerate(
        {
            "small-1": 300,
            "small-2": 300,
            "big-1": 4500,
            "big-2": 4500,
            "still-1": 300,
            "still-2": 4500,
            "busy": 4500,
        }.items()
    ):
        ships.spawn(key, 150000 + 20000 * index, armor, N2 if index % 2 else N1)
    for key in ships.grids:
        ships.quiet(key)
    time.sleep(10)
    logs = []

    def bad(part: str) -> None:
        """Before the backup replaces the logs."""
        for name in ("gateway", "wa-1", N1, N2):
            text = (cluster.config.root / f"{name}.log").read_text(errors="replace")
            logs.extend(
                f"{part} {name}: {line[:300]}"
                for line in text.splitlines()
                if BAD_LOG.search(line)
            )

    part_load(bench, ships)
    part_kept(bench, ships)
    bad("kept")
    part_backup(bench, ships)
    part_crash(bench, ships, rounds, random.Random(seed))
    bad("crash")
    bench.record("bad-log-lines", logs)
    bench.check(
        "no stored save was unreadable and the store audit repaired nothing",
        not logs,
        json.dumps(logs[:5]),
    )
    bench.check("the cluster stops cleanly at the end", bool(cluster.stop(grace=300)))


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--rounds", type=int, default=8)
    parser.add_argument("--seed", type=int, default=3427)
    args = parser.parse_args()
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime(
        "%Y%m%d-%H%M%SZ-stored-saves"
    )
    results.mkdir(parents=True, exist_ok=True)

    def run(bench):
        scenario(bench, args.rounds, args.seed)

    run.regular_nodes = 2
    outcome = bench_module.run_scenario(
        run,
        "P2-STORED-SAVES",
        "SE-3427: saves whose bodies only registry.db has",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
