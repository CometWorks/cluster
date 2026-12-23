"""SE-3032: a player who presses use at a seat of another node's ship.

    python Test/ghost_seat_request_scenario.py [--expect-old]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 in space, one stock client. node-1 simulates ships with an open cockpit, a passenger seat and a cryo
chamber. The client's body starts on node-2, which shows it a ghost of the ship.

hop off (the body stays on node-2): the seat of the ghost is refused, the body stays on its feet, moves, and can sit
down in a ship of its own node.
hop on (the normal setting): the body appears before the seat, or comes in from 40 m at 8 m/s, and presses use again and
again from the first moment. It must end up in the seat on node-1 and fly the ship. The presses before the hop is over
are listed with their times: that is the window in which a press is refused.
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
from scenarios_core import _character_rows, _join, _move_unit, _unit_of
from scenarios_planet import CLIENT_ID, _poll, _try

N1, N2 = "node-1", "node-2"
SITE = (2_000_000.0, 50_000.0, 2_000_000.0)
HOP_OFF = {"character.hopMeters": "0", "character.hopAtMeters": "0"}
HOP_ON = {
    "character.hopMeters": "50",
    "character.hopSeconds": "3",
    "character.hopAtMeters": "10",
    "character.hopAtSeconds": "0",
}
CONFIG = {**HOP_OFF, "unit.contactSeconds": "0", "unit.idleSeconds": "3600"}
SEATS = ("OpenCockpitLarge", "PassengerSeatLarge", "LargeBlockCryoChamber")
# Where in front of a seat the body stands, and how long a player may have to press use in all.
REACH = (0.0, 1.6, 2.6)
PATIENCE_SECONDS = 20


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

    def ship(self, name: str) -> dict:
        """A new ship of its own place, simulated by the node and pinned there."""
        self.sites += 1
        x, y, z = SITE[0] + 2000 * self.sites, SITE[1], SITE[2]
        owner = self.row().get("Identity") or 0
        ship = self.node(
            name, f"/seat-request-test-ship?x={x}&y={y}&z={z}&owner={owner}", "POST"
        )
        unit = wait_until(
            lambda: _unit_of(self.bench, name, ship["grid"]), 30, "the ship's unit"
        )
        self.bench.cluster.post(f"/registry/units/pin?unit={unit}&node={name}")
        return ship

    def seat(self, name: str, ship: dict, subtype: str) -> dict:
        seats = self.node(name, f"/seat-request-test-ship?grid={ship['grid']}")
        return next(
            (s for s in seats.get("seats") or [] if s["subtype"] == subtype), {}
        )

    def place(self, seat: dict, dz: float) -> None:
        """The body in front of the seat, dz meters further out than arm's reach, on the node it is on now."""
        x, y, z = (a + b for a, b in zip(seat["position"], REACH))
        path = f"/teleport?client={CLIENT_ID}&x={x}&y={y}&z={z + dz}"
        try:
            self.node(self.row()["Node"], path, "POST")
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
        self.node(
            row["Node"], f"/teleport?client={CLIENT_ID}&x={x}&y={y}&z={z}", "POST"
        )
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

    def press(self, seat: dict, turn: int) -> dict:
        """Aims at the seat and presses use once: whether it was at a seat, and the client's own answer."""
        x, y, z = seat["position"]
        height = (-0.3, -0.7, 0.0, -1.0)[turn % 4]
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
        return {"meters": round(math.dist(before, where()), 2)}


def hop_off(rig: Rig) -> None:
    ship, own = rig.ship(N1), rig.ship(N2)
    for subtype in SEATS:
        seat = rig.seat(N1, ship, subtype)
        rig.before(ship, seat, 0)
        time.sleep(1)
        count, presses = rig.refused(), []
        for turn in range(8):
            presses.append(rig.press(seat, turn))
            time.sleep(0.6)
            if rig.state() == "sitting":
                break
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
        if hopped is None and rig.row().get("Node") == N1:
            hopped = time.monotonic()
        time.sleep(0.25)
    seated = round(time.monotonic() - reached, 2) if rig.state() == "sitting" else None
    real = _poll(
        lambda: (s := rig.seat(N1, ship, subtype)).get("pilot") and s, 10
    ) or rig.seat(N1, ship, subtype)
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


def run(bench) -> None:
    rig = Rig(bench)
    rig.api = _join(bench)
    bench.record("config", bench.cluster.handover_config(CONFIG))
    wait_until(lambda: rig.row().get("Node"), 60, "the client's character row")
    rig.to_node2()
    rig.api.set_input_state(keys=["V"], mode="enqueue")  # first person
    try:
        hop_off(rig)
        for number in (1, 2, 3):
            hop_on(rig, SEATS[0], False, f"cockpit at once {number}")
        for number in (1, 2):
            hop_on(rig, SEATS[0], True, f"cockpit after an approach {number}")
        hop_on(rig, SEATS[1], False, "passenger seat at once")
        hop_on(rig, SEATS[2], False, "cryo chamber at once")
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
