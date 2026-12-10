"""SE-2432: docked, gear-locked and resting grids keep their locks and poses across a handover and an offline wake.

On Octahedron a player's miner came off its connector when its partition moved to another node, while the client kept
showing the connector green; flying it then spun the ship. A load lets each grid go its own way: a landing gear looks
for a body under it and unlocks itself after a few frames when there is none (a voxel whose physics cells don't exist
yet, a grid not added yet), and a grid simulates before the one it rests on is in the world.

Both scenarios use WA + two regular nodes and the Earth planet world. Node-1 cuts a level 40 m pit 20 m under the
surface and spawns, on its floor, a heavy-armor base slab (static like a station pad; ``SE2432_BASE=dynamic`` for a
ship) carrying:

* ``docked``: a ship on the slab's connector, connected;
* ``geared``: a grid on a landing gear locked to the slab;
* ``plate``: a grid on a magnetic plate locked to the slab;
* ``resting``, ``resting2``: armor ships lying on the slab, not locked;
* ``voxelGear``, ``voxelGear2``: beside the slab, grids on a landing gear locked to the rock.

P2-HND-DOCKED, one client: once everything rests, the client sits in the docked ship's cockpit (``SE2432_SEAT=pit``
stands it in the pit) and the partition is handed node-1 -> node-2 and back. After each leg, for ``SE2432_WATCH_S``
seconds: every lock holds on the node at every sample, each grid's pose in the base's frame and the base's world pose
stay put, nothing moves or spins, and the client's copies show the same connector link and relative poses as the node.

P2-OFF-DOCKED, no client: the partition goes offline on node-1 and a grid appearing 1.5 km away wakes it. The wake is a
staged recovery of one physical group per frame, frames spaced ``SE2432_SLICE_GAP_MS`` apart, so the load takes seconds
as a station's does. From the first grid's arrival to ``SE2432_WATCH_S`` seconds after the last one, nothing moves,
spins or unlocks. Before ``recovery.freeze`` (or with it off) the resting ship arrived before the slab and fell, and
the gear on the rock came back Unlocked.
"""

from __future__ import annotations

import json
import math
import os
import re
import time

from scenarios_core import (
    CLIENT_ID,
    _client_partition,
    _handover_url,
    _lines,
    _partitions,
)
from scenarios_planet import _earthlike, _node, _query, _try, planet_template
from scenarios_redeliver import _poll, _require, _xyz

NODES = ("node-1", "node-2")
PIT = 40
DEPTH = 20
WATCH_S = float(os.environ.get("SE2432_WATCH_S", "15"))
# Where the client is during the handovers: "docked" seats it in the docked ship's cockpit, "pit" stands it in the pit.
SEAT = os.environ.get("SE2432_SEAT", "docked")
# The base slab: "static" like a station pad (Octahedron hands over partitions holding stations), or "dynamic".
BASE = os.environ.get("SE2432_BASE", "static")
# How far a held or resting grid may drift in the base's frame, and the base in the world, over a leg.
POSE_M = float(os.environ.get("SE2432_POSE_M", "0.15"))
ANGLE_DEG = float(os.environ.get("SE2432_ANGLE_DEG", "2"))
SPIN_RAD_S = 0.2
# Octahedron's live Performance settings: SleepSupportedGrids forces resting, supported grids to sleep.
PERFORMANCE = os.environ.get("SE2432_PERFORMANCE", "live")
PERFORMANCE_CFG = """<?xml version="1.0" encoding="utf-8"?>
<PerformanceConfig>
  <FixAccess>true</FixAccess>
  <FixConveyor>true</FixConveyor>
  <FixProjection>true</FixProjection>
  <FixTextPanel>true</FixTextPanel>
  <FixScriptCounter>true</FixScriptCounter>
  <FixScriptScheduler>true</FixScriptScheduler>
  <FixScriptProxies>true</FixScriptProxies>
  <SleepSupportedGrids>true</SleepSupportedGrids>
</PerformanceConfig>
"""
ROCK = ("voxelGear", "voxelGear2")
GEARS = ("geared", "plate", *ROCK)
LINKED = ("docked", *GEARS)
HELD = ("docked", "geared", "plate", "resting", "resting2")
ROLES = ("base", *HELD, *ROCK)


