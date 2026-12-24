"""SE-3032: a player who presses use at a seat of another node's ship.

    python Test/ghost_seat_request_scenario.py [--expect-old] [--only PART,PART of the cases' names]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 in space, one stock client. node-1 simulates ships with an open cockpit, a passenger seat and a cryo
chamber. The client's body starts on node-2, which shows it a ghost of the ship.

hop off (the body stays on node-2): the seat of the ghost is refused, the body stays on its feet, moves, and can sit
down in a ship of its own node.
hop on (the normal setting): the body appears before the seat, or comes in from 40 m at 8 m/s, and presses use again and
again from the first moment. It must end up in the seat on node-1 and fly the ship. The presses before the hop is over
are listed with their times: that is the window in which a press is refused.
parked ship: the player's own ship of node-2 stands before the seats of a node-1 station. The player beside it doesn't
hop alone; the run measures how long the seat is refused until the ship and the station are on one node. With the
station pinned to node-1 that never happens: each press is refused, and the player reads why.
--expect-old only prints the results of a build without the refusal, and always ends with PASS.
"""

from __future__ import annotations

import json
import math
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from character_units_scenario import connected_at
from cluster import wait_until
from scenarios_core import _character_rows, _join, _level, _move_unit, _unit_of
from scenarios_planet import CLIENT_ID, _poll, _try

N1, N2 = "node-1", "node-2"
SITE = (2_000_000.0, 50_000.0, 2_000_000.0)
# Nothing moves by itself: the bodies and units stay where the scenario puts them.
HOP_OFF = {
    "character.hopMeters": "0",
    "character.hopAtMeters": "0",
    "unit.contactSeconds": "0",
}
HOP_ON = {
    "character.hopMeters": "50",
    "character.hopSeconds": "3",
    "character.hopAtMeters": "10",
    "character.hopAtSeconds": "0",
    "unit.contactSeconds": None,
}
CONFIG = {**HOP_OFF, "unit.idleSeconds": "3600"}
SEATS = ("OpenCockpitLarge", "PassengerSeatLarge", "LargeBlockCryoChamber")
# Where in front of a seat the body stands, and how long a player may have to press use in all.
REACH = (0.0, 1.6, 2.6)
PATIENCE_SECONDS = 20
# The parked ship: how long the player may be refused, and how long the run waits to measure it.
PARKED_SECONDS, PARKED_WAIT_SECONDS = 15, 120
# A pinned station never gets the ship: how long the player presses in vain, several times what it takes without the pin.
PINNED_SECONDS = 30
REFUSAL = "That seat is on another server right now."


