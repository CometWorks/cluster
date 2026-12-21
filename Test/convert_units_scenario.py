"""SE-2882, SE-2944: the offline unit converter on a stopped cluster (P2-UNIT-CONVERT).

    CONVERT_SOURCE_BUILD=/path/to/ClusterForLinux-0.3.107 python Test/convert_units_scenario.py
    (Test/'s virtualenv, host.env done; CONVERT_SOURCE_BUILD may be set in host.env too)

The build under test has no partitions any more (SE-2946), so it can't make the world the converter reads. The source
phase runs an earlier build, CONVERT_SOURCE_BUILD: an unpacked release package from before SE-2946, laid out like the
package under test (plugins/, registry/, tools/MagnetarWorld/), plus that build's test plugin in its test-plugin/
folder, made with that build's checkout: ``Test/ClusterTestPlugin/build.sh <package> <package>/test-plugin``. The
converter and the warm start after it run the build under test. The rig fails at once without CONVERT_SOURCE_BUILD.

WA + node-1 + node-2, no client. On the source build's nodes, in partitions:

- a station with a rotor (ShadowTestHarness: a programmable block counts its runs in Storage), so its unit has two
  grids, and a plain station;
- a lounge with a seated pilot (seated);
- a character standing on the rotor station, within SE-2940's 3 m of its box (aboard), one far from everything
  (lone), one 5 km from the plain station whose client has no row (stray); the lone body's client has a character home, and so has a client whose body no save holds (the
  game saves no dead body);
- a ship resting 0.5 m above a pad with no lock joins the pad's unit, one 7.5 m off stays apart (SE-2939);
- loose ore 40 m from the rotor station and a bag beside the plain station ride the unit whose center is nearest; a
  bag 3 km out rides as a far rider, and ore 20 km from any unit is dropped (SE-2939, unit.looseMeters 1000 m);
- a third station that is already an offline unit, with loose ore 30 m from it, and the registry stamped unit
  format 1: the shape of a world the first converter left;
- a fourth station that node-1 still simulates as a unit at the stop (SE-2942 writes its final save).

The cluster stops cleanly and the converter runs: ``ClusterRegistry --convert-units plan``, ``MagnetarWorld
to-units`` (a dry run first, then the real one) and ``--convert-units apply``. Checks:

- the dry run writes only its report, and its counts equal the real run's;
- the counts: one seated group and pilot, one character aboard, one lone body kept for its row, the stray body
  dropped (no unit save may hold a body off its grids), the bag and both ores ride, nothing is dropped, the format 1 unit is extended with its ore;
- the character unit rows are written anew (the nodes' reports named partition nodes): the seated and aboard bodies'
  carry their unit, the lone body's has its builder in CharacterSaves, and the stray body (its row removed) and the
  home without a body get none;
- the registry is in unit format 2 with no partition row, catalogued save, offline row or manifest entry left, and
  every partition save is archived;
- a second plan, to-units and apply pass with nothing to do and change nothing, apply of a real output is refused, and
  a failing plan prints its reason and writes it into the plan file;
- apply parks the unit simulated at the stop;
- the cluster starts on it warm (the stop marker names every unit), every station and the lounge are offline unit
  rows, no node holds them, and a load names node-2, which builds both grids of the rotor station and runs its
  programmable block on from the count it stopped with.
- SE-2945: the partitions go offline before the stop, so their grids have offline rows. Apply writes the grid list of
  every unit whose grids those rows or a format 1 unit's list know, and only of those: the format 1 unit a node parked
  reported its list, so it keeps one for its newer save; the held unit's node never parked it, so it has none and is
  left to the nodes' backfill. The lists are in registry.db before the cluster starts, so no backfill wrote them, and
  the started Registry serves them;
- SE-2945, on units alone: a lobby station made from a blueprint is placed alone in a unit of its own and confirmed,
  then moved to another site and confirmed again, in the same unit, with no partition in the logs; a node's admin-menu
  self-test section passes.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import json
import os
import base64
import math
import re
import sqlite3
import subprocess
import sys
import time
import uuid
from datetime import datetime, timezone
from pathlib import Path

import bench as bench_module
from cluster import wait_until
from scenarios_offline import _put_config
from unit_lifecycle_scenario import LOBBY_BLUEPRINT
from unit_services_scenario import census_row, log_lines

N1, N2 = "node-1", "node-2"
#: The folders of a release package that the source phase takes from CONVERT_SOURCE_BUILD.
SOURCE_PARTS = (
    "plugins/ClusterNode/ClusterNode.dll",
    "plugins/WorldAuthority/WorldAuthority.dll",
    "registry/ClusterRegistry.dll",
    "tools/MagnetarWorld/MagnetarWorld.dll",
    "test-plugin/ClusterTestNode/ClusterTestNode.dll",
    "test-plugin/ClusterTestWA/ClusterTestWA.dll",
)
TEST_PLUGINS = {"node": "ClusterTestNode", "wa": "ClusterTestWA"}


def source_build() -> Path:
    """CONVERT_SOURCE_BUILD, checked: a pre-SE-2946 package with its test plugin."""
    value = os.environ.get("CONVERT_SOURCE_BUILD", "").strip()
    if not value:
        raise SystemExit(
            "P2-UNIT-CONVERT needs CONVERT_SOURCE_BUILD: an unpacked release package from before SE-2946 (the build"
            " under test can't make a partition world), with its test plugin in test-plugin/"
        )
    build = Path(value).expanduser().resolve()
    missing = [part for part in SOURCE_PARTS if not (build / part).is_file()]
    if missing:
        raise SystemExit(
            f"CONVERT_SOURCE_BUILD {build} lacks {', '.join(missing)}; the test plugin comes from that build's"
            " checkout: Test/ClusterTestPlugin/build.sh <package> <package>/test-plugin"
        )
    return build


BUILD_ENV = ("MAGNETAR_GATEWAY_DLL", "MAGNETAR_WORLD_TOOL")


def use_source_build(bench, package: Path):
    """Points the next start, and the world split of a fresh one, at ``package``'s cluster binaries and its test
    plugin. Other extra plugins of the host stay. Returns what puts the build under test back.
    """
    config = bench.cluster.config
    saved = (
        {key: os.environ.get(key) for key in BUILD_ENV},
        config.plugin_binaries,
        dict(config.extra_plugins),
        config.units_seed,
    )

    def restore() -> None:
        for key, value in saved[0].items():
            if value is None:
                os.environ.pop(key, None)
            else:
                os.environ[key] = value
        config.plugin_binaries, config.extra_plugins, config.units_seed = saved[1:]
        bench.record("build-under-test", {"package": str(bench_module.HOST.package)})

    test_plugin = package / "test-plugin"
    os.environ["MAGNETAR_GATEWAY_DLL"] = str(package / "registry/ClusterRegistry.dll")
    os.environ["MAGNETAR_WORLD_TOOL"] = str(
        package / "tools/MagnetarWorld/MagnetarWorld.dll"
    )
    config.plugin_binaries = package / "plugins"
    # The source build's split has no units-seed/: its own registry starts the world in partitions.
    config.units_seed = False
    config.extra_plugins = {
        role: [p for p in config.extra_plugins.get(role, []) if p.name != name]
        + [test_plugin / name]
        for role, name in TEST_PLUGINS.items()
    }
    bench.record("build-source", {"package": str(package)})
    return restore


def node(bench, name: str, path: str, method: str = "GET"):
    return bench.cluster.node(name, path, method, timeout=120)


def station(bench, name: str, grid: int) -> dict:
    return node(bench, name, f"/shadow-test-state?grid={grid}")


def runs(state: dict) -> int:
    return int(state.get("storage") or 0)


def spawn(bench, name: str, x: float, rotor: bool) -> int:
    grid = node(
        bench,
        name,
        f"/shadow-test-spawn?x={x}&y=0&z=0&owner=0&rotor={int(rotor)}",
        "POST",
    )["grid"]
    wait_until(lambda: runs(station(bench, name, grid)) > 2, 60, f"station {grid} runs")
    if rotor:
        wait_until(
            lambda: station(bench, name, grid).get("groupGrids") == 2,
            30,
            "the rotor top is attached",
        )
    return grid


def identity(bench, name: str, steam: int) -> int:
    return node(
        bench,
        name,
        f"/bot-ship-test-identity?name=convert{steam}&steamId={steam}",
        "POST",
    )["identityId"]


def person(bench, name: str, x: float, y: float, steam: int) -> tuple[int, int]:
    """A character body: its entity and identity."""
    owner = identity(bench, name, steam)
    return (
        node(
            bench,
            name,
            f"/hand-drill-test-spawn?x={x}&y={y}&z=0&owner={owner}",
            "POST",
        )["id"],
        owner,
    )


def ore(bench, name: str, x: float, y: float = 0) -> None:
    node(bench, name, f"/test-spawn-floating?x={x}&y={y}&z=0", "POST")


def tool(bench, arguments: list[str], label: str) -> subprocess.CompletedProcess:
    package = bench_module.HOST.package
    executable = {
        "registry": ["dotnet", str(package / "registry/ClusterRegistry.dll")],
        "world": ["dotnet", str(package / "tools/MagnetarWorld/MagnetarWorld.dll")],
    }[label]
    started = time.time()
    done = subprocess.run(
        executable + arguments,
        capture_output=True,
        text=True,
        env=bench.cluster._tool_env(),
        timeout=3600,
    )
    bench.record(
        f"{label}-{arguments[0]}-{int(started)}.log",
        f"$ {' '.join(executable + arguments)}\nexit {done.returncode} in {time.time() - started:.1f}s\n"
        + done.stdout
        + done.stderr,
    )
    return done


def row(bench, grid: int) -> dict | None:
    return next(
        (r for r in bench.cluster.get("/registry/units") if r["Unit"] == grid), None
    )


def admin(bench, path: str, method: str = "GET", body=None):
    """The Gateway admin contract (/admin/v1); the answer's data."""
    headers = {"Idempotency-Key": str(uuid.uuid4())} if method != "GET" else None
    answer = bench.cluster._request(
        method,
        "/admin/v1" + path,
        bench.cluster.config.gateway_control,
        60,
        body=body,
        headers=headers,
    )
    return answer.get("data", answer) if isinstance(answer, dict) else answer