def _state(bench, node: str, ids: dict) -> dict:
    grids = ",".join(str(ids[role]) for role in ROLES)
    answer = _try(
        lambda: _node(
            bench,
            node,
            f"/dock-handover-test-state?grids={grids}&base={ids['base']}",
            timeout=15,
        )
    )
    rows = (answer or {}).get("grids") or {}
    return {role: rows.get(str(ids[role]), {"exists": False}) for role in ROLES}


def _holder(bench, ids: dict) -> str | None:
    for node in NODES:
        if _state(bench, node, ids)["base"].get("exists"):
            return node
    return None


def _connector_lock(connector: dict) -> str | None:
    """A connector's status; "Pending" while it has not run its first update since it was added or thawed. That update
    re-forms the saved link before the next physics step, so nothing simulates on the unlinked state.
    """
    status = connector.get("status")
    if status != "Connected" and connector.get("updated") is False:
        return "Pending"
    return status


def _locks(state: dict) -> dict:
    """role -> the lock it should hold, as the node reports it now."""
    locks = {
        role: _connector_lock((state[role].get("connectors") or [{}])[0])
        for role in ("base", "docked")
    }
    locks["base-connector"] = locks.pop("base")
    for role in GEARS:
        locks[role] = ((state[role].get("gears") or [{}])[0]).get("lockMode")
    return locks


def _all_locked(state: dict) -> bool:
    locks = _locks(state)
    return locks["base-connector"] == locks["docked"] == "Connected" and all(
        locks[role] == "Locked" for role in GEARS
    )


def _angle(a, b) -> float:
    dot = sum(x * y for x, y in zip(a, b)) / max(1e-9, math.hypot(*a) * math.hypot(*b))
    return math.degrees(math.acos(max(-1.0, min(1.0, dot))))


def _pose_delta(before: dict, now: dict, frame: str) -> tuple[float, float]:
    """(metres, degrees) between two poses: frame 'relative' (in the base's frame) or '' (world)."""
    a, b = (before.get(frame) or {}, now.get(frame) or {}) if frame else (before, now)
    if not a or not b:
        return math.inf, math.inf
    return math.dist(a["position"], b["position"]), max(
        _angle(a["forward"], b["forward"]), _angle(a["up"], b["up"])
    )


def _at_rest(state: dict) -> bool:
    return all(
        row.get("exists")
        and row.get("physics")
        and row.get("speed", 9) < 0.05
        and row.get("spin", 9) < 0.02
        for row in state.values()
    )


def _client_view(api, ids: dict, state: dict) -> dict:
    """The client's copies: each connector's ConnectedEntityId and each grid's origin and axes from three cells."""
    calls = []
    for role in ("base", "docked"):
        for connector in state[role].get("connectors") or []:
            calls.append(
                {
                    "target": "fat_block",
                    "entityId": connector["block"],
                    "method": "GetObjectBuilder",
                }
            )
    for role in ROLES:
        for cell in ((0, 0, 0), (1, 0, 0), (0, 1, 0)):
            calls.append(
                {
                    "target": "grid",
                    "entityId": ids[role],
                    "method": "GridIntegerToWorld",
                    "args": {"pos": list(cell)},
                }
            )
    answer = _try(lambda: api._post("/v1/grids/ops", {"calls": calls}), {}) or {}
    results = answer.get("calls") or []
    view = {"connectors": {}, "grids": {}}
    index = 0
    for role in ("base", "docked"):
        for connector in state[role].get("connectors") or []:
            row = results[index] if index < len(results) else {}
            xml = ((row.get("data") or {}).get("xml")) or ""
            found = re.search(r"<ConnectedEntityId>(-?\d+)</ConnectedEntityId>", xml)
            view["connectors"][role] = (
                int(found.group(1)) if found else (0 if row.get("success") else None)
            )
            index += 1
    for role in ROLES:
        points = []
        for _ in range(3):
            row = results[index] if index < len(results) else {}
            points.append(
                ((row.get("data") or {}).get("world")) if row.get("success") else None
            )
            index += 1
        view["grids"][role] = points if all(points) else None
    return view


