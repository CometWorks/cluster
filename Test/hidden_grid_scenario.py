"""SE-3498: every grid and character a node sends to a client is shown there, also when the node takes it over meanwhile.

    python Test/hidden_grid_scenario.py [--rounds 5]
        [--arms plain,ghost,freshghost,boards,freshboards,boardstaken,queued,taken,standin,freshstandin,left,fresh,jam]
    (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, two stock clients. A sits in a ship. B goes 30 km away and comes back, which makes its node send
it the ship. Then watch_view.py compares what B's client shows with what its node sent it, and again after A has left the
seat and after A has sat down again.

plain     all on node-1
ghost     B is on node-2, which shows the ship of node-1 with a stand-in pilot
freshghost as ghost, and B has just logged in on node-2
boards    as ghost, but the seat is empty at first: A sits down while the ship waits in node-2's queue for B's client
freshboards as boards, and B has just logged in on node-2
boardstaken as boards, but A sits down once the ship's data is written, while it is on its way
queued    B is on node-2. The ship waits in node-2's queue for B's client until node-2 has taken it over with A aboard
taken     as queued, but the ship's data was written before the takeover, without A, and is on its way until after it
standin   as taken, but the ghost's stand-in pilot sat in the ship when its data was written, and the ship's blocks become
          ready on B's client a frame after the ship, as happens now and then (SE-3497). It must be gone once A sits
freshstandin as standin, and B has just logged in on node-2
left      as queued, and A leaves the seat before the ship goes out
fresh     as left, and B has just logged in on node-2: that node took nothing over for its client yet
jam       as queued, and B's client stands still from before the takeover: it gets all of it in one frame. With the
          pilot sent both alone and inside the ship, the client refuses the ship
meet      not a default: B comes near while node-2 takes the ship over, --step seconds later in each of --steps rounds
"""

from __future__ import annotations

import argparse
import json
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

import bench as bench_module
import ghost_pilot_scenario as pilots
from ghost_pilot_scenario import A, B, N1, N2, SITE, node
from keep_view_scenario import PROBE, Probe
from scenarios_core import _move_unit, _unit_of
from scenarios_planet import _poll
from watch_view import differences

ARGS = argparse.Namespace()
FAR = 30_000
LEFTOVER: set[str] = set()
BOARDS = ("boards", "freshboards", "boardstaken")
STANDINS = ("standin", "freshstandin")
GHOSTS = ("ghost", "freshghost", *BOARDS)


def start_b(bench, client, port, **_):
    plugins = (PROBE, *ARGS.client_plugin)
    return bench.start_client(client, port, render=ARGS.render, dev_plugins=plugins)


def late_blocks(probe: Probe, arm: str) -> None:
    late = probe.path.with_name(probe.path.name + ".late")
    late.write_text(str(int(arm in STANDINS)))