def lobby_set(bench, body: dict, label: str) -> dict:
    """PUT /lobby and wait past the Gateway's 5 minute placement limit for the operation to end."""
    started = admin(bench, "/lobby", "PUT", body)
    return wait_until(
        lambda: (o := admin(bench, "/operations/" + started["operationId"]))["state"]
        != "Running"
        and o,
        330,
        label,
    )


def lobby_units_only(bench) -> None:
    """SE-2945: a lobby made from a blueprint is a unit of its own, and a move keeps it one."""
    revision = int(admin(bench, "/lobby").get("revision") or 0)
    created = lobby_set(
        bench,
        {"expectedRevision": revision, "blueprintXml": LOBBY_BLUEPRINT},
        "lobby: the blueprint station is placed",
    )
    lobby = admin(bench, "/lobby")
    anchor = lobby.get("anchor") or {}
    grid = int(anchor.get("gridId") or 0)
    placed = row(bench, grid) if grid else None
    bench.check(
        "a lobby made from a blueprint is placed alone in a unit of its own, owned by its node",
        created.get("state") == "Succeeded"
        and (created.get("result") or {}).get("partition") == "0"
        and anchor.get("unit") == grid
        and lobby.get("state") == "assigned"
        and placed is not None
        and not placed["Offline"]
        and placed["Owner"]["Node"] == lobby.get("owner"),
        json.dumps({"operation": created, "lobby": lobby, "row": placed})[:800],
    )
    if not grid:
        return
    # 200 km further out along x: clear of the converted world, which sits within a few km of the origin
    to = {axis: float(anchor["position"][axis]) for axis in "xyz"}
    to["x"] += 200_000 if to["x"] >= 0 else -200_000
    moved = lobby_set(
        bench,
        {"expectedRevision": lobby["revision"], "gridId": grid, "position": to},
        "lobby: the station is moved",
    )
    lobby = admin(bench, "/lobby")
    anchor = lobby.get("anchor") or {}
    bench.check(
        "the lobby station moves to the new site and stays its unit",
        moved.get("state") == "Succeeded"
        and anchor.get("unit") == grid
        and abs(float((moved.get("result") or {}).get("x", "nan")) - to["x"]) <= 1
        and lobby.get("state") == "assigned",
        json.dumps({"operation": moved, "lobby": lobby})[:800],
    )


