"""SE-2534: a client running OctahedronMod's VoxelRegions keeps its generated planet and gets only the edited regions.

A node sent a player inside a planet's storage box the whole saved storage on the ordered reliable channel (45.5 MiB for
EarthLike on Octahedron), and block placements queued behind it. P2-VOX-REGIONS, WA + two nodes, the Earth planet world.
node-1 cuts a 64 m pit at the surface, then:

* ``vanilla``: a client without the mod gets the planet with its content (``data?: True``) and no region traffic.
* ``mod``: a client with the mod's two region scripts as a Pulsar client mod (``SE2534_MOD_DIR``, staged under a fake
  Workshop id) says Hello; node-1 sends it the planet without content, the client teleports into the pit and fetches
  the pit's regions, each written and read back equal (``mismatched=0``).
* ``change``: node-1 cuts a second cube next to the pit; the client fetches its new content.
* ``handover``: node-1 hands the client's partition to node-2, which serves the client from the marker the handover
  carried: no planet content, nothing fetched again.
* ``retire``: 1.5 km up, the regions go back to the generated terrain.
* ``reconnect``: the same client data folder joins again and returns to the pit: every region comes from its cache,
  none is fetched.

``voxelRegions.range`` is 200 m, so the retire leg needs no long flight.
"""

from __future__ import annotations

import json
import os
import re
import shutil
import time
from pathlib import Path

from cluster import wait_until
from hostenv import HOST
from scenarios_core import _handover_url, _lines, _partitions
from scenarios_offline import _put_config
from scenarios_planet import (
    _earthlike,
    _hash,
    _node,
    _query,
    _require,
    _try,
    planet_template,
)

CLIENT_ID = 1234567895
MOD_ID = 902534
PIT = 64
RANGE = 200
MOD_SCRIPTS = ("VoxelRegions.cs", "VoxelRegionCodec.cs")
SUMMARY = re.compile(
    r"voxel_regions summary announced=(\d+) fetched=(\d+) cache=(\d+) equal=(\d+) applied=(\d+) retired=(\d+)"
    r" damaged=(\d+) mismatched=(\d+) bytes=(\d+)"
)
FIELDS = (
    "announced",
    "fetched",
    "cache",
    "equal",
    "applied",
    "retired",
    "damaged",
    "mismatched",
    "bytes",
)
PLANET_LOAD = re.compile(
    r"MyVoxelReplicable\.OnLoad - isUserCreated:\w+ isFromPrefab:True contentChanged:(\w+) data\?: (\w+)"
)


def _stage_mod() -> Path:
    """The two region scripts as a client mod under a fake Workshop id next to the client's Bin64."""
    source = Path(os.environ.get("SE2534_MOD_DIR", "")).expanduser()
    scripts = source / "Data/Scripts/OctahedronMod"
    if not all((scripts / name).is_file() for name in MOD_SCRIPTS):
        raise RuntimeError(
            f"SE2534_MOD_DIR must hold OctahedronMod's {MOD_SCRIPTS} under Data/Scripts/OctahedronMod"
        )
    target = (
        HOST.client_bin64 / "../../../workshop/content/244850" / str(MOD_ID)
    ).resolve()
    shutil.rmtree(target, ignore_errors=True)
    (target / "Data/Scripts/OctahedronMod").mkdir(parents=True)
    for name in MOD_SCRIPTS:
        shutil.copy2(scripts / name, target / "Data/Scripts/OctahedronMod" / name)
    return target


def _game_log(bench) -> Path | None:
    client = bench.clients.get(CLIENT_ID)
    logs = (
        sorted(
            client.user_data.glob("SpaceEngineers_*.log"),
            key=lambda f: f.stat().st_mtime,
        )
        if client
        else []
    )
    return logs[-1] if logs else None


def _client_lines(bench, pattern: re.Pattern) -> list[re.Match]:
    log = _game_log(bench)
    if log is None:
        return []
    return [
        m
        for m in (
            pattern.search(line)
            for line in log.read_text(errors="replace").splitlines()
        )
        if m
    ]


def _planet_loads(bench) -> list[re.Match]:
    # The character can spawn before the client logs the planet load.
    return _try(
        lambda: wait_until(
            lambda: _client_lines(bench, PLANET_LOAD), 30, "planet load", interval=1
        ),
        [],
    )