def _client_relative(view: dict, role: str):
    """A grid's origin and axes on the client, in the base's frame (cells are 2.5 m apart)."""
    base, grid = view["grids"].get("base"), view["grids"].get(role)
    if not base or not grid:
        return None
    o, x1, y1 = base
    ex = [(a - b) / 2.5 for a, b in zip(x1, o)]
    ey = [(a - b) / 2.5 for a, b in zip(y1, o)]
    ez = [
        ex[1] * ey[2] - ex[2] * ey[1],
        ex[2] * ey[0] - ex[0] * ey[2],
        ex[0] * ey[1] - ex[1] * ey[0],
    ]

    def local(point):
        d = [a - b for a, b in zip(point, o)]
        return [sum(p * q for p, q in zip(d, axis)) for axis in (ex, ey, ez)]

    g0, gx, gy = (local(point) for point in grid)
    return {
        "position": g0,
        "right": [a - b for a, b in zip(gx, g0)],
        "up": [a - b for a, b in zip(gy, g0)],
    }


def _client_node(bench) -> tuple[str, int] | None:
    for node in NODES:
        partition = _client_partition(_try(lambda: _partitions(bench, node), []) or [])
        if partition is not None:
            return node, partition
    return None


def _partition_of(bench, node: str, entity: int) -> int | None:
    rows = _try(lambda: _node(bench, node, "/partitions")["partitions"], []) or []
    return next(
        (
            row["id"]
            for row in rows
            if any(m.get("id") == entity for m in row.get("members") or [])
        ),
        None,
    )


