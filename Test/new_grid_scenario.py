"""SE-3170: the grids a player starts have physics, for the player too, and are still there after a relog.

    python Test/new_grid_scenario.py [--rotate | --trash | --cross]   (Test/'s venv, host.env)

WA + node-1 + node-2 and one client, who stands on a station. A round starts new grids next to it in the ways a player
does: a ship and a station of one block in free space, and a ship made by building on the station and taking the
connecting block out (at a plain station, and at one that a ship was converted into). The rounds: on node-1, right after
the handover to node-2, right after the way back, after a relog, and with --rotate right after a node swap. After each
round the client and its node agree on what every new grid is, all of them have physics, and a push moves the ships on
the client too. In the end the client logs on again, and with a node killed the grids come back from their saves.
With --cross, parts are cut off right around the client's change of its node, and while it is on another node than the
station. With --trash, one round, then the player leaves, with another one far away and the game's trash removal on: it takes the unpowered ships of fewer
than 20 blocks (what happened to the grids of the report). Prints a ROUND line per round, then PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import threading
import time
from datetime import datetime, timezone

import bench as bench_module
from character_units_scenario import CONFIG
from cluster import wait_until
from keep_view_scenario import A, B, N1, N2, PROBE, Probe, Rig
from scenarios_core import _character
from scenarios_wa_ops import _poll, _try

TITLE = "SE-3170: new grids have physics and are kept"
PORT = 24158
# When the cut is: right before the move, as the station arrives, seconds after the client changed its node; and with the
# client on another node. At most seven, one per column of the station.
CROSS = ("before", "arrival", "0", "0.3", "1", "other node", "other node")
SHIPS = ("ship", "part", "flagged-part")


class NewGrids(Rig):
    def __init__(self, bench):
        super().__init__(bench, "default")
        self.clients = [A]
        self.made: dict[int, str] = {}
        self.rounds = 0

    @property
    def api(self):
        return self.bench.apis[A]

    @property
    def probe(self) -> Probe:
        return Probe(self.bench.clients[A].data / "keep-view-probe.jsonl")

    def login(self) -> None:
        # The client's folder stays over a relog; what the last login saw would count as still there.
        (self.bench.run_root / f"client-{A}/keep-view-probe.jsonl").unlink(
            missing_ok=True
        )
        self.bench.launch_client(A, PORT, dev_plugins=(PROBE,))
        self.bench.attach_api(A)
        self.bench.wait_spawned(A)
        self.bench.ensure_gameplay_focus(A)
        wait_until(lambda: self.body(A).get("Character"), 60, "the body's row")

    def list(self, node: str) -> dict[int, dict]:
        return {row["id"]: row for row in self.node(node, "/new-grid-list")}

    def client_view(self) -> dict[int, dict]:
        """{grid: its last "solid" row} of the grids in the client's scene."""
        here, rows = set(self.probe.grids()), {}
        for row in self.probe.events():
            if row["e"] == "solid" and row["id"] in here:
                rows[row["id"]] = row
        return rows

    def scene(self, up: float = 400) -> None:
        x, y, z = _character(self.api)["position"]
        self.at = (x, y + up, z)
        plain = self.spawn("plain", self.at, static=True)
        flagged = self.spawn("flagged", (x + 200, y + up, z))
        print(
            "STATION",
            self.node(N1, f"/new-grid-station?grid={flagged['grid']}", "POST"),
        )
        self.stations = {"part": plain["grid"], "flagged-part": flagged["grid"]}
        self.stand(A, plain["grid"], x=-1, z=1)
        wait_until(
            lambda: set(self.stations.values()) <= set(self.client_view()),
            120,
            "the client sees both stations",
        )

    def built(self, what: str, node: str, act, first: str | None = None) -> int:
        """The grid that ``act`` made the client's node add; ``first`` is where its block was in the station."""
        known = set(self.list(node))
        answer = act()

        def fresh() -> set[int]:
            # The first split also drops a panel that hangs on nothing.
            return {
                grid
                for grid, row in self.list(node).items()
                if grid not in known and first in (None, row["first"])
            }

        new = _poll(fresh, 15, interval=0.2)
        if not new:
            raise RuntimeError(f"no new grid for {what}: {json.dumps(answer)[:600]}")
        grid = new.pop()
        self.made[grid] = what
        return grid

    def cut_off(self, what: str, node: str) -> int:
        """Three blocks down from the station's edge, then the middle one goes. The next round takes the next column."""
        station, x = self.stations[what], self.rounds % 7 - 3
        answers = []

        def place(y: int) -> bool:
            answers.append(self.api.character_build_block(station, (x, y, 3)))
            return answers[-1]["occupied"]

        for y in (-2, -3):
            # Again until the client has the block: the next one needs it to hang on.
            _poll(lambda: place(y), 15, interval=1)
        return self.built(
            what,
            node,
            lambda: [
                self.node(node, f"/new-grid-raze?grid={station}&x={x}&y=-2&z=3", "POST")
            ]
            + answers[-2:],
            f"[X:{x}, Y:-3, Z:3]",
        )

    def round(self, name: str) -> None:
        node = self.session(A)
        self.node(node, "/new-grid-lose-flag", "POST")
        plates = f"/new-grid-plates?body={self.body(A)['Character']}"
        self.node(node, plates, "POST")
        time.sleep(0.5)
        x, y, z = self.at
        side = 12 + 6 * self.rounds
        new = {
            self.built(what, node, act): what
            for what, act in (
                (
                    "ship",
                    lambda: self.api.character_build_grid(
                        "LargeBlockArmorBlock", (x - side, y + 12, z), static=False
                    ),
                ),
                (
                    "station",
                    lambda: self.api.character_build_grid(
                        "LargeBlockArmorBlock", (x - side, y + 20, z), static=True
                    ),
                ),
            )
        }
        new |= {self.cut_off(what, node): what for what in self.stations}
        self.rounds += 1
        rows: dict[str, dict] = {}

        def agree() -> bool:
            server, client = self.list(node), self.client_view()
            for grid, what in new.items():
                rows[what] = {
                    "id": grid,
                    "server": {
                        k: server.get(grid, {}).get(k)
                        for k in ("isStatic", "physics", "ghost")
                    },
                    "client": {
                        k: client.get(grid, {}).get(k)
                        for k in ("static", "physics", "solid")
                    },
                }
            return all(
                r["server"]
                == {"isStatic": w == "station", "physics": True, "ghost": False}
                and r["client"]
                == {
                    "static": w == "station",
                    "physics": True,
                    "solid": True,
                }
                for w, r in rows.items()
            )

        agreed = bool(_poll(agree, 15, interval=0.5))
        ships = {grid: what for grid, what in new.items() if what in SHIPS}
        pushed = time.time() * 1000
        self.node(
            node, f"/new-grid-push?grids={','.join(map(str, ships))}&mps=2", "POST"
        )
        time.sleep(3)
        moves = {
            r["id"] for r in self.probe.events() if r["e"] == "move" and r["t"] > pushed
        }
        where = {
            what: (_try(self.api.get_grid, grid) or {}).get("speed")
            for grid, what in ships.items()
        }
        self.node(
            node, f"/new-grid-push?grids={','.join(map(str, ships))}&mps=0", "POST"
        )
        units = {what: _try(self.owner, grid) for grid, what in new.items()}
        row = {
            "round": name,
            "node": node,
            "grids": rows,
            "moves": [w for g, w in ships.items() if g in moves],
            "speed": where,
            "units": units,
        }
        self.bench.record(f"round-{name}", row)
        print("ROUND " + json.dumps(row), flush=True)
        self.bench.check(
            f"{name}: the new grids are what they should be on the node and on the client, with physics",
            agreed,
            json.dumps(rows),
        )
        self.bench.check(
            f"{name}: a push moves the new ships on the client",
            all(where.values()),
            json.dumps(where),
        )

    def kept(self, name: str) -> None:
        """Every grid made so far is simulated by one node, and the client has it with physics."""
        rows: dict[int, dict] = {}

        def all_there() -> bool:
            client = self.client_view()
            nodes = {n: _try(self.list, n) or {} for n in self.serving()}
            for grid, what in self.made.items():
                rows[grid] = {
                    "what": what,
                    "nodes": [
                        n
                        for n, grids in nodes.items()
                        if grid in grids and not grids[grid]["ghost"]
                    ],
                    "client": (client.get(grid) or {}).get("solid"),
                }
            return all(len(r["nodes"]) == 1 and r["client"] for r in rows.values())

        good = bool(_poll(all_there, 60, interval=2))
        bad = {g: r for g, r in rows.items() if len(r["nodes"]) != 1 or not r["client"]}
        print(
            "KEPT " + json.dumps({"after": name, "grids": len(rows), "bad": bad}),
            flush=True,
        )
        self.bench.check(
            f"{name}: all new grids are there, with physics", good, json.dumps(bad)
        )

    def serving(self) -> list[str]:
        rows = self.bench.cluster.get("/registry/units") or []
        return sorted(
            {(r.get("Owner") or {}).get("Node") for r in rows if isinstance(r, dict)}
            - {None, "wa-1"}
        )

    def units(self) -> set[int]:
        """The units of the stations now: one that a new grid touched can have become part of that grid's unit."""
        ids = ",".join(map(str, self.stations.values()))
        rows = self.node(self.session(A), f"/lifecycle-test-state?ids={ids}")
        return {row["unit"] for row in rows["entities"]}

    def move_to(self, node: str) -> None:
        for unit in self.units():
            self.bench.cluster.post(f"/registry/units/pin?unit={unit}&node={node}")
        self.follow(A, node)
        wait_until(
            lambda: all(
                (self.list(node).get(s) or {}).get("ghost") is False
                for s in self.stations.values()
            ),
            60,
            f"both stations are simulated on {node}",
        )

    def relog(self) -> None:
        self.bench.kill_client(A)
        wait_until(lambda: self.session(A) is None, 120, "the client's session ended")
        time.sleep(5)
        self.login()

    def cross(self) -> None:
        """A part is cut off the flagged station around the moment the client changes its node, and while the client is on
        another node than the station. It has to become a ship on the client too: that change is an event of its own.
        """
        station = self.stations["flagged-part"]
        rows = []
        for number, case in enumerate(CROSS):
            source = self.session(A)
            target = N2 if source == N1 else N1
            for node in (N1, N2):
                self.node(node, "/new-grid-lose-flag", "POST")
            self.node(
                source, f"/new-grid-plates?body={self.body(A)['Character']}", "POST"
            )
            x, known = number - 3, set(self.list(source)) | set(self.list(target))

            def place(y: int) -> bool:
                return self.api.character_build_block(station, (x, y, 3))["occupied"]

            for y in (-2, -3):
                _poll(lambda: place(y), 15, interval=0.5)
            time.sleep(1)
            raze = f"/new-grid-raze?grid={station}&x={x}&y=-2&z=3"
            units = self.units()
            own = self.node(source, f"/lifecycle-test-state?ids={station}")
            own = own["entities"][0]["unit"]
            if case == "before":
                self.node(source, raze, "POST")
            for unit in {own} if case == "other node" else units:
                self.bench.cluster.post(
                    f"/registry/units/pin?unit={unit}&node={target}"
                )

            def simulated() -> bool:
                return (self.list(target).get(station) or {}).get("ghost") is False

            wait_until(simulated, 60, f"the station is on {target}", 0.05)
            if case == "other node":
                time.sleep(5)
            elif case not in ("before", "arrival"):
                wait_until(
                    lambda: self.session(A) == target, 30, "the client's node", 0.05
                )
                time.sleep(float(case))
            on = self.session(A)
            cut = time.time() * 1000
            if case != "before":
                self.node(target, raze, "POST")
            row: dict = {
                "case": case,
                "client on": on,
                "cut on": source if case == "before" else target,
            }

            def right() -> bool:
                found = {
                    (grid, node)
                    for node in (N1, N2)
                    for grid, entry in self.list(node).items()
                    if grid not in known
                    and not entry["ghost"]
                    and entry["first"] == f"[X:{x}, Y:-3, Z:3]"
                }
                row["simulated"] = sorted(found)
                if len(found) != 1:
                    return False
                grid, node = next(iter(found))
                server = self.list(node)[grid]
                client = self.client_view().get(grid) or {}
                row["server"] = {k: server[k] for k in ("isStatic", "physics")}
                row["client"] = {
                    k: client.get(k) for k in ("static", "physics", "solid")
                }
                return row["server"] == {"isStatic": False, "physics": True} and row[
                    "client"
                ] == {"static": False, "physics": True, "solid": True}

            good = bool(_poll(right, 30, interval=0.25))
            row["right after ms"] = round(time.time() * 1000 - cut) if good else None
            if row["simulated"]:
                grid, node = row["simulated"][0]
                self.node(node, f"/new-grid-push?grids={grid}&mps=2", "POST")
                time.sleep(3)
                row["speed"] = (_try(self.api.get_grid, grid) or {}).get("speed")
                self.node(node, f"/new-grid-push?grids={grid}&mps=0", "POST")
            rows.append(row)
            print("CROSS " + json.dumps(row), flush=True)
            self.bench.check(
                f"cross {number} ({case}): the part is a ship with physics on its node and on the client",
                good and bool(row.get("speed")),
                json.dumps(row),
            )
            if case == "other node":
                self.move_to(target)
            time.sleep(2)
        self.bench.record("cross", rows)

    def trash(self) -> None:
        """The game's trash removal is on and another player far away. The player leaves: it takes the small unpowered ships, the stations stay."""
        node, route = self.session(A), "/admin-sync-trash"
        now = self.node(node, route)
        print("TRASH settings " + json.dumps(now), flush=True)
        self.node(
            node,
            f"{route}-upload?enable=true&blockCount=20&voxelAge={now['VoxelAgeThreshold']}",
            "POST",
        )
        time.sleep(20)
        before = set(self.list(node)) & set(self.made)
        self.bench.kill_client(A)
        left = time.time()
        ships = {grid for grid, what in self.made.items() if what in SHIPS}
        gone = _poll(lambda: not ships & set(self.list(node)), 180, interval=1)
        took = round(time.time() - left)
        after = set(self.list(node)) & set(self.made)
        row = {
            "with the player": sorted(self.made[g] for g in before),
            "after": sorted(self.made[g] for g in after),
            "seconds": took,
        }
        print("TRASH " + json.dumps(row), flush=True)
        self.bench.check(
            "trash: all new grids stay while the player is there",
            before == set(self.made),
            json.dumps(row),
        )
        self.bench.check(
            "trash: the ships go once the player left, the station stays",
            bool(gone) and [self.made[g] for g in after] == ["station"],
            json.dumps(row),
        )

    def swap(self) -> None:
        cluster, old = self.bench.cluster, self.session(A)
        for unit in self.units():
            cluster.post(f"/registry/units/pin?unit={unit}&node=")
        cluster.nodes_stop(
            "recycle", old, reason="SE-3170: new grids after a node swap"
        )

        def moved() -> bool:
            _try(cluster.actualize_step)
            return self.session(A) not in (old, None)

        wait_until(moved, 420, "the client is on another node")