def _summary(bench) -> dict:
    found = _client_lines(bench, SUMMARY)
    return dict(zip(FIELDS, map(int, found[-1].groups()))) if found else {}


def _wait_summary(bench, label: str, predicate, timeout: float = 90) -> dict:
    found = _try(
        lambda: wait_until(
            lambda: (s := _summary(bench)) and predicate(s) and s,
            timeout,
            label,
            interval=2,
        )
    )
    summary = found or _summary(bench)
    bench.record(f"summary-{label}", summary)
    return summary


def _join(bench, mods: tuple[int, ...]) -> dict:
    if CLIENT_ID in bench.clients:
        bench.kill_client(CLIENT_ID)
        # End the old session now so the new join skips the 120 s transport timeout.
        bench.cluster.post(
            f"/admission/kick?user={CLIENT_ID}&reason=reconnect&cause=test-voxel-rejoin"
        )
    bench.start_client(CLIENT_ID, 24158, render=False, mods=mods)
    return bench.wait_spawned(CLIENT_ID)


def _teleport(bench, position) -> None:
    bench.apis[CLIENT_ID].character_teleport(*position)


def p2_vox_regions(bench) -> None:
    mod_dir = _stage_mod()
    try:
        _run(bench)
    finally:
        shutil.rmtree(mod_dir, ignore_errors=True)