def _leg(bench, api, ids: dict, index: int) -> dict:
    source = _holder(bench, ids)
    target = next(node for node in NODES if node != source)
    partition = _partition_of(bench, source, ids["base"])
    place = _client_node(bench)
    _require(
        bench,
        f"leg {index}: the fixture and the client share a partition on {source}",
        partition is not None and place == (source, partition),
        json.dumps({"fixture": partition, "client": place}),
    )
    before = _state(bench, source, ids)
    client_before = _client_view(api, ids, before)
    bench.record(f"leg{index}-before", {"node": before, "client": client_before})
    committed_marker = len(
        _lines(bench, "gateway", rf"partition={partition} state=committed")
    )
    started = time.monotonic()
    bench.record(
        f"leg{index}-handover",
        bench.cluster.post(
            _handover_url(
                bench, partition, source=source, target=target, client=CLIENT_ID
            ),
            timeout=300,
        ),
    )
    committed = _poll(
        lambda: len(_lines(bench, "gateway", rf"partition={partition} state=committed"))
        > committed_marker
        or None,
        120,
        interval=0.5,
    )
    _require(bench, f"leg {index}: {source} -> {target} committed", committed)
    answered = time.monotonic() - started

    samples, problems = [], []
    first_exists = None
    deadline = time.monotonic() + WATCH_S
    while time.monotonic() < deadline:
        now = _state(bench, target, ids)
        t = round(time.monotonic() - started, 2)
        if not now["base"].get("exists"):
            time.sleep(0.2)
            continue
        first_exists = first_exists or t
        row = {
            "t": t,
            "locks": _locks(now),
            "physics": {r: now[r].get("physics") for r in ROLES},
            "speed": {r: round(now[r].get("speed", 0), 3) for r in ROLES},
            "spin": {r: round(now[r].get("spin", 0), 3) for r in ROLES},
            "base": [round(v, 3) for v in _pose_delta(before["base"], now["base"], "")],
        }
        for role in ROCK:
            row[role] = [round(v, 3) for v in _pose_delta(before[role], now[role], "")]
        for role in HELD:
            row[role] = [
                round(v, 3) for v in _pose_delta(before[role], now[role], "relative")
            ]
        samples.append(row)
        time.sleep(0.25)
    bench.record(f"leg{index}-samples", samples)
    after = _state(bench, target, ids)

    unlocked = sorted(
        {
            role
            for row in samples
            for role, mode in row["locks"].items()
            if mode not in ("Connected", "Locked", "Pending")
        }
    )
    if unlocked or not samples:
        problems.append(f"locks not held at every sample: {unlocked or 'no samples'}")
    for role in (*HELD, "base", *ROCK):
        worst = max(
            (row[role] for row in samples),
            key=lambda pair: pair[0] + pair[1] / 10,
            default=[math.inf, math.inf],
        )
        if worst[0] > POSE_M or worst[1] > ANGLE_DEG:
            problems.append(
                f"{role} moved {worst[0]} m / {worst[1]} deg ({'world' if role in ('base', *ROCK) else 'in the base frame'})"
            )
    spun = (
        {role: max(row["spin"][role] for row in samples) for role in ROLES}
        if samples
        else {}
    )
    if any(value > SPIN_RAD_S for value in spun.values()):
        problems.append(f"spin over {SPIN_RAD_S} rad/s: {spun}")

    # The client: the true connector link and the same relative poses as the node.
    def client_agrees():
        view = _client_view(api, ids, after)
        want = {
            role: (
                after[role]["connectors"][0]["other"]
                if after[role].get("connectors")
                else 0
            )
            for role in ("base", "docked")
        }
        rel_ok = all(
            (rel := _client_relative(view, role)) is not None
            and math.dist(rel["position"], after[role]["relative"]["position"]) < 0.3
            for role in HELD
        )
        return view if view["connectors"] == want and rel_ok else None

    agreed = _poll(client_agrees, 30, interval=2)
    client_after = agreed or _client_view(api, ids, after)
    if not agreed:
        problems.append(
            "the client's connector link or relative poses differ from the node's"
        )
    result = {
        "source": source,
        "target": target,
        "answeredS": round(answered, 2),
        "firstSampleS": first_exists,
        "samples": len(samples),
        "unlocked": unlocked,
        "spin": spun,
        "problems": problems,
        "client": {
            "connectors": client_after["connectors"],
            "relative": {role: _client_relative(client_after, role) for role in HELD},
        },
        "after": {
            role: {"relative": after[role].get("relative"), "locks": _locks(after)}
            for role in ("docked",)
        },
    }
    bench.record(f"leg{index}-result", result)
    print(
        f"  [INFO] leg {index} {source}->{target}: {json.dumps({k: result[k] for k in ('unlocked', 'spin', 'problems')})}"
    )
    return result


