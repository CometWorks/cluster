"""SE-2943: a cluster on units alone across two regions, on the multi-region rig.

``P2-UNITS-ONLY-REGION`` needs the rig with two regions, two region nodes, a hold window and the delay on:

    CLUSTER_MR_REGIONS=1 CLUSTER_MR_REMOTE_SERVING=2 CLUSTER_MR_HOLD_SECONDS=60 \\
        .venv/bin/python multiregion/rig.py --bed netns --delay on P2-UNITS-ONLY-REGION

The main host (region ``home``) runs the Gateway, the Registry, the World Authority and one regular node; the remote
host (region ``far``) runs the region relay and two regular nodes.

Setup. The fixture world starts on units, as every fresh world does since SE-2946, with ``unit.placement`` on. Client 1
sits in the fixture ship's cockpit, client 2 stands 3 km away, and both log off. The region tier's confirm and dwell
(120 s and 600 s in ``CostModel.Deployed()``) are cut to seconds through ``POST /balance/cost-model``.

Cases, in this order, each ending with a ``CASE <name>: PASS|FAIL`` line:

- ``region``: both clients join through the far relay. Client 1's ship loads on a home node for the join; the region
  tier moves the ship with client 1 aboard, and client 2's body alone, to far nodes.
- ``keep`` (SE-3262, only when named in ``SE2943_CASES``, after ``region``): client 1 owns two drones far from everyone,
  one in each region. Both run on with nobody near. A limit of 0 unloads them, and without it each loads again in the
  region it was in, its script running.
- ``rotate``: the ship, client 2's body and two stations end on one far node, which is recycled. The ship with
  client 1 and the stations are granted to the drain's receiver, a far node, client 2's body is sent there
  (``character_send``), and the recycled node closes.
- ``nodekill``: once the recycle's replacement serves, the far host gets a warm spare (node control, spares 1) and
  the ship's node is SIGKILLed. The Registry gives its units to their previous owner while it lives, else to another
  far node, which loads them from their saves, and both clients join again. The spare replaces the dead node at once
  (SE-2943: the promotion was keyed on lost partitions), the host's serving count is back, and a new spare starts.
- ``linkcut``: the region link is cut for less than the hold window: no far unit changes owner. Then it is cut past
  the window: the far nodes are declared Dead and their units go to the home node. After the return no unit is
  simulated twice, and client 1 joins again through the main relay.

``SE2943_IDLE_SHIPS=N`` (SE-3231, default 0) gives ``rotate`` N ships with a refinery and an assembler on the recycled
node, 20 km from the players, all nodes switched to survival first: they go to a far node by a grant, the node closes within a minute, and
the ships unload there once they are idle.

Knobs: ``SE2943_CASES`` (default ``region,rotate,nodekill,linkcut``), ``SE2943_SHORT_CUT_S`` (default 30),
``SE2943_NODEKILL_SPARE`` (default 1; 0 runs the node kill without a spare).
"""

from __future__ import annotations

import json
import os
import signal
import threading
import time

from cluster import ClusterError, wait_until
from scenarios_core import _enter_nearest_cockpit, _lines

import netem
import remote as multiregion
from rigconfig import load

CASES = [c for c in os.environ.get("SE2943_CASES", "region,rotate,nodekill,linkcut").split(",") if c]
SHORT_CUT_S = int(os.environ.get("SE2943_SHORT_CUT_S", "30"))
IDLE_SHIPS = int(os.environ.get("SE2943_IDLE_SHIPS", "0"))
SHIP_CLIENT, ALONE_CLIENT = 1, 2
CONFIG = {
    "unit.lifecycle": "true",
    "unit.saveSeconds": "5",
    "unit.saveMaxSeconds": "30",
    "shadow.intervalMs": "500",
    "flip.leadMs": "300",
    # Nothing unloads while the run goes on: a station without a player near would otherwise.
    "unit.idleSeconds": "3600",
    # A join waits this long for a lost node's body alone before it falls back to the default backend. A body aboard
    # a unit waits for the unit's next owner however long that takes (r8: at 10 s client 1 fell back to the home node,
    # whose ghost player then force-reconnected it for 10 min).
    "character.lostNodeSeconds": "10",
    # A respawn at the ship's medical room holds the ship on the respawn node like a pin for 90 s: a client that joins
    # without a body respawns aboard.
    "unit.summonSeconds": "10",
}
# The region tier's timers, from 120 s and 600 s (CostModel.Deployed()).
COST_MODEL = "RegionConfirmSeconds=10&RegionMinDwellSeconds=30"
FENCE = r"registry epoch fenced|registry rejection is terminal|node admission failed terminally|registration heartbeat rejected"


def _try(call, *args, **kwargs):
    try:
        return call(*args, **kwargs)
    except Exception:  # noqa: BLE001 - a failed read is "not yet" for the polls
        return None


