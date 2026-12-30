"""SE-3293: a crowd in separate places on one overloaded node is divided over the nodes (P2-GROUP-CROWD).

    python Test/group_crowd_scenario.py [--minutes 16]   (Test/'s virtualenv, host.env; run it alone on the host)

WA and four nodes, seven clients (4 to 5 GB of memory each), the rule's production settings. Each client sits
in the cockpit of a ship of its own, with a script beside it that burns BURN ms in every frame. Six of them are on
node-1, AWAY m from each other, and together they need more than a frame has, so node-1 falls behind. The rest:

  pilots   clients 1 and 2 fly their ship back and forth by hand all the time
  docked   groups 1 to 4 have a ship docked to a station by its connector
  patrol   groups 1, 3 and 5 have a ship that an AI block flies around them
  beside   client 7 is on node-2, 6.5 km from client 6: the group of client 6 must stay

Phases: the rule off for OFF s (nothing moves, node-1 stays slow); on, until the first group has left; off for longer
than the quiet time (no other group leaves); on again until node-1 is back under its budget; then --minutes with
nothing moving.

Every 5 s it records each node's sim speed, load and players, and each client's seat and grid. Prints a time line, a
line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import re
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from rotation_aboard_scenario import node_at, owner, row, session
from scenarios_ai import _post_json
from scenarios_core import CLIENT_ID, _lines
from scenarios_wa_ops import _poll, _try

CLIENTS = [CLIENT_ID + i for i in range(7)]
NODES = ["node-1", "node-2", "node-3", "node-4"]
HOME = NODES[0]
AWAY = 60_000.0
BESIDE = 6_500.0
BURN = (3.5, 3.0, 3.0, 2.5, 2.5, 2.0, 2.0)  # ms in every frame
PILOTS = (0, 1)
DOCKED = (0, 1, 2, 3)
PATROLS = (0, 2, 4)
OFF = 100
QUIET = 180
BUDGET = 600_000
MOVE = re.compile(
    r"Unit placement: (\S+) is over .*groups of players; the one at (-?\d+), .* moves to (\S+) "
)
BURNER = """
int[] buf = new int[2048];
public Program() { Runtime.UpdateFrequency = UpdateFrequency.Update1; }
public void Main() {
  var start = DateTime.UtcNow;
  while ((DateTime.UtcNow - start).TotalMilliseconds < BURN) { Array.Reverse(buf); Array.Sort(buf); }
}
"""


def post(bench, node: str, path: str, body) -> dict:
    status, answer = _post_json(bench, node, path, body)
    if status != 200:
        raise RuntimeError(f"{node} {path}: {status} {answer}")
    return answer


class Crowd:
    def __init__(self, bench):
        self.bench = bench
        self.groups: list[dict] = []
        self.samples: list[dict] = []
        self.stop = threading.Event()
        self.started = 0.0

    # -- setup ---------------------------------------------------------------------------------

    def pin(self, unit: int, node: str = "") -> None:
        self.bench.cluster.post(f"/registry/units/pin?unit={unit}&node={node}")

    def is_unit(self, grid: int, node: str) -> None:
        wait_until(
            lambda: owner(self.bench, grid) == node, 90, f"{grid} is a unit of {node}"
        )
        self.pin(grid, node)

    def ship(self, node: str, at, kind: str = "script", **more) -> dict:
        # A script that does nothing: the ship stays where its pilot leaves it.
        body = {"kind": kind, "at": at, "route": [], "program": "public void Main() {}"}
        made = post(self.bench, node, "/flight-test-spawn", body | more)
        self.is_unit(made["grid"], node)
        return made

    def seat(self, index: int, at) -> dict:
        """The client's ship, spawned where its body is now simulated, with the client in the cockpit."""
        client = CLIENTS[index]
        body = wait_until(
            lambda: row(self.bench, client).get("Node")
            and not row(self.bench, client).get("Transit")
            and row(self.bench, client),
            120,
            f"client {client}'s row",
        )
        node = body["Node"]
        made = self.ship(node, at, cockpit=True)
        px, py, pz = (self.bench.living_character(client) or {})["position"]
        self.bench.cluster.node(
            node,
            f"/test-position?entity={body['Character']}&relativeTo={body['Character']}"
            f"&x={at[0] - px}&y={at[1] + 15 - py}&z={at[2] - pz}",
            "POST",
        )
        time.sleep(3)
        self.bench.cluster.node(
            node,
            f"/ghost-character-test-sit?block={made['seat']}&client={client}",
            "POST",
        )
        wait_until(
            lambda: row(self.bench, client).get("Carrier") == made["grid"],
            60,
            f"client {client} is aboard its ship",
        )
        return made

    def group(self, index: int) -> None:
        node = NODES[1] if index == 6 else HOME
        x = AWAY * (min(index, 5) + 1) + (BESIDE if index == 6 else 0)
        at = [x, 0.0, 0.0]
        ship = self.seat(index, at)
        self.pin(ship["grid"], node)
        wait_until(
            lambda: owner(self.bench, ship["grid"]) == node
            and row(self.bench, CLIENTS[index]).get("Node") == node
            and not row(self.bench, CLIENTS[index]).get("Transit"),
            120,
            f"client {index + 1} is on {node}",
        )
        grids = {"ship": ship["grid"]}
        burner = BURNER.replace("BURN", str(BURN[index]))
        grids["burner"] = self.ship(node, [x + 150, 0, 0], program=burner)["grid"]
        if index in PATROLS:
            route = [[x - 200, 150, 0], [x + 200, 150, 0], [x + 200, 150, 300]]
            grids["patrol"] = self.ship(node, [x, 150, 0], "patrol", route=route)[
                "grid"
            ]
            post(
                self.bench, node, f"/flight-test-start?grid={grids['patrol']}", "patrol"
            )
        connector = 0
        if index in DOCKED:
            identity = row(self.bench, CLIENTS[index])["Identity"]
            pair = self.bench.cluster.node(
                node,
                f"/lifecycle-test-pair?x={x}&y=-200&z=0&lift=10&owner={identity}",
                "POST",
            )
            grids["station"], grids["docked"] = pair["station"], pair["ship"]
            connector = pair["shipConnector"]
            for grid in (pair["station"], pair["ship"]):
                self.is_unit(grid, node)
            time.sleep(3)
            self.bench.cluster.node(
                node,
                f"/lifecycle-test-move?grid={pair['ship']}&dx=0&dy=-10.15&dz=0",
                "POST",
            )
            path = f"/lifecycle-test-connect?connector={connector}"
            wait_until(
                lambda: self.bench.cluster.node(node, path, "POST").get("connected")
                is True,
                60,
                f"group {index + 1}: the connectors lock",
            )
        self.groups.append(
            {"index": index, "x": x, "grids": grids, "connector": connector}
        )

    # -- watching ------------------------------------------------------------------------------

    def fly(self, index: int) -> None:
        """W and S by turns, with time for the dampeners between them: the ship stays near its group."""
        api = self.bench.apis[CLIENTS[index]]
        while not self.stop.is_set():
            for key in ("W", "S"):
                _try(lambda: api.set_input_state(keys=[key], mode="override"))
                self.stop.wait(2)
                _try(api.clear_input_state)
                self.stop.wait(4)
        _try(api.clear_input_state)

    def seat_of(self, index: int) -> dict:
        """What the client itself sees: its body's state and its ship."""
        api = self.bench.apis[CLIENTS[index]]
        try:
            state = (api.get_character() or {}).get("state")
        except Exception as error:  # noqa: BLE001 - a sample
            state = f"no answer: {error}"[:80]
        ship = next(g for g in self.groups if g["index"] == index)["grids"]["ship"]
        try:
            grid = bool(api.get_grid(ship))
        except Exception:  # noqa: BLE001
            grid = False
        return {"state": state, "grid": grid}

    def owners(self) -> dict[int, str]:
        rows = self.bench.cluster.get("/registry/units")
        return {
            r["Unit"]: "offline" if r.get("Offline") else r["Owner"]["Node"]
            for r in rows
        }

    def units_of(self, grids: dict[str, int]) -> dict[str, int]:
        """The unit of each grid: a docked ship joins its station's."""
        found = {}
        for name, grid in grids.items():
            for node in NODES:
                unit = (
                    _try(self.bench.cluster.node, node, f"/partition-of?entity={grid}")
                    or {}
                ).get("unit")
                if unit:
                    found[name] = unit
                    break
        return found

    def sample(self, pool) -> dict:
        reports = list(
            pool.map(
                lambda n: _try(self.bench.cluster.node, n, "/partitions") or {}, NODES
            )
        )
        rows = [row(self.bench, client) for client in CLIENTS]
        owners = self.owners()
        admin = _try(self.bench.cluster.get, "/admin/v1/units") or {}
        loads = {int(r["unit"]): r.get("loadUs") or 0 for r in admin.get("data") or []}
        return {
            "t": round(time.monotonic() - self.started, 1),
            "sim": [round(r.get("simulationRatio") or 0, 2) for r in reports],
            "load": [round((r.get("unitsLoadUs") or 0) / 1000) for r in reports],
            "players": [r.get("Node") for r in rows],
            "units": {
                f"{g['index'] + 1} {name}": round(loads.get(unit, 0) / 1000)
                for g in self.groups
                for name, unit in g["units"].items()
            },
            "groups": {
                g["index"]
                + 1: sorted({str(owners.get(u)) for u in g["units"].values()})
                for g in self.groups
            },
            "clients": list(pool.map(self.seat_of, range(len(CLIENTS)))),
        }

    def watch(self) -> None:
        with ThreadPoolExecutor(10) as pool:
            while not self.stop.is_set():
                begun = time.monotonic()
                try:
                    self.samples.append(self.sample(pool))
                except Exception as error:  # noqa: BLE001 - the next one
                    print(f"INFO sample: {error}", flush=True)
                self.stop.wait(max(0, 5 - (time.monotonic() - begun)))

    def moves(self) -> list[tuple[str, int, str]]:
        """(from, group, to) of every group move so far."""
        found = []
        for line in _lines(self.bench, "gateway", "groups of players; "):
            match = MOVE.search(line)
            x = float(match.group(2))
            index = min(self.groups, key=lambda g: abs(g["x"] - x))["index"]
            found.append((match.group(1), index + 1, match.group(3)))
        return found

    def between(self, since: float, until: float | None = None) -> list[dict]:
        end = until or time.monotonic() - self.started
        return [s for s in self.samples if since <= s["t"] <= end]

    def now(self) -> float:
        return time.monotonic() - self.started


