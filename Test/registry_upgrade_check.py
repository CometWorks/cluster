"""SE-2854: take a Registry database (a live backup's) through main, the ghost grids build and main again.

    unshare -rn sh -c 'ip link set lo up && python Test/registry_upgrade_check.py --db registry.db \
        --main BUILD --ghosts BUILD'

Run it in a network namespace of its own, as above: the database names the live cluster's nodes and deployment, and
the Gateway must not reach them. Each BUILD folder holds that build's ClusterRegistry.dll (as for
upgrade_rollback_scenario.py). The Gateway starts alone, with no node, on a copy of the database, four times:

1. main     the control: what starting the Gateway on this database changes by itself
2. ghosts   the upgrade
3. main     the rollback, on what the ghosts build left
4. ghosts   the upgrade again, on what the rollback left

After each start it reads the Registry's status and row counts over HTTP, stops the Gateway and hashes every table of
the database. A table the control leaves alone must stay alone in the other legs, and the ghosts build may add only
its own tables (Units, UnitSaves). Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import shutil
import sqlite3
import sys
import time
from pathlib import Path

import hostenv

hostenv.activate(hostenv.HOST)
from cluster import Cluster, Config  # noqa: E402  (the package's cli/cluster.py)

HOST = hostenv.HOST
NEW_TABLES = {"Units", "UnitSaves"}
checks: list[tuple[bool, str, str]] = []


def check(label: str, ok: bool, detail: str = "") -> bool:
    checks.append((ok, label, detail))
    print(
        ("ok     " if ok else "FAILED ") + label + (f" - {detail}" if detail else ""),
        flush=True,
    )
    return ok


def tables(db: Path) -> dict[str, tuple[int, str]]:
    """Table -> (rows, SHA-256 of its rows in key order)."""
    connection = sqlite3.connect(f"file:{db}?mode=ro", uri=True)
    try:
        names = [
            row[0]
            for row in connection.execute(
                "SELECT name FROM sqlite_master WHERE type = 'table'"
            )
        ]
        out = {}
        for name in names:
            digest = hashlib.sha256()
            count = 0
            for row in connection.execute(f'SELECT * FROM "{name}" ORDER BY 1'):
                digest.update(repr(row).encode())
                count += 1
            out[name] = (count, digest.hexdigest()[:16])
        return out
    finally:
        connection.close()


def state_keys(db: Path) -> dict[str, str]:
    """The small properties (table `state`), by name, hashed."""
    connection = sqlite3.connect(f"file:{db}?mode=ro", uri=True)
    try:
        return {
            k: hashlib.sha256(v).hexdigest()[:16]
            for k, v in connection.execute('SELECT k, v FROM "state"')
        }
    finally:
        connection.close()


def start(cluster: Cluster, build: Path, label: str) -> dict:
    shutil.copy2(
        build / "ClusterRegistry.dll", HOST.package / "registry" / "ClusterRegistry.dll"
    )
    began = time.time()
    cluster.start(nodes=[])
    cluster.wait_node_log("gateway", "Gateway listening", timeout=900)
    seconds = round(time.time() - began, 1)
    status = cluster.get("/registry/status")
    partitions = cluster.get("/registry/partitions")
    seen = {
        "seconds": seconds,
        "phase": status.get("phase") if "phase" in status else status.get("Phase"),
        "lifecycle": status.get("lifecycle"),
        "partitions": len(partitions),
    }
    try:
        seen["units"] = cluster.get("/registry/units")
    except Exception as error:  # noqa: BLE001 - main has no such route
        seen["units"] = f"no route ({type(error).__name__})"
    check(
        f"{label}: the Gateway started on the database and answers",
        True,
        json.dumps(seen)[:300],
    )
    time.sleep(10)  # let it run its first reconcile rounds
    cluster.kill()
    return seen


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--db", type=Path, required=True)
    parser.add_argument("--main", type=Path, required=True)
    parser.add_argument("--ghosts", type=Path, required=True)
    args = parser.parse_args()
    root = HOST.test_root / "registry-upgrade"
    cluster = Cluster(
        Config(root=root, regular_nodes=2, steam_listen=None, node_control=False)
    )
    cluster.kill()
    cluster.prepare(wipe=True)
    registry = root / "gateway-registry"
    shutil.rmtree(registry, ignore_errors=True)
    registry.mkdir(parents=True)
    db = registry / "registry.db"
    shutil.copy2(args.db, db)
    for (
        spec
    ) in (
        cluster.config.nodes
    ):  # node data beside the registry: a warm restart, not a stale run root
        cluster.config.node_data(spec).mkdir(parents=True, exist_ok=True)
    original = tables(db)
    state_keys_before = state_keys(db)
    # A Quasar-managed Registry (live's) opens only with its deployment manifest and start generation. The stored
    # ones make each start a Gateway process restart inside the running generation, the path that keeps the
    # deployment's state as it is (GatewayRegistry.InitializeManagedDeployment).
    connection = sqlite3.connect(f"file:{db}?mode=ro", uri=True)
    row = connection.execute(
        "SELECT CAST(v AS TEXT) FROM state WHERE k = 'ManagedDeployment'"
    ).fetchone()
    connection.close()
    if row and row[0] not in (None, "null"):
        deployment = json.loads(row[0])
        manifest = root / "managed-deployment.json"
        manifest.write_text(json.dumps(deployment))
        os.environ["CLUSTER_MANAGED_DEPLOYMENT"] = str(manifest)
        os.environ["CLUSTER_START_GENERATION"] = (
            deployment.get("StartGeneration") or deployment["startGeneration"]
        )
        print(
            f"managed deployment: revision {deployment.get('Revision') or deployment.get('revision')}",
            flush=True,
        )
    print(
        f"database: {sum(rows for rows, _ in original.values())} rows in {len(original)} tables",
        flush=True,
    )

    legs = [
        ("main", args.main),
        ("ghosts", args.ghosts),
        ("rollback", args.main),
        ("again", args.ghosts),
    ]
    after: dict[str, dict] = {}
    states: dict[str, dict] = {}
    seen: dict[str, dict] = {}
    for label, build in legs:
        seen[label] = start(cluster, build.resolve(), label)
        after[label] = tables(db)
        states[label] = state_keys(db)

    control = after["main"]
    moved = {name for name in original if control.get(name) != original[name]}
    print(f"tables a start on main changes by itself: {sorted(moved)}", flush=True)
    for label in ("ghosts", "rollback", "again"):
        now = after[label]
        before = after[
            {"ghosts": "main", "rollback": "ghosts", "again": "rollback"}[label]
        ]
        lost = [name for name in original if name not in now]
        check(
            f"{label}: every table of the database is still there",
            not lost,
            f"lost {lost}",
        )
        changed = [
            name
            for name in original
            if name not in moved and now.get(name) != before.get(name)
        ]
        check(
            f"{label}: the tables a start leaves alone are unchanged",
            not changed,
            f"changed {changed}",
        )
        added = sorted(set(now) - set(original))
        check(
            f"{label}: only the ghosts build's own tables were added",
            set(added) <= NEW_TABLES,
            f"added {added}",
        )
        counts = {
            name: now[name][0] for name in now if name in moved or name in NEW_TABLES
        }
        print(f"  {label}: rows of the tables a start changes: {counts}", flush=True)
    first = state_keys_before
    by_main = {
        k
        for k in set(first) | set(states["main"])
        if first.get(k) != states["main"].get(k)
    }
    print(
        f"state keys a start on main changes by itself: {sorted(by_main)}", flush=True
    )
    for label, previous in (
        ("ghosts", "main"),
        ("rollback", "ghosts"),
        ("again", "rollback"),
    ):
        keys = {
            k
            for k in set(states[previous]) | set(states[label])
            if states[previous].get(k) != states[label].get(k)
        }
        check(
            f"{label}: state changes only where a start on main changes it",
            keys <= by_main,
            f"changed {sorted(keys)}, beyond main's {sorted(keys - by_main)}",
        )
    check(
        "the partitions the Registry serves are the same in every leg",
        len({leg["partitions"] for leg in seen.values()}) == 1,
        json.dumps({label: leg["partitions"] for label, leg in seen.items()}),
    )
    check(
        "the ghosts build serves no unit from an upgraded database",
        seen["ghosts"]["units"] == [] and seen["again"]["units"] == [],
        json.dumps(
            {"ghosts": seen["ghosts"]["units"], "again": seen["again"]["units"]}
        ),
    )
    passed = all(ok for ok, _, _ in checks)
    print(f"{sum(ok for ok, _, _ in checks)}/{len(checks)} checks passed")
    print("PASS" if passed else "FAIL")
    cluster.kill()
    return 0 if passed else 1


if __name__ == "__main__":
    sys.exit(main())