class Run:
    def __init__(self, bench):
        self.bench = bench
        self.config = load()
        self.far_relay = multiregion.region_listen()
        self.ship = 0
        self.alone_body = 0
        self.stations: list[int] = []
        self.timings: dict = {}
        self.cases: dict = {}

    # -- reads ----------------------------------------------------------------------------------------------------

    def units(self) -> dict[int, dict]:
        return {r["Unit"]: r for r in _try(self.bench.cluster.get, "/registry/units") or [] if isinstance(r, dict)}

    def owner(self, unit: int) -> str | None:
        row = self.units().get(unit)
        return None if not row or row.get("Offline") else (row.get("Owner") or {}).get("Node")

    def row(self, client: int) -> dict:
        data = _try(self.bench.cluster.get, "/registry/character-units") or {}
        return (data.get("rows") or {}).get(str(client)) or {}

    def hosts(self) -> dict[str, str]:
        view = _try(self.bench.cluster.node_control) or {}
        return {n["node"]: n.get("host") for n in view.get("nodes") or [] if n.get("node")}

    def region(self, node: str | None) -> str | None:
        names = {self.config.main.name: multiregion.MAIN_REGION}
        names.update({r.side.name: region for r, region in zip(self.config.remotes, multiregion.REMOTE_REGIONS)})
        return names.get(self.hosts().get(node or ""))

    def states(self) -> dict[str, str]:
        status = _try(self.bench.cluster.get, "/registry/status") or {}
        rows = status.get("nodes") or status.get("Nodes") or []
        return {r.get("node", r.get("Node")): str(r.get("state", r.get("State"))) for r in rows}

    def active(self, region: str) -> list[str]:
        states = self.states()
        return sorted(n for n, h in self.hosts().items()
                      if n.startswith("node-") and states.get(n) in ("Active", "0") and self.region(n) == region)

    def simulating(self, node: str) -> set[int]:
        rows = _try(self.bench.cluster.node, node, "/units", timeout=10)
        return {r["unit"] for r in rows or [] if r.get("role") == "sim"}

    def log_counts(self, text: str) -> dict[str, int]:
        """Lines holding ``text`` per log of the run root: the Gateway's and every node's, the remote ones
        mirrored."""
        if self.bench.log_mirror is not None:
            self.bench.log_mirror.sync()
        counts: dict[str, int] = {}
        for path in sorted(self.bench.run_root.glob("*.log*")):
            name = path.name.split(".log")[0]
            content = path.read_text(errors="replace")
            counts[name] = counts.get(name, 0) + sum(text in line for line in content.splitlines())
        for path in sorted(self.bench.run_root.glob("node-*-data/SpaceEngineersDedicated_*.log")):
            name = path.parent.name.removesuffix("-data") + " (game log)"
            content = path.read_text(errors="replace")
            counts[name] = counts.get(name, 0) + sum(text in line for line in content.splitlines())
        return counts

    def snapshot(self, name: str) -> None:
        self.bench.record(name, {"units": self.units(), "rows": (_try(self.bench.cluster.get, "/registry/character-units")
                                                                 or {}).get("rows"),
                                 "hosts": self.hosts(), "states": self.states()})

    def control_nodes(self) -> list[dict]:
        return (_try(self.bench.cluster.node_control) or {}).get("nodes") or []

    @staticmethod
    def operator_state(node: dict) -> str:
        state = node.get("state")
        names = ["Starting", "Serving", "Spare", "Draining", "Stopping", "Failed"]
        return names[state] if isinstance(state, int) and 0 <= state < len(names) else str(state)

    def capacity(self, host: str | None) -> dict:
        """The host's serving and spare nodes as node control counts them (actual)."""
        view = _try(self.bench.cluster.node_control) or {}
        row = next((h for h in view.get("hosts") or [] if h.get("host") == host), {})
        return {"serving": (row.get("serving") or {}).get("actual"), "spares": (row.get("spares") or {}).get("actual")}

    def node_of_body(self, client: int) -> str | None:
        row = self.row(client)
        return None if not row or row.get("Transit") else row.get("Node") or None

    def character(self, node: str, client: int) -> int:
        return (_try(self.bench.cluster.node, node, f"/respawn-test-player?userId={client}") or {}).get("character") or 0

    def bound_body(self, client: int) -> tuple[str, int] | None:
        # A regional move can finish between the client's join and the next Registry heartbeat.
        row = self.row(client)
        node = row.get("Node")
        if not node or row.get("Transit") or row.get("Dead"):
            return None
        body = self.character(node, client)
        if body and row.get("Character") == body:
            return node, body
        return None

    def join(self, client: int, gateway: str | None) -> dict:
        self.bench.kill_client(client)
        self.bench.start_client(client, remote_port=24157 + client, gateway=gateway)
        return self.bench.wait_spawned(client, timeout=420)

    def pin(self, unit: int, node: str, why: str) -> None:
        self.bench.cluster.post(f"/registry/units/pin?unit={unit}&node={node}")
        try:
            wait_until(lambda: self.owner(unit) == node, 180, why)
        finally:
            self.bench.cluster.post(f"/registry/units/pin?unit={unit}&node=")


# -- setup: the fixture world, on units from the start -------------------------------------------------------------


