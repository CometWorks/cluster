"""Keep a recovered unit out of uncut rock while its last voxel edit is in flight."""

import json
import re
import time
from pathlib import Path

from cluster import wait_until
from flip_scenario import admin_unit
from scenarios import _all_partitions
from ownership import sim_overlap
from scenarios_core import _lines, _unit_of
from scenarios_ext import _procedural_template, node_self_test
from scenarios_planet import (
    _earthlike,
    _hash,
    _node,
    _query,
    _require,
    _try,
    _write,
    planet_template,
)
from voxel_append_hold import AppendHold

NODES = ("node-1", "node-2")
FAR = (40000, 40000, 40000)
PIT = 24
DEPTH = 20


def _grid(bench, node: str, entity: int) -> dict:
    return (
        _try(
            lambda: _node(
                bench, node, f"/voxel-fence-test-grid?entity={entity}", timeout=10
            ),
            {},
        )
        or {}
    )


def p2_vox_recovery(bench) -> None:
    """Kill a source with an append in flight. Its saved grid must reappear with the cut."""
    planet_template(bench)
    hold = AppendHold(bench, peers=("node-2",))
    bench.cluster.config.lease_ttl_seconds = 3
    bench.start_cluster(nodes=["wa-1", *NODES])
    bench.cluster.handover_config(
        {
            "unit.saveSeconds": "2",
            "unit.saveMaxSeconds": "2",
            "unit.placement": "false",
            "voxel.fenceSeconds": "10",
        }
    )
    storage, _, _ = _earthlike(bench)
    site = _node(
        bench,
        "node-1",
        f"/voxel-fence-test-site?storage={storage}&depth={DEPTH}&size={PIT}",
    )
    query = _query(storage, *site["min"], PIT)
    before = _hash(bench, "node-2", query)
    _require(
        bench,
        "both nodes start with the same rock",
        before and before == _hash(bench, "node-1", query),
    )
    x, y, z = site["surface"]
    grid = int(
        _node(
            bench,
            "node-1",
            f"/trash-test-spawn?x={x}&y={y}&z={z}&blocks=8&static=true",
            "POST",
        )["grid"]
    )
    unit = wait_until(lambda: _unit_of(bench, "node-1", grid), 15, "the grid's unit")
    wait_until(
        lambda: bench.cluster.get(f"/registry/unit-copies/stamp?unit={unit}")["stamp"]
        > 0,
        45,
        "the unit's first save",
    )
    delay = "/voxel-test-append-delay"
    _node(bench, "wa-1", f"{delay}?ms=9000", "POST")
    try:
        _write(bench, "node-1", query, 0, 0)
        cut = _hash(bench, "node-1", query)
        _require(bench, "the source cut the pit", cut is not None and cut != before)
        wait_until(
            lambda: hold.pending(storage),
            10,
            "the WA is holding the cut before append",
            interval=0.1,
        )
        bench.cluster.kill(slot="node-1")

        def reading():
            bench.cluster.post("/registry/leases/expire")
            return _all_partitions(bench).get(unit) == "node-2"

        wait_until(
            reading, 15, "the Registry reassigned the unit to node-2", interval=0.1
        )
        _require(
            bench,
            "the cut is still pending when recovery begins",
            hold.pending(storage),
        )
        _require(
            bench,
            "the recovering node still holds the uncut rock",
            _hash(bench, "node-2", query) == before,
        )
        wait_until(
            lambda: _grid(bench, "node-2", grid).get("exists"),
            40,
            "node-2 recovered the grid",
            interval=0.2,
        )
        actual = _hash(bench, "node-2", query)
    finally:
        _try(lambda: _node(bench, "wa-1", f"{delay}?ms=0", "POST"))
    lines = _lines(bench, "node-2", rf"voxel_recovery_fence unit={unit} .*met=True")
    bench.check(
        "the recovery fence saw the append in flight",
        any(
            int(match.group(1)) > 500
            for line in lines
            if (match := re.search(r"waited_ms=(\d+)", line))
        ),
        str(lines[-1:]),
    )
    bench.check(
        "the cut was applied before the grid returned",
        actual == cut,
        f"{actual} vs {cut}",
    )
    bench.exercised(unit=unit, cut=cut, atRecovery=actual, fence=lines[-1:])