def mean(samples: list[dict], key: str, node: int) -> float:
    return round(sum(s[key][node] for s in samples) / max(1, len(samples)), 2)


def scenario(bench, minutes: float) -> None:
    bench.start_cluster()
    bench.cluster.handover_config(
        {
            "unit.groupMoves": "false",
            "unit.idleSeconds": "3600",
            "npc.sweepSeconds": "0",
        }
    )
    # The first start fills the caches the others share.
    for index, client in enumerate(CLIENTS):
        bench.launch_client(client, remote_port=24158 + index)
        if index == 0:
            bench.attach_api(client)
            bench.wait_spawned(client)
    for client in CLIENTS[1:]:
        bench.attach_api(client)
        bench.wait_spawned(client)
    crowd = Crowd(bench)
    for index in range(len(CLIENTS)):
        crowd.group(index)
        print(f"group {index + 1} is ready", flush=True)
    for client in CLIENTS:
        bench.ensure_gameplay_focus(client)
    for group in crowd.groups:
        group["units"] = crowd.units_of(group["grids"])
    bench.record("groups", crowd.groups)
    bench.check(
        "setup: each docked pair is one unit",
        all(
            g["units"].get("station") == g["units"].get("docked") is not None
            for g in crowd.groups
            if g["connector"]
        ),
        json.dumps([g["units"] for g in crowd.groups]),
    )
    forced = r"Force reconnect client "
    before = len(_lines(bench, "gateway", forced))
    pilots = [
        threading.Thread(target=crowd.fly, args=(i,), daemon=True) for i in PILOTS
    ]
    crowd.started = time.monotonic()
    watcher = threading.Thread(target=crowd.watch, daemon=True)
    try:
        for group in crowd.groups:
            for unit in set(group["units"].values()) | set(group["grids"].values()):
                _try(crowd.pin, unit)
        for thread in [*pilots, watcher]:
            thread.start()

        time.sleep(OFF)
        slow = crowd.between(OFF - 60)
        bench.check(
            "rule off: node-1 holds six groups, is over its budget and runs below 0.95",
            not crowd.moves()
            and all(s["groups"][i] == [HOME] for s in slow for i in range(1, 7))
            and mean(slow, "sim", 0) < 0.95
            and mean(slow, "load", 0) * 1000 > BUDGET,
            json.dumps(
                {
                    "sim": [mean(slow, "sim", n) for n in range(len(NODES))],
                    "load": [mean(slow, "load", n) for n in range(len(NODES))],
                    "last": slow[-1]["groups"] if slow else None,
                }
            ),
        )

        bench.cluster.handover_config({"unit.groupMoves": "true"})
        began = crowd.now()
        first = _poll(lambda: crowd.moves(), 120, 1)
        bench.check(
            "rule on: one group leaves",
            bool(first) and len(first) == 1,
            json.dumps({"moves": first, "after s": round(crowd.now() - began)}),
        )
        bench.cluster.handover_config({"unit.groupMoves": "false"})
        time.sleep(QUIET + 60)
        bench.check(
            f"switched off while running: no other group leaves in {QUIET + 60} s",
            crowd.moves() == first
            and crowd.samples[-1]["groups"][first[0][1]] == [first[0][2]],
            json.dumps({"moves": crowd.moves(), "now": crowd.samples[-1]["groups"]}),
        )

        bench.cluster.handover_config({"unit.groupMoves": "true"})

        def settled() -> bool:
            # The EMA of a load is 10 s, a move waits for the quiet time and unit.spreadSeconds.
            last = crowd.between(crowd.now() - QUIET - 90)
            return (
                len(last) > 18
                # A player's row follows its group's units a few seconds later.
                and len({json.dumps([s["groups"], s["players"]]) for s in last}) == 1
                and all(s["load"][0] * 1000 < BUDGET for s in last[-18:])
            )

        _poll(settled, 1500, 5)
        moves = crowd.moves()
        calm = crowd.now()
        bench.check(
            "node-1 is back under its budget",
            settled(),
            json.dumps({"moves": moves, "last": crowd.samples[-1]}),
        )
        bench.check(
            "the groups left node-1 one by one, each once, none of them the one beside node-2's player",
            2 <= len(moves) == len({g for _, g, _ in moves})
            and all(s == HOME and g not in (6, 7) for s, g, _ in moves),
            json.dumps(moves),
        )
        time.sleep(max(0, minutes * 60 - (QUIET + 90)))
        quiet = crowd.between(calm - QUIET - 90)
        bench.check(
            f"nothing moved in the last {(quiet[-1]['t'] - quiet[0]['t']) / 60:.1f} minutes",
            crowd.moves() == moves
            and len({json.dumps([s["groups"], s["players"]]) for s in quiet}) == 1,
            json.dumps(quiet[-1]["groups"]),
        )
        speeds = [mean(quiet, "sim", n) for n in range(len(NODES))]
        bench.check(
            "every node runs at 0.95 or more and under its budget",
            min(speeds) >= 0.95
            and all(mean(quiet, "load", n) * 1000 <= BUDGET for n in range(len(NODES))),
            json.dumps(
                {
                    "sim": speeds,
                    "load": [mean(quiet, "load", n) for n in range(len(NODES))],
                }
            ),
        )
        bench.check(
            "every player is on the node of its group",
            all(
                [s["players"][g["index"]]] == s["groups"][g["index"] + 1]
                for s in quiet
                for g in crowd.groups
            ),
        )

        lost = [
            (s["t"], i + 1, c)
            for s in crowd.samples
            for i, c in enumerate(s["clients"])
            if c["state"] != "sitting" or not c["grid"]
        ]
        bench.check(
            "every client sat in its ship, and had the ship, in every sample",
            not lost,
            json.dumps(lost[:8]),
        )
        bench.check(
            "no client was reconnected, and each session is on its player's node",
            not _lines(bench, "gateway", forced)[before:]
            and all(
                node_at(bench, session(bench, c).get("backend"))
                == row(bench, c).get("Node")
                for c in CLIENTS
            ),
            json.dumps(_lines(bench, "gateway", forced)[before:])[:300],
        )
        moving = {}
        for index in PILOTS:
            group = next(g for g in crowd.groups if g["index"] == index)
            node = row(bench, CLIENTS[index])["Node"]
            seen = []
            for _ in range(8):
                v = bench.cluster.node(
                    node, f"/fast-test-velocity?entity={group['grids']['ship']}"
                )
                seen.append([round(x, 2) for x in v["position"]])
                time.sleep(1)
            moving[index + 1] = round(
                max(p[2] for p in seen) - min(p[2] for p in seen), 1
            )
        bench.check(
            "the pilots still fly their ships",
            min(moving.values()) > 1,
            json.dumps(moving),
        )
        docks = {}
        for group in crowd.groups:
            if group["connector"]:
                grids = group["grids"]
                node = owner(bench, group["units"]["station"])
                state = bench.cluster.node(
                    node,
                    f"/dock-handover-test-state?grids={grids['docked']},{grids['station']}&base={grids['station']}",
                )["grids"]
                docks[group["index"] + 1] = [
                    g["connectors"][0]["status"] if g["exists"] else "gone"
                    for g in state.values()
                ]
        bench.check(
            "every docked ship is still connected",
            all(set(d) == {"Connected"} for d in docks.values()),
            json.dumps(docks),
        )
        bench.exercised(moves=moves, speeds=speeds)
    finally:
        crowd.stop.set()
        bench.record("samples", crowd.samples)
        for s in crowd.samples[::6]:
            held = [s["players"].count(n) for n in NODES]
            print(
                f"TIME {s['t']:6.0f} s  players {held}  sim {s['sim']}  load {s['load']} ms/s",
                flush=True,
            )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--minutes", type=float, default=16)
    args = parser.parse_args()
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime(
        "%Y%m%d-%H%M%SZ-group-crowd"
    )
    results.mkdir(parents=True, exist_ok=True)

    def run(bench):
        scenario(bench, args.minutes)

    run.regular_nodes = len(NODES)
    outcome = bench_module.run_scenario(
        run,
        "P2-GROUP-CROWD",
        "SE-3293: a crowd in separate places is divided over the nodes",
        "2",
        results,
    )
    for c in outcome.checks:
        print(("PASS " if c.passed else "FAIL ") + c.label + f"  [{c.detail[:700]}]")
    print(
        f"{'PASS' if outcome.passed else 'FAIL'} {outcome.error or ''} results: {results}"
    )
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