def setup(run: Run) -> bool:
    bench = run.bench
    started = time.time()
    bench.start_cluster()
    config = bench.cluster.handover_config(CONFIG)
    model = bench.cluster.post(f"/balance/cost-model?{COST_MODEL}")
    bench.record("config", {"handover": config, "costModel": model})
    homes, fars = run.active(multiregion.MAIN_REGION), run.active(multiregion.REMOTE_REGION)
    bench.check("setup: the cluster serves one home node and two far nodes",
                len(homes) == 1 and len(fars) == 2, json.dumps({"home": homes, "far": fars}))
    got = _try(bench.cluster.handover_config) or {}
    values = got.get("values") or got.get("Values") or got
    bench.check("setup: unit.placement is on", str(values.get("unit.placement", "")).lower() == "true",
                json.dumps(values)[:400])
    api = bench.start_client(SHIP_CLIENT, remote_port=24158)
    bench.wait_spawned(SHIP_CLIENT)
    bench.ensure_gameplay_focus(SHIP_CLIENT)
    cockpit = _enter_nearest_cockpit(bench, api)
    bench.start_client(ALONE_CLIENT, remote_port=24159)
    bench.wait_spawned(ALONE_CLIENT)
    here, body = wait_until(
        lambda: run.bound_body(ALONE_CLIENT),
        120,
        "client 2's body bound on the home node",
    )
    run.alone_body = body
    bench.cluster.node(here, f"/test-position?entity={body}&relativeTo={body}&x=3000", "POST")
    seated = _try(wait_until, lambda: run.row(SHIP_CLIENT).get("Carrier"), 60, "client 1's row names its ship")
    bench.record("setup-before-logoff", {"cockpit": cockpit, "rows": (_try(bench.cluster.get, "/registry/character-units")
                                                                      or {}).get("rows")})
    bench.check("setup: client 1 sits in the fixture ship, a unit", bool(seated), json.dumps(run.row(SHIP_CLIENT)))
    for client in (SHIP_CLIENT, ALONE_CLIENT):
        bench.kill_client(client)
    time.sleep(10)
    run.timings["setup.s"] = round(time.time() - started)
    return True


# -- cases -------------------------------------------------------------------------------------------------------------


def case_region(run: Run) -> None:
    bench = run.bench
    # With the confirm and dwell cut to seconds the region tier can move the ship right after the join, before the
    # baseline below: count the Gateway's lines from here on (its log stamps local HH:MM:SS).
    since = time.strftime("%H:%M:%S")
    run.join(SHIP_CLIENT, run.far_relay)
    row = wait_until(lambda: (r := run.row(SHIP_CLIENT)).get("Carrier") and r.get("Node") and not r.get("Transit") and r,
                     120, "client 1's row names its ship and node")
    run.ship = row["Carrier"]
    first = row["Node"]
    run.snapshot("region-joined")
    bench.check("region: client 1 joined through the far relay into its ship",
                (bench.living_character(SHIP_CLIENT) or {}).get("state") == "sitting",
                json.dumps({"row": row, "character": bench.living_character(SHIP_CLIENT)})[:300])
    if run.region(first) != multiregion.MAIN_REGION:
        # The join loaded the ship on a far node, or the region tier moved it there before the row above: bring it
        # home first, so the region tier has a move to make. Moves before this pin are not the one checked below.
        run.pin(run.ship, run.active(multiregion.MAIN_REGION)[0], "the ship on the home node")
        since = time.strftime("%H:%M:%S")
    home = run.owner(run.ship)
    asked = time.time()
    back = rf"Unit placement: unit {run.ship} granted to {home} "

    def moved():
        owner = run.owner(run.ship)
        body = run.row(SHIP_CLIENT)
        return (owner and run.region(owner) == multiregion.REMOTE_REGION and body.get("Node") == owner
                and not body.get("Transit") and owner)

    target = _try(wait_until, moved, 300, "the region tier to move the ship with client 1 to a far node")
    run.timings["region.shipMovedS"] = round(time.time() - asked, 1)
    # The move has to hold: placement once pulled the ship back to the home node within 3 s, and the region tier moved
    # it again after its dwell, every 30 s.
    time.sleep(45)
    held = moved()
    line = _lines(bench, "gateway", rf"Region move: unit {run.ship} with client\(s\) {SHIP_CLIENT}\b")
    moves = [m for m in _lines(bench, "gateway", rf"Region move: unit {run.ship} ") if m[:8] >= since]
    after_pin = time.strftime("%H:%M:%S", time.localtime(asked))
    backs = [b for b in _lines(bench, "gateway", back) if b[:8] >= after_pin]
    bench.check("region: the ship and client 1 moved from the home node to a far node",
                bool(target), json.dumps({"from": home, "to": target, "row": run.row(SHIP_CLIENT),
                                          "seconds": run.timings["region.shipMovedS"]}))
    bench.check("region: the Gateway logged the ship's region move", bool(line), (line or [""])[-1][:300])
    bench.check("region: the ship stayed there 45 s later, after one region move and no grant back home",
                held == target and len(moves) == 1 and not backs,
                json.dumps({"now": held, "moves": moves, "grantsHome": backs})[:600])
    bench.check("region: client 1 is still seated after the move",
                (bench.living_character(SHIP_CLIENT) or {}).get("state") == "sitting",
                json.dumps(bench.living_character(SHIP_CLIENT))[:200])

    # Client 2: its body alone, 10 km from everything.
    dead_before = len(_lines(bench, "gateway", rf"Character unit of client {ALONE_CLIENT}: dead"))
    run.join(ALONE_CLIENT, run.far_relay)
    first2 = wait_until(lambda: run.node_of_body(ALONE_CLIENT), 120, "client 2's body on a node")
    joined = run.row(ALONE_CLIENT)
    died = _lines(bench, "gateway", rf"Character unit of client {ALONE_CLIENT}: dead")[dead_before:]
    found = {"setupBody": run.alone_body, "row": joined, "deadLines": died,
             # A loading client's node may report it dead for a heartbeat before the body binds (r9): the same body
             # after that is still its own body, not a respawn.
             "foundBody": joined.get("Character") == run.alone_body and not joined.get("Dead")}
    bench.record("region-client2-body", found)
    print(f"INFO client 2 (logged off) {'found its body' if found['foundBody'] else 'did not find its body'}: "
          + json.dumps(found)[:300], flush=True)
    here, body = wait_until(
        lambda: run.bound_body(ALONE_CLIENT),
        120,
        "client 2's body bound after joining the far relay",
    )
    bench.cluster.node(
        here, f"/test-position?entity={body}&relativeTo={body}&x=10000", "POST"
    )
    asked = time.time()

    def alone_far():
        r = run.row(ALONE_CLIENT)
        node = r.get("Node")
        return (
            node
            and not r.get("Transit")
            and not r.get("Carrier")
            and run.region(node) == multiregion.REMOTE_REGION
            and run.bound_body(ALONE_CLIENT) == (node, body)
            and node
        )

    alone = _try(wait_until, alone_far, 300, "client 2's body alone on a far node")
    run.timings["region.bodyFarS"] = round(time.time() - asked, 1)
    sent = _lines(bench, "gateway", rf"Region move: client {ALONE_CLIENT}'s body alone")
    run.snapshot("region-done")
    bench.check("region: client 2's body alone plays on a far node",
                bool(alone), json.dumps({"joined": first2, "now": run.row(ALONE_CLIENT),
                                         "regionMove": sent[-1:] if sent else None}))
    bench.record("region", {"ship": run.ship, "shipFrom": home, "shipTo": target, "bodyJoined": first2,
                            "bodyTo": alone, "bodyRegionMove": bool(sent), "timings": run.timings})