SIDE = 12
PIT_LAYERS = 12
DEEPER = 5
BOX_LAYERS = 40
WATCH_SECONDS = 6
DIGS = tuple(f"drill-{n}" for n in range(1, 6))
DELAY = "/voxel-test-append-delay"
WATCH = "/voxel-flip-test-watch"
# Long enough to cut the floor in the last part of the lead: a cut made after the target's ack.
LONG_LEAD = {"flip.leadMs": "3000"}
BEFORE_T = 2.4
# leg: World Authority append delay ms, frames per layer the ship digs, config. Each leg has a shaft of its own.
FLIP_LEGS = {
    "plain-1": (0, 0, {}),
    "plain-2": (0, 0, {}),
    "quiet": (4000, 0, {}),
    "pit": (4000, 0, {}),
    "aboard": (4000, 0, {}),
    **{name: (0, 30, {}) for name in DIGS},
    "off": (4000, 0, {"voxel.fenceSeconds": "0"}),
}
# Ships on ground nobody has ever cut: the ordinary flip, which must cost what it did before.
UNTOUCHED_LEGS = {f"untouched-{n}": (0, 0, {}) for n in range(1, 11)}
REFUSE_LEGS = {
    "refused": (9000, 0, LONG_LEAD),
    "refused-aboard": (9000, 0, LONG_LEAD),
    "silent": (40000, 0, {}),
    "slow-drill": (4000, 30, {}),
    "authority-dies": (0, 0, {}),
}
DEATH_LEGS = {
    "target-dies": (9000, 0, LONG_LEAD),
    "source-dies": (20000, 0, LONG_LEAD),
    "source-dies-switch": (60000, 0, LONG_LEAD),
    "source-closes": (1200, 0, LONG_LEAD),
    "source-closes-slow": (9000, 0, LONG_LEAD),
}


def _box(storage: str, site: dict, layers: int, top: int) -> str:
    """``layers`` voxel layers of the shaft whose highest one is ``top``."""
    x, _, z = site["min"]
    return f"storage={storage}&x={x}&y={top - layers + 1}&z={z}"


def _cut(bench, storage: str, site: dict, top: int, layers: int) -> None:
    """Cuts whole layers of the shaft on node-1, downward from ``top``."""
    for row in range(0, layers, SIDE):
        y = top - row - SIDE + 1
        _node(
            bench,
            "node-1",
            f"/voxel-test-write?storage={storage}&x={site['min'][0]}&y={y}&z={site['min'][2]}"
            f"&size={SIDE}&content=0&material=0",
            "POST",
        )