def _run(bench) -> None:
    planet_template(bench)
    bench.start_cluster(nodes=["wa-1", "node-1", "node-2"])
    bench.cluster.post("/automatic/pause")
    for node in ("node-1", "node-2"):
        _put_config(
            bench, node, {"offline.enabled": "false", "voxelRegions.range": str(RANGE)}
        )
    storage, center, _ = _earthlike(bench)
    site = _node(
        bench,
        "node-1",
        f"/voxel-fence-test-site?storage={storage}&depth=0&size={PIT}&dx=0&dy=1&dz=0",
    )
    bench.record("site", site)
    pit = _query(storage, *site["min"], PIT)
    pristine = _hash(bench, "node-1", pit)
    bench.record(
        "cut",
        _node(bench, "node-1", f"/voxel-test-write?{pit}&content=0&material=0", "POST"),
    )
    _require(
        bench,
        "setup: node-1 cut the pit",
        _hash(bench, "node-1", pit) not in (None, pristine),
    )

    # vanilla: the planet with its content, no region traffic
    _join(bench, ())
    loads = _planet_loads(bench)
    bench.record("vanilla-planet-loads", [m.group(0) for m in loads])
    bench.check(
        "vanilla: a client without the mod gets the edited planet's content",
        any(m.group(2) == "True" for m in loads),
        json.dumps([m.group(0) for m in loads])[:400],
    )

    # mod: Hello, a planet without content, the pit's regions fetched and equal after writing. A cache an
    # earlier run left in the client folder would answer from disk.
    shutil.rmtree(
        bench.clients[CLIENT_ID].user_data / f"Storage/{MOD_ID}.sbm_OctahedronMod",
        ignore_errors=True,
    )
    hellos = len(_lines(bench, "node-1", rf"voxel_regions hello client={CLIENT_ID}"))
    started = time.monotonic()
    _join(bench, (MOD_ID,))
    joined_s = time.monotonic() - started
    loads = _planet_loads(bench)
    bench.check(
        "mod: node-1 took the client's Hello",
        len(_lines(bench, "node-1", rf"voxel_regions hello client={CLIENT_ID}"))
        > hellos,
    )
    bench.check(
        "mod: the client got the planet without content and kept its own",
        bool(loads) and all(m.groups() == ("False", "False") for m in loads),
        json.dumps([m.group(0) for m in loads])[:400],
    )
    _teleport(bench, site["spawn"])
    # A 64 m cut contains at least one aligned 32 m cube. Both channels are
    # uniform there, so the octree can store all eight regions in a parent.
    regions = 1
    for start in site["min"]:
        regions *= (start + PIT - 1) // 16 - start // 16 + 1
    arrived = _wait_summary(bench, "pit", lambda s: s["applied"] >= regions, timeout=25)
    bench.check(
        "mod: the client applied every pit region, including uniform air",
        arrived.get("applied", 0) >= regions,
        f"expected {regions}, got {arrived}",
    )
    bench.check(
        "mod: the client fetched the pit's regions and each one reads back equal",
        arrived.get("fetched", 0) >= 1
        and arrived.get("mismatched", 1) == 0
        and arrived.get("damaged", 1) == 0,
        json.dumps(arrived),
    )

    # change: a second cube next to the pit, cut while the client is there
    side = [site["min"][0] + PIT, site["min"][1], site["min"][2]]
    before = arrived.get("fetched", 0)
    bench.record(
        "change",
        _node(
            bench,
            "node-1",
            f"/voxel-test-write?{_query(storage, *side, 16)}&content=0&material=0",
            "POST",
        ),
    )
    changed = _wait_summary(bench, "change", lambda s: s["fetched"] > before)
    bench.check(
        "change: the client fetched the region node-1 changed",
        changed.get("fetched", 0) > before,
        json.dumps(changed),
    )

    # handover: node-2 serves the client from the carried marker
    partition = next(
        (
            p["id"]
            for p in _partitions(bench, "node-1")
            if CLIENT_ID in (p.get("clients") or [])
        ),
        None,
    )
    _require(
        bench, "handover: the client's partition is on node-1", partition is not None
    )
    loads_before = len(_client_lines(bench, PLANET_LOAD))
    reports_before = len(_lines(bench, "node-2", rf"voxel_regions client={CLIENT_ID} "))
    bench.record(
        "handover",
        bench.cluster.post(
            _handover_url(bench, partition, client=CLIENT_ID), timeout=300
        ),
    )
    served = _try(
        lambda: wait_until(
            lambda: len(_lines(bench, "node-2", rf"voxel_regions client={CLIENT_ID} "))
            > reports_before,
            60,
            "node-2 serves the client",
            interval=1,
        ),
        False,
    )
    hellos_node2 = _lines(bench, "node-2", rf"voxel_regions hello client={CLIENT_ID}")
    after = _summary(bench)
    reloads = _client_lines(bench, PLANET_LOAD)[loads_before:]
    bench.record(
        "handover-after",
        {
            "summary": after,
            "reloads": [m.group(0) for m in reloads],
            "node2Hellos": hellos_node2,
        },
    )
    bench.check(
        "handover: node-2 served the client, sent no planet content and nothing was fetched again",
        bool(served)
        and not any(m.group(2) == "True" for m in reloads)
        and after.get("fetched") == changed.get("fetched"),
        json.dumps(
            {
                "served": bool(served),
                "reloads": [m.group(0) for m in reloads],
                "summary": after,
            }
        )[:500],
    )

    # retire: out of range, back to the generated terrain
    out = [s - c for s, c in zip(site["spawn"], center)]
    scale = 1 + 1500 / sum(v * v for v in out) ** 0.5
    up = [c + v * scale for c, v in zip(center, out)]
    _teleport(bench, up)
    gone = _wait_summary(
        bench, "retire", lambda s: s["retired"] > 0 and s["applied"] == 0, timeout=60
    )
    bench.check(
        "retire: every applied region went back to the generated terrain",
        gone.get("applied") == 0 and gone.get("retired", 0) > 0,
        json.dumps(gone),
    )
    node_sent = _lines(bench, "node-1", rf"voxel_regions client={CLIENT_ID} ")

    # reconnect: the same data folder, every region from the cache
    _join(bench, (MOD_ID,))
    _teleport(bench, site["spawn"])
    cached = _wait_summary(
        bench, "reconnect", lambda s: s["cache"] + s["equal"] > 0 and s["applied"] > 0
    )
    bench.check(
        "reconnect: the regions came from the client's cache, none fetched again",
        cached.get("cache", 0) > 0 and cached.get("fetched", 1) == 0,
        json.dumps(cached),
    )
    bench.exercised(
        joinS=round(joined_s, 1),
        regionsExpected=regions,
        pit=arrived,
        change=changed,
        retire=gone,
        reconnect=cached,
        nodeReports=node_sent[-3:],
    )


SCENARIOS_VOXEL_REGIONS = {
    "P2-VOX-REGIONS": (
        p2_vox_regions,
        "SE-2534: a client with OctahedronMod keeps its generated planet and fetches only the edited regions near it",
        "2",
    ),
}