def case_keep(run: Run) -> None:
    bench = run.bench
    owner = run.row(SHIP_CLIENT)["Identity"]
    drones = {}
    for i, region in enumerate((multiregion.MAIN_REGION, multiregion.REMOTE_REGION)):
        path = f"/shadow-test-spawn?x={i * 100000}&y=300000&z=0&owner={owner}&static=0&name=drone-{region}"
        drones[region] = bench.cluster.node(run.active(region)[0], path, "POST")["grid"]

    def places() -> dict:
        return {region: run.region(run.owner(drone)) for region, drone in drones.items()}

    def runs() -> dict:
        states = {region: _try(bench.cluster.node, run.owner(drone), f"/shadow-test-state?grid={drone}") or {}
                  for region, drone in drones.items()}
        return {region: int((state.get("runs") or "n=0").rpartition("=")[2]) for region, state in states.items()}

    def own_region() -> bool:
        return all(region == at for region, at in places().items())

    def check_running(label: str) -> None:
        before = runs()
        time.sleep(5)
        after = runs()
        bench.check(f"keep: {label}, each in its region, their scripts running",
                    own_region() and all(after[r] > before[r] for r in drones),
                    json.dumps({"at": places(), "runs": [before, after]}))

    wait_until(own_region, 90, "the drones are units")
    bench.cluster.handover_config({"unit.idleSeconds": "15", "unit.keepWindowSeconds": "20", "unit.keepStepSeconds": "5"})
    time.sleep(60)
    check_running("both drones run on with nobody near")
    bench.cluster.handover_config({"unit.keepPerPlayer": "0"})
    gone = _try(wait_until, lambda: all(run.owner(d) is None for d in drones.values()), 330, "the drones to unload")
    bench.check("keep: a limit of 0 unloads both", bool(gone), json.dumps(places()))
    bench.cluster.handover_config({"unit.keepPerPlayer": "9999"})
    _try(wait_until, own_region, 120, "the drones to load again")
    check_running("both load again")
    bench.cluster.handover_config({"unit.idleSeconds": CONFIG["unit.idleSeconds"]})


