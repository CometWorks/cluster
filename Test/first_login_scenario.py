"""SE-2849: the first login after a restart of the cluster gives the player what is theirs.

    python Test/first_login_scenario.py   (Test/'s venv, host.env)

After a restart no node has had the player yet: only the World Authority's bindings say which identity is theirs. The
world a node sends at the join holds the GPS markers and reputations of that identity alone, so a node that looks the
player up in the game's own tables sends none (0.4.30: every marker gone, every reputation the client's default).

WA + node-1 + node-2 and one client. It makes three GPS markers, gets a reputation with an NPC faction, sits down in the
cockpit of a small powered ship and flies it. Then come the steps of CLUSTER_TEST_LOGIN (all by default). Before each
of them it logs off in the seat, after each of them it is in the seat with its markers and its reputation, and W moves
the ship:

  rejoin    it joins again, the ship stayed loaded
  unloaded  the ship goes offline before the client joins again, and loads for the join
  other     the same, and the ship is pinned to the other node before the join
  restart   the cluster stops cleanly and starts before the client joins again; a fourth marker made then leaves the
            three old ones on the World Authority
  message   the same restart, and the server has a message of the day from then on. The game shows it to a player who
            comes back to their body, over the game: the window takes the keys, and W moves the ship once it is closed

W is pressed 2, 10 and 30 s after the character is there. When it doesn't move the ship, the client gets up, sits down again and tries once more. Each step records what the client
says it controls, and who the server has at the controls. Runs with the test plugin of 0.3.88 too, once it has
Source/SeatRequestTestRoutes.cs.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import json
import math
import os
import time
from datetime import datetime, timezone

import bench as bench_module
from scenarios_core import CLIENT_ID, HANDOVER_TIMEOUT, _character, _join
from scenarios_wa import _client_node, _poll, _post, _session, _try

NAMES = ("first-login-1", "first-login-2", "first-login-3")
FOURTH = "first-login-4"
REPUTATION = 321
WORKING_METERS = 5
STEPS = ("rejoin", "unloaded", "other", "restart", "message")
NODES = ("node-1", "node-2")
# What sends the ship offline soon after its pilot left; the second is 0.3.88's.
SOON_OFFLINE = (
    {"unit.idleSeconds": "10"},
    # The ship of a player who left is held for a rejoin (300 s by default), then its
    # owner may observe it before it parks it (180 s, and a minute more at most).
    {"unit.joinHoldSeconds": "20"},
    {"offline.observeSeconds": "10"},
    {
        "offline.enabled": "true",
        "offline.minOnlineSeconds": "0",
        "offline.graceSeconds": "0",
        "offline.quietMeters": "0",
    },
)


def _config(bench, config: dict[str, str]) -> None:
    try:
        bench.cluster.handover_config(config)
    except Exception:  # noqa: BLE001 - the keys of the other version
        pass


class Login:
    def __init__(self, bench):
        self.bench = bench
        self.api = _join(bench)
        known = self.api.get_faction()
        self.identity = known["identityId"]
        self.faction = next(
            f["factionId"]
            for f in known["factions"]
            if self.reputation(f["factionId"]) not in (None, REPUTATION)
        )
        self.ship = self.seat = self.unit = 0

    # -- markers and reputations ---------------------------------------------------------------

    def reputation(self, faction: int) -> int | None:
        return self.api.get_reputation(faction).get("reputation")

    def shown(self) -> dict:
        names = [e["name"] for e in self.api.list_gps().get("entries") or []]
        return {
            "markers": sorted(n for n in names if n.startswith("first-login-")),
            "reputation": self.reputation(self.faction),
        }

    def authority(self) -> dict:
        table = json.dumps(
            self.bench.cluster.node("wa-1", "/gps-test-table?prefix=first-login-")
        )
        return {name: name in table for name in (*NAMES, FOURTH)}

    def check_belongings(self, label: str, wanted: dict) -> None:
        """The world comes with the join and nothing sends this later; the wait is for a client that still loads. The
        test sets the reputation on the server alone, so the client learns it at its next join.
        """
        _poll(lambda: self.shown() == wanted, 20)
        shown = self.shown()
        print(f"NOTE {label}: {json.dumps(shown)}", flush=True)
        for what in ("markers", "reputation"):
            self.bench.check(
                f"{label}: the client shows its {what}",
                shown[what] == wanted[what],
                json.dumps(shown),
            )

    # -- the ship --------------------------------------------------------------------------------

    def node(self, path: str, method: str = "GET"):
        """The node the client plays on answers."""
        name = _poll(lambda: _client_node(self.bench), 30)
        return self.bench.cluster.node(name, path, method=method)

    def ship_at(self) -> tuple[str, dict] | None:
        """The node that simulates the ship, and the ship there."""
        for name in NODES:
            # A node without a player or a unit sleeps, and answers nothing.
            ship = (
                _try(self.bench, name, f"/seat-request-test-ship?grid={self.ship}")
                or {}
            )
            if ship.get("present") and not ship.get("ghost"):
                return name, ship
        return None

    def ship_now(self) -> tuple[str, dict]:
        found = _poll(self.ship_at, 30)
        if not found:
            raise RuntimeError("no node simulates the ship")
        return found

    def state(self) -> str | None:
        return (_character(self.api) or {}).get("state")

    def make_ship(self) -> None:
        x, y, z = self.api.get_character()["position"]
        ship = self.node(
            f"/seat-request-test-ship?x={x}&y={y + 150}&z={z}&owner={self.identity}",
            "POST",
        )
        self.bench.record("ship", ship)
        self.ship = ship["grid"]
        seat = next(s for s in ship["seats"] if s["subtype"] == "OpenCockpitLarge")
        self.seat = seat["block"]
        time.sleep(5)  # the ship is simulated, and in the node's records
        self.unit = self.node(f"/partition-of?entity={self.ship}").get("unit") or 0
        self.sit()

    def sit(self) -> bool:
        """The body to a place in front of the cockpit, then F."""
        for height in (-0.3, -0.7, 0.0, -1.0, -0.5, 0.3) * 2:
            ship = self.ship_now()[1]
            at = next(s for s in ship["seats"] if s["block"] == self.seat)["position"]
            body = self.node(f"/respawn-test-player?userId={CLIENT_ID}")["character"]
            offset = [a - b for a, b in zip(at, ship["position"])]
            self.node(
                f"/test-position?entity={body}&relativeTo={self.ship}"
                f"&x={offset[0]}&y={offset[1] + 1.6}&z={offset[2] + 2.6}",
                "POST",
            )
            time.sleep(2)
            try:
                self.api.character_look_at(at[0], at[1] + height, at[2], tolerance=1)
                self.api.character_use()
            except Exception:  # noqa: BLE001 - the client has not got the ship yet
                pass
            if _poll(lambda: self.state() == "sitting", 4):
                return True
        return False

    def controls(self) -> dict:
        """Who is at the controls, as the client and as the server have it."""
        view = self.api.get_view()
        node, ship = self.ship_now()
        seat = next((s for s in ship["seats"] if s["block"] == self.seat), {})
        census = self.node("/characters").get("characters") or []
        player = self.node(f"/respawn-test-player?userId={CLIENT_ID}")
        named = {self.seat: "cockpit", self.ship: "ship", 0: "nothing"}
        named[player.get("character")] = "body"
        named[self.identity] = "the player"

        def name(value):
            return named.get(value or 0, value)

        row = next(
            (
                c
                for c in census
                if str(c.get("entityId")) == str(player.get("character"))
            ),
            {},
        )
        return {
            "client": {
                "state": self.state(),
                "controls": name(view.get("controlledEntityId")),
                "focus": self.bench.focus(CLIENT_ID),
                "camera": view.get("cameraController"),
                "character": name(view.get("localCharacterId")),
            },
            "server": {
                "node": _client_node(self.bench),
                "ship's node": node,
                "player controls": name(player.get("controlled")),
                "pilot": name(seat.get("pilot")),
                "controller": name(seat.get("controller")),
                "client reports": row.get("clientControl"),
                "gate": row.get("clientGate"),
            },
        }

    def flies(self) -> float:
        """Holds W for three seconds: how far the ship moved on its node, which stops it afterwards."""

        def where():
            return self.ship_now()[1]["position"]

        def halt():
            self.bench.cluster.node(
                self.ship_now()[0],
                f"/fast-test-velocity?entity={self.ship}&vx=0&vy=0&vz=0",
                method="POST",
            )

        halt()
        time.sleep(1)
        before = where()
        self.api.set_input_state(keys=["W"], mode="override")
        time.sleep(3)
        self.api.clear_input_state()
        moved = round(math.dist(before, where()), 2)
        halt()
        return moved

    def check_flight(self, label: str, waits=(0,)) -> None:
        # A busy host shows the loading screen for up to 20 s after the character is there, and it takes the keys.
        asked = time.monotonic()
        _poll(lambda: self.bench.focus(CLIENT_ID) == "MyGuiScreenGamePlay", 90)
        there = time.monotonic()
        print(f"NOTE {label}: loading ended after {there - asked:.1f} s", flush=True)
        flights = []
        for wait in waits:
            time.sleep(max(0.0, there + wait - 1 - time.monotonic()))
            flight = {"at": round(time.monotonic() - there + 1, 1)}
            flight["meters"] = self.flies()
            flight |= self.controls()
            flights.append(flight)
            print(f"NOTE {label}: {json.dumps(flight)}", flush=True)
        self.bench.record(f"{label}-flights", flights)
        self.bench.check(
            f"{label}: the client sits in the cockpit",
            all(f["client"]["state"] == "sitting" for f in flights),
            json.dumps(flights),
        )
        meters = [f["meters"] for f in flights]
        steers = all(m > WORKING_METERS for m in meters)
        self.bench.check(
            f"{label}: W for 3 s moves the ship",
            steers,
            f"{meters} m, {[f['at'] for f in flights]} s after the loading screen",
        )
        if steers:
            return
        if self.state() == "sitting":
            self.api.character_use()
            _poll(lambda: self.state() != "sitting", 10)
        again = {"seated": self.sit(), "meters": self.flies(), **self.controls()}
        self.bench.record(f"{label}-again", again)
        print(f"NOTE {label}, seated again: {json.dumps(again)}", flush=True)

    def log_off(self) -> None:
        self.bench.kill_client(CLIENT_ID)
        _poll(lambda: _session(self.bench, CLIENT_ID) is None, 90)
        time.sleep(8)  # a save of the ship with the pilot in it

    def set_message(self) -> None:
        for name in NODES:
            path = self.bench.run_root / f"{name}-data" / "SpaceEngineers-Dedicated.cfg"
            text = path.read_text()
            message = "<MessageOfTheDay>Welcome back</MessageOfTheDay>"
            path.write_text(
                text.replace(
                    "</MyConfigDedicated>", f"  {message}\n</MyConfigDedicated>"
                )
            )

    def check_message(self) -> None:
        """The message is there after the join, and takes the keys until it is closed."""
        focus = _poll(
            lambda: (f := self.bench.focus(CLIENT_ID)) == "MyGuiScreenMotD" and f, 30
        )
        moved = self.flies()
        flight = {"meters": moved, **self.controls()}
        self.bench.record("message-open", flight)
        print(f"NOTE message open: {json.dumps(flight)}", flush=True)
        self.bench.check(
            "message: the window is open and W doesn't reach the ship",
            bool(focus) and moved < 1,
            f"{moved} m, focus {self.bench.focus(CLIENT_ID)}",
        )
        self.bench.ensure_gameplay_focus(CLIENT_ID)

    def offline(self) -> bool:
        try:
            units = self.bench.cluster.get("/registry/units") or []
        except (
            Exception
        ):  # noqa: BLE001 - 0.3.88 has no units: the ship is on no node then
            return self.ship_at() is None
        unit = next((u for u in units if u.get("Unit") == self.unit), {})
        return unit.get("Offline") is True

    def unload(self) -> None:
        for config in SOON_OFFLINE:
            _config(self.bench, config)
        started = time.monotonic()
        gone = _poll(self.offline, 300)
        self.bench.check(
            "the ship is offline before the client joins",
            bool(gone),
            f"{time.monotonic() - started:.0f} s",
        )
        # The join gets the default hold back: the client may load longer than 20 s.
        _config(self.bench, {"unit.joinHoldSeconds": "300"})

    def join(self) -> None:
        self.api = self.bench.start_client(CLIENT_ID)
        self.bench.wait_spawned(CLIENT_ID, timeout=420)


def first_login(bench) -> None:
    login = Login(bench)
    before = login.shown()
    for index, name in enumerate(NAMES):
        login.api.add_gps(name, 1000.0 * (index + 1), 0, 0)
    _post(
        bench,
        "node-2",
        f"/faction-test-reputation?identityId={login.identity}&factionId={login.faction}&reputation={REPUTATION}",
    )
    wanted = {"markers": sorted(NAMES), "reputation": REPUTATION}
    ready = _poll(
        lambda: login.shown()["markers"] == wanted["markers"]
        and all(login.authority()[name] for name in NAMES),
        HANDOVER_TIMEOUT,
    )
    bench.check(
        "before: the client shows three markers, the World Authority has them",
        bool(ready),
        json.dumps({"first": before, "now": login.shown()}),
    )
    login.make_ship()
    login.check_flight("before")

    steps = os.environ.get("CLUSTER_TEST_LOGIN") or ",".join(STEPS)
    for step in steps.split(","):
        print(f"--- step {step}", flush=True)
        node = login.ship_now()[0]
        login.log_off()
        if step in ("unloaded", "other"):
            login.unload()
        if step == "other" and login.unit:
            other = next(n for n in NODES if n != node)
            bench.cluster.post(f"/registry/units/pin?unit={login.unit}&node={other}")
        if step in ("restart", "message"):
            stopped = bench.cluster.stop(grace=240)
            bench.check(f"{step}: the cluster stops cleanly", bool(stopped))
            if step == "message":
                login.set_message()
            bench.cluster.start()
            bench.cluster.wait_ready(serving=True)
            kept = login.authority()
            bench.check(
                f"{step}: the World Authority still has the markers",
                all(kept[name] for name in NAMES),
                json.dumps(kept),
            )
        login.join()
        if step == "message":
            login.check_message()
        login.check_flight(step, waits=(2, 10, 30))
        login.check_belongings(step, wanted)
        if step == "restart":
            login.api.add_gps(FOURTH, 4000.0, 0, 0)
            wanted["markers"].append(FOURTH)
            _poll(lambda: login.authority()[FOURTH], 30)
            bench.check(
                "restart: a new marker leaves the old ones on the World Authority",
                all(login.authority().values()),
                json.dumps(login.authority()),
            )


first_login.regular_nodes = 2


def main(
    scenario=first_login,
    name: str = "P2-FIRST-LOGIN",
    title: str = "SE-2849: the first login after a restart gives the player their markers, reputations and ship controls",
) -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-") + name[3:].lower()
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        scenario,
        name,
        title,
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    for c in outcome.checks:
        print(
            ("PASS " if c.passed else "FAIL ")
            + c.label
            + (f"  [{c.detail[:900]}]" if c.detail else "")
        )
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