def registry_counts(registry) -> dict:
    db = sqlite3.connect(f"file:{registry / 'registry.db'}?mode=ro", uri=True)

    def state(key: str):
        found = db.execute("select v from state where k=?", (key,)).fetchone()
        return json.loads(found[0]) if found else None

    def count(table: str) -> int:
        return db.execute(f"select count(*) from {table}").fetchone()[0]

    try:
        return {
            "unitFormat": state("UnitFormat") or 0,
            "partitions": count("Partitions"),
            "saves": count("Saves"),
            "archivedSaves": count("ArchivedSaves"),
            "offlinePartitions": len(state("OfflinePartitions") or {}),
            "clientPartitions": len(state("ClientPartitions") or {}),
            "manifest": len((state("CleanShutdown") or {}).get("Manifest") or []),
            "unitRiders": count("UnitRiders"),
            "characterHomes": len(state("CharacterHomes") or {}),
        }
    finally:
        db.close()


def grid_lists(registry) -> tuple[dict, dict, dict]:
    """SE-2945: the offline partitions' grid ids, the units' grid lists and their saves' stamps."""
    db = sqlite3.connect(f"file:{registry / 'registry.db'}?mode=ro", uri=True)
    try:
        found = db.execute("select v from state where k='OfflinePartitions'").fetchone()
        offline = {
            int(k): [g["id"] for g in (row.get("Grids") or [])]
            for k, row in (json.loads(found[0]) if found else {}).items()
        }
        lists = {
            int(k): json.loads(v)
            for k, v in db.execute("select k, v from UnitGridRows").fetchall()
        }
        stamps = {
            int(k): json.loads(v)["Stamp"]
            for k, v in db.execute("select k, v from UnitSaves").fetchall()
        }
        return offline, lists, stamps
    finally:
        db.close()


def current_lists(lists: dict, stamps: dict) -> dict[int, list[int]]:
    """The grid ids of the lists that hold for their unit's newest save."""
    return {
        unit: sorted(g["id"] for g in row["Grids"])
        for unit, row in lists.items()
        if stamps.get(unit) == row["Stamp"]
    }


def stamp_format_1(registry) -> None:
    """The first converter's stamp, on a world whose only unit was made at runtime."""
    db = sqlite3.connect(registry / "registry.db")
    try:
        db.execute(
            "insert or replace into state(k, v) values ('UnitFormat', ?)", (b"1",)
        )
        db.commit()
        db.execute("pragma wal_checkpoint(truncate)")
    finally:
        db.close()


def add_homes(registry, homes: dict[int, tuple[int, int]], homeless: list[int]) -> None:
    """Character homes as joins leave them (the scenario has no client): steam id -> (identity, body entity). The
    clients in ``homeless`` lose the character row the nodes reported for them."""
    db = sqlite3.connect(registry / "registry.db")
    try:
        found = db.execute("select v from state where k='CharacterHomes'").fetchone()
        rows = json.loads(found[0]) if found else {}
        # A home names the partition its body was in; the conversion removes that partition.
        partition = int(db.execute("select k from Partitions limit 1").fetchone()[0])
        for steam, (who, entity) in homes.items():
            rows[str(steam)] = {
                "Identity": who,
                "Entity": entity,
                "Partition": partition,
                "Node": "",
                "Updated": "2026-12-20T00:00:00+00:00",
            }
        db.execute(
            "insert or replace into state(k, v) values ('CharacterHomes', ?)",
            (json.dumps(rows).encode(),),
        )
        found = db.execute("select v from state where k='CharacterUnits'").fetchone()
        people = json.loads(found[0]) if found else {}
        for steam in homeless:
            people.pop(str(steam), None)
        db.execute(
            "insert or replace into state(k, v) values ('CharacterUnits', ?)",
            (json.dumps(people).encode(),),
        )
        db.commit()
        db.execute("pragma wal_checkpoint(truncate)")
    finally:
        db.close()


