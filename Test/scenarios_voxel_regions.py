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

SE-3339: a dead player has no position (it reads 0,0,0), so the mod took every region for out of range and put the
generated terrain back, while the node still counted the regions as announced: after a respawn nearby the player saw
none of the holes until the next login. P2-VOX-RESPAWN digs, kills the player and respawns it near the hole and 5 km
away, with a handover, at an asteroid and without the mod, and compares the hole's voxels on both nodes and on the
client (VoxelViewProbe).
"""

from __future__ import annotations

import json
import math
import os
import re
import shutil
import time
from pathlib import Path

from character_units_scenario import make_unit
from cluster import wait_until
from hostenv import HOST
from scenarios_core import _lines
from scenarios_offline import _put_config
from scenarios_planet import (
    _client_node,
    _earthlike,
    _hash,
    _node,
    _poll,
    _query,
    _require,
    _try,
    planet_template,
)
from scenarios_wa_ops import _points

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


def _join(bench, mods: tuple[int, ...], dev_plugins: tuple[Path, ...] = ()) -> dict:
    if CLIENT_ID in bench.clients:
        bench.kill_client(CLIENT_ID)
        # End the old session now so the new join skips the 120 s transport timeout.
        bench.cluster.post(
            f"/admission/kick?user={CLIENT_ID}&reason=reconnect&cause=test-voxel-rejoin"
        )
    bench.start_client(
        CLIENT_ID, 24158, render=False, mods=mods, dev_plugins=dev_plugins
    )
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
    _require(
        bench,
        "handover: the client's character is on node-1",
        _client_node(bench, CLIENT_ID) == "node-1",
    )
    loads_before = len(_client_lines(bench, PLANET_LOAD))
    reports_before = len(_lines(bench, "node-2", rf"voxel_regions client={CLIENT_ID} "))
    bench.record(
        "handover",
        bench.cluster.post(
            f"/registry/character-units/follow?client={CLIENT_ID}&source=node-1&target=node-2&unit=0&grant=-1"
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


HOLE = 16
PROBE = Path(__file__).parent / "VoxelViewProbe/VoxelViewProbe.xml"


def _client_hash(bench, storage: str, cube: list[int], size: int) -> str | None:
    """The hash of the client's own voxels, comparable with a node's /voxel-range-hash."""
    ask = bench.clients[CLIENT_ID].data / "tmp/voxel-read"
    out = ask.with_name("voxel-read.out")
    out.unlink(missing_ok=True)
    ask.with_name("voxel-read.part").write_text(
        " ".join(map(str, cube)) + f" {size} {storage}"
    )
    ask.with_name("voxel-read.part").rename(ask)
    return _poll(lambda: out.exists() and out.read_text(), 20, 0.2)


def _views(bench, storage: str, cube: list[int]) -> dict:
    query = _query(storage, *cube, HOLE)
    return {
        "node-1": _hash(bench, "node-1", query),
        "node-2": _hash(bench, "node-2", query),
        "client": _client_hash(bench, storage, cube, HOLE),
    }


def _die_and_respawn(bench, room: str, place: tuple[float, float, float]) -> dict:
    """The player dies and takes ``room``, which is at ``place``, on the respawn screen, as a player does it."""
    api = bench.apis[CLIENT_ID]
    died_on = _client_node(bench, CLIENT_ID)

    def lost() -> int:
        return bench.clients[CLIENT_ID].log.read_bytes().count(b"position lost")

    lost_before = lost()
    kill = _node(bench, died_on, f"/respawn-test-kill?userId={CLIENT_ID}", "POST")
    _require(
        bench,
        f"{room}: the player was killed",
        kill.get("killed") is True,
        json.dumps(kill),
    )
    died = time.monotonic()
    # Past the death countdown, and the respawn times seen on the live servers are 5 to 43 s
    time.sleep(12)
    selected = 0

    def respawned() -> bool:
        nonlocal selected
        screens = _try(api.list_screens) or []
        screen = next(
            (s["index"] for s in screens if s.get("type") == "MyGuiScreenMedicals"),
            None,
        )
        if screen is None:
            return bool(bench.living_character(CLIENT_ID))
        state = _try(api.get_respawn_state) or {}
        if not state.get("rowsCount"):
            click = "Join"  # the faction page comes first
        elif selected < 2 or state.get("respawnButtonEnabled") is not True:
            click = room  # another row is selected when the page opens
            selected += 1
        else:
            click = "Respawn"
        _try(lambda: api.control_click(text=click, screen=screen))
        return False

    _require(
        bench,
        f"{room}: the player is alive",
        _poll(respawned, 120, 2),
    )
    # What the lane is about (VoxelViewProbe logs it): without it a pass would prove nothing
    _require(
        bench,
        f"{room}: the dead player's position read 0,0,0 on the client",
        lost() > lost_before,
    )
    at = api.get_character()["position"]
    away = math.dist(at, place)
    _require(bench, f"{room}: the player is at the room", away < 100, f"{away:.0f} m")
    return {
        "from": died_on,
        "to": _client_node(bench, CLIENT_ID),
        "seconds": round(time.monotonic() - died, 1),
    }


def p2_vox_respawn(bench) -> None:
    mod_dir = _stage_mod()
    try:
        _run_respawn(bench)
    finally:
        shutil.rmtree(mod_dir, ignore_errors=True)


def _run_respawn(bench) -> None:
    planet_template(bench)
    bench.start_cluster(nodes=["wa-1", "node-1", "node-2"])
    bench.cluster.post("/automatic/pause")
    for node in ("node-1", "node-2"):
        _put_config(
            bench, node, {"offline.enabled": "false", "voxelRegions.range": str(RANGE)}
        )
    storage, _, _ = _earthlike(bench)
    site = _node(
        bench,
        "node-1",
        f"/voxel-fence-test-site?storage={storage}&depth=0&size={HOLE}&dx=0&dy=1&dz=0",
    )
    x, y, z = site["surface"]
    rooms = {}
    # Up is +Y at the site. The far room is out of the regions' range. It starts on node-2, but
    # the respawn brings it to the player's node: only the handover leg changes the player's node.
    for name, node, place in (
        ("near", "node-1", (x + 80, y + 40, z)),
        ("far", "node-2", (x + 80, y + 5000, z)),
    ):
        spawned = _node(
            bench,
            node,
            f"/shadow-test-spawn?x={place[0]}&y={place[1]}&z={place[2]}&owner=0&medbay=1&name={name}",
            "POST",
        )
        make_unit(bench, spawned["grid"], node)
        point = _poll(
            lambda: next(
                (
                    p
                    for p in _points(bench, "wa-1").get("points") or []
                    if p.get("RespawnEntityId") == spawned["medbay"]
                    and p.get("Working")
                ),
                None,
            ),
            60,
        )
        _require(bench, f"the {name} medical room is listed", point)
        rooms[name] = (point["Name"], place)
    # An asteroid next to the far room: the regions don't cover asteroids
    rock = (x + 380, y + 5000, z)
    asteroid = _node(
        bench,
        "wa-1",
        f"/voxel-test-spawn-asteroid?x={rock[0]}&y={rock[1]}&z={rock[2]}&radius=60",
        "POST",
    )["name"]

    stand = [x, y + 3, z]
    holes = 0
    legs = {}

    def leg(name, room, back=None, handover=False, at=None, mods=None) -> None:
        """A new hole, a death next to it, a respawn in ``room``: do the nodes and the client still have the hole?"""
        nonlocal holes
        if at is None:
            where = storage
            if mods is None:
                _teleport(bench, stand)
            cube = [site["min"][0] - HOLE * holes, *site["min"][1:]]
            holes += 1
            pristine = _hash(bench, "node-1", _query(where, *cube, HOLE))
            _node(
                bench,
                "node-1",
                f"/voxel-test-write?{_query(where, *cube, HOLE)}&content=0&material=0",
                "POST",
            )
            if mods is not None:
                # Without the mod a client learns of the test's write only with the planet it joins to
                _join(bench, mods, (PROBE,))
                _teleport(bench, stand)
        else:
            where = asteroid
            _teleport(bench, at)
            time.sleep(10)  # until the client has the asteroid
            node = _client_node(bench, CLIENT_ID)
            row, *_ = _poll(
                lambda: _node(
                    bench,
                    node,
                    f"/voxel-test-asteroids?x={rock[0]}&y={rock[1]}&z={rock[2]}&radius=300",
                )["asteroids"],
                60,
            )
            cut = f"/voxel-test-cutout-live?entity={row['entityId']}&x={at[0]}&y={at[1]}&z={at[2]}&radius=6"
            hit = _node(bench, node, cut + "&dry=1", "POST")
            cube = [v - HOLE // 2 for v in hit["voxel"]]
            pristine = _hash(bench, node, _query(where, *cube, HOLE))
            _node(bench, node, cut, "POST")

        def same() -> dict | None:
            views = _views(bench, where, cube)
            return views if len(set(views.values())) == 1 else None

        dug = _poll(same, 40, 2)
        _require(
            bench,
            f"{name}: both nodes and the client have the hole",
            dug and dug["node-1"] != pristine,
            json.dumps(_views(bench, where, cube)),
        )
        way = _die_and_respawn(bench, *rooms[room])
        # Long enough for the client and the node to see the player there
        time.sleep(5)
        if handover:
            source = _client_node(bench, CLIENT_ID)
            target = "node-2" if source == "node-1" else "node-1"
            bench.cluster.post(
                f"/registry/character-units/follow?client={CLIENT_ID}&source={source}&target={target}&unit=0&grant=-1"
            )
            _require(
                bench,
                f"{name}: the player moved to {target}",
                _poll(lambda: _client_node(bench, CLIENT_ID) == target, 60),
            )
            way["handover"] = target
        if back:
            _teleport(bench, back)
        views = _poll(same, 40, 2) or _views(bench, where, cube)
        legs[name] = {
            "way": way,
            "pristine": pristine,
            "dug": dug,
            "after": views,
            "summary": _summary(bench),
        }
        bench.record(f"leg-{len(legs)}", legs[name])
        bench.check(
            f"{name}: both nodes kept the hole",
            views["node-1"] == views["node-2"] == dug["node-1"],
            json.dumps(legs[name]),
        )
        bench.check(
            f"{name}: the client shows the hole after the respawn",
            views["client"] == dug["client"],
            json.dumps(legs[name]),
        )

    _join(bench, (MOD_ID,), (PROBE,))
    leg("near", "near")
    leg("near, back at the hole", "near", back=stand)
    leg("far, back at the hole", "far", back=stand)
    leg("near, then a handover", "near", handover=True)
    leg("asteroid", "far", at=[rock[0] - 90, rock[1], rock[2]])
    leg("client without the mod", "near", mods=())
    bench.exercised(legs=legs)


SCENARIOS_VOXEL_REGIONS = {
    "P2-VOX-RESPAWN": (
        p2_vox_respawn,
        "SE-3339: a client with OctahedronMod keeps showing the holes near it after its player died and respawned",
        "2",
    ),
    "P2-VOX-REGIONS": (
        p2_vox_regions,
        "SE-2534: a client with OctahedronMod keeps its generated planet and fetches only the edited regions near it",
        "2",
    ),
}