def case_rotate(run: Run) -> None:
    bench = run.bench
    node = run.node_of_body(ALONE_CLIENT)
    if run.owner(run.ship) != node:
        run.pin(run.ship, node, f"the ship on {node}, with client 2's body")
        wait_until(lambda: run.node_of_body(SHIP_CLIENT) == node, 60, "client 1 aboard on the same node")
    at = (bench.living_character(SHIP_CLIENT) or {}).get("position") or [0.0, 0.0, 0.0]
    run.stations = []
    for dx in (250.0, -250.0):
        grid = bench.cluster.node(node, f"/shadow-test-spawn?x={at[0] + dx}&y={at[1]}&z={at[2] + 100}&owner=0&pb=0",
                                  "POST")["grid"]
        run.stations.append(grid)
    wait_until(lambda: all(run.owner(s) == node for s in run.stations), 60, f"the stations are units of {node}")
    if IDLE_SHIPS:
        # The offline profile of a creative world's unit is complete at once.
        for name in run.active(multiregion.MAIN_REGION) + run.active(multiregion.REMOTE_REGION):
            bench.cluster.node(name, "/hand-drill-test-survival", "POST")
    idle = [bench.cluster.node(node, f"/changes-ship?x={at[0] + 500 * i}&y={at[1] + 20000}&z={at[2]}&armor=100",
                               "POST")["grid"] for i in range(IDLE_SHIPS)]
    wait_until(lambda: (rows := run.units()) and all(s in rows and rows[s]["Owner"]["Node"] == node for s in idle),
               90, f"the idle ships are units of {node}")
    time.sleep(8)  # their first saves
    run.snapshot("rotate-before")
    asked = time.time()
    sends_before = len(_lines(bench, "gateway", r"character_send client="))
    answer = bench.cluster.nodes_stop("recycle", node, reason="SE-2943: a units-only drain")
    bench.record("rotate-recycle", answer)

    def drained():
        owners = {u: run.owner(u) for u in (run.ship, *run.stations)}
        rows = {c: run.row(c) for c in (SHIP_CLIENT, ALONE_CLIENT)}
        if any(not o or o == node for o in owners.values()):
            return None
        if any(not r.get("Node") or r.get("Node") == node or r.get("Transit") for r in rows.values()):
            return None
        return {"units": owners, "bodies": {c: r.get("Node") for c, r in rows.items()}}

    moved = _try(wait_until, drained, 900, f"{node}'s units and bodies off it") or {}
    places = {*(moved.get("units") or {}).values(), *(moved.get("bodies") or {}).values()}
    receiver = next(iter(places)) if len(places) == 1 else None
    run.timings["rotate.drainedS"] = round(time.time() - asked, 1)
    closed = _try(wait_until, lambda: run.states().get(node) not in ("Active", "0", None) and run.states().get(node),
                  420, f"{node} to close")
    run.timings["rotate.closedS"] = round(time.time() - asked, 1)
    sends = _lines(bench, "gateway", r"character_send client=")[sends_before:]
    paused = _lines(bench, "gateway", r"Unit region tier (paused|resumed)")
    run.snapshot("rotate-done")
    bench.record("rotate", {"node": node, "moved": moved, "receiver": receiver, "closed": closed, "sends": sends,
                            "tierLines": paused[-6:], "timings": run.timings})
    bench.check(f"rotate: the ship with client 1, both stations and client 2's body left {node}", bool(moved),
                json.dumps({"units": {u: run.owner(u) for u in (run.ship, *run.stations)},
                            "bodies": {c: run.row(c).get("Node") for c in (SHIP_CLIENT, ALONE_CLIENT)}}))
    bench.check("rotate: all of them went to one receiver, a far node",
                bool(receiver) and run.region(receiver) == multiregion.REMOTE_REGION,
                json.dumps({"places": sorted(places), "regions": {p: run.region(p) for p in places}}))
    bench.check("rotate: client 2's body alone was sent off the node (character_send)",
                any(f"client={ALONE_CLIENT} {node}->" in s and "outcome=failed" not in s for s in sends),
                json.dumps(sends)[:400])
    bench.check("rotate: client 1 is still seated", (bench.living_character(SHIP_CLIENT) or {}).get("state") == "sitting")
    bench.check("rotate: client 2 is still in the game", bench.living_character(ALONE_CLIENT) is not None)
    bench.check(f"rotate: {node} closed", bool(closed), f"state {closed} after {run.timings['rotate.closedS']} s")
    if idle:
        idle_ships_drained(run, node, idle)


def idle_ships_drained(run: Run, node: str, idle: list[int]) -> None:
    """SE-3231: the recycled node's idle ships went to a node of its region and unload there."""
    bench = run.bench
    rows = run.units()
    owners = {rows[s]["Owner"]["Node"] or "offline" for s in idle}
    unloaded = [s for s in idle if _lines(bench, "gateway", rf"unit {s} unloaded")]
    bench.check("rotate: every idle ship went to a far node, none was asked to unload",
                all(run.region(o) == multiregion.REMOTE_REGION for o in owners) and not unloaded,
                f"{len(unloaded)} of {len(idle)} unloaded, now on {sorted(owners)}")
    bench.check(f"rotate: {node} closed within a minute", run.timings["rotate.closedS"] < 60,
                f"{run.timings['rotate.closedS']} s, the players' units and bodies left after "
                f"{run.timings['rotate.drainedS']} s")
    bench.cluster.handover_config({"unit.idleSeconds": "5"})
    asked = time.time()
    offline = _try(wait_until, lambda: (now := run.units()) and all(now[s]["Offline"] for s in idle), 330,
                   "the idle ships to unload")
    run.timings["rotate.idleOfflineS"] = round(time.time() - asked, 1)
    bench.cluster.handover_config({"unit.idleSeconds": CONFIG["unit.idleSeconds"]})
    bench.check("rotate: the idle ships unload on their new node", bool(offline),
                f"{run.timings['rotate.idleOfflineS']} s")