def run(bench, rotate: bool, trash: bool = False, cross: bool = False) -> None:
    rig = NewGrids(bench)
    config = {**CONFIG, "npc.sweepSeconds": "0"}

    def configure() -> None:
        while _try(bench.cluster.handover_config, config) is None:
            time.sleep(0.3)

    threading.Thread(target=configure, daemon=True).start()
    if rotate:
        bench.start_cluster()  # all of it, or node control stays off
    else:
        bench.start_cluster(nodes=[N1, N2, "wa-1"])
    bench.record("config", bench.cluster.handover_config(config))
    rig.login()
    if rig.session(A) != N1:
        bench.cluster.post(
            f"/registry/character-units/follow?client={A}&source={N2}&target={N1}&unit=0&grant=-1"
        )
        rig.follow(A, N1)
    rig.no_trash()
    if trash:
        # The game keeps everything while nobody plays: another player, 3 km from the new grids.
        bench.launch_client(B, PORT + 1)
        bench.attach_api(B)
        bench.wait_spawned(B)
    rig.scene(3000 if trash else 400)
    if cross:
        rig.cross()
        return
    rig.round("node-1")
    if trash:
        rig.trash()
        return
    rig.move_to(N2)
    rig.round("handover to node-2")
    rig.move_to(N1)
    rig.round("handover back to node-1")
    if rotate:
        rig.swap()
        rig.round("node swap")
    rig.relog()
    rig.kept("relog")
    rig.round("relog")
    if not rotate:
        time.sleep(15)  # unit.saveSeconds is 2 here
        bench.cluster.kill(slot=rig.session(A))
        rig.kept("crash of the node")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--rotate", action="store_true")
    parser.add_argument("--trash", action="store_true")
    parser.add_argument("--cross", action="store_true")
    args = parser.parse_args()
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime(
        "%Y%m%d-%H%M%SZ-new-grid"
    )
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, args.rotate, args.trash, args.cross)

    scenario.regular_nodes = 2
    if args.rotate:
        scenario.node_control, scenario.spare_nodes = True, 1
    outcome = bench_module.run_scenario(scenario, "P2-NEW-GRID", TITLE, "2", results)
    for c in outcome.checks:
        print(
            ("PASS " if c.passed else "FAIL ")
            + c.label
            + (f"  [{c.detail[:900]}]" if c.detail and not c.passed else "")
        )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