class Round:
    def __init__(self, rig, probe: Probe, arm: str, number: int):
        self.rig, self.bench, self.probe = rig, rig.bench, probe
        self.arm, self.number = arm, number
        self.grid = rig.ship["grid"]
        self.block = rig.seat("LargeBlockCockpitSeat")["block"]
        self.up_first = arm in ("left", "fresh")
        # Where the ship is simulated once B has it, and B's node.
        self.home = N1 if arm in ("plain", *GHOSTS) else N2
        self.view = N1 if arm == "plain" else N2
        self.unit = _unit_of(self.bench, N1, self.grid)

    def b_to(self, dy: float) -> None:
        x, y, z = SITE
        at = f"x={x - 5}&y={y + 2 + dy}&z={z + 8}"
        node(self.bench, self.view, f"/teleport?client={B}&{at}", "POST")

    def b_logs_in_again(self) -> None:
        self.bench.kill_client(B)
        time.sleep(3)
        self.rig.api_b = start_b(self.bench, B, 24159)
        self.bench.wait_spawned(B)
        # The new client knows nothing of what the one before it was told.
        late_blocks(self.probe, self.arm)
        time.sleep(3)

    def begin_takeover(self) -> None:
        """Until node-2 has the ship's shadow. That can take seconds, the rest takes less than one."""
        self.bench.cluster.post(f"/registry/units/pin?unit={self.unit}&node={N2}")
        _poll(
            lambda: self.bench.node_units(N2).get(self.unit, {}).get("role")
            in ("shadow", "sim"),
            60,
            interval=0.02,
        )

    def a_sits(self) -> None:
        at = f"client={A}&block={self.block}"
        node(self.bench, self.home, f"/pilot-test-seat?{at}", "POST")

    def a_leaves(self) -> None:
        node(self.bench, self.home, f"/pilot-test-leave?block={self.block}", "POST")

    def queued(self) -> None:
        hold = f"/stream-test-hold?client={B}&entity={self.grid}"
        taken = "&taken=true" if self.arm in ("taken", "boardstaken") else ""
        node(self.bench, N2, hold + taken, "POST")
        try:
            self.b_to(0)
            in_view = _poll(
                lambda: (node(self.bench, N2, hold).get("grid") or {}).get("inView"),
                30,
                interval=0.1,
            )
            if not in_view:
                raise RuntimeError("node-2 never queued the ship for B")
            if self.arm in BOARDS:
                if taken:
                    self.wait_taken(hold)
                self.a_sits()
                self.wait_stand_in(True)
                time.sleep(1)
                return
            if self.arm in STANDINS:
                self.take_with_stand_in(hold)
            self.begin_takeover()
            if self.arm == "jam":
                path = self.probe.path
                path.with_name(path.name + ".freeze").write_text(str(ARGS.jam))
            _move_unit(self.bench, self.unit, N2)
            if self.up_first:
                self.a_leaves()
                time.sleep(1)
        finally:
            node(self.bench, N2, "/stream-test-release", "POST")

    def wait_stand_in(self, sits: bool) -> None:
        def seated() -> bool:
            seats = node(self.bench, N2, "/ghost-characters")["pilots"]["seats"]
            return any(seat["grid"] == self.grid and seat["seated"] for seat in seats)

        if not _poll(lambda: seated() == sits, 30, interval=0.05):
            raise RuntimeError(f"node-2's stand-in pilot: seated is not {sits}")

    def wait_taken(self, hold: str) -> None:
        if not _poll(
            lambda: node(self.bench, N2, hold)["heldSends"] > 0, 30, interval=0.1
        ):
            raise RuntimeError("node-2 never took the ship's data")

    def take_with_stand_in(self, hold: str) -> None:
        self.wait_stand_in(True)
        node(self.bench, N2, hold + "&taken=true", "POST")
        self.wait_taken(hold)

    def run(self) -> dict:
        self.b_to(FAR)
        if not _poll(lambda: self.grid not in self.probe.grids(), 30, interval=0.1):
            raise RuntimeError("B's client still has the ship 30 km away")
        if self.arm.startswith("fresh"):
            self.b_logs_in_again()
        if self.arm in BOARDS:
            self.a_leaves()
            self.wait_stand_in(False)
        time.sleep(1)
        if self.arm in ("plain", "ghost", "freshghost"):
            self.b_to(0)
        elif self.arm == "meet":
            self.begin_takeover()
            time.sleep(ARGS.step * (self.number % ARGS.steps))
            self.b_to(0)
            _move_unit(self.bench, self.unit, N2)
        else:
            self.queued()
        # A refused ship never comes into the scene: the comparison says so.
        _poll(lambda: self.grid in self.probe.grids(), 10, interval=0.2)
        time.sleep(1.5)
        row = {
            "round": self.number,
            "differences": self.differences(),
            "pilot": self.pilot_times(),
        }
        if not row["differences"]:
            steps = (("up", self.a_leaves), ("down", self.a_sits))
            for name, step in steps[self.up_first :]:
                step()
                time.sleep(1.5)
                row["differences"] += [f"{name}: {x}" for x in self.differences()]
        elif self.up_first:
            self.a_sits()
        if ARGS.render:
            self.rig.look(self.block)
            time.sleep(1)
            state = "wrong" if row["differences"] else "right"
            self.bench.screenshot(B, f"{self.arm}-{self.number}-{state}")
        print(
            f"  {self.arm} {self.number}: {row['differences'] or 'right'} {row['pilot']}",
            flush=True,
        )
        if row["differences"] and ARGS.again:
            # What the player can do about it: go out of sight of the ship and come back.
            self.b_to(FAR)
            time.sleep(15)
            self.b_to(0)
            time.sleep(8)
            row["again"] = self.differences()
            print(
                f"    after going away and back: {row['again'] or 'right'}", flush=True
            )
        if self.home == N2:
            _move_unit(self.bench, self.unit, N1)
        return row

    def pilot_times(self) -> dict:
        """When the first figure stood on B's screen and when one sat, in ms after the ship came into the scene."""
        events = self.probe.events()
        ship = [e["t"] for e in events if e["e"] == "grid+" and e["id"] == self.grid]
        if not ship:
            return {}
        gone = [e["t"] for e in events if e["e"] == "grid-" and e["id"] == self.grid]
        near = [
            (e["t"] - ship[-1], bool(e.get("parent")))
            for e in events
            if e["e"] == "person+" and e["t"] > max(gone, default=0)
        ]
        return {
            "stood": next((ms for ms, sits in near if not sits), None),
            "sat": next((ms for ms, sits in near if sits), None),
        }

    def differences(self) -> list[str]:
        """A stand-in pilot left on the client (SE-3497) stays there for good: it counts for the round it came in."""
        found = differences(self.bench, self.view, B, self.probe)
        new = [text for text in found if text not in LEFTOVER]
        LEFTOVER.update(text for text in new if text.endswith("only on the client"))
        return new