def _fixture(bench, with_client: bool):
    """Cluster up, the pit cut and the fixture linked and at rest; with_client also seats or stands the client."""
    planet_template(bench)
    if PERFORMANCE == "live":
        prepare = bench.cluster.prepare

        def with_config(*args, **kwargs):
            prepare(*args, **kwargs)
            for process in (*NODES, "wa-1"):
                folder = bench.run_root / f"{process}-data"
                folder.mkdir(parents=True, exist_ok=True)
                (folder / "Performance.cfg").write_text(
                    PERFORMANCE_CFG, encoding="utf-8"
                )

        bench.cluster.prepare = with_config
    bench.start_cluster(nodes=["wa-1", *NODES])
    if with_client:
        bench.cluster.post(
            "/automatic/pause"
        )  # the only partition moves are the forced handovers
    # Without a client the offline round trip needs the automatic loop: offline admission reads its geometry reports.
    api = None
    source = "node-1"
    if with_client:
        api = bench.start_client(CLIENT_ID)
        bench.wait_spawned(CLIENT_ID, timeout=300)
        for flag in ("creativeTools", "invulnerable"):
            bench.record(f"admin-{flag}", _try(lambda: api.set_admin_flag(flag, True)))
        place = _poll(lambda: _client_node(bench), 60)
        _require(bench, "the client is in a partition", place)
        source = place[0]
    storage, _, _ = _earthlike(bench)
    site = _node(
        bench,
        source,
        f"/voxel-fence-test-site?storage={storage}&depth={DEPTH}&size={PIT}&dx=0&dy=1&dz=0",
    )
    bench.record("site", site)
    lo = site["min"]
    query = _query(storage, *lo, PIT)
    bench.record(
        "pit",
        _node(bench, source, f"/voxel-test-write?{query}&content=0&material=0", "POST"),
    )
    x, y, z = site["spawn"]
    if with_client:
        # The client stands on the pit floor beside the base, in the same partition as the fixture.
        api.character_teleport(x - 16, y - 3, z + 12)
        time.sleep(2)
        source = _poll(lambda: (_client_node(bench) or (None,))[0], 60)
    ids = _node(
        bench,
        source,
        f"/dock-handover-test-spawn?x={x}&y={y}&z={z}&static={str(BASE == 'static').lower()}",
        "POST",
    )
    bench.record("fixture", ids)
    ids = {role: int(ids[role]) for role in ROLES}

    settled = _poll(
        lambda: _at_rest(_state(bench, source, ids)) or None, 30, interval=0.5
    )
    _require(
        bench,
        "the fixture came to rest on the pit floor",
        settled,
        json.dumps(_state(bench, source, ids))[:600],
    )
    for role, action in (
        ("docked", "connect"),
        ("geared", "gear-lock"),
        ("plate", "gear-lock"),
        ("voxelGear", "gear-lock"),
        ("voxelGear2", "gear-lock"),
    ):
        bench.record(
            f"link-{role}",
            _try(
                lambda: _node(
                    bench,
                    source,
                    f"/rich-test-act?grid={ids[role]}&action={action}",
                    "POST",
                ),
                "failed",
            ),
        )
    linked = _poll(
        lambda: (lambda s: s if _all_locked(s) and _at_rest(s) else None)(
            _state(bench, source, ids)
        ),
        30,
        0.5,
    )
    _require(
        bench,
        "every lock formed and the fixture rests",
        linked,
        json.dumps(_locks(_state(bench, source, ids))),
    )
    if with_client:
        _require(
            bench,
            "the client has the fixture replicated",
            _poll(
                lambda: _client_view(api, ids, linked)["grids"]["base"] or None, 60, 2
            ),
        )
        if SEAT == "docked":
            character = _poll(lambda: bench._server_character(CLIENT_ID), 30)
            bench.record(
                "seat",
                _node(
                    bench,
                    source,
                    f"/rich-test-act?grid={ids['docked']}&action=seat&target={character}",
                    "POST",
                ),
            )
            _require(
                bench,
                "the client sits in the docked ship and every lock holds",
                _poll(
                    lambda: (lambda s: s if _all_locked(s) and _at_rest(s) else None)(
                        _state(bench, source, ids)
                    ),
                    30,
                    0.5,
                ),
                json.dumps(_locks(_state(bench, source, ids))),
            )
        time.sleep(3)  # let the client's copy settle on the latest pose
        return api, ids
    return ids, source


def p2_hnd_docked(bench) -> None:
    api, ids = _fixture(bench, with_client=True)
    results = [_leg(bench, api, ids, index) for index in (1, 2)]
    for index, result in enumerate(results, 1):
        leg = f"leg {index} ({result['source']} -> {result['target']})"
        bench.check(
            f"{leg}: every lock held at every sample (connector, gear, magnetic plate, gear on rock)",
            not result["unlocked"] and result["samples"] > 0,
            json.dumps(result["unlocked"]),
        )
        bench.check(
            f"{leg}: poses held (under {POSE_M} m / {ANGLE_DEG} deg), nothing spun",
            not [p for p in result["problems"] if "moved" in p or "spin" in p],
            json.dumps(result["problems"])[:600],
        )
        bench.check(
            f"{leg}: the client shows the node's connector link and relative poses",
            not [p for p in result["problems"] if "client" in p],
            json.dumps(result["client"])[:600],
        )
    bench.exercised(
        seat=SEAT,
        base=BASE,
        performance=PERFORMANCE,
        legs=[
            {
                k: r[k]
                for k in (
                    "source",
                    "target",
                    "answeredS",
                    "firstSampleS",
                    "samples",
                    "spin",
                )
            }
            for r in results
        ],
    )