def character_rows(registry) -> tuple[dict, dict]:
    """SE-2940's character unit rows and the saves of bodies alone, by client."""
    db = sqlite3.connect(f"file:{registry / 'registry.db'}?mode=ro", uri=True)
    try:
        found = db.execute("select v from state where k='CharacterUnits'").fetchone()
        saves = dict(db.execute("select k, v from CharacterSaves").fetchall())
        return json.loads(found[0]) if found else {}, {
            k: json.loads(v) for k, v in saves.items()
        }
    finally:
        db.close()


def scenario(bench) -> None:
    under_test = use_source_build(bench, source_build())
    bench.start_cluster()
    # A world from before SE-2939: grids stay in their partitions unless made units below.
    bench.cluster.handover_config({"unit.lifecycle": "false"})
    rotor = spawn(bench, N1, 20000.0, rotor=True)
    plain = spawn(bench, N2, 40000.0, rotor=False)
    lounge = node(bench, N1, "/rich-test-spawn?kind=lounge&x=24000&y=0&z=0", "POST")[
        "grids"
    ][0]["grid"]
    seated = identity(bench, N1, 76561190000029441)
    pilot = node(
        bench, N1, f"/bot-ship-test-pilot?grid={lounge}&owner={seated}", "POST"
    )["pilot"]
    # The station's box is y -1.25 to 3.75 (cells 0 and 1 of 2.5 m): 5 m is above its deck, within 3 m.
    aboard, _ = person(bench, N1, 20018.75, 5.0, 76561190000029442)
    lone, lone_identity = person(bench, N2, 60000.0, 0.0, 76561190000029443)
    # Far from everything too, but no home names it.
    stray, _ = person(bench, N2, 40000.0, 5000.0, 76561190000029445)
    ore(bench, N1, 20000.0, 40.0)
    ore(bench, N1, -40000.0)
    bag = node(bench, N2, "/bag-test-spawn?x=40000&y=-15&z=0&count=1", "POST")
    # SE-2939: 3 km from the plain station, beyond its sphere plus unit.looseMeters (1000 m): a far rider.
    node(bench, N2, "/bag-test-spawn?x=40000&y=-3000&z=0&count=1", "POST")
    # Format 1: a station already an offline unit, loose ore beside it in a partition.
    old = spawn(bench, N2, 45000.0, rotor=False)
    bench.cluster.post(f"/registry/units/create?unit={old}&node={N2}")
    wait_until(lambda: (r := row(bench, old)) and r, 30, "the unit has a row")
    time.sleep(5)
    bench.cluster.post(f"/registry/units/unload?unit={old}")
    wait_until(
        lambda: row(bench, old)["Offline"], 120, "the format 1 unit goes offline"
    )
    ore(bench, N2, 45000.0, 30.0)
    # SE-2942: a unit node-1 still simulates at the clean stop, which writes its final save.
    held = spawn(bench, N1, -20000.0, rotor=False)
    # Viktor's rule (SE-2939): a ship landed on a pad without a lock is in the pad's unit. Both at rest, boxes 0.5 m
    # apart; a second ship 7.5 m off the pad stays its own unit.
    pad = spawn(bench, N1, 80000.0, rotor=False)
    landed = node(
        bench, N1, "/shadow-test-spawn?x=80000&y=5.5&z=0&owner=0&static=0&pb=0", "POST"
    )["grid"]
    apart = node(
        bench, N1, "/shadow-test-spawn?x=80000&y=0&z=10&owner=0&static=0&pb=0", "POST"
    )["grid"]
    bench.cluster.post(f"/registry/units/create?unit={held}&node={N1}")
    wait_until(lambda: (r := row(bench, held)) and r, 30, "the held unit has a row")
    bench.record(
        "spawned",
        {
            "rotor": rotor,
            "plain": plain,
            "lounge": lounge,
            "pilot": pilot,
            "aboard": aboard,
            "lone": lone,
            "stray": stray,
            "bag": bag,
            "old": old,
            "held": held,
            "pad": pad,
            "landed": landed,
            "apart": apart,
        },
    )
    # SE-2945: node-2's partitions go offline, their grids in the offers: the converter lists their units.
    _put_config(
        bench, N2, {"offline.graceSeconds": "0", "offline.minOnlineSeconds": "0"}
    )
    wait_until(
        lambda: any(
            r["grid"]["id"] == plain
            for r in bench.cluster.get("/registry/partitions/offline/grids")["grids"]
        ),
        240,
        "the plain station's partition goes offline",
    )
    time.sleep(3)
    before = runs(station(bench, N1, rotor))
    bench.check(
        "the cluster stops cleanly", bench.cluster.stop(grace=120), "graceful stop"
    )
    registry = bench.cluster.config.root / "gateway-registry"
    # The converter and everything after it run the build under test.
    under_test()
    stamp_format_1(registry)
    # The lone body's client has a home, and so has a client whose body no save holds.
    add_homes(
        registry,
        {
            76561190000029443: (lone_identity, lone),
            76561190000029446: (144115188075855999, 1),
        },
        homeless=[76561190000029445],
    )
    work = bench.run_root / "convert"
    plan = work / "plan.json"
    work.mkdir(parents=True, exist_ok=True)

    done = tool(
        bench, ["--convert-units", "plan", str(registry), str(plan)], "registry"
    )
    bench.check("plan", done.returncode == 0, done.stdout.strip() + done.stderr.strip())
    dry = tool(bench, ["to-units", str(plan), str(work / "dry"), "--dry-run"], "world")
    bench.check("to-units --dry-run", dry.returncode == 0, dry.stdout.strip()[-400:])
    real = tool(bench, ["to-units", str(plan), str(work / "out")], "world")
    bench.check("to-units", real.returncode == 0, real.stdout.strip()[-400:])
    dry_counts = json.loads((work / "dry/result.json").read_text())["counts"]
    counts = json.loads((work / "out/result.json").read_text())["counts"]
    dry_counts.pop("seconds"), counts.pop("seconds")
    bench.check(
        "the dry run writes only its report, with the real run's counts",
        sorted(p.name for p in (work / "dry").iterdir()) == ["result.json"]
        and dry_counts == counts,
        json.dumps({"dry": dry_counts, "real": counts}),
    )
    bench.record("convert-counts", counts)
    lines = [
        json.loads(line) for line in (work / "out/units.jsonl").read_text().splitlines()
    ]
    units = {line["unit"]: line for line in lines}
    # No grid is lost or doubled, by ids: every grid the saves and the format 1 units held is in exactly one unit, and
    # so is every grid the scenario made.
    result = json.loads((work / "out/result.json").read_text())
    kept = [
        json.loads(line)
        for line in (work / "out/boxes.jsonl").read_text().splitlines()
        if line
    ]
    out_ids = [g for u in lines for g in u["grids"]] + [
        g for u in kept for g in u["grids"]
    ]
    saved_ids = {g for save in result["saves"] for g in save["grids"]}
    made = {rotor, plain, lounge, old, held, pad, landed, apart}
    bench.check(
        "grid ids: the grids read are the grids in the units, each once, the scenario's own among them",
        len(out_ids) == len(set(out_ids)) == result["counts"]["gridsRead"]
        and saved_ids <= set(out_ids)
        and made <= set(out_ids)
        and not result["problems"],
        json.dumps(
            {
                "out": len(out_ids),
                "distinct": len(set(out_ids)),
                "read": result["counts"].get("gridsRead"),
                "savedNotOut": sorted(saved_ids - set(out_ids)),
                "madeNotOut": sorted(made - set(out_ids)),
            }
        ),
    )
    characters = {
        c["Entity"]: c
        for c in map(
            json.loads, (work / "out/characters.jsonl").read_text().splitlines()
        )
    }
    bench.check(
        "seated: the lounge is a unit and its pilot a seated character of it",
        lounge in units
        and characters.get(pilot, {}).get("Kind") == "seated"
        and characters[pilot]["Unit"] == lounge,
        json.dumps(characters.get(pilot)),
    )
    bench.check(
        "aboard: the character beside the rotor station rides its unit",
        characters.get(aboard, {}).get("Kind") == "aboard"
        and aboard in units.get(rotor, {}).get("members", []),
        json.dumps(characters.get(aboard)),
    )
    bench.check(
        "lone: the character far away is no unit, its builder goes with its row",
        characters.get(lone, {}).get("Kind") == "lone"
        and characters[lone]["Unit"] == 0
        and "MyObjectBuilder_Character"
        in base64.b64decode(characters[lone].get("Body") or "").decode(errors="replace")
        and characters[lone]["BodyAt"] > 0
        and lone not in units
        and not any(lone in u["members"] for u in units.values()),
        json.dumps({k: v for k, v in characters.get(lone, {}).items() if k != "Body"}),
    )
    bench.check(
        "stray: a living body off every unit that no client names is dropped, in no unit's save",
        stray not in characters
        and not any(stray in u["members"] for u in units.values())
        and counts["dropped"].get("Character (no client)") == 1,
        json.dumps(counts["dropped"]),
    )
    bench.check(
        "resting (SE-2939): the ship landed on the pad without a lock is in the pad's unit, the one 7.5 m off is not",
        landed in units.get(pad, {}).get("members", [])
        and landed not in units
        and apart in units
        and apart not in units.get(pad, {}).get("members", [])
        and counts["restJoins"] >= 1,
        json.dumps(
            {
                "pad": units.get(pad, {}).get("members"),
                "restJoins": counts.get("restJoins"),
                "restUnits": counts.get("restUnits"),
            }
        ),
    )
    plain_members = units.get(plain, {}).get("members", [])
    bench.check(
        "loose (SE-2939): the near ores and both bags ride, the far bag as a far rider, the ore 20 km out is dropped",
        len(plain_members) >= 3  # the station and both bags
        and len(units.get(rotor, {}).get("members", []))
        >= 4  # two grids, the person, the ore
        and counts["looseRiding"] >= 5  # the person, both bags, two ores
        and counts["dropped"]
        == {"Character (no client)": 1, "FloatingObject (beyond unit.looseMeters)": 1}
        and len(riders := units.get(plain, {}).get("riders", [])) == 1
        and math.dist(riders[0], (40000, -3000, 0)) < 5,
        json.dumps(
            {k: counts[k] for k in ("looseRiding", "looseRidingGap", "dropped")}
        ),
    )
    bench.check(
        "format 1: the existing unit takes the ore beside it, whole, and nothing else of it changes",
        counts["format1Units"] == 2  # the old one and the held one
        and counts["format1UnitsExtended"] >= 1
        and units.get(old, {}).get("replace") is True
        and len(units[old]["members"]) == 2,
        json.dumps(units.get(old, {}).get("members")),
    )
    offline_grids, old_lists, old_stamps = grid_lists(registry)
    known = {g for grids in offline_grids.values() for g in grids} | {
        g for grids in current_lists(old_lists, old_stamps).values() for g in grids
    }
    listable = {u for u, line in units.items() if set(line["grids"]) <= known}
    # A source build from before SE-2945 writes no grid list for the format 1 unit, so apply has none to carry over.
    old_listed = old in current_lists(old_lists, old_stamps)
    done = tool(
        bench,
        ["--convert-units", "apply", str(registry), str(work / "out")],
        "registry",
    )
    bench.check(
        "apply", done.returncode == 0, done.stdout.strip() + done.stderr.strip()
    )
    _, new_lists, new_stamps = grid_lists(registry)
    lists = current_lists(new_lists, new_stamps)
    printed = re.search(r"(\d+)/(\d+) with grid lists", done.stdout)
    bench.check(
        "SE-2945: apply writes the grid list of every unit whose grids the offline rows or a format 1 list know, and of"
        " no other unit: the plain station's among them, the parked format 1 unit's if the source build listed it,"
        " the held unit's not",
        plain in listable
        and (old in listable or not old_listed)
        and held not in listable
        and all(lists.get(u) == sorted(units[u]["grids"]) for u in listable)
        and not any(u in lists for u in set(units) - listable)
        and printed is not None
        and int(printed[1]) == len(listable)
        and int(printed[2]) == len(units),
        json.dumps(
            {
                "offlinePartitions": len(offline_grids),
                "format1Listed": old_listed,
                "listable": sorted(listable),
                "listed": sorted(u for u in lists if u in units),
                "unlisted": sorted(set(units) - listable),
                "printed": printed[0] if printed else None,
            }
        ),
    )
    early = tool(
        bench,
        ["--convert-units", "cleanup", str(registry), str(work / "cleanup-early.json")],
        "registry",
    )
    bench.check(
        "the cleanup of the partition save files waits: the converted cluster has not run yet (the rollback window)",
        early.returncode == 0
        and "not yet" in early.stdout
        and json.loads((work / "cleanup-early.json").read_text())["files"] == [],
        early.stdout.strip()[-300:],
    )
    bench.check(
        "the unit simulated at the stop is parked",
        "1 owned units parked" in done.stdout,
        done.stdout.strip()[-300:],
    )
    boxed = re.search(r"(\d+)/(\d+) units with grid boxes", done.stdout)
    bench.check(
        "every unit row has its grid boxes, the format 1 ones too (SE-2943)",
        boxed is not None and boxed[1] == boxed[2] and int(boxed[2]) > 0,
        boxed[0] if boxed else done.stdout.strip()[-300:],
    )
    after = registry_counts(registry)
    bench.check(
        "unit format 2, and no partition row, save, offline row, client route, character home or manifest entry left;"
        " the far bag's"
        " unit has its far riders",
        after["unitFormat"] == 2
        and after["archivedSaves"] > 0
        and after["unitRiders"] == 1
        and all(
            after[key] == 0
            for key in (
                "partitions",
                "saves",
                "offlinePartitions",
                "clientPartitions",
                "manifest",
                "characterHomes",
            )
        ),
        json.dumps(after),
    )
    people, bodies = character_rows(registry)
    lone_row = people.get("76561190000029443", {})
    lone_save = bodies.get("76561190000029443", {})
    bench.check(
        "character rows: written anew with no node, the seated and aboard bodies' carry their unit, the lone body's has"
        " its save, the stray body and a home without a body get none",
        people.get("76561190000029441", {}).get("Carrier") == lounge
        and people.get("76561190000029442", {}).get("Carrier") == rotor
        and lone_row.get("Character") == lone
        and lone_row.get("Carrier") == 0
        and not any(r.get("Dead") or r.get("Node") for r in people.values())
        and "76561190000029445" not in people
        and "76561190000029446" not in people
        # The harness's own client body at the origin is alone too.
        and "76561190000029443" in bodies
        and all(people[k]["Carrier"] == 0 for k in bodies)
        and lone_save.get("Character") == lone
        and "MyObjectBuilder_Character"
        in base64.b64decode(lone_save.get("Body") or "").decode(errors="replace")
        and lone_save.get("At", 0) > 0,
        json.dumps(
            {
                "rows": people,
                "saves": {k: v.get("Character") for k, v in bodies.items()},
            }
        ),
    )
    # An update of the converted cluster runs the three steps again (the deploy hook does on every update): nothing to
    # do, every step passes, and the registry stays as it is.
    converted = registry_counts(registry)
    second = work / "second"
    second.mkdir(exist_ok=True)
    again = tool(
        bench,
        ["--convert-units", "plan", str(registry), str(second / "plan.json")],
        "registry",
    )
    replan = (
        json.loads((second / "plan.json").read_text())
        if (second / "plan.json").is_file()
        else {}
    )
    redo = tool(
        bench, ["to-units", str(second / "plan.json"), str(second / "out")], "world"
    )
    redone = (
        json.loads((second / "out/result.json").read_text())
        if (second / "out/result.json").is_file()
        else {}
    )
    reapply = tool(
        bench,
        ["--convert-units", "apply", str(registry), str(second / "out")],
        "registry",
    )
    bench.check(
        "a second conversion of the converted registry: plan, to-units and apply pass with nothing to do, and the"
        " registry is unchanged",
        again.returncode == 0
        and "already converted" in again.stdout
        and replan.get("converted") is True
        and replan.get("saves") == []
        and replan.get("problems") == []
        and redo.returncode == 0
        and redone.get("converted") is True
        and redone.get("problems") == []
        and reapply.returncode == 0
        and "nothing to do" in reapply.stdout
        and registry_counts(registry) == converted,
        json.dumps(
            {
                "plan": (again.returncode, again.stdout.strip()[-200:]),
                "toUnits": (redo.returncode, redo.stdout.strip()[-200:]),
                "apply": (
                    reapply.returncode,
                    (reapply.stdout + reapply.stderr).strip()[-200:],
                ),
            }
        ),
    )
    stale = tool(
        bench,
        ["--convert-units", "apply", str(registry), str(work / "out")],
        "registry",
    )
    bench.check(
        "apply of a real conversion's output to the converted registry is refused",
        stale.returncode != 0 and "unit format 2" in stale.stderr,
        stale.stderr.strip()[-300:],
    )
    # A plan that fails says why on its output and in the plan file, which is all a caller like the deploy hook reads.
    (work / "no-registry").mkdir(exist_ok=True)
    failed = tool(
        bench,
        [
            "--convert-units",
            "plan",
            str(work / "no-registry"),
            str(second / "failed.json"),
        ],
        "registry",
    )
    reason = (
        json.loads((second / "failed.json").read_text())
        if (second / "failed.json").is_file()
        else {}
    )
    bench.check(
        "a failing plan prints its reason and writes it into the plan's problems",
        failed.returncode != 0
        and "plan: refused: No registry in" in failed.stdout
        and any("No registry in" in p for p in reason.get("problems") or []),
        json.dumps({"stdout": failed.stdout.strip()[-300:], "plan": reason}),
    )

    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    # The converter's lists, served at once: a node's backfill posts no list for a unit that has one.
    served = bench.cluster.get("/registry/units/offline/grids")
    by_unit: dict[int, list[int]] = {}
    for r in served["grids"]:
        by_unit.setdefault(r["unit"], []).append(r["grid"]["id"])
    offline_units = [
        r["Unit"] for r in bench.cluster.get("/registry/units") if r["Offline"]
    ]
    bench.check(
        "SE-2945: the started Registry lists every grid of the converted units with lists, each naming its unit; the"
        " others are counted unknown",
        all(sorted(by_unit.get(u, [])) == sorted(units[u]["grids"]) for u in listable)
        and served["unknown"] <= len(offline_units) - len(listable),
        json.dumps(
            {
                "unknown": served["unknown"],
                "offlineUnits": len(offline_units),
                "listed": {u: by_unit.get(u) for u in sorted(listable)},
            }
        ),
    )
    lifecycle = bench.cluster.get("/registry/status").get("lifecycle") or {}
    named = {
        u["Unit"] for u in (lifecycle.get("LastShutdown") or {}).get("Units") or []
    }
    bench.check(
        "the converted world starts warm, its stop marker naming every unit (SE-2942)",
        lifecycle.get("Startup") == 0 and {rotor, plain, lounge, old, held} <= named,
        f"Startup {lifecycle.get('Startup')}, {len(named)} units named",
    )
    # The converted world runs as a current cluster does: SE-2939's unit pass on.
    got = bench.cluster.handover_config() or {}
    values = got.get("values") or got.get("Values") or got
    bench.cluster.handover_config({"unit.lifecycle": "true"})
    bench.check(
        "the converted world starts with unit.placement on (SE-2943)",
        str(values.get("unit.placement", "")).lower() == "true",
        json.dumps(values)[:400],
    )
    every = bench.cluster.get("/registry/units")
    named = {
        r["Unit"]: [p.get("PartitionId") for p in json.loads(r["RespawnPoints"])]
        for r in every
        if r.get("RespawnPoints")
    }
    bench.check(
        "no unit's respawn point names a partition: each names its unit",
        all(all(p == unit for p in points) for unit, points in named.items()),
        json.dumps(named)[:400],
    )
    # The client whose body no save holds had a home in a partition the conversion removed: its join must not go
    # looking for that partition. With no row and no home there is no route, and the join takes the default backend.
    try:
        route = bench.cluster.get("/registry/client-routes?client=76561190000029446")
    except Exception as failure:
        route = {"error": str(failure)[:200]}
    bench.check(
        "a client whose home named a removed partition gets no route from it",
        "error" in route,
        json.dumps(route),
    )
    rows = {grid: row(bench, grid) for grid in (rotor, plain, lounge, old, held)}
    bench.check(
        "every station, the lounge and the held unit are offline unit rows with their box, grid boxes and rest flag",
        all(
            r
            and r["Offline"]
            and r["Sphere"]
            and len(r.get("Box") or []) == 6
            and r.get("GridBoxes")
            and all(len(b) == 6 for b in r["GridBoxes"])
            and r.get("AtRest") is not None
            for r in rows.values()
        ),
        json.dumps(rows),
    )
    # The format 1 units had no partition census. Only their saved grids can supply the missing rows.
    for grid in (old, held):
        npc = wait_until(
            lambda: (g := census_row(bench, grid)) and g.get("o") and g,
            45,
            f"offline census row for {grid}",
        )
        source = f"NPC census backfill: unit {grid} (save {new_stamps[grid]}): 1 rows"
        readers = [name for name in (N1, N2) if log_lines(bench, name, source)]
        bench.check(
            f"a node read unit {grid}'s ownerless grid from its offline save",
            bool(readers) and npc["k"] == "unowned" and row(bench, grid)["Offline"],
            json.dumps({"readers": readers, "row": npc}),
        )
    time.sleep(10)
    held = {
        grid: {name: station(bench, name, grid) for name in (N1, N2)}
        for grid in (rotor, plain)
    }
    bench.check(
        "no node holds a converted station",
        not any(s["present"] for states in held.values() for s in states.values()),
        json.dumps(held),
    )
    bench.cluster.post(f"/registry/units/load?unit={rotor}&node={N2}")
    loaded = wait_until(
        lambda: (s := station(bench, N2, rotor))["present"]
        and not s["ghost"]
        and s.get("groupGrids") == 2
        and s,
        120,
        "node-2 builds the loaded station",
    )
    bench.check(
        "both grids of the rotor station are loaded",
        loaded.get("groupGrids") == 2,
        json.dumps(loaded),
    )
    resumed = runs(loaded)
    bench.check(
        "the station resumes from the count it stopped with",
        resumed >= before,
        f"runs {resumed}, before the stop {before}",
    )
    later = wait_until(
        lambda: runs(station(bench, N2, rotor)) > resumed
        and runs(station(bench, N2, rotor)),
        60,
        "the station runs on node-2",
    )
    bench.check("simulated again", later > resumed, f"{resumed} -> {later}")
    # SE-2945's admin menu rules on a node of the converted world (Shared/Cluster/ClusterSelfTest.AdminMenu.cs).
    try:
        selftest = node(bench, N1, "/self-test?section=admin-menu")
    except Exception as failure:  # a failing section answers an error
        selftest = {"error": str(failure)[:600]}
    bench.check(
        "node self-test admin-menu",
        selftest.get("ok") is True and selftest.get("ran") == ["admin-menu"],
        json.dumps(selftest)[:600],
    )
    lobby_units_only(bench)
    # No join goes looking for a partition a character home named, and no node logs a refused partition (SE-2943's
    # PARTITIONS OFF lines, gone with the partition code since SE-2946).
    stale = ("PARTITIONS OFF", "character home partition", "is routed to client")
    refused = {
        path.name: n
        for path in sorted(
            [
                *bench.run_root.glob("*.log*"),
                *bench.run_root.glob("node-*-data/SpaceEngineersDedicated_*.log"),
            ]
        )
        if (n := sum(path.read_text(errors="replace").count(x) for x in stale))
    }
    bench.check(
        "no stale home partition or route pin line in the Gateway's or any node's log",
        not refused,
        json.dumps(refused),
    )

    # The cleanup after the converted cluster has served on units and stopped cleanly: every archived partition save
    # file goes, nothing else.
    bench.check(
        "the converted cluster stops cleanly", bench.cluster.stop(grace=120), "stop"
    )

    def saves_on_disk() -> dict[str, int]:
        return {
            str(f): f.stat().st_size
            for f in bench.run_root.glob("**/cluster/saves/P-*/g*-s*.mps")
        }

    before_files = saves_on_disk()
    cleanup = tool(
        bench,
        [
            "--convert-units",
            "cleanup",
            str(registry),
            str(work / "cleanup.json"),
            "--min-hours",
            "0",
            "--delete",
        ],
        "registry",
    )
    listed = json.loads((work / "cleanup.json").read_text())["files"]
    after_files = saves_on_disk()
    gone = set(before_files) - set(after_files)
    again = tool(
        bench,
        ["--convert-units", "cleanup", str(registry), str(work / "cleanup-again.json")],
        "registry",
    )
    sizes = {
        "before": [len(before_files), sum(before_files.values())],
        "after": [len(after_files), sum(after_files.values())],
        "listed": len(listed),
    }
    bench.record("cleanup", sizes)
    bench.check(
        "cleanup: the listed partition save files are deleted, no other file, and a second cleanup has nothing to do",
        cleanup.returncode == 0
        and len(listed) > 0
        and gone == {f for f in listed if f in before_files}
        and not any(f in after_files for f in listed)
        and not any(Path(f).exists() for f in listed)
        and again.returncode == 0
        and "cleaned already" in again.stdout,
        json.dumps({**sizes, "stdout": cleanup.stdout.strip()[-300:]}),
    )


scenario.regular_nodes = 2


def main() -> int:
    source_build()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-convert")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-CONVERT",
        "SE-2882, SE-2944: the offline unit converter on a stopped cluster",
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
    os.environ.setdefault("CLUSTER_LEASE_TTL_SECONDS", "6")
    sys.exit(main())
