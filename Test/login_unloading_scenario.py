"""SE-2849: a player logs in while their ship unloads.

    python Test/login_unloading_scenario.py   (Test/'s venv, host.env)

A login that is accepted in the 2 s between the unload order and the ship going offline ends on the respawn screen: the
node has no body for the player and reports them dead. The test makes that moment itself, with the hold for a returning
player off (unit.joinHoldSeconds 0) and an unload it orders once the session is there.

WA + node-1 + node-2 and one client, which logs off in the cockpit of a small ship with seven gold ingots:

  screen    that login: the respawn screen, the ship offline
  rejoin    nobody clicks; the client leaves and joins again, the hold is on. By the code: the respawn screen again
  loaded    the client leaves, the ship is loaded as for another player near it, then the client joins: it is in the
            seat with its items, and W moves the ship
  bag       that login again, and this time the client clicks Respawn. The ship is loaded: the old body is gone, and one
            bag at the ship has every item it carried

CLUSTER_TEST_LOGIN=bag runs the last part alone. Prints NOTE lines with what was seen, a line per check and PASS or FAIL.
"""

from __future__ import annotations

import json
import os
import time

import first_login_scenario
from character_units_scenario import (
    body_row,
    give_mark,
    living,
    medical_screens,
    unit_row,
)
from first_login_scenario import Login
from scenarios_core import CLIENT_ID
from scenarios_wa import _poll, _session


class Unloading:
    def __init__(self, bench):
        self.bench = bench
        self.login = Login(bench)
        bench.cluster.handover_config({"unit.idleSeconds": "3600"})
        self.login.make_ship()
        self.login.check_flight("before")
        self.node = self.login.ship_now()[0]
        give_mark(bench, self.node)
        self.body = body_row(bench)["Character"]
        self.items = self.carried(self.body)
        self.note("before", items=self.items, body=self.body)
        self.login.log_off()

    def note(self, label: str, **facts) -> dict:
        facts = {
            "screens": (
                medical_screens(self.bench) if CLIENT_ID in self.bench.clients else 0
            ),
            "row": body_row(self.bench),
            "offline": unit_row(self.bench, self.login.unit).get("Offline"),
            **facts,
        }
        self.bench.record(label, facts)
        print(f"NOTE {label}: {json.dumps(facts)}", flush=True)
        return facts

    def carried(self, entity: int) -> dict:
        state = self.bench.cluster.node(
            self.node, f"/inv-dupe-test-state?entity={entity}&client={CLIENT_ID}"
        )
        return amounts(state.get("items") or [])

    def hold(self, seconds: int) -> None:
        self.bench.cluster.handover_config({"unit.joinHoldSeconds": str(seconds)})

    def load(self) -> None:
        """As placement does for a player near the ship."""
        if unit_row(self.bench, self.login.unit).get("Offline"):
            _try_load(self.bench, self.login.unit, self.node)
        _poll(self.login.ship_at, 60)

    def leave(self) -> None:
        self.bench.kill_client(CLIENT_ID)
        _poll(lambda: _session(self.bench, CLIENT_ID) is None, 90)
        time.sleep(3)

    def login_while_unloading(self, label: str) -> bool:
        self.hold(0)
        self.bench.launch_client(CLIENT_ID)
        _poll(lambda: _session(self.bench, CLIENT_ID), 180, 0.1)
        self.bench.cluster.post(f"/registry/units/unload?unit={self.login.unit}")
        self.login.api = self.bench.attach_api(CLIENT_ID)
        screen = _poll(lambda: medical_screens(self.bench) > 0, 120)
        time.sleep(10)
        seen = self.note(label)
        self.bench.check(
            f"{label}: the client gets the respawn screen, the ship is offline",
            bool(screen)
            and seen["offline"] is True
            and seen["row"].get("Dead") is True,
            json.dumps(seen),
        )
        return bool(screen)


def _try_load(bench, unit: int, node: str) -> None:
    try:
        bench.cluster.post(f"/registry/units/load?unit={unit}&node={node}")
    except Exception as error:  # noqa: BLE001 - placement was first
        print(f"NOTE load: {error}", flush=True)


def amounts(items: list) -> dict:
    found: dict[str, float] = {}
    for item in items:
        name = item.get("subtype") or str(item.get("type"))
        found[name] = found.get(name, 0) + item.get("amount", 0)
    return found


def login_unloading(bench) -> None:
    run = Unloading(bench)
    if os.environ.get("CLUSTER_TEST_LOGIN") != "bag":
        if not way_back(run):
            return
        run.login.log_off()
    bag_left(run)


def way_back(run: Unloading) -> bool:
    bench = run.bench
    if not run.login_while_unloading("screen"):
        return False

    run.leave()
    run.hold(300)
    run.login.api = bench.start_client(CLIENT_ID)
    # A login that finds the body has it within seconds of the end of the loading.
    _poll(lambda: medical_screens(bench) > 0 or run.login.state(), 120)
    time.sleep(30)
    seen = run.note("rejoin", state=run.login.state())
    print(f"NOTE rejoin alone helps: {not seen['screens']}", flush=True)

    run.leave()
    run.load()
    alive = _poll(lambda: body_row(bench).get("Character") == run.body, 60)
    run.note("ship loaded, player away")
    bench.check("loaded: the player's row names the old body again", bool(alive))
    run.login.api = bench.start_client(CLIENT_ID)
    _poll(lambda: run.login.state() == "sitting" or medical_screens(bench) > 0, 120)
    run.note("loaded", state=run.login.state(), items=run.carried(run.body))
    bench.check(
        "loaded: the client is in its old body, in the seat",
        run.login.state() == "sitting" and body_row(bench).get("Character") == run.body,
    )
    if medical_screens(bench):
        return False
    run.login.check_flight("loaded")
    run.items = run.carried(run.body)
    return True


def bag_left(run: Unloading) -> None:
    bench = run.bench
    if not run.login_while_unloading("bag"):
        return
    bench.wait_spawned(CLIENT_ID)
    time.sleep(3)
    new = body_row(bench).get("Character")
    run.load()
    gone = _poll(lambda: not any(living(bench, run.body).values()), 90)
    time.sleep(10)
    node, ship = run.login.ship_now()
    at = ship["position"]
    near = f"/bag-test-near?x={at[0]}&y={at[1]}&z={at[2]}&radius=500"
    bags = bench.cluster.node(node, near)["bags"]
    seen = run.note(
        "bag, ship loaded",
        carried=run.items,
        bags=[amounts(bag.get("items") or []) for bag in bags],
        new=new,
        old=living(bench, run.body),
    )
    bench.check(
        "bag: the old body is gone, the new one is the player's",
        bool(gone) and new not in (0, None, run.body),
    )
    bench.check(
        "bag: one bag at the ship has every item the old body carried",
        seen["bags"] == [run.items],
        json.dumps(seen),
    )


login_unloading.regular_nodes = 2

if __name__ == "__main__":
    raise SystemExit(
        first_login_scenario.main(
            login_unloading,
            "P2-LOGIN-UNLOADING",
            "SE-2849: a player who logs in while their ship unloads",
        )
    )