def ids_site(bench):
    """The site's spawn point, as _fixture recorded it."""
    return json.loads((bench.dir / "site.json").read_text())["spawn"]


def _offline_row(bench, entity: int) -> dict | None:
    rows = bench.cluster.get("/registry/partitions/offline").get("Partitions", [])
    return next((row for row in rows if entity in (row.get("Members") or [])), None)


# The offline wake: recovery.activatePerFrame=1 adds one physical group per frame, and the bench seam spaces the frames,
# so a load takes seconds as a station partition's does on the live cluster.
WAKE_SLICE_GAP_MS = int(os.environ.get("SE2432_SLICE_GAP_MS", "500"))


def p2_off_docked(bench) -> None:
    """The same fixture through an offline round trip: offline on node-1, woken by a grid appearing 1.5 km away."""
    env = bench.cluster.config.node_env_by_id
    for node in NODES:
        env[node] = {
            **env.get(node, {}),
            "CLUSTER_TEST_STAGED_SLICE_GAP_MS": str(WAKE_SLICE_GAP_MS),
        }
    ids, source = _fixture(bench, with_client=False)
    bench.record(
        "config-fixture",
        bench.cluster.handover_config(
            {"recovery.mode": "staged", "recovery.activatePerFrame": "1"}
        ),
    )
    before = _state(bench, source, ids)
    bench.record("before", before)
    bench.record(
        "config-offline",
        bench.cluster.handover_config(
            {
                "offline.enabled": "true",
                "offline.minOnlineSeconds": "0",
                "offline.graceSeconds": "0",
                "offline.settleFrames": "0",
            }
        ),
    )
    went = _poll(lambda: _offline_row(bench, ids["base"]), 120, 2)
    bench.record(
        "config-online", bench.cluster.handover_config({"offline.enabled": "false"})
    )
    _require(
        bench,
        "the fixture went offline in one partition",
        went and all(ids[role] in (went.get("Members") or []) for role in ROLES),
        json.dumps(went)[:600],
    )
    partition = went["Partition"]

    x, y, z = ids_site(bench)
    demander = _node(
        bench,
        "node-1",
        f"/trash-test-spawn?x={x + 1500}&y={y + 200}&z={z}&static=true&blocks=8",
        "POST",
    )["grid"]
    bench.record("demander", {"grid": demander, "partition": partition})
    started = time.monotonic()
    holder, first = None, None
    samples = []
    deadline = time.monotonic() + 120
    while time.monotonic() < deadline:
        for node in NODES:
            now = _state(bench, node, ids)
            if not any(row.get("exists") for row in now.values()):
                continue
            holder = node
            t = round(time.monotonic() - started, 2)
            first = first or t
            row = {
                "t": t,
                "node": node,
                "exists": {r: now[r].get("exists") for r in ROLES},
                "locks": _locks(now),
                "speed": {r: round(now[r].get("speed", 0), 3) for r in ROLES},
                "spin": {r: round(now[r].get("spin", 0), 3) for r in ROLES},
            }
            for role in ROLES:
                if now[role].get("exists"):
                    row[role] = [
                        round(v, 3) for v in _pose_delta(before[role], now[role], "")
                    ]
            samples.append(row)
            break
        if (
            first is not None
            and time.monotonic() - started - first
            > WATCH_S + len(ROLES) * WAKE_SLICE_GAP_MS / 1000
        ):
            break
        time.sleep(0.2)
    bench.record("samples", samples)
    loaded = _lines(
        bench, holder or "node-1", rf"recovery loaded partition {partition} "
    )
    bench.record("loaded", loaded)
    _require(
        bench,
        "the partition was woken and loaded on a node",
        holder and loaded,
        json.dumps(samples[-1:])[:400],
    )
    after = _state(bench, holder, ids)
    final = [row for row in samples if all(row["exists"].values())]
    unlocked = sorted(
        {
            role
            for row in final
            for role, mode in row["locks"].items()
            if mode not in ("Connected", "Locked", "Pending")
        }
    )
    moved = {
        role: max(
            (row[role] for row in samples if role in row),
            key=lambda p: p[0] + p[1] / 10,
            default=[math.inf, math.inf],
        )
        for role in ROLES
    }
    bad = {
        role: pair
        for role, pair in moved.items()
        if pair[0] > POSE_M or pair[1] > ANGLE_DEG
    }
    spun = {
        role: max((row["spin"][role] for row in samples), default=0) for role in ROLES
    }
    result = {
        "holder": holder,
        "firstSampleS": first,
        "samples": len(samples),
        "unlocked": unlocked,
        "moved": moved,
        "spin": spun,
        "finalLocks": _locks(after),
    }
    bench.record("result", result)
    print(f"  [INFO] offline wake: {json.dumps(result)}")
    bench.check(
        "after the wake every lock holds (connector, gear, magnetic plate, gear on rock), from the first "
        "sample with every grid loaded, and all are formed at the end",
        bool(final) and not unlocked and _all_locked(after),
        json.dumps({"unlocked": unlocked, "final": _locks(after)}),
    )
    bench.check(
        f"after the wake no grid moved in the world (under {POSE_M} m / {ANGLE_DEG} deg) or spun "
        f"(under {SPIN_RAD_S} rad/s), during the load and after it",
        not bad and all(value <= SPIN_RAD_S for value in spun.values()),
        json.dumps({"moved": bad, "spin": spun}),
    )
    bench.exercised(
        base=BASE,
        sliceGapMs=WAKE_SLICE_GAP_MS,
        holder=holder,
        loadSpanS=(final[0]["t"] - first) if final else None,
    )


