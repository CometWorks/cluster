"""SE-2942: the Registry is lost on a stopped cluster and comes back from the hosts' copies (P2-UNIT-REBUILD).

    python Test/unit_rebuild_scenario.py [--units 5]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 and one client. The client joins on node-1, sits in the fixture ship (a unit) and is then put
500 m away from it, so its body is a body alone with a save of its own. node-1 spawns --units stations and loads stone
into each. A banking account at the World Authority stands for the global state. Once the saves are quiet and every
host holds a copy of every unit save and a fresh unit index, the client quits and the cluster stops cleanly.

Then registry.db is gone: the registry directory is deleted. The documented recovery runs
(Docs/Gateway/StateDurability.md, "Losing the Registry"):

1. `ClusterRegistry --import-unit-copies REGISTRY_DIR COPY_DIR...` into the empty directory;
2. the Gateway starts alone, `MagnetarWorld catalog-scan` reads the node data roots, and `POST /registry/rebuild`
   puts the global saves and the voxel catalogs back;
3. the nodes start.

Checks: the rebuilt Registry's unit index equals the newest index a host held, each unit at its newest copy; every
unit, ledger, respawn point list, far rider list, character row and the body alone equal the Registry's before the
stop; every station resumes with its stone; the World Authority still has the account; the client joins again and
gets the same body back.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import random
import shutil
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

import bench as bench_module
from cluster import wait_until
from scenarios_core import CLIENT_ID, _enter_nearest_cockpit, _join
from unit_durability_scenario import amount, node, rows

N1, N2, WA = "node-1", "node-2", "wa-1"
STONE_KG = 900
CONFIG = {
    "offline.enabled": "false",
    "unit.saveSeconds": "2",
    "unit.saveMaxSeconds": "600",
    "unit.placement": "true",
    "unit.idleSeconds": "3600",
    # SE-2880: an unloaded unit is profiled this long before it parks.
    "offline.observeSeconds": "5",
}


def clock(bench) -> dict:
    return bench.cluster.get("/registry/offline-accounting-clock")


def credits(bench, name: str) -> int:
    return node(bench, name, "/unit-flips")["offline"]["credits"]


def _try(call, *args):
    try:
        return call(*args)
    except Exception:  # noqa: BLE001 - a failed poll is an answer
        return None


def tool(bench, label: str, arguments: list[str]) -> subprocess.CompletedProcess:
    package = bench_module.HOST.package
    executable = {
        "registry": ["dotnet", str(package / "registry/ClusterRegistry.dll")],
        "world": ["dotnet", str(bench.cluster.config.world_tool)],
    }[label]
    done = subprocess.run(
        executable + arguments,
        capture_output=True,
        text=True,
        env=bench.cluster._tool_env(),
        timeout=1800,
    )
    bench.record(f"{label}-{arguments[0].strip('-')}.txt", done.stdout + done.stderr)
    return done


def copy_dirs(bench) -> list[Path]:
    """Every unit copy folder of the run: the hosts' shared ones and the nodes' own."""
    config = bench.cluster.config
    found = [bench.run_root / "unit-copies"] + [
        config.node_data(n) / "cluster" / "unit-copies" for n in config.nodes
    ]
    return [p for p in found if p.is_dir()]


def import_unit_copies(bench, registry: Path) -> subprocess.CompletedProcess:
    return tool(
        bench,
        "registry",
        ["--import-unit-copies", str(registry), *map(str, copy_dirs(bench))],
    )


def disk_index(bench) -> dict:
    files = [f for d in copy_dirs(bench) for f in d.rglob("I-*.json")]
    newest = max(files, key=lambda f: int(f.stem.split("-")[1]))
    return json.loads(newest.read_text())


def newest_copies(bench) -> dict[int, int]:
    stamps: dict[int, int] = {}
    for d in copy_dirs(bench):
        for f in d.rglob("U-*.json"):
            _, unit, stamp = f.stem.split("-")
            stamps[int(unit)] = max(stamps.get(int(unit), 0), int(stamp))
    return stamps


def durable(index: dict) -> dict:
    """The index without its revision and time, units and characters by id."""
    return {
        "units": {u["Unit"]: u for u in index["Units"]},
        "ended": index["Ended"],
        "characters": {c["Client"]: c for c in index["Characters"]},
    }


def body_row(bench) -> dict:
    status = _try(bench.cluster.get, "/registry/character-units") or {}
    return (status.get("rows") or {}).get(str(CLIENT_ID)) or {}


def body_save(bench) -> dict:
    status = _try(bench.cluster.get, "/registry/character-units") or {}
    return next(
        (x for x in status.get("saves") or [] if x.get("Client") == CLIENT_ID), {}
    )


def run(bench, units: int) -> None:
    bench.cluster.config.gateway_env.update({"CLUSTER_UNIT_INDEX_SECONDS": "5"})
    api = _join(bench)
    bench.record("config", bench.cluster.handover_config(CONFIG))

    # A body alone: in the ship first (the ship becomes a unit), then 500 m away from it.
    cockpit = _enter_nearest_cockpit(bench, api)
    ship = cockpit["gridId"]
    if ship not in rows(bench):
        _try(bench.cluster.post, f"/registry/units/create?unit={ship}&node={N1}")
    wait_until(lambda: ship in rows(bench) or None, 60, "the ship is a unit")
    api.character_use()
    time.sleep(2)
    character = (
        node(bench, N1, f"/respawn-test-player?userId={CLIENT_ID}").get("character")
        or 0
    )
    node(
        bench, N1, f"/test-position?entity={character}&relativeTo={ship}&x=500", "POST"
    )
    wait_until(
        lambda: body_row(bench).get("Carrier") == 0
        and body_save(bench).get("Character") == character
        or None,
        180,
        "the body alone has a save",
    )

    # Stations with stone, and an account of the World Authority's global state.
    grids = [
        node(
            bench,
            N1,
            f"/shadow-test-spawn?x={i * 150.0}&y=0&z=60000&owner=0&pb=0",
            "POST",
        )["grid"]
        for i in range(units)
    ]
    for grid in grids:
        if grid not in rows(bench):
            _try(bench.cluster.post, f"/registry/units/create?unit={grid}&node={N1}")
    wait_until(
        lambda: set(grids) <= set(rows(bench)) or None, 60, "every station is a unit"
    )
    node(
        bench,
        N1,
        f"/shadow-test-cargo?grids={','.join(map(str, grids))}&kg={STONE_KG}",
        "POST",
    )
    stone = {
        g: wait_until(lambda g=g: amount(bench, N1, g), 60, f"station {g} simulated")
        for g in grids
    }
    owner = 942100000000000000 + random.randrange(32768)
    node(bench, N1, f"/banking-test-create?ownerId={owner}&balance=750", "POST")
    wait_until(
        lambda: (
            _try(node, bench, WA, f"/banking-test-status?ownerId={owner}") or {}
        ).get("balance")
        == 750
        or None,
        120,
        "the account at the World Authority",
    )
    _try(node, bench, WA, "/global-save-capture", "POST")

    # One station offline: the rebuilt Registry brings it back at its parked save, whose load credits the interval.
    parked = grids[-1]
    bench.cluster.post(f"/registry/units/unload?unit={parked}")
    wait_until(
        lambda: rows(bench)[parked]["Offline"] or None,
        120,
        "the last station is offline",
    )

    # Quiet: the periodic saves stop, then every host catches up with the copies and the index.
    time.sleep(5)  # the saves of the stone go out at 2 s
    bench.cluster.handover_config({"unit.saveSeconds": "600"})
    time.sleep(5)
    # Logging off saves a body alone even with periodic saves paused.
    online_stamp = body_save(bench)["At"]
    bench.kill_client(CLIENT_ID)
    wait_until(
        lambda: body_save(bench).get("At", 0) > online_stamp or None,
        120,
        "the body alone has its logout save before we compare the indexes",
    )

    def caught_up():
        if "unitCopiesBehind" in json.dumps(
            bench.cluster.get("/admin/v1/recovery-readiness")
        ):
            return None
        live = durable(bench.cluster.get("/registry/unit-copies/index"))
        held = _try(disk_index, bench)
        return (live, held) if held and durable(held) == live else None

    before, held = wait_until(
        caught_up, 240, "a copy of every save and a fresh index on the hosts"
    )
    bench.record("index-before-stop", held)
    clock_before = clock(bench)
    bench.record("clock-before-stop", clock_before)
    bench.check(
        "the Registry before the stop holds the units, a ledger, the body alone",
        set(grids) | {ship} <= set(before["units"])
        and any(u.get("Ledger") for u in before["units"].values())
        and (before["characters"].get(CLIENT_ID) or {}).get("Save") is not None,
        f"{len(before['units'])} units, {len(before['characters'])} characters",
    )

    bench.check(
        "the cluster stops cleanly", bench.cluster.stop(grace=240), "graceful stop"
    )
    registry = bench.cluster.config.root / "gateway-registry"
    shutil.rmtree(registry)
    registry.mkdir()

    # 1. units and characters from the hosts' copies
    held = disk_index(bench)
    copies = newest_copies(bench)
    done = import_unit_copies(bench, registry)
    bench.check(
        "the import rebuilds the units from the copies",
        done.returncode == 0,
        (
            done.stdout.strip().splitlines()[-1]
            if done.stdout.strip()
            else done.stderr[-300:]
        ),
    )

    # 2. the Gateway alone; global saves and voxel catalogs from the node data roots
    bench.cluster.start(nodes=[])
    bench.cluster.wait_node_log("gateway", "Gateway listening", timeout=300)
    # The node configuration was in the lost registry too.
    bench.cluster.handover_config({**CONFIG, "unit.saveSeconds": "600"})
    after = durable(bench.cluster.get("/registry/unit-copies/index"))
    expected = durable(held)
    for unit, row in expected["units"].items():
        row["Stamp"] = max(row["Stamp"], copies.get(unit, 0))
    mismatch = [
        u for u in expected["units"] if after["units"].get(u) != expected["units"][u]
    ]
    bench.record("index-after-import", after)
    bench.check(
        "the rebuilt Registry's units are the newest index a host held, each at its newest copy",
        not mismatch and set(after["units"]) == set(expected["units"]),
        f"{len(after['units'])} units, mismatched {mismatch[:5]}",
    )
    bench.check(
        "the ended units and the character rows with the body alone are the index's",
        after["ended"] == expected["ended"]
        and after["characters"] == expected["characters"],
        json.dumps(after["characters"])[:300],
    )

    def same(a: dict, b: dict, keys: list[str]) -> bool:
        return all(a.get(k) == b.get(k) for k in keys)

    lost = [
        u
        for u, r in before["units"].items()
        if not same(
            r,
            after["units"].get(u) or {},
            ["Owner", "Epoch", "Offline", "RespawnPoints", "Ledger", "Riders"],
        )
    ]
    bench.check(
        "every unit with its ledger, respawn points and far riders is as the Registry had it before the stop",
        not lost,
        f"{len(lost)} differ: {lost[:5]}",
    )
    bench.check(
        "every character row and the body alone are as the Registry had them before the stop",
        after["characters"] == before["characters"],
    )

    payload_path = bench.dir / "rebuild-payload.json"
    roots = {
        n.node_id: bench.cluster.config.node_data(n) for n in bench.cluster.config.nodes
    }
    scan = tool(
        bench,
        "world",
        ["catalog-scan", str(payload_path), *(f"{k}={v}" for k, v in roots.items())],
    )
    bench.check(
        "the catalog scan reads the node data roots",
        scan.returncode == 0,
        scan.stderr[-300:],
    )
    rebuilt = bench.cluster.post(
        "/registry/rebuild", body=json.loads(payload_path.read_text())
    )
    bench.record("rebuild-summary", rebuilt)
    bench.check(
        "the rebuild catalogs the global saves",
        rebuilt.get("GlobalSaves", 0) >= 1
        and rebuilt.get("WorldAuthorityGeneration", 0) >= 1,
        json.dumps(rebuilt),
    )

    clock_after = clock(bench)
    bench.check(
        "the accounting clock comes back as the newest index has it, on the epoch of before the stop",
        clock_after.get("Epoch") == clock_before.get("Epoch")
        and clock_after == held.get("AccountingClock"),
        json.dumps(
            {
                "before": clock_before,
                "index": held.get("AccountingClock"),
                "after": clock_after,
            }
        ),
    )

    # 3. the nodes
    for name in (WA, N1, N2):
        bench.cluster.start_node(name)
    bench.cluster.wait_ready(serving=True)
    going = _try(
        wait_until,
        lambda: (c := clock(bench)).get("Frame", 0) > clock_after.get("Frame", 0) and c,
        120,
        "the World Authority's clock goes on",
    )
    bench.check(
        "the World Authority's accounting clock goes on in the rebuilt Registry",
        bool(going) and going.get("Epoch") == clock_before.get("Epoch"),
        json.dumps(going),
    )
    bench.check(
        "the offline station is offline in the rebuilt Registry",
        rows(bench)[parked]["Offline"],
    )
    bench.cluster.post(f"/registry/units/load?unit={parked}&node={N2}")
    _try(wait_until, lambda: amount(bench, N2, parked), 180, "the offline station")
    loaded = credits(bench, N2)
    bench.check(
        "node-2 loads the offline station from its parked save and credits the interval once",
        loaded == 1,
        f"credits {loaded}",
    )
    bench.record(
        "lifecycle", bench.cluster.get("/registry/status").get("lifecycle") or {}
    )
    seen: dict[int, tuple] = {}

    def resumed():
        table = rows(bench)
        for grid in grids:
            holder = table[grid]["Owner"]["Node"]
            seen[grid] = (holder, _try(amount, bench, holder, grid) if holder else None)
        return all(v[1] is not None for v in seen.values()) or None

    _try(wait_until, resumed, 300, "every station resumed")
    short = {
        g: v for g, v in seen.items() if v[1] is None or abs(v[1] - stone[g]) > 0.5
    }
    bench.check(
        "every station resumes on a live node with its stone",
        not short,
        f"{len(short)} of {units} short: {json.dumps({str(g): v for g, v in list(short.items())[:5]})}",
    )
    balance = _try(
        wait_until,
        lambda: (
            _try(node, bench, WA, f"/banking-test-status?ownerId={owner}") or {}
        ).get("balance"),
        180,
        "the account",
    )
    bench.check(
        "the World Authority has the account from the global save",
        balance == 750,
        str(balance),
    )

    bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)

    def body():
        for name in (N1, N2):
            player = _try(node, bench, name, f"/respawn-test-player?userId={CLIENT_ID}")
            if player and player.get("character"):
                return player["character"]
        return None

    again = _try(wait_until, body, 120, "the client's body")
    bench.check(
        "the client joins again and gets its body back",
        again == character,
        f"{again} vs {character}",
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--units", type=int, default=5)
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-unit-rebuild")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, args.units)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-REBUILD",
        "SE-2942: the lost Registry comes back from the hosts' unit copies and index",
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