class _Leg:
    """One ship in a shaft on node-1, whose floor is cut around the time it flips to node-2."""

    def __init__(self, bench, storage: str, name: str, direction, delay_ms, drill):
        self.bench, self.storage, self.name = bench, storage, name
        self.delay_ms, self.drill = delay_ms, drill
        dx, dy, dz = direction
        self.site = _node(
            bench,
            "node-1",
            f"/voxel-fence-test-site?storage={storage}&depth=0&size={SIDE}&dx={dx}&dy={dy}&dz={dz}",
        )
        # The shaft: air above the surface included, its floor PIT_LAYERS under the surface.
        self.top = self.site["min"][1] + SIDE + SIDE - 1
        untouched = name.startswith("untouched")
        if not untouched:
            _cut(bench, storage, self.site, self.top, SIDE + PIT_LAYERS)
        self.floor = self.top - SIDE - PIT_LAYERS
        x, _, z = self.site["min"]
        self.hashed = _query(storage, x - 2, self.floor - 24, z - 2, 32)
        self.same_rock(NODES)
        self.layers = BOX_LAYERS
        at = self.site["pitCenter"]
        if untouched:  # as far above the ground as the pit's center is below it
            at = [2 * up - down for up, down in zip(self.site["surface"], at)]
        self.launch(at)
        self.push()
        time.sleep(3)  # it lands on the floor
        self.grant()
        self.watch(drill)

    def launch(self, at) -> None:
        bench, name = self.bench, self.name
        x, y, z = at
        self.started_ms = int(time.time() * 1000)
        self.ship = int(
            _node(
                bench, "node-1", f"/trash-test-spawn?x={x}&y={y}&z={z}&blocks=8", "POST"
            )["grid"]
        )
        self.seat = f"/overlap-test-seat?grid={self.ship}"
        self.aboard = "aboard" in name
        if self.aboard:
            _node(bench, "node-1", self.seat, "POST")
        self.unit = wait_until(
            lambda: _unit_of(bench, "node-1", self.ship), 30, f"{name}: the unit"
        )

    def same_rock(self, nodes) -> bool:
        return bool(
            _try(
                lambda: wait_until(
                    lambda: len(
                        {_hash(self.bench, node, self.hashed) for node in nodes}
                    )
                    == 1,
                    30,
                    f"{self.name}: every node holds the same rock",
                    interval=1,
                )
            )
        )

    def push(self) -> None:
        """A spawned ship, and one whose floor a script cut away, sleeps in the air until something moves it."""
        _node(
            self.bench,
            "node-1",
            f"/fast-test-velocity?entity={self.ship}&vx=0&vy=-1&vz=0",
            "POST",
        )

    def grant(self, seconds: int = 30) -> None:
        grant = self.bench.cluster.post(
            f"/registry/units/grant?unit={self.unit}&target=node-2"
        )["grant"]
        wait_until(
            lambda: (row := self.bench.node_units("node-2").get(self.unit))
            and row["role"] == "shadow"
            and row["epoch"] == grant,
            seconds,
            f"{self.name}: node-2 holds the shadow",
        )

    def watch(self, drill: int = 0, nodes=NODES) -> None:
        for node in nodes:
            _node(
                self.bench,
                node,
                f"{WATCH}?grid={self.ship}&{_box(self.storage, self.site, self.layers, self.top)}"
                f"&side={SIDE}&layers={self.layers}&drill={drill}",
                "POST",
            )

    def state(self, node: str) -> dict:
        return _node(self.bench, node, WATCH)

    def event(self, node: str, kind: str, after: int = 0) -> dict | None:
        """The last such event. The watch starts with a "start" on the node that has the ship: ``after`` skips it."""
        found = [
            e
            for e in self.state(node)["events"]
            if e["kind"] == kind and e["ms"] > after
        ]
        return found[-1] if found else None

    def delay(self, ms: int) -> None:
        _node(self.bench, "wa-1", f"{DELAY}?ms={ms}", "POST")

    def deepen(self) -> None:
        _cut(self.bench, self.storage, self.site, self.floor + SIDE - DEEPER, SIDE)
        self.push()

    def flip(self) -> None:
        _node(self.bench, "node-1", f"/unit-flip?unit={self.unit}", "POST")

    def flip_and_cut_late(self) -> dict:
        """The cut comes after the target's ack: the ship stops at T, and the end marker has to wait."""
        self.flip()
        time.sleep(BEFORE_T)
        self.delay(self.delay_ms)
        self.deepen()
        return wait_until(
            lambda: self.event("node-1", "stop"),
            10,
            f"{self.name}: node-1 stopped the ship",
            interval=0.05,
        )

    def moves(self, seconds: int) -> dict:
        """Asks for the move again and again, as placement would, until node-2 simulates the ship."""
        deadline = time.time() + seconds
        while time.time() < deadline:
            if state := self.event("node-2", "start"):
                return state
            row = self.bench.node_units("node-2").get(self.unit) or {}
            if row.get("role") != "shadow":
                _try(lambda: self.grant(8))
            _try(self.flip)
            time.sleep(1)
        raise TimeoutError(f"{self.name}: node-2 never simulated the ship")

    def line(self, node: str, pattern: str) -> list:
        return _lines(self.bench, node, pattern)[-1:]

    def result(self, stop: dict, start: dict, holders=("wa-1", *NODES)) -> dict:
        """After the move: node-2 simulates the ship since ``start``; node-1 stopped it at ``stop``."""
        time.sleep(WATCH_SECONDS)
        target = self.state("node-2")
        live = [node for node in holders if node != "wa-1" and self.state(node)["live"]]
        _try(lambda: self.delay(0))
        self.watch(nodes=[node for node in holders if node != "wa-1"])
        result = {
            "gapMs": start["ms"] - stop["ms"],
            # cells the source had cut at T and the target still held when the ship started there
            "uncut": sum(max(0, b - a) for a, b in zip(stop["rock"], start["rock"])),
            "blocks": [start["blocks"], target["blocks"]],
            "farthest": round(target["farthest"], 2),
            "fastest": round(target["fastest"], 2),
            "converged": self.same_rock(holders),
            "liveOn": live,
            "bothSimulate": sim_overlap(
                {
                    node: (self.bench.node_units(node).get(self.unit) or {}).get(
                        "history"
                    )
                    or []
                    for node in holders
                    if node != "wa-1"
                },
                self.started_ms,
            ),
            "owner": _all_partitions(self.bench).get(self.unit),
        }
        if "node-1" in holders:
            result["wait"] = self.line("node-1", rf"voxel_flip_fence unit={self.unit} ")
        if self.aboard:
            result["seated"] = [
                _node(self.bench, node, self.seat).get("seated")
                for node in reversed(NODES)
            ]
        return result