def p2_gear_cold_sector(bench) -> None:
    """SE-2572: the thaw's relock of a gear locked to a planet sector the target node has closed.

    A grid on a gear locked to the planet arrives where no Havok world is (its add creates one) and no physics sector
    exists, and the thaw's relock runs at once. Before the fix the relock left the gear to vanilla's FindBody retry,
    which unlocks it when the sector's rigid body comes later than four frames (1 of 4 P2-HND-DOCKED runs). The route
    picks a spot that no Havok world reaches, so the arrival creates one.
    """
    planet_template(bench)
    bench.start_cluster(nodes=["wa-1", "node-1"])
    for name in ("spot",):
        # The route picks a surface spot no Havok world reaches. One spot: the relock runs synchronously in the
        # route, so there is no timing to be lucky with. (On the bench planet a second call found no cold spot left
        # after the first, msi 2026-12-10.)
        result = _node(bench, "node-1", "/dock-handover-test-cold-relock", "POST")
        bench.record(f"cold-relock-{name}", result)
        detail = json.dumps(result)
        bench.check(
            f"{name}: the arrival is cold (no sector, a new Havok world, the gear waiting to relock)",
            result.get("sectorBefore") is False
            and result.get("clusterCreated") is True
            and result.get("pending") is True,
            detail,
        )
        bench.check(
            f"{name}: the thaw relocks the gear to the planet sector in the grid's world",
            result.get("relocked") == 1
            and result.get("left") == 0
            and result.get("constraint") is True
            and result.get("sameWorld") is True
            and result.get("lockMode") == "Locked",
            detail,
        )


SCENARIOS_DOCK_HANDOVER = {
    "P2-HND-DOCKED": (
        p2_hnd_docked,
        "SE-2432: connector-docked, gear- and plate-locked and resting grids keep their locks and poses across a "
        "handover in gravity, on the node and on the client",
        "2",
    ),
    "P2-GEAR-COLD-SECTOR": (
        p2_gear_cold_sector,
        "SE-2572: a gear locked to a planet sector the node has closed relocks in the thaw, in a new Havok world",
        "2",
    ),
    "P2-OFF-DOCKED": (
        p2_off_docked,
        "SE-2432: connector-docked, gear- and plate-locked and resting grids keep their locks and poses through an "
        "offline round trip and its staged recovery load",
        "2",
    ),
}