def run(bench) -> None:
    pilots._start_client = start_b
    rig = pilots.setup(bench)
    probe = Probe(bench.clients[B].data / "keep-view-probe.jsonl")
    rig.sit(rig.seat("LargeBlockCockpitSeat")["block"])
    for arm in ARGS.arms:
        late_blocks(probe, arm)
        if arm != "plain" and rig.station_node() != N2:
            rig.move_station(N2)
        rows = [Round(rig, probe, arm, number).run() for number in range(ARGS.rounds)]
        bench.record(f"{arm}-rounds", rows)
        wrong = [row for row in rows if row["differences"]]
        print(f"SHOWN {arm}: {len(wrong)} of {len(rows)} rounds wrong", flush=True)
        bench.check(
            f"{arm}: B's client shows what its node sent it in all {len(rows)} rounds",
            not wrong,
            json.dumps(wrong[:2])[:1500],
        )
    bench.record("leftover-stand-ins", sorted(LEFTOVER))
    print(f"left on B's client for good: {len(LEFTOVER)}")
    bench.exercised(ship=rig.ship["grid"], arms=ARGS.arms)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--rounds", type=int, default=5)
    parser.add_argument(
        "--arms",
        type=lambda text: text.split(","),
        default=[
            "plain",
            "ghost",
            "freshghost",
            *BOARDS,
            "queued",
            "taken",
            *STANDINS,
            "left",
            "fresh",
            "jam",
        ],
    )
    parser.add_argument("--step", type=float, default=0.1)
    parser.add_argument("--steps", type=int, default=12)
    parser.add_argument(
        "--jam", type=int, default=4000, help="how long B stands still, ms"
    )
    parser.add_argument(
        "--again",
        action="store_true",
        help="after a wrong round B goes away and comes back",
    )
    parser.add_argument(
        "--render",
        action="store_true",
        help="B's client renders, with a screenshot of the ship in each round",
    )
    parser.add_argument(
        "--client-plugin",
        type=Path,
        action="append",
        default=[],
        help="plugin XML in a checkout: B's client loads that plugin as well",
    )
    parser.parse_args(namespace=ARGS)
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-hidden-grid")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    run.regular_nodes = 2
    outcome = bench_module.run_scenario(
        run,
        "P2-HIDDEN-GRID",
        "SE-3498: a client shows what its node sent it",
        "2",
        results,
    )
    print(json.dumps({"passed": outcome.passed, "error": outcome.error}))
    for item in outcome.checks:
        if not item.passed:
            print(f"FAILED {item.label} - {item.detail}")
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