def case_nodekill(run: Run) -> None:
    bench = run.bench
    node = run.owner(run.ship)
    # The recycle's replacement joins the ship's region: with another live node there, the units must stay in it.
    others = _try(wait_until, lambda: [n for n in run.active(run.region(node)) if n != node], 300,
                  f"another live node in {node}'s region") or []
    node = run.owner(run.ship)
    host = run.hosts().get(node)
    # SE-2943: a warm spare on the host, which a dead node of units must promote (the promotion was keyed on lost
    # partitions). SE2943_NODEKILL_SPARE=0 leaves it out.
    spare = None
    if os.environ.get("SE2943_NODEKILL_SPARE", "1") == "1" and host:
        bench.record("nodekill-spare-set", _try(bench.cluster.nodes_set, host, spares=1,
                                                reason="SE-2943: a spare for the node kill"))
        spare = _try(wait_until, lambda: next((n["node"] for n in run.control_nodes() if n.get("host") == host
                                               and run.operator_state(n) == "Spare"
                                               and run.states().get(n["node"]) in ("Active", "0")), None),
                     600, f"a warm spare on {host}")
    capacity_before = run.capacity(host)
    unit_rows = run.units()
    units = [u for u, r in unit_rows.items() if not r.get("Offline") and (r.get("Owner") or {}).get("Node") == node]
    previous = {u: (unit_rows[u].get("Previous") or {}).get("Node") for u in units}
    time.sleep(8)  # every unit has a save of its current state (unit.saveSeconds 5)
    run.snapshot("nodekill-before")
    fallback = rf"Client {SHIP_CLIENT} character .*falls back to the default backend"
    rescue = rf"Force reconnect client {SHIP_CLIENT}: control-liveness-reconnect"
    fallback_before, rescue_before = len(_lines(bench, "gateway", fallback)), len(_lines(bench, "gateway", rescue))
    alarm = "ALARM control_liveness_failed"
    alarms_before = sum(run.log_counts(alarm).values())
    killed = multiregion.signal_node(bench, node, signal.SIGKILL)
    asked = time.time()
    region = run.region(node)  # the host's region; the node-control view may drop the dead node

    def reassigned():
        owners = {u: run.owner(u) for u in units}
        states = run.states()
        if any(not o or o == node or states.get(o) not in ("Active", "0") for o in owners.values()):
            return None
        return owners

    owners = _try(wait_until, reassigned, 240, f"{node}'s units on live nodes")
    run.timings["nodekill.reassignedS"] = round(time.time() - asked, 1)
    simulated = _try(wait_until, lambda: owners and all(u in run.simulating(o) for u, o in owners.items()) and owners,
                     180, "the new owners simulate the units")
    run.timings["nodekill.simulatedS"] = round(time.time() - asked, 1)
    bench.check(f"nodekill: every unit of {node} went to a live node",
                bool(owners), json.dumps({"units": units, "owners": owners, "killed": killed}))
    # A lost owner's unit goes back to its previous owner whatever its region while that node lives (GhostFlip
    # AnyNodeOnLoss); any other unit stays in the region, which has another live node.
    bench.check("nodekill: every one went to its previous owner or stayed in its region",
                bool(owners) and bool(others)
                and all(o == previous.get(u) or run.region(o) == region for u, o in owners.items()),
                json.dumps({"region": region, "others": others, "previous": previous,
                            "owners": {u: [o, run.region(o)] for u, o in (owners or {}).items()}}))
    if spare:
        promoted = _try(wait_until, lambda: next((n["node"] for n in run.control_nodes()
                                                  if n.get("replaces") == node
                                                  and run.operator_state(n) == "Serving"), None),
                        120, f"a serving replacement of {node}")
        capacity_after = run.capacity(host)
        landed = [u for u, o in (owners or {}).items() if o == promoted]
        bench.check(f"nodekill: the spare {spare} replaced {node} at once, serving back to its count",
                    promoted == spare and capacity_after["serving"] == capacity_before["serving"],
                    json.dumps({"promoted": promoted, "before": capacity_before, "after": capacity_after}))
        refilled = _try(wait_until, lambda: (c := run.capacity(host))["spares"] >= 1 and c, 600,
                        f"a new spare on {host}")
        bench.check(f"nodekill: a new spare starts on {host}", bool(refilled),
                    json.dumps({"before": capacity_before, "after": refilled or run.capacity(host)}))
        bench.record("nodekill-capacity", {"spare": spare, "promoted": promoted, "before": capacity_before,
                                           "after": capacity_after, "refilled": refilled,
                                           "unitsOnPromoted": landed, "owners": owners})
        run.timings["nodekill.unitsOnPromoted"] = len(landed)
    bench.check("nodekill: the new owners simulate them (loaded from their saves)", bool(simulated),
                f"{run.timings['nodekill.simulatedS']} s")
    asked = time.time()
    joined = _try(run.join, SHIP_CLIENT, run.far_relay)
    run.timings["nodekill.rejoinS"] = round(time.time() - asked, 1)
    row = run.row(SHIP_CLIENT)
    bench.check("nodekill: client 1 joined again, into its ship on the new owner",
                bool(joined) and row.get("Carrier") == run.ship and row.get("Node") == run.owner(run.ship),
                json.dumps({"row": row, "owner": run.owner(run.ship), "character": joined})[:300])
    joined2 = _try(run.join, ALONE_CLIENT, run.far_relay)
    bench.check("nodekill: client 2 joined again", bool(joined2), json.dumps(run.row(ALONE_CLIENT)))
    time.sleep(30)  # a ghost player on another node would force-reconnect client 1 within this
    fell = _lines(bench, "gateway", fallback)[fallback_before:]
    rescues = _lines(bench, "gateway", rescue)[rescue_before:]
    alarms = {k: v for k, v in run.log_counts(alarm).items() if v}
    bench.check("nodekill: client 1, aboard its ship, waited for the ship's next owner (no fallback join)",
                not fell, json.dumps(fell)[:300])
    bench.check("nodekill: no control-liveness reconnect of client 1 and no control_liveness_failed alarm",
                not rescues and sum(alarms.values()) == alarms_before,
                json.dumps({"rescues": rescues[:5], "alarms": alarms, "alarmsBefore": alarms_before})[:400])
    bench.check("nodekill: client 1 is still seated in its ship 30 s later",
                (bench.living_character(SHIP_CLIENT) or {}).get("state") == "sitting"
                and run.row(SHIP_CLIENT).get("Carrier") == run.ship, json.dumps(run.row(SHIP_CLIENT)))
    run.snapshot("nodekill-done")
    bench.record("nodekill", {"node": node, "others": others, "owners": owners, "client2": run.row(ALONE_CLIENT),
                              "timings": run.timings})