class Rig:
    def __init__(self, bench):
        self.bench = bench
        self.api = None
        self.sites = 0
        self.windows: list[dict] = []

    def check(self, label: str, ok, detail="") -> None:
        text = detail if isinstance(detail, str) else json.dumps(detail)
        self.bench.check(label, bool(ok), text[:900])

    def node(self, name: str, path: str, method: str = "GET"):
        return self.bench.cluster.node(name, path, method)

    def row(self) -> dict:
        return _character_rows(self.bench).get(CLIENT_ID) or {}

    def state(self) -> str | None:
        return (_try(self.api.get_character) or {}).get("state")

    def refused(self) -> int:
        return self.node(N2, "/unit-flips").get("seatsRefused", 0)

    def ship(self, name: str, station: bool = False, at=None) -> dict:
        """A new ship (or station) of its own place, simulated by the node and pinned there."""
        self.sites += 1
        x, y, z = at or (SITE[0] + 2000 * self.sites, SITE[1], SITE[2])
        owner = self.row().get("Identity") or 0
        ship = self.node(
            name,
            f"/seat-request-test-ship?x={x}&y={y}&z={z}&owner={owner}"
            f"&static={str(station).lower()}",
            "POST",
        )
        unit = wait_until(
            lambda: _unit_of(self.bench, name, ship["grid"]), 30, "the ship's unit"
        )
        self.bench.cluster.post(f"/registry/units/pin?unit={unit}&node={name}")
        return {**ship, "unit": unit}

    def owner(self, unit: int) -> str | None:
        """The node that simulates the unit."""
        rows = self.bench.cluster.get("/registry/units") or []
        row = next((r for r in rows if r.get("Unit") == unit), {})
        return (row.get("Owner") or {}).get("Node")

    def seat(self, name: str, ship: dict, subtype: str) -> dict:
        seats = self.node(name, f"/seat-request-test-ship?grid={ship['grid']}")
        return next(
            (s for s in seats.get("seats") or [] if s["subtype"] == subtype), {}
        )

    def move(self, x: float, y: float, z: float) -> None:
        """The body to a place on the node it is on, at rest: who leaves a flying ship keeps the ship's speed."""

        def teleport() -> dict | None:
            # The row follows the body with the node's next report, some 2 s after a switch.
            row = self.row()
            try:
                self.node(
                    row["Node"],
                    f"/teleport?client={CLIENT_ID}&x={x}&y={y}&z={z}",
                    "POST",
                )
            except Exception as error:  # noqa: BLE001
                if "Online player" not in str(error):
                    raise
                return None
            return row

        row = wait_until(teleport, 10, "the body is on the node of its row")
        body = row["Character"]
        self.node(
            row["Node"], f"/test-position?entity={body}&relativeTo={body}", "POST"
        )

    def place(self, seat: dict, dz: float, down: float = 0) -> None:
        """The body in front of the seat, dz meters further out than arm's reach, on the node it is on now."""
        x, y, z = (a + b for a, b in zip(seat["position"], REACH))
        y -= down
        try:
            self.move(x, y, z + dz)
        except (
            Exception
        ):  # noqa: BLE001 - the body left this node a moment ago: the next step finds it
            pass

    def to_node2(self) -> None:
        """The body alone on node-2: with a station of its own, away from every ship."""
        self.bench.cluster.handover_config(HOP_OFF)
        if self.state() == "sitting":
            self.api.character_use()
            wait_until(lambda: self.state() != "sitting", 15, "the client gets up")
        self.sites += 1
        x, y, z = SITE[0] + 2000 * self.sites, SITE[1] + 5000, SITE[2]
        row = self.row()
        self.move(x, y, z)
        if row["Node"] == N2:
            return
        grid = self.node(
            N1,
            f"/trash-test-spawn?x={x + 2}&y={y}&z={z}&static=true&owner={row.get('Identity') or 0}",
            "POST",
        )["grid"]
        unit = wait_until(
            lambda: (u := _unit_of(self.bench, N1, int(grid)))
            and self.row().get("Carrier") == u
            and u,
            75,
            "the client aboard its station",
        )
        _move_unit(self.bench, unit, N2)
        wait_until(lambda: self.row().get("Node") == N2, 75, "the body on node-2")

    def before(self, ship: dict, seat: dict, dz: float) -> None:
        """The body on node-2, dz meters before the seat, with the ship's ghost on the client."""
        self.place(seat, dz)
        wait_until(
            lambda: self.node(N2, f"/seat-request-test-ship?grid={ship['grid']}").get(
                "ghost"
            ),
            60,
            "node-2 has the ghost",
        )
        block = {
            "target": "fat_block",
            "entityId": seat["block"],
            "method": "GetObjectBuilder",
        }
        wait_until(
            lambda: _try(lambda: self.api.call([block]).call(0)["xml"]),
            60,
            "the client has the ship",
        )
        _try(lambda: _level(self.api))

    def again(self, seat: dict, turn: int) -> None:
        """After some presses beside the seat: upright before it once more, each time a bit lower or higher."""
        self.place(seat, 0, (0.8, 1.6, 0)[turn // 4 % 3])
        _try(lambda: _level(self.api))

    def press(self, seat: dict, turn: int) -> dict:
        """Aims at the seat and presses use once: whether it was at a seat, and the client's own answer."""
        x, y, z = seat["position"]
        heights = (-0.3, -0.7, 0.0, -1.0, -0.5, 0.3, -0.15, -0.85)
        height = heights[turn % len(heights)]
        _try(lambda: self.api.character_look_at(x, y + height, z, tolerance=1))
        time.sleep(0.1)
        answer = _try(self.api.character_use) or {}
        kind = str((answer.get("target") or {}).get("type"))
        return {
            "used": bool(answer.get("used")) and ("Cockpit" in kind or "Cryo" in kind),
            "type": kind,
        }

    def flies(self, ship: dict, name: str) -> dict:
        """Holds W for two seconds: how far the ship moved on its node."""
        where = lambda: self.node(
            name, f"/seat-request-test-ship?grid={ship['grid']}"
        )[  # noqa: E731
            "position"
        ]
        before = where()
        self.api.set_input_state(keys=["W"], mode="override")
        time.sleep(2)
        self.api.clear_input_state()
        time.sleep(0.5)
        moved = {"meters": round(math.dist(before, where()), 2)}
        # Who leaves a flying ship keeps its speed, and the jetpack holds it.
        self.node(
            name,
            f"/ghost-hit-test-velocity?grid={ship['grid']}&vx=0&vy=0&vz=0",
            "POST",
        )
        time.sleep(1)
        return moved


def hop_off(rig: Rig) -> None:
    ship, own = rig.ship(N1), rig.ship(N2)
    for subtype in SEATS:
        seat = rig.seat(N1, ship, subtype)
        rig.before(ship, seat, 0)
        time.sleep(1)
        count, presses = rig.refused(), []
        for turn in range(12):
            presses.append(rig.press(seat, turn))
            time.sleep(0.6)
            if rig.state() == "sitting":
                break
            if turn % 4 == 3 and not any(p["used"] for p in presses):
                rig.again(seat, turn)
        ghost, real = rig.seat(N2, ship, subtype), rig.seat(N1, ship, subtype)
        rig.check(
            f"hop off, {subtype}: the ghost's seat is refused, the player stays on foot and no seat is taken",
            any(p["used"] for p in presses)
            and rig.state() != "sitting"
            and not ghost.get("pilot")
            and not real.get("pilot")
            and rig.refused() > count,
            {
                "state": rig.state(),
                "presses": presses,
                "ghost": ghost,
                "real": real,
                "refused": rig.refused() - count,
            },
        )
        if rig.state() == "sitting":
            rig.api.character_use()
            time.sleep(2)
    rig.bench.screenshot(CLIENT_ID, "refused")
    # Free to act: the body flies away by itself and sits down in a ship of its own node.
    before = rig.api.get_character()["position"]
    rig.api.set_input_state(keys=["Space"], mode="override")
    time.sleep(2)
    rig.api.clear_input_state()
    time.sleep(0.5)
    moved = math.dist(before, rig.api.get_character()["position"])
    rig.check(
        "hop off: after the refusals the player still moves",
        moved > 1,
        f"{moved:.1f} m",
    )
    seat = rig.seat(N2, own, SEATS[0])
    rig.place(seat, 0)
    time.sleep(3)
    presses = []
    for turn in range(12):
        presses.append(rig.press(seat, turn))
        time.sleep(0.6)
        if rig.state() == "sitting":
            break
    rig.check(
        "hop off: and sits down in a ship of its own node",
        rig.state() == "sitting" and rig.seat(N2, own, SEATS[0]).get("controller"),
        {"presses": presses, "seat": rig.seat(N2, own, SEATS[0])},
    )


def hop_on(rig: Rig, subtype: str, approach: bool, label: str) -> None:
    rig.to_node2()
    ship = rig.ship(N1)
    seat = rig.seat(N1, ship, subtype)
    # 90 m is outside of both hop distances.
    rig.before(ship, seat, 90)
    connected, count = connected_at(rig.bench), rig.refused()
    rig.bench.cluster.handover_config(HOP_ON)
    time.sleep(1)
    presses, hopped = [], None
    distances = [40 - 1.6 * step for step in range(26)] if approach else [0]
    start = time.monotonic()
    for dz in distances:
        rig.place(seat, max(0, dz))
        if approach:
            time.sleep(0.2)
            if dz <= 1.6:
                break
    reached = time.monotonic()
    if hopped is None and rig.row().get("Node") == N1:
        hopped = reached
    turn = 0
    while time.monotonic() - reached < PATIENCE_SECONDS and rig.state() != "sitting":
        at = round(time.monotonic() - reached, 2)
        presses.append({"at": at, **rig.press(seat, turn)})
        turn += 0 if presses[-1]["used"] else 1
        if turn % 4 == 3 and not presses[-1]["used"]:
            # A step of the approach is lost while the body changes nodes.
            rig.again(seat, turn)
        if hopped is None and rig.row().get("Node") == N1:
            hopped = time.monotonic()
        time.sleep(0.25)
    seated = round(time.monotonic() - reached, 2) if rig.state() == "sitting" else None
    real = _poll(
        lambda: (s := rig.seat(N1, ship, subtype)).get("pilot") and s, 10
    ) or rig.seat(N1, ship, subtype)
    # The registry's row follows the body with the node's next report.
    _poll(lambda: rig.row().get("Node") == N1, 10, 0.2)
    ghost = rig.seat(N2, ship, subtype)
    window = {
        "case": label,
        "approachSeconds": round(reached - start, 2),
        "hopSeconds": round(hopped - reached, 2) if hopped else None,
        "seatedSeconds": seated,
        "presses": len(presses),
        "atSeat": sum(p["used"] for p in presses),
        "refused": rig.refused() - count,
        "node": rig.row().get("Node"),
    }
    rig.windows.append(window)
    print("  window: " + json.dumps(window), flush=True)
    rig.check(
        f"hop on, {label}: the player who presses use at once sits on node-1",
        seated is not None
        and real.get("pilot") == rig.row().get("Character")
        and rig.row().get("Node") == N1,
        {**window, "real": real, "ghost": ghost, "list": presses[:12]},
    )
    if subtype == SEATS[0]:
        moved = rig.flies(ship, N1)
        rig.check(f"hop on, {label}: and flies the ship", moved["meters"] > 2, moved)
    rig.check(
        f"hop on, {label}: the client was never reconnected",
        connected_at(rig.bench) == connected,
    )
    rig.bench.screenshot(CLIENT_ID, "seated-" + label.replace(" ", "-"))


def parked(rig: Rig, pinned: bool) -> None:
    """The player's own ship on node-2 is parked before the seats of a station node-1 simulates. The player gets out of
    it and presses use on the station's seat. The body is within 3 m of its own ship, so it doesn't hop alone: the
    ship at rest and the station have to come to one node first. `pinned` keeps the station on node-1, as an
    administrator's pin does: every press is refused and the player is told so. Else either may move.
    """
    label = "parked ship, station " + ("held on node-1" if pinned else "free")
    rig.to_node2()
    station = rig.ship(N1, station=True)
    seat = rig.seat(N1, station, SEATS[0])
    x, y, z = station["position"]
    # In front of the station's row, 3.75 m of free space between the two hulls and the body in the middle.
    own = rig.ship(N2, at=(x, y, z + 300))
    rig.before(station, seat, 90)
    rig.place(rig.seat(N2, own, SEATS[0]), 0)
    time.sleep(3)
    for turn in range(12):
        rig.press(rig.seat(N2, own, SEATS[0]), turn)
        time.sleep(0.6)
        if rig.state() == "sitting":
            break
    boarded = rig.state() == "sitting"
    rig.node(
        N2,
        f"/test-position?entity={own['grid']}&relativeTo={station['grid']}&x=0&y=0&z=6.25",
        "POST",
    )
    time.sleep(3)
    gap = [
        round(a - b, 2)
        for a, b in zip(
            rig.node(N2, f"/seat-request-test-ship?grid={own['grid']}")["position"],
            station["position"],
        )
    ]
    rig.api.character_use()
    wait_until(lambda: rig.state() != "sitting", 15, "the player gets out")
    rig.place(seat, 0)
    time.sleep(1)
    before = {
        "node": rig.row().get("Node"),
        "aboardOwnShip": rig.row().get("Carrier") == own["unit"],
        "ship": rig.owner(own["unit"]),
        "station": rig.owner(station["unit"]),
        "gap": gap,
    }
    connected, count = connected_at(rig.bench), rig.refused()
    # From here on the normal rules: nothing before had a chance to bring the two together.
    rig.bench.cluster.post(f"/registry/units/pin?unit={own['unit']}&node=")
    if not pinned:
        rig.bench.cluster.post(f"/registry/units/pin?unit={station['unit']}&node=")
    rig.bench.cluster.handover_config(HOP_ON)
    told = rig.api.get_hud_notifications().get("latest", 0)
    start, together, turn, presses = time.monotonic(), None, 0, []
    limit = PINNED_SECONDS if pinned else PARKED_WAIT_SECONDS
    while time.monotonic() - start < limit and rig.state() != "sitting":
        at = round(time.monotonic() - start, 2)
        presses.append({"at": at, **rig.press(seat, turn)})
        turn += 0 if presses[-1]["used"] else 1
        if together is None and rig.owner(own["unit"]) == rig.owner(station["unit"]):
            together = round(time.monotonic() - start, 2)
        time.sleep(0.25)
    seated = round(time.monotonic() - start, 2) if rig.state() == "sitting" else None
    # The registry's row follows the body with the node's next report.
    _poll(lambda: rig.row().get("Node") == rig.owner(station["unit"]), 10, 0.2)
    home = rig.row().get("Node") or N1
    real = rig.seat(home, station, SEATS[0])
    window = {
        "case": label,
        "togetherSeconds": together,
        "seatedSeconds": seated,
        "presses": len(presses),
        "refused": rig.refused() - count,
        "boarded": boarded,
        "before": before,
        "node": home,
        "ship": rig.owner(own["unit"]),
        "station": rig.owner(station["unit"]),
    }
    rig.windows.append(window)
    print("  window: " + json.dumps(window), flush=True)
    rig.check(
        f"{label}: the player begins on node-2, aboard the own ship, before a seat of node-1",
        boarded
        and before["node"] == N2 == before["ship"]
        and before["station"] == N1
        and before["aboardOwnShip"],
        window,
    )
    if pinned:
        texts = [
            n.get("text") or ""
            for n in rig.api.get_hud_notifications(after=told).get("notifications")
            or []
        ]
        at_seat = sum(p["used"] for p in presses)
        rig.check(
            f"{label}: every press is refused and the player stays on foot on node-2",
            seated is None
            and at_seat > 0
            and window["refused"] == at_seat
            and home == N2
            and not real.get("pilot"),
            {**window, "atSeat": at_seat, "real": real},
        )
        rig.check(
            f"{label}: the player is told that the seat is on another server",
            any(REFUSAL in text for text in texts),
            {"texts": sorted(set(texts))[:5]},
        )
    else:
        rig.check(
            f"{label}: within {PARKED_SECONDS} s the player sits in the station's seat, on the node that simulates it",
            seated is not None
            and seated <= PARKED_SECONDS
            and home == window["station"]
            and real.get("pilot") == rig.row().get("Character"),
            {**window, "real": real, "last": presses[-3:]},
        )
    rig.check(
        f"{label}: the client was never reconnected",
        connected_at(rig.bench) == connected,
    )
    rig.bench.screenshot(CLIENT_ID, "parked-" + ("held" if pinned else "free"))


def run(bench) -> None:
    rig = Rig(bench)
    rig.api = _join(bench)
    bench.record("config", bench.cluster.handover_config(CONFIG))
    wait_until(lambda: rig.row().get("Node"), 60, "the client's character row")
    rig.to_node2()
    rig.api.set_input_state(keys=["V"], mode="enqueue")  # first person
    cases = [("hop off", lambda: hop_off(rig))]
    for number in (1, 2, 3):
        label = f"cockpit at once {number}"
        cases.append((label, lambda label=label: hop_on(rig, SEATS[0], False, label)))
    cases += [
        ("parked, held", lambda: parked(rig, True)),
        ("parked, free", lambda: parked(rig, False)),
    ]
    for number in (1, 2):
        label = f"cockpit after an approach {number}"
        cases.append((label, lambda label=label: hop_on(rig, SEATS[0], True, label)))
    cases += [
        (label, lambda seat=seat, label=label: hop_on(rig, seat, False, label))
        for seat, label in (
            (SEATS[1], "passenger seat at once"),
            (SEATS[2], "cryo chamber at once"),
        )
    ]
    wanted = sys.argv[sys.argv.index("--only") + 1] if "--only" in sys.argv else ""
    try:
        for label, case in cases:
            if not any(part in label for part in wanted.split(",")):
                continue
            try:
                case()
            except Exception as exception:  # noqa: BLE001 - the other cases stand alone
                rig.check(f"{label}: the case ran to its end", False, str(exception))
    finally:
        bench.record("windows", rig.windows)
    bench.exercised(cases=[w["case"] for w in rig.windows])


run.regular_nodes = 2


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-ghost-seat-request")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-GHOST-SEAT-REQUEST",
        "SE-3032: a player who wants to sit down in another node's ship",
        "2",
        results,
    )
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    for item in outcome.checks:
        print(
            ("ok     " if item.passed else "FAILED ")
            + item.label
            + (f" - {item.detail}" if item.detail and not item.passed else "")
        )
    if outcome.error:
        print("ERROR " + str(outcome.error))
    passed = outcome.passed or "--expect-old" in sys.argv[1:]
    print("PASS" if passed else "FAIL")
    return 0 if passed else 1


if __name__ == "__main__":
    sys.exit(main())