class _AsteroidLeg(_Leg):
    """A ship in a hole of a procedural asteroid that node-2 has never generated. The base class digs in a planet."""

    def __init__(self, bench, name: str, rocks: list[dict]):
        """Takes the first of ``rocks`` that has rock on the way to its center."""
        cut = None
        while rocks and cut is None:
            cut = _hole(bench, rock := rocks.pop(0))
        self.bench, self.name, self.storage = bench, name, rock["storage"]
        self.aboard, self.drill, self.delay_ms, self.rock = False, 0, 0, rock
        _require(bench, f"{name}: there is a hole in the asteroid", cut is not None)
        x, y, z = (v - SIDE // 2 for v in cut["voxel"])
        self.site, self.layers, self.top = {"min": [x, y, z]}, SIDE, y + SIDE - 1
        self.hashed = _query(
            self.storage, max(0, x - 10), max(0, y - 10), max(0, z - 10), 32
        )
        time.sleep(3)  # the World Authority has the cuts
        self.launch(cut["center"])
        self.grant()
        self.watch()

    def on_target(self) -> dict | None:
        near = _node(
            self.bench,
            "node-2",
            f"/voxel-test-asteroids?{_point(self.rock['center'])}&radius=2000",
        )["asteroids"]
        return next((a for a in near if a["storage"] == self.storage), None)


def _hole(bench, rock: dict) -> dict | None:
    """Cuts into the rock from one side, each cut behind the last one; None when that reaches no rock."""
    center, cut = rock["center"], None
    side = [center[0] + rock["halfExtent"] + 50, center[1], center[2]]
    for _ in range(4):
        cut = (
            _try(
                lambda: _node(
                    bench,
                    "node-1",
                    f"/voxel-test-cutout-live?entity={rock['entityId']}&{_point(side)}&radius=12",
                    "POST",
                )
            )
            or cut
        )
    return cut


def _point(at) -> str:
    return "&".join(f"{axis}={value:.3f}" for axis, value in zip("xyz", at))


def _asteroids(bench) -> list[dict]:
    """A cluster with procedural asteroids; the ones node-1 has generated around FAR, none of them on node-2."""
    bench.cluster.config.world_template = _procedural_template(bench)
    bench.cluster.config.lease_ttl_seconds = 6
    bench.start_cluster(nodes=["wa-1", *NODES])
    bench.cluster.handover_config(
        {"unit.placement": "false", "offline.enabled": "false", "unit.saveSeconds": "2"}
    )
    _track(bench, "node-1", FAR, 10000)
    return wait_until(
        lambda: (
            found := [
                a
                for a in _near(bench, "node-1", FAR, 12000)
                if a["halfExtent"] > 150 and not a["save"]
            ]
        )
        and len(found) > 2
        and found,
        90,
        "three asteroids on node-1",
        interval=2,
    )


def _track(bench, node: str, at, radius: int) -> None:
    _node(bench, node, f"/voxel-test-track-point?{_point(at)}&radius={radius}", "POST")


def _near(bench, node: str, at, radius: int) -> list[dict]:
    path = f"/voxel-test-asteroids?{_point(at)}&radius={radius}"
    return _node(bench, node, path)["asteroids"]


def p2_vox_flip_asteroid(bench) -> None:
    """The target has no asteroid where the ship is: it makes it and replays the cuts before the ship starts."""
    rocks = _asteroids(bench)
    for name in ("asteroid", "asteroid-source-dies"):
        try:
            leg = _AsteroidLeg(bench, name, rocks)
            rock = leg.rock
            _require(
                bench, f"{name}: node-2 has no such asteroid", leg.on_target() is None
            )
            if name == "asteroid":
                leg.flip()
                started = lambda: leg.event("node-2", "start")
                holders = ("wa-1", *NODES)
            else:
                time.sleep(5)  # its auto-save
                bench.cluster.kill(slot="node-1")
                holders = ("wa-1", "node-2")

                def started():
                    bench.cluster.post("/registry/leases/expire")
                    return leg.event("node-2", "start")

            before = (
                leg.event("node-1", "start")
                if name == "asteroid"
                else {"ms": int(time.time() * 1000), "rock": []}
            )
            start = wait_until(
                started, 60, f"{name}: node-2 simulates the ship", interval=0.2
            )
            time.sleep(8)  # an asteroid made late would be around it by now
            state = leg.state("node-2")
            stop = leg.event("node-1", "stop") if name == "asteroid" else before
            result = {
                "gapMs": start["ms"] - stop["ms"],
                "rockAtStart": sum(start["rock"]),
                "mostRock": state["mostRock"],
                "blocks": [start["blocks"], state["blocks"]],
                "farthest": round(state["farthest"], 2),
                "sameAsteroid": (leg.on_target() or {}).get("entityId")
                == rock["entityId"],
                "sameRock": len(
                    {_hash(bench, n, leg.hashed) for n in holders if n != "wa-1"}
                )
                == 1,
                "made": _lines(bench, "node-2", "voxel_asteroids_made count=")[-3:],
                "resume": leg.line("node-2", rf"voxel_recovery_fence unit={leg.unit} "),
            }
        except Exception as error:  # noqa: BLE001 - the other leg still counts
            bench.check(f"{name}: ran to the end", False, f"{error}")
            continue
        print(f"  [INFO] {name}: {json.dumps(result)}", flush=True)
        bench.exercised(**{name: result})
        detail = json.dumps(result)
        bench.check(
            f"{name}: never any rock where the ship is",
            result["rockAtStart"] == result["mostRock"] == 0,
            detail,
        )
        bench.check(
            f"{name}: the ship is whole and where it was",
            result["blocks"] == [8, 8] and result["farthest"] < 1,
            detail,
        )
        bench.check(
            f"{name}: node-2 has the same asteroid with the same rock",
            result["sameAsteroid"] and result["sameRock"],
            detail,
        )
    bench.record(
        "hitches", {n: _try(lambda: _node(bench, n, "/hitches")) for n in ("node-2",)}
    )


def _unit_save(bench, unit: int) -> dict:
    """The unit's row and newest save, as an admin sees them."""
    row = admin_unit(bench, unit)
    return {key: row.get(key) for key in ("state", "owner", "save")}


def p2_vox_fence_keep(bench) -> None:
    """The saved base of an asteroid is broken on every host and its node dies: the ship in its hole waits, also over a
    clean stop, and comes back whole once the base is good again. Nothing else waits."""
    rocks = _asteroids(bench)
    leg = _AsteroidLeg(bench, "keep", rocks)
    rock = leg.rock
    away = next(
        at
        for step in range(1, 40)
        for at in [[FAR[0] + 400 * step, FAR[1], FAR[2]]]
        if all(
            sum((a - b) ** 2 for a, b in zip(at, r["center"])) ** 0.5
            > 2 * r["halfExtent"] + 300
            for r in _near(bench, "node-1", FAR, 40000)
        )
    )
    far = int(
        _node(
            bench,
            "node-1",
            "/trash-test-spawn?" + _point(away) + "&blocks=8",
            "POST",
        )["grid"]
    )
    wait_until(lambda: _unit_of(bench, "node-1", far), 30, "the far ship's unit")

    # The World Authority generates the asteroid, replays the cuts and compacts them into a base.
    _track(bench, "wa-1", rock["center"], 2000)
    _require(
        bench, "the World Authority has the cuts", leg.same_rock(("wa-1", "node-1"))
    )
    time.sleep(3)
    rows = _node(bench, "wa-1", "/voxel-compact", "POST")
    basis = next((r for r in rows if r["storage"] == leg.storage), {})
    _require(
        bench,
        "the cuts are in a base",
        basis.get("tailSequence", 0) > 0,
        json.dumps(basis),
    )
    good = Path(basis["path"]).read_bytes()
    # A node reads the list of bases when it starts. Until then it replays the journal, which still has the cuts.
    bench.cluster.restart_node("node-2")
    wait_until(
        lambda: _try(lambda: _node(bench, "node-2", "/node-state")["state"])
        == "Serving",
        120,
        "node-2 serves again",
        interval=1,
    )
    leg.watch(nodes=["node-2"])
    time.sleep(5)

    def copies():
        return [
            path
            for path in Path(bench.cluster.config.root).rglob("*.vx2*")
            if path.is_file() and path.stat().st_size == len(good)
        ]

    broken = [path for path in copies() if path.read_bytes() == good]
    for path in broken:
        path.write_bytes(bytes(len(good)))
    before = _unit_save(bench, leg.unit)
    bench.cluster.kill(slot="node-1")

    def there():
        bench.cluster.post("/registry/leases/expire")
        return _grid(bench, "node-2", far).get("exists") and (
            _all_partitions(bench).get(leg.unit) == "node-2"
        )

    result = {"broken": len(broken), "saveBefore": before}
    asked = time.time()

    def errors(node: str) -> list:
        pattern = rf"voxel_base_unusable storage={re.escape(leg.storage)} "
        return [line for line in _lines(bench, node, pattern) if str(leg.unit) in line]

    try:
        wait_until(there, 60, "node-2 simulates the far ship", interval=0.5)
        result["farAfterS"] = round(time.time() - asked, 1)
        result["error"] = wait_until(
            lambda: errors("node-2"), 120, "the error names the ship", interval=2
        )[-1]
        waits = {"crash": leg.state("node-2")["live"]}
        result["snapshot"] = [
            ref
            for ref in bench.cluster.post(
                "/registry/snapshots/online?id=keep&clusterTime=1"
            ).get("UnitRefs")
            or []
            if leg.unit in ref.values()
        ]
        result["saveWaiting"] = _unit_save(bench, leg.unit)
        asked = time.time()
        result["stopped"] = bench.cluster.stop(grace=240)
        result["stopS"] = round(time.time() - asked, 1)
        bench.cluster.start()
        bench.cluster.wait_ready(serving=True)
        result["startup"] = bench.cluster.get("/registry/status").get("Startup")
        seen = {node: len(errors(node)) for node in NODES}
        owner = _all_partitions(bench).get(leg.unit)
        leg.watch()
        wait_until(
            lambda: len(errors(owner)) > seen[owner]
            or seen[owner]
            and owner != "node-2",
            150,
            "the error names the ship again after the restart",
            interval=2,
        )
        waits["restart"] = any(leg.state(node)["live"] for node in NODES)
        result["farAfterRestart"] = any(
            _grid(bench, node, far).get("exists") for node in NODES
        )
        result["saveAfterStop"] = _unit_save(bench, leg.unit)
        result["live"] = waits
    finally:
        for path in {*broken, *copies()}:
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(good)
    asked = time.time()
    start = wait_until(
        lambda: leg.event(owner, "start"), 180, "the ship is back", interval=1
    )
    result["backAfterS"] = round(time.time() - asked, 1)
    time.sleep(8)
    state = leg.state(owner)
    result |= {
        "rockAtStart": sum(start["rock"]),
        "mostRock": state["mostRock"],
        "blocks": [start["blocks"], state["blocks"]],
        "farthest": round(state["farthest"], 2),
    }
    bench.record("keep", result)
    detail = json.dumps(result)
    print(f"  [INFO] keep: {detail}", flush=True)
    grids = [
        (result[key]["save"] or {}).get("entities")
        for key in ("saveBefore", "saveWaiting", "saveAfterStop")
    ]
    for text, good_ in (
        (
            "the ship waits after the crash and after the clean restart",
            waits == {"crash": False, "restart": False},
        ),
        ("the far ship is there both times", bool(result["farAfterRestart"])),
        (
            "its row and save stay",
            grids[0]
            and len(set(grids)) == 1
            and result["saveAfterStop"]["owner"] in NODES,
        ),
        (
            "a backup taken meanwhile has it",
            [ref["Stamp"] for ref in result["snapshot"]] == [before["save"]["stamp"]],
        ),
        (
            "the stop is clean and does not wait for it",
            result["stopped"] and result["stopS"] < 90,
        ),
        (
            "it comes back whole, in the hole",
            result["blocks"] == [8, 8] and result["farthest"] < 1,
        ),
        (
            "never any rock where it is",
            result["rockAtStart"] == result["mostRock"] == 0,
        ),
    ):
        bench.check(text, bool(good_), detail)


def _healthy_leg(leg: _Leg) -> dict:
    """The cut is made before the flip, or the ship digs all along."""
    bench, name = leg.bench, leg.name
    if leg.delay_ms:
        leg.delay(leg.delay_ms)
    if name == "quiet":
        # The cut is far from the ship: nothing to wait for.
        far = _node(
            bench,
            "node-1",
            f"/voxel-fence-test-site?storage={leg.storage}&depth=0&size={SIDE}&dx=0&dy=1&dz=0.1",
        )
        _cut(bench, leg.storage, far, far["min"][1] + SIDE - 1, SIDE)
    elif not leg.drill and not name.startswith(("plain", "untouched")):
        leg.deepen()
    leg.push()
    time.sleep(2.5 if leg.drill else 1.3)  # the ship falls to the new floor
    asked = time.time()
    leg.flip()
    start = wait_until(
        lambda: leg.event("node-2", "start"),
        30,
        f"{name}: node-2 simulates the ship",
        interval=0.1,
    )
    moved = time.time() - asked
    return {
        **leg.result(leg.event("node-1", "stop"), start),
        "movedAfterS": round(moved, 1),
    }


def _refuse_leg(leg: _Leg) -> dict:
    """The World Authority owes the cut for too long: the ship stays or comes back, and moves once it answers."""
    bench, name = leg.bench, leg.name
    if name.startswith("refused"):
        stop = leg.flip_and_cut_late()
        back = wait_until(
            lambda: leg.event("node-1", "start", stop["ms"]),
            30,
            f"{name}: node-1 simulates the ship again",
            interval=0.1,
        )
        first = {
            "backMs": back["ms"] - stop["ms"],
            "backBlocks": back["blocks"],
            "startedOnTarget": leg.event("node-2", "start") is not None,
            "refusal": leg.line(
                "node-2", rf"unit {leg.unit} is not started at the end"
            ),
            "inPlace": leg.line("node-1", rf"unit {leg.unit} simulated here again in"),
        }
        if leg.aboard:
            first["seatedBack"] = _node(bench, "node-1", leg.seat).get("seated")
    else:
        if name == "authority-dies":
            bench.cluster.kill(slot="wa-1")
        else:
            leg.delay(leg.delay_ms)
        if leg.drill:
            time.sleep(2)
        else:
            leg.deepen()
        leg.flip()
        time.sleep(35 if name == "silent" else 20)
        first = {
            "stopsWhileSilent": sum(
                e["kind"] == "stop" for e in leg.state("node-1")["events"]
            ),
            "liveWhileSilent": [n for n in NODES if leg.state(n)["live"]],
        }
        if name == "authority-dies":
            bench.cluster.restart_node("wa-1")
    _try(lambda: leg.delay(0))
    asked = time.time()
    start = leg.moves(180 if name == "authority-dies" else 90)
    first["movedLaterS"] = round(time.time() - asked, 1)
    return {**leg.result(leg.event("node-1", "stop"), start), **first}


def _wait_serving(bench, name: str) -> None:
    wait_until(
        lambda: _try(lambda: _node(bench, name, "/node-state")["state"]) == "Serving",
        240,
        f"{name} serves again",
        interval=1,
    )
    time.sleep(5)


def _death_leg(leg: _Leg) -> dict:
    """A node dies or closes while the ship is stopped and the target still lacks the cut."""
    bench, name = leg.bench, leg.name
    stop = leg.flip_and_cut_late()
    if name == "target-dies":
        bench.cluster.kill(slot="node-2")
        back = wait_until(
            lambda: leg.event("node-1", "start", stop["ms"]),
            90,
            f"{name}: node-1 simulates the ship again",
            interval=0.2,
        )
        time.sleep(3)
        result = {
            "backMs": back["ms"] - stop["ms"],
            "blocks": leg.state("node-1")["blocks"],
            "owner": _all_partitions(bench).get(leg.unit),
            "liveOn": ["node-1"] if leg.state("node-1")["live"] else [],
        }
        _try(lambda: leg.delay(0))
        bench.cluster.restart_node("node-2")
        _wait_serving(bench, "node-2")
        return result
    if name.startswith("source-dies"):
        time.sleep(0.3)  # the cut is with the World Authority, which holds it back
        bench.cluster.kill(slot="node-1")
    else:
        epoch = next(
            int(row["Epoch"])
            for row in bench.cluster.get("/registry/nodes")
            if row["Node"] == "node-1"
        )
        bench.cluster.post(
            f"/registry/nodes/close?node=node-1&epoch={epoch}&forceAfterSeconds=180"
        )

    def started():
        if name.startswith("source-dies"):
            bench.cluster.post("/registry/leases/expire")
        return leg.event("node-2", "start")

    switched = 0
    if name == "source-dies-switch":
        wait_until(
            lambda: started()
            or leg.line("node-2", rf"ERROR: voxel_recovery_fence unit={leg.unit} "),
            60,
            f"{name}: node-2 reports the resume that waits",
            interval=0.5,
        )
        _require(bench, f"{name}: the ship is not built yet", not started())
        switched = int(time.time() * 1000)
        bench.cluster.handover_config({"voxel.fenceSeconds": "0"})
    start = wait_until(started, 90, f"{name}: node-2 simulates the ship", interval=0.2)
    result = {
        **leg.result(stop, start, holders=("wa-1", "node-2")),
        "resume": leg.line(
            "node-2", rf"voxel_recovery_fence unit={leg.unit} .*met=True"
        ),
        "reported": leg.line(
            "node-2", rf"ERROR: voxel_recovery_fence unit={leg.unit} "
        ),
    }
    if switched:
        result["builtAfterSwitchMs"] = start["ms"] - switched
    bench.cluster.restart_node("node-1")
    _wait_serving(bench, "node-1")
    return result


def _flip_legs(bench, legs: dict, run) -> dict:
    planet_template(bench)
    bench.cluster.config.lease_ttl_seconds = 6
    bench.start_cluster(nodes=["wa-1", *NODES])
    base = {
        "unit.placement": "false",
        "offline.enabled": "false",
        "voxel.fenceSeconds": "2",
        "flip.leadMs": "500",
    }
    bench.cluster.handover_config(base)
    # A build without the wait has no such section: the red run goes on.
    selftest = _try(lambda: node_self_test(bench, "voxel-cuts"), {}) or {}
    bench.check("node self-test voxel-cuts", selftest.get("ok"), json.dumps(selftest))
    storage, _, _ = _earthlike(bench)
    results = {}
    for index, (name, (delay_ms, drill, config)) in enumerate(legs.items()):
        bench.cluster.handover_config({**base, **config})
        leg = None
        try:
            leg = _Leg(bench, storage, name, (index * 0.01, 1.0, 0.0), delay_ms, drill)
            results[name] = run(leg)
        except (
            Exception
        ) as error:  # noqa: BLE001 - one leg failing must not hide the others
            bench.check(f"{name}: ran to the end", False, f"{error}")
        else:
            print(f"  [INFO] {name}: {json.dumps(results[name])}", flush=True)
            _judge(bench, name, results[name])
        finally:
            _try(lambda: _node(bench, "wa-1", f"{DELAY}?ms=0", "POST"))
            if leg:
                for node in NODES:
                    _try(lambda: bench.record(f"{name}-{node}", leg.state(node)))
    bench.exercised(**results)
    return results


def p2_vox_flip(bench) -> None:
    """A ship on fresh cuts changes node: it starts on the target only once the target holds the cuts."""
    results = _flip_legs(bench, FLIP_LEGS, _healthy_leg)
    gaps = sorted(results[name]["gapMs"] for name in DIGS if name in results)
    if gaps:
        bench.exercised(
            digStandstillMs={"median": gaps[len(gaps) // 2], "worst": gaps[-1]}
        )


def p2_vox_flip_untouched(bench) -> None:
    """The standstill of ten flips without a cut anywhere near."""
    results = _flip_legs(bench, UNTOUCHED_LEGS, _healthy_leg)
    gaps = sorted(result["gapMs"] for result in results.values())
    if gaps:
        bench.exercised(
            standstillMs={
                "all": gaps,
                "median": gaps[len(gaps) // 2],
                "worst": gaps[-1],
            }
        )
        print(f"  [INFO] untouched gaps: {gaps}", flush=True)


def p2_vox_flip_refuse(bench) -> None:
    """The World Authority owes the cuts for longer than a ship may stand still."""
    _flip_legs(bench, REFUSE_LEGS, _refuse_leg)


def p2_vox_flip_death(bench) -> None:
    """Target or source dies, or the source closes, while the ship is stopped and waits for the cuts."""
    _flip_legs(bench, DEATH_LEGS, _death_leg)


def _judge(bench, name: str, result: dict) -> None:
    detail = json.dumps(result)

    def check(label: str, ok: bool) -> None:
        bench.check(f"{name}: {label}", ok, detail)

    if name == "target-dies":
        check("the source has the ship back, whole", result["blocks"] == 8)
        check(
            "the Registry names the source, which simulates it",
            result["owner"] == "node-1" and result["liveOn"] == ["node-1"],
        )
        return
    blocks = 9 if "aboard" in name else 8
    check("never simulated on both nodes", result["bothSimulate"] is None)
    if name != "source-dies-switch":  # the rock can crush the whole ship
        check(
            "node-2 alone has the ship at the end",
            result["owner"] == "node-2" and result["liveOn"] == ["node-2"],
        )
    check("every node ends with the same rock", result["converged"])
    if name == "source-dies-switch":
        check(
            "the switch releases a unit that already waits",
            0 < result["builtAfterSwitchMs"] < 10000 and bool(result["reported"]),
        )
        return
    if name == "off":
        check(
            "no wait, the ship starts in uncut rock",
            result["uncut"] > 0 and result["gapMs"] < 200,
        )
        return
    check("the target held every cut at the start", result["uncut"] == 0)
    check("the ship kept its blocks", result["blocks"] == [blocks, blocks])
    if name.startswith("untouched"):
        check("no wait", not result["wait"])
        check("it starts at once", result["gapMs"] < 200)
        return
    if name in ("plain-1", "plain-2", "quiet", "pit", "aboard"):
        check("nothing cut since the ack, no wait", not result["wait"])
        check("it starts at once", result["gapMs"] < 200)
    if name in ("pit", "aboard"):
        check("the ship stayed where it stood", result["farthest"] < 1)
    if "aboard" in name:
        check("the body sits in the ship on the target", result["seated"][0] == 1)
    if name in DIGS:
        check("the ship stood still for under 1 s", result["gapMs"] < 1000)
    if name.startswith("refused"):
        check(
            "the target refused it and never started it",
            bool(result["refusal"]) and not result["startedOnTarget"],
        )
        check(
            "the source goes on in the entity it kept, within 3.2 s",
            bool(result["inPlace"])
            and result["backBlocks"] == blocks
            and result["backMs"] < 3200,
        )
        if "aboard" in name:
            check("the pilot kept the seat", result["seatedBack"] == 1)
    if name in ("silent", "authority-dies"):
        check(
            "the ship runs on on the source while the World Authority is silent",
            result["stopsWhileSilent"] == 0 and result["liveWhileSilent"] == ["node-1"],
        )
    if name == "slow-drill":
        check(
            "it never ran on two nodes while the World Authority was slow",
            len(result["liveWhileSilent"]) <= 1,
        )
    if name == "source-dies":
        check(
            "the node reported the resume that waits, and built the ship once it had the cut",
            bool(result["resume"]) and bool(result["reported"]),
        )


SCENARIOS_VOXEL_FENCE = {
    "P2-VOX-FLIP": (
        p2_vox_flip,
        "A ship standing on fresh cuts or digging changes node: the target starts it once it holds the cuts",
        "2",
    ),
    "P2-VOX-FLIP-UNTOUCHED": (
        p2_vox_flip_untouched,
        "The standstill of a flip on a planet without cuts near the ship",
        "2",
    ),
    "P2-VOX-FLIP-ASTEROID": (
        p2_vox_flip_asteroid,
        "A ship in a hole of an asteroid that the target has not generated yet changes node",
        "2",
    ),
    "P2-VOX-FENCE-KEEP": (
        p2_vox_fence_keep,
        "A ship beside an asteroid whose saved base is broken waits, over a clean restart too, until the base is good",
        "2",
    ),
    "P2-VOX-FLIP-REFUSE": (
        p2_vox_flip_refuse,
        "The World Authority is slow or silent about the cuts near a ship: it stays on its node and moves later",
        "2",
    ),
    "P2-VOX-FLIP-DEATH": (
        p2_vox_flip_death,
        "A node dies or closes while a ship is stopped for its flip and waits for the cuts",
        "2",
    ),
    "P2-VOX-RECOVERY": (
        p2_vox_recovery,
        "Hold a recovered grid until the replica applies the dead node's last cut at the World Authority",
        "2",
    ),
}