def case_linkcut(run: Run) -> None:
    bench = run.bench
    host = run.config.remote.name

    def link():
        answer = _try(bench.cluster.get, "/admin/v1/regions") or {}
        data = answer.get("data", answer)
        return next((r for r in data.get("linkLoss") or [] if r.get("host") == host), {})

    if run.region(run.owner(run.ship)) != multiregion.REMOTE_REGION:
        run.pin(run.ship, run.active(multiregion.REMOTE_REGION)[0], "the ship on a far node")
    far = {u: r["Owner"]["Node"] for u, r in run.units().items()
           if not r.get("Offline") and run.region(r["Owner"]["Node"]) == multiregion.REMOTE_REGION}
    bench.record("linkcut-before", far)
    bench.check("linkcut: far nodes own units before the cuts", bool(far), json.dumps(far))
    dead = r"Declaring (node-\S+) epoch \d+ dead"
    dead_before = len(_lines(bench, "gateway", dead))

    # 1. Inside the hold window.
    started = time.time()
    netem.cut(run.config, True)
    restore = threading.Timer(SHORT_CUT_S, netem.cut, args=(run.config, False))
    restore.start()
    try:
        held = _try(wait_until, lambda: (r := link()).get("state") == "held" and r, SHORT_CUT_S - 2, "the window to open")
        during = {u: run.owner(u) for u in far}
    finally:
        restore.join()
    run.timings["linkcut.shortS"] = round(time.time() - started, 1)
    _try(wait_until, lambda: link().get("state") == "up", 90, "the link up again")
    time.sleep(10)
    after = {u: run.owner(u) for u in far}
    declared = _lines(bench, "gateway", dead)[dead_before:]
    bench.record("linkcut-short", {"held": held, "during": during, "after": after, "declared": declared})
    bench.check("linkcut short: the link-loss window held the far nodes", bool(held), json.dumps(held or link()))
    bench.check("linkcut short: no far unit changed owner during or after the cut",
                during == far and after == far, json.dumps({"during": during, "after": after}))
    bench.check("linkcut short: no node was declared dead", not declared, json.dumps(declared))

    # 2. Past the window.
    time.sleep(20)
    home = run.active(multiregion.MAIN_REGION)
    started = time.time()
    netem.cut(run.config, True)
    try:
        lost = _try(wait_until, lambda: link().get("state") == "lost", 15 + 60 + 120, "the window to run out")
        run.timings["linkcut.lostS"] = round(time.time() - started, 1)
        moved = _try(wait_until, lambda: (o := {u: run.owner(u) for u in far})
                     and all(v in home for v in o.values()) and o, 180, "the far units on the home node")
        run.timings["linkcut.reassignedS"] = round(time.time() - started, 1)
        loaded = _try(wait_until, lambda: moved and all(u in run.simulating(o) for u, o in moved.items()), 180,
                      "the home node simulates them")
        run.timings["linkcut.loadedS"] = round(time.time() - started, 1)
        states = run.states()
    finally:
        netem.cut(run.config, False)
        run.timings["linkcut.longS"] = round(time.time() - started, 1)
    back = time.time()
    fenced = _try(wait_until, lambda: all(_lines(bench, n, FENCE) for n in set(far.values())), 180,
                  "the far nodes to fence after the return")
    run.timings["linkcut.fencedAfterReturnS"] = round(time.time() - back, 1)
    # Every node that answers, for 30 s after the fence: no unit simulated on two of them.
    doubles, polls = [], 0
    until = time.time() + 30
    while time.time() < until:
        seen: dict[int, list[str]] = {}
        for node in [n for n in run.hosts() if n.startswith("node-")]:
            for unit in run.simulating(node):
                seen.setdefault(unit, []).append(node)
        polls += 1
        doubles += [{"unit": u, "nodes": n} for u, n in seen.items() if len(n) > 1]
        time.sleep(2)
    final = {u: run.owner(u) for u in far}
    run.snapshot("linkcut-done")
    bench.record("linkcut-long", {"lost": lost, "moved": moved, "states": states, "fenced": bool(fenced),
                                  "doubles": doubles, "final": final, "timings": run.timings})
    bench.check("linkcut long: the window ran out", bool(lost), json.dumps(link()))
    bench.check("linkcut long: the far nodes were declared Dead",
                all(states.get(n) not in ("Active", "0") for n in set(far.values())),
                json.dumps({n: states.get(n) for n in set(far.values())}))
    bench.check("linkcut long: every far unit went to the home node", bool(moved), json.dumps(moved))
    bench.check("linkcut long: the home node simulates them", bool(loaded))
    bench.check("linkcut long: the far nodes fenced on their return", bool(fenced),
                f"{run.timings['linkcut.fencedAfterReturnS']} s")
    bench.check(f"linkcut long: no unit simulated on two nodes after the return ({polls} polls over 30 s)",
                not doubles, json.dumps(doubles)[:400])
    bench.check("linkcut long: every far unit has an owner after the return", all(final.values()), json.dumps(final))
    joined = _try(run.join, SHIP_CLIENT, None)
    row = run.row(SHIP_CLIENT)
    bench.check("linkcut long: client 1 joined again through the main relay, into its ship",
                bool(joined) and row.get("Carrier") == run.ship and row.get("Node") == run.owner(run.ship),
                json.dumps({"row": row, "owner": run.owner(run.ship)}))


def p2_units_only_region(bench) -> None:
    """SE-2943, see the module docstring."""
    hold = int(os.environ.get("CLUSTER_MR_HOLD_SECONDS", "0"))
    ready = (multiregion.regions() and multiregion.remote_share(3) == 2 and hold > 0
             and os.environ.get("CLUSTER_MR_DELAYED") == "1")
    bench.check("runs on the two-region rig with two region nodes, a hold window and the delay on", ready,
                json.dumps({"regions": multiregion.regions(), "hold": hold}))
    if not ready:
        return
    run = Run(bench)
    if not setup(run):
        return
    for name in CASES:
        print(f"--- case {name}", flush=True)
        first = len(bench.result.checks)
        try:
            globals()["case_" + name](run)
        except Exception as error:  # noqa: BLE001 - a failed case must not hide the next one
            run.snapshot(f"{name}-failed")
            bench.check(f"{name}: ran to the end", False, f"{type(error).__name__}: {error}"[:400])
        checks = bench.result.checks[first:]
        failed = [c.label for c in checks if not c.passed]
        run.cases[name] = "PASS" if not failed else "FAIL"
        print(f"CASE {name}: {run.cases[name]} ({len(checks) - len(failed)}/{len(checks)} checks)"
              + (f" failed: {'; '.join(failed)}" if failed else ""), flush=True)
    ended = _lines(bench, "gateway", r"ended by ")
    refused = _lines(bench, "gateway", r"end refused|never saved it")
    bench.record("end-lines", {"endedBy": ended, "endRefused": refused})
    print(f"INFO 'ended by' lines: {len(ended)}; end-guard lines: {len(refused)}", flush=True)
    for line in (ended + refused)[:20]:
        print("INFO   " + line[:300], flush=True)
    bench.record("timings", run.timings)
    bench.record("cases", run.cases)
    print("CASES " + " ".join(f"{k}={v}" for k, v in run.cases.items()), flush=True)
    bench.exercised(cases=run.cases, timings=run.timings, ship=run.ship, stations=run.stations)


p2_units_only_region.regular_nodes = 3

SCENARIOS_UNITS_ONLY_REGION = {
    "P2-UNITS-ONLY-REGION": (p2_units_only_region,
                             "SE-2943: units only across two regions: region move, drain, node loss, link loss", "2"),
}
