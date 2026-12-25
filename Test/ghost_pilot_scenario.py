"""SE-3032: the pilot of another node's ship is seen in the seat of the ship's ghost.

    python Test/ghost_pilot_scenario.py [--off | --crowd | --guns | --guns-home]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 in space, two stock clients. Client A sits in a ship node-1 simulates (a row of an open cockpit, a
fighter cockpit, a passenger seat and a cryo chamber). Client B (rendering) looks at it from a station of its own 8 m
in front. The station first is on node-1: the same steps there are the control, what one node shows. Then it moves to
node-2, which shows B a ghost of the ship, with a puppet of A in the seat (Shared/Cluster/GhostCharacters.Seat.cs).

What B's client has is read from the client itself: the cockpit's builder on the client names its pilot.

Both arms: A in each seat; B tries to take the occupied seat; A leaves the seat; A dies in the seat; a gun fires at the
pilot in the open cockpit (the damage calls on the pilot are counted).
Across nodes also: the ghost is built again with A seated; ghostCharacter.pilots=false (red arm); node-2 takes the ship
over with A aboard, and node-1 takes it back; A gets up and moves to node-2 and back; A logs off in the seat and joins.
--crowd measures 30 seated NPCs: node-2's frame cost and log lines, with the key off and on, over time and rebuilds.
--guns shows where the shots of the two guns go, by the counters of the hits on ghosts.
--off runs with ghostCharacter.pilots=false from the start: empty seats, and the seat part never does anything.
"""

from __future__ import annotations

import json
import os
import re
import statistics
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from scenarios_core import _character_rows, _join, _lines, _move_unit, _unit_of
from scenarios_planet import CLIENT2_ID, CLIENT_ID, _poll, _start_client, _try

A, B = CLIENT_ID, CLIENT2_ID
N1, N2 = "node-1", "node-2"
SITE = (2_000_000.0, 50_000.0, 2_000_000.0)
CONFIG = {
    # The bodies and units stay where the scenario puts them: B stands beside another node's ship on purpose.
    "character.hopMeters": "0",
    "character.hopAtMeters": "0",
    "unit.contactSeconds": "0",
    "unit.idleSeconds": "3600",
    "ghostCharacter.enabled": "true",
    "ghostCharacter.pilots": "true",
}
GONE_SECONDS = 1.0
SITTING_SECONDS = 2.0


def node(bench, name: str, path: str, method: str = "GET"):
    return bench.cluster.node(name, path, method)


def on_client(api, block: int) -> dict:
    """Who sits in a seat on a client, by the client's own copy of the block. Empty for nobody; raises when the client
    doesn't have the block."""
    call = {"target": "fat_block", "entityId": block, "method": "GetObjectBuilder"}
    xml = api.call([call]).call(0)["xml"]
    pilot = re.search(r"<Pilot[ >].*?</Pilot>", xml, re.S)
    if not pilot:
        return {}
    field = lambda name: (  # noqa: E731
        m.group(1)
        if (m := re.search(rf"<{name}>(.*?)</{name}>", pilot.group(0)))
        else None
    )
    return {
        "entity": int(field("EntityId") or 0),
        "name": field("DisplayName"),
        "state": field("MovementState"),
        "model": field("CharacterModel"),
    }


SECOND_FIGURE_SECONDS = 1.0


class Rig:
    def __init__(self, bench):
        self.bench = bench
        self.arm = ""
        self.api_a = self.api_b = None
        self.ship: dict = {}
        self.station = 0
        self.timings: dict = {}

    def check(self, label: str, ok, detail="") -> bool:
        text = detail if isinstance(detail, str) else json.dumps(detail)
        return self.bench.check(f"{self.arm}: {label}", bool(ok), text[:500])

    # ---- what each side has

    def character(self) -> int:
        return _character_rows(self.bench)[A]["Character"]

    def identity(self) -> int:
        return _character_rows(self.bench)[A].get("Identity") or 0

    def seat(self, subtype: str) -> dict:
        return next(s for s in self.ship["seats"] if s["subtype"] == subtype)

    def seats(self, name: str) -> dict:
        return node(self.bench, name, f"/pilot-test-seats?grid={self.ship['grid']}")

    def row(self, name: str, block: int) -> dict:
        return next(
            (s for s in self.seats(name).get("seats") or [] if s["block"] == block), {}
        )

    def viewed(self, block: int) -> dict:
        return _try(lambda: on_client(self.api_b, block)) or {}

    def on_foot(self) -> list[dict]:
        """The characters B's client has near the ship outside of a seat, its own aside."""
        own = self.api_b.get_character().get("entityId")
        x, y, z = self.seat("LargeBlockCockpitSeat")["position"]
        return [
            row
            for row in self.api_b.get_entities(x, y, z, 40).get("entities") or []
            if "Character" in str(row.get("type")) and row.get("entityId") != own
        ]

    def pilots(self) -> dict:
        return node(self.bench, N2, "/ghost-characters")["pilots"]

    # ---- the steps

    def sit(self, block: int) -> float:
        node(self.bench, N1, f"/pilot-test-seat?client={A}&block={block}", "POST")
        return time.monotonic()

    def seen_seated(self, block: int, since: float, timeout: float = 15) -> dict:
        view = _poll(
            lambda: (v := self.viewed(block)).get("entity") and v,
            timeout,
            interval=0.1,
        )
        return {**(view or {}), "seconds": round(time.monotonic() - since, 2)}

    def seen_empty(self, block: int, since: float, timeout: float = 10) -> dict:
        empty = _poll(
            lambda: _try(lambda: not on_client(self.api_b, block)),
            timeout,
            interval=0.05,
        )
        return {"empty": bool(empty), "seconds": round(time.monotonic() - since, 2)}

    def one_pilot(self, label: str, block: int) -> None:
        """One picture of A and one body: on node-2 only the puppet, in this seat; on B's client nobody else.

        On B's client the old figure may stay for up to SECOND_FIGURE_SECONDS beside the new one: since 0.4.43 the kept
        view ends the old body only once the client has confirmed the new one. How long it stays is printed each time.
        """
        here = self.seats(N2)
        taken = [s for s in here.get("seats") or [] if s["pilot"]]
        begin, client = time.monotonic(), self.on_foot()
        gone, seconds = not client, 0.0
        if client:
            gone = _poll(lambda: not self.on_foot(), 10, interval=0.05)
            seconds = round(time.monotonic() - begin, 2)
        self.check(
            f"{label}: node-2 has one puppet, in the seat, and no second figure after {SECOND_FIGURE_SECONDS} s",
            len(taken) == 1
            and taken[0]["block"] == block
            and taken[0]["puppet"]
            and taken[0]["controller"] == 0
            and not [s for s in here["standing"] if s["identity"] == self.identity()]
            and gone
            and seconds <= SECOND_FIGURE_SECONDS,
            # The text is cut at the end.
            {
                "secondFigure": [row.get("entityId") for row in client],
                "seconds": seconds,
                "gone": bool(gone),
                "standing": here["standing"],
                "node-2": here,
            },
        )

    def look(self, block: int) -> None:
        x, y, z = next(s for s in self.ship["seats"] if s["block"] == block)["position"]
        self.api_b.character_look_at(x, y + 0.3, z)

    def move_station(self, target: str) -> None:
        unit = _unit_of(self.bench, self.station_node(), self.station)
        _move_unit(self.bench, unit, target)
        wait_until(
            lambda: _character_rows(self.bench)[B]["Node"] == target,
            75,
            f"B's body on {target}",
        )
        if target == N2:
            wait_until(
                lambda: self.seats(N2).get("ghost"),
                60,
                "node-2 has a ghost of the ship",
            )

    def station_node(self) -> str:
        return _character_rows(self.bench)[B]["Node"]

    def place_b(self, dx: float, dy: float, dz: float) -> None:
        x, y, z = SITE
        node(
            self.bench,
            self.station_node(),
            f"/teleport?client={B}&x={x + dx}&y={y + dy}&z={z + dz}",
            "POST",
        )
        time.sleep(1.5)


def setup(bench) -> Rig:
    rig = Rig(bench)
    rig.api_a = _join(bench)
    bench.record("config", bench.cluster.handover_config(CONFIG))
    rig.api_b = _start_client(bench, B, 24159, render=True, resolution="1280x720")
    bench.wait_spawned(B)
    bench.ensure_gameplay_focus(B)
    rows = wait_until(
        lambda: (r := _character_rows(bench)).get(A) and r.get(B) and r, 60, "both rows"
    )
    x, y, z = SITE
    if rows[A]["Node"] != N1:
        raise RuntimeError("A's body is not on node-1: " + json.dumps(rows[A]))
    node(bench, N1, f"/teleport?client={A}&x={x}&y={y + 8}&z={z}", "POST")
    rig.ship = node(
        bench,
        N1,
        f"/pilot-test-ship?x={x}&y={y}&z={z}&owner={rows[A].get('Identity') or 0}",
        "POST",
    )
    unit = wait_until(
        lambda: _unit_of(bench, N1, rig.ship["grid"]), 30, "the ship's unit"
    )
    bench.cluster.post(f"/registry/units/pin?unit={unit}&node={N1}")
    bench.record("ship", rig.ship)
    # B's station, 8 m in front of the seats' row (it runs along -X and faces +Z), level with the seats.
    b_node = rows[B]["Node"]
    node(bench, b_node, f"/teleport?client={B}&x={x - 5}&y={y + 2}&z={z + 8}", "POST")
    rig.station = int(
        node(
            bench,
            b_node,
            f"/trash-test-spawn?x={x - 5}&y={y}&z={z + 11}&static=true"
            f"&owner={rows[B].get('Identity') or 0}",
            "POST",
        )["grid"]
    )
    wait_until(
        lambda: (u := _unit_of(bench, b_node, rig.station))
        and _character_rows(bench)[B].get("Carrier") == u,
        75,
        "B aboard its station",
    )
    node(bench, N2, "/pilot-test-ticks?reset=true")
    # First person: B's own body covers what is in front of the camera behind it.
    rig.api_b.set_input_state(keys=["V"], mode="enqueue")
    time.sleep(1)
    wait_until(
        lambda: _try(lambda: on_client(rig.api_b, rig.ship["seats"][0]["block"]))
        is not None,
        60,
        "B's client has the ship",
    )
    return rig


def each_seat(rig: Rig, ghost: bool) -> None:
    for seat in rig.ship["seats"]:
        subtype, block = seat["subtype"], seat["block"]
        rig.look(block)
        view = rig.seen_seated(block, rig.sit(block))
        rig.timings[f"{rig.arm}-{subtype}"] = view
        expected = rig.row(N2 if ghost else N1, block)
        rig.check(
            f"{subtype}: B's client has A in the seat, seated and with its name",
            view.get("entity")
            and view["entity"] == expected.get("pilot")
            and view["state"] == "Sitting"
            and view["name"] == rig.name,
            {"client": view, "node": expected},
        )
        rig.check(
            (
                f"{subtype}: the figure is A's own body"
                if not ghost
                else f"{subtype}: the figure is a puppet, not A's body"
            ),
            (view.get("entity") == rig.character()) != ghost,
            view,
        )
        if ghost:
            rig.one_pilot(subtype, block)
        time.sleep(1)
        rig.bench.screenshot(B, f"{rig.arm}-{subtype}")


def uses(rig: Rig, block: int) -> tuple[bool, str, list]:
    """B aims at the seat and uses it. Whether an attempt really was at this seat, B's state after it, the answers."""
    x, y, z = next(s for s in rig.ship["seats"] if s["block"] == block)["position"]
    answers, state = [], None
    for dy in (-0.3, -0.7, 0.0, -1.0):
        _try(lambda: rig.api_b.character_look_at(x, y + dy, z, tolerance=1))
        time.sleep(0.3)
        answers.append(_try(lambda: rig.api_b.character_use()) or {})
        time.sleep(1)
        state = (rig.api_b.get_character() or {}).get("state")
        if state == "sitting":
            break
    aimed = any(
        a.get("used") and "Cockpit" in str((a.get("target") or {}).get("type"))
        for a in answers
    )
    return aimed, state, answers


def taken_seat(rig: Rig, block: int, other: int, ghost: bool) -> None:
    """B stands before the occupied seat and uses it; then A sits in another one and B uses the empty seat."""
    before = rig.row(N1, block)
    rig.place_b(0, 1.6, 2.6)
    aimed, state, answers = uses(rig, block)
    after = rig.row(N1, block)
    rig.bench.screenshot(B, f"{rig.arm}-taken")
    rig.check(
        "B uses the occupied seat and can't take it, A keeps it and its control",
        aimed
        and state != "sitting"
        and after.get("pilot") == before.get("pilot") == rig.character()
        and after.get("controller") == before.get("controller") != 0,
        {"b": state, "uses": answers, "before": before, "after": after},
    )
    # The same attempt at the empty seat: on one node it must work, or the refusal above shows nothing.
    rig.sit(other)
    rig.seen_empty(block, time.monotonic())
    aimed, state, answers = uses(rig, block)
    seat = rig.row(N1, block)
    if ghost:
        rig.check(
            "B uses the empty seat of a ghost: the seat stays free on its own node, whatever B's node does",
            aimed and not seat.get("pilot"),
            {"b": state, "uses": answers, "node-1": seat},
        )
    else:
        rig.check(
            "control: B's same attempt at the empty seat works",
            aimed and state == "sitting" and seat.get("pilot"),
            {"b": state, "uses": answers, "node-1": seat},
        )
        if seat.get("pilot"):
            node(rig.bench, N1, f"/pilot-test-leave?block={block}", "POST")
            time.sleep(1)
    rig.place_b(-5, 2, 8)


def leaves(rig: Rig, block: int, ghost: bool) -> None:
    rig.sit(block)
    rig.seen_seated(block, time.monotonic())
    rig.look(block)
    node(rig.bench, N1, f"/pilot-test-leave?block={block}", "POST")
    left = time.monotonic()
    empty = rig.seen_empty(block, left)
    standing = _poll(lambda: rig.on_foot(), 10, interval=0.1)
    seconds = round(time.monotonic() - left, 2)
    rig.timings[f"{rig.arm}-leave"] = {**empty, "onFootSeconds": seconds}
    rig.check(
        f"A leaves the seat: it is empty on B's client within {GONE_SECONDS:.0f} s and A is there on foot",
        empty["empty"]
        and empty["seconds"] <= GONE_SECONDS
        and len(standing or []) == 1,
        {**empty, "onFootSeconds": seconds, "onFoot": standing},
    )
    if ghost:
        here = rig.seats(N2)
        rig.check(
            "A left the seat: node-2 has one ghost of A on foot and no puppet",
            not [s for s in here["seats"] if s["pilot"]]
            and len([s for s in here["standing"] if s["ghost"]]) == 1,
            here,
        )


def dies(rig: Rig, block: int, ghost: bool) -> None:
    rig.sit(block)
    rig.seen_seated(block, time.monotonic())
    rig.look(block)
    node(rig.bench, N1, f"/pilot-test-kill?block={block}", "POST")
    empty = rig.seen_empty(block, time.monotonic())
    time.sleep(1)
    rig.bench.screenshot(B, f"{rig.arm}-died")
    figures = rig.on_foot()
    rig.timings[f"{rig.arm}-death"] = {**empty, "figures": figures}
    rig.check(
        "A dies in the seat: the seat is empty on B's client within 1.5 s, at most one figure is left",
        empty["empty"] and empty["seconds"] <= 1.5 and len(figures) <= 1,
        {**empty, "figures": figures},
    )
    if ghost:
        here = rig.seats(N2)
        rig.check(
            "A died: no puppet is left on node-2",
            not [s for s in here["seats"] if s["pilot"]],
            here,
        )
    # A comes back for what follows.
    rig.bench.wait_spawned(A)
    rig.bench.ensure_gameplay_focus(A)
    row = wait_until(
        lambda: (r := _character_rows(rig.bench).get(A) or {}).get("Character")
        and not r.get("Dead")
        and r,
        60,
        "A's new body",
    )
    x, y, z = SITE
    if row["Node"] != N1:
        raise RuntimeError("A respawned away from node-1: " + json.dumps(row))
    node(rig.bench, N1, f"/teleport?client={A}&x={x}&y={y + 8}&z={z}", "POST")
    time.sleep(3)


def block_hits(bench, name: str) -> dict:
    """What a node counted of the hits on ghosts' blocks since the last reset: sent on by the shooter's node, applied
    on the ship's node, and why any was refused."""
    status = node(bench, name, "/ghost-hits")
    # rayTests: segments of bullets in flight, rayBoxes: those that met a ghost's box.
    keys = ("rayTests", "rayBoxes", "sent", "accepted", "rejected", "failed", "applied")
    row = {k: status[k] for k in keys}
    refused = [r["rejected"] for r in status["recent"] if r.get("rejected")]
    return {**row, "refused": refused[-3:]} if refused else row


def gun_lines(bench) -> None:
    """Whether every shot at the seat of a ghost is relayed: ten new pairs of guns, one at the pilot's chest and one at
    the seat, three bursts each. Per burst: the bullets node-2 saw in flight, the hits it sent on, those node-1 applied,
    the damage of the seat's block."""
    rig = setup(bench)
    rig.arm = "gun lines"
    rig.move_station(N2)
    block = rig.seat("OpenCockpitLarge")["block"]
    rig.sit(block)
    rig.seen_seated(block, time.monotonic())
    x, y, z = rig.seat("OpenCockpitLarge")["position"]
    owner = _character_rows(bench)[B].get("Identity") or 0
    rows = []
    for number in range(10):
        guns = {
            target: node(
                bench,
                N2,
                f"/ghost-hit-test-gun?x={x}&y={y + dy}&z={z + dz}&kind=fixed&owner={owner}",
                "POST",
            )["grid"]
            for target, dy, dz in (("chest", 0.4, 20), ("seat", -0.8, 26))
        }
        time.sleep(1.5)
        for target in ("chest", "seat", "seat", "seat"):
            node(bench, N1, f"/pilot-test-repair?block={block}", "POST")
            time.sleep(0.3)
            for name in (N1, N2):
                node(bench, name, "/ghost-hits?reset=true")
            before = rig.row(N1, block)["integrity"]
            fire = f"/ghost-hit-test-fire?grid={guns[target]}"
            node(bench, N2, f"{fire}&on=true", "POST")
            time.sleep(0.4)
            state = node(bench, N2, f"{fire}&on=false", "POST")["state"][0]
            time.sleep(1.2)
            row = {
                "pair": number,
                "at": target,
                "damage": round(before - rig.row(N1, block)["integrity"]),
                "gun": {k: state[k] for k in ("working", "shooting", "owner")},
                "gunHere": not node(
                    bench, N2, f"/ghost-hit-test-state?grid={guns[target]}"
                ).get("ghost"),
                "node-2": block_hits(bench, N2),
                "applied": block_hits(bench, N1)["applied"],
            }
            rows.append(row)
            print(f"  gun: {json.dumps(row)}", flush=True)
        for target, gun in guns.items():
            node(
                bench,
                N2,
                f"/ghost-hit-test-move?grid={gun}&dx=0&dy={60 + 5 * number}&dz=0",
                "POST",
            )
    bench.record("gun-lines", rows)
    rig.check(
        "every hit node-2 saw on the ghost was applied on node-1 and cost the seat's block",
        all(
            r["node-2"]["sent"] == r["node-2"]["accepted"] == r["applied"]
            and (r["applied"] > 0) == (r["damage"] > 0)
            for r in rows
        ),
        [r for r in rows if r["node-2"]["sent"] != r["applied"]][:3],
    )
    rig.check(
        "every burst in which the gun fired hit the ghost",
        all(r["node-2"]["sent"] > 0 for r in rows if r["node-2"]["rayTests"] > 0),
        [r for r in rows if not r["node-2"]["sent"]][:3],
    )
    silent = [r for r in rows if r["node-2"]["rayTests"] == 0]
    print(f"  gun: bursts without a bullet: {len(silent)} of {len(rows)}", flush=True)
    bench.exercised(ship=rig.ship["grid"], arms=["gun lines"])


def guns_home(bench) -> None:
    """The "one node" half of the row with ten new pairs of guns before and ten after what the row does ahead of its
    own shots there (seats, a taken seat, leaving, a death in the seat). Station, ship, pilot and guns are on node-1,
    so nothing is relayed. Per burst: rounds fired, what the gun has ahead, ghost or not, the damage of the seat.
    """
    rig = setup(bench)
    rig.name = rig.api_a.get_character().get("displayName") or f"Bench-{A % 10000}"
    rig.arm = "guns at home"
    rig.move_station(N1)
    block = rig.seat("OpenCockpitLarge")["block"]
    fighter = rig.seat("LargeBlockCockpitSeat")["block"]
    x, y, z = rig.seat("OpenCockpitLarge")["position"]
    rows = []

    def ghost(name: str, grid) -> bool | None:
        state = node(bench, name, f"/ghost-hit-test-state?grid={grid}")
        return state["ghost"] if state["present"] else None

    def pairs(phase: str) -> None:
        rig.sit(block)
        rig.seen_seated(block, time.monotonic())
        owner = _character_rows(bench)[B].get("Identity") or 0
        for number in range(10):
            guns = {
                target: node(
                    bench,
                    N1,
                    f"/ghost-hit-test-gun?x={x}&y={y + dy}&z={z + dz}&kind=fixed&owner={owner}"
                    + os.environ.get("CLUSTER_TEST_GUN_START", ""),
                    "POST",
                )["grid"]
                for target, dy, dz in (("chest", 0.4, 20), ("seat", -0.8, 26))
            }
            time.sleep(1.5)
            for target in ("chest", "seat", "seat", "seat"):
                node(bench, N1, f"/pilot-test-repair?block={block}", "POST")
                time.sleep(0.3)
                before = rig.row(N1, block)
                fire = f"/ghost-hit-test-fire?grid={guns[target]}"
                on = node(bench, N1, f"{fire}&on=true", "POST")["state"][0]
                time.sleep(0.4)
                answer = node(bench, N1, f"{fire}&on=false", "POST")
                off = answer["state"][0]
                time.sleep(1.2)
                after = rig.row(N1, block)
                row = {
                    "phase": phase,
                    "pair": number,
                    "at": target,
                    "fired": any(on[k] != off[k] for k in ("rounds", "magazines")),
                    "rounds": [on["rounds"], off["rounds"]],
                    "lateStart": on["lateStart"],
                    "damage": round(before["integrity"] - after["integrity"]),
                    "seated": after.get("pilot") == before.get("pilot"),
                    "gun": {
                        k: [on[k], off[k]]
                        for k in ("working", "shooting", "status", "owner")
                    },
                    "ahead": on["ahead"],
                    "inFlight": answer["projectiles"],
                    "ghost": {
                        what: [ghost(N1, grid), ghost(N2, grid)]
                        for what, grid in (
                            ("gun", guns[target]),
                            ("ship", rig.ship["grid"]),
                            ("station", rig.station),
                        )
                    },
                }
                rows.append(row)
                print(f"  gun: {json.dumps(row)}", flush=True)
                if target == "chest":
                    node(
                        bench,
                        N1,
                        f"/test-position?entity={guns[target]}&relativeTo={guns[target]}&y=60",
                        "POST",
                    )
            for gun in guns.values():
                node(
                    bench,
                    N1,
                    f"/ghost-hit-test-move?grid={gun}&dx=0&dy={60 + 5 * number}&dz=0",
                    "POST",
                )

    pairs("before")
    each_seat(rig, False)
    rig.sit(block)
    rig.seen_seated(block, time.monotonic())
    taken_seat(rig, block, fighter, False)
    leaves(rig, block, False)
    dies(rig, block, False)
    pairs("after")
    bench.record("guns-home", rows)
    for phase in ("before", "after"):
        seat = [r for r in rows if r["phase"] == phase and r["at"] == "seat"]
        silent = [r for r in seat if not r["fired"]]
        rig.check(
            f"{phase} the death: every gun at the seat fired, and every burst cost the seat",
            all(r["fired"] and r["damage"] > 0 for r in seat),
            {
                "bursts": len(seat),
                "silent": len(silent),
                "firedWithoutDamage": len(
                    [r for r in seat if r["fired"] and r["damage"] <= 0]
                ),
                "first": [r for r in seat if not r["fired"] or r["damage"] <= 0][:2],
            },
        )
    bench.exercised(ship=rig.ship["grid"], arms=["guns at home"])


def shot(rig: Rig, block: int, viewer: str) -> None:
    """Guns of B's node fire at the pilot's chest in the open cockpit, then at the seat's block below it until the
    block no longer works. Then the game puts the pilot out of the seat, alive, wherever the gun stands.
    """
    bench = rig.bench
    rig.sit(block)
    rig.seen_seated(block, time.monotonic())
    x, y, z = rig.seat("OpenCockpitLarge")["position"]
    node(bench, N2, "/ghost-characters?reset=true")
    for name in (N1, N2):
        node(bench, name, "/ghost-hits?reset=true")
    owner = _character_rows(bench)[B].get("Identity") or 0
    before = rig.row(N1, block)
    # On one node A's body from the death before still lies there; across nodes it is missing.
    lying = {figure["entityId"] for figure in rig.on_foot()}
    guns = {
        target: node(
            bench,
            viewer,
            f"/ghost-hit-test-gun?x={x}&y={y + dy}&z={z + dz}&kind=fixed&owner={owner}",
            "POST",
        )["grid"]
        for target, dy, dz in (("chest", 0.4, 20), ("seat", -0.8, 26))
    }
    time.sleep(1.5)
    bursts = []
    for target in ("chest", *["seat"] * 8):
        fire = f"/ghost-hit-test-fire?grid={guns[target]}"
        on = node(bench, viewer, f"{fire}&on=true", "POST")["state"][0]
        # Each gun waits its own 0 to 29 ticks after a start, so 0.4 s of fire need that much more of the trigger.
        time.sleep(0.4 + on["lateStart"] / 60)
        off = node(bench, viewer, f"{fire}&on=false", "POST")["state"][0]
        time.sleep(1.5)
        if target == "chest":
            # Out of the line of the gun behind it.
            node(
                bench,
                viewer,
                f"/test-position?entity={guns[target]}&relativeTo={guns[target]}&y=60",
                "POST",
            )
        after = rig.row(N1, block)
        bursts.append(
            {
                "at": target,
                "lateStart": on["lateStart"],
                "rounds": on["rounds"] - off["rounds"],
                "integrity": round(after.get("integrity") or 0),
                "functional": bool(after.get("functional")),
                "seated": after.get("pilot") == before["pilot"],
            }
        )
        if not bursts[-1]["functional"]:
            break
    row = _character_rows(bench)[A]
    result = {
        "integrityBefore": round(before["integrity"]),
        "bursts": bursts,
        "aliveSameBody": row["Character"] == before["pilot"] and not row.get("Dead"),
        "health": (rig.api_a.get_character() or {}).get("health"),
        "blockHits": {name: block_hits(bench, name) for name in (N1, N2)},
        "puppetDamageCalls": node(bench, N2, "/ghost-characters")["damage"],
        "node-2": [s["pilot"] for s in rig.seats(N2).get("seats") or [] if s["puppet"]],
        "onFoot": len([f for f in rig.on_foot() if f["entityId"] not in lying]),
    }
    rig.timings[f"{rig.arm}-shot"] = result
    print(f"  {rig.arm} shot at the pilot: {json.dumps(result)}", flush=True)
    bench.record(f"{rig.arm}-shot", result)
    node(bench, N1, f"/pilot-test-repair?block={block}", "POST")
    rig.check(
        "guns at the pilot and its seat: the pilot sits exactly as long as the seat works, and lives",
        bursts[-1]["at"] == "seat"
        and not bursts[-1]["functional"]
        and all(b["seated"] == b["functional"] for b in bursts)
        and result["aliveSameBody"]
        and result["puppetDamageCalls"] == 0
        and not result["node-2"]
        and result["onFoot"] == 1,
        result,
    )


def rebuilt(rig: Rig, block: int) -> None:
    rig.sit(block)
    rig.seen_seated(block, time.monotonic())
    puppet = rig.row(N2, block).get("pilot")
    built = rig.pilots()["built"]
    started = time.monotonic()
    node(
        rig.bench,
        N2,
        f"/ghost-watch?source={N1}&grid={rig.ship['grid']}&detail=full",
        "POST",
    )
    again = _poll(lambda: rig.pilots()["built"] > built, 15, interval=0.05)
    view = _poll(
        lambda: (v := rig.viewed(block)).get("entity") not in (None, 0, puppet) and v,
        20,
        interval=0.1,
    )
    seconds = round(time.monotonic() - started, 2)
    rig.timings["rebuild"] = {"seconds": seconds, "view": view, "rebuilt": bool(again)}
    rig.check(
        "the ghost is built again with A seated: B's client has A in the seat of the new one",
        again and view and view["state"] == "Sitting",
        rig.timings["rebuild"],
    )
    rig.one_pilot("rebuilt", block)
    rows = _character_rows(rig.bench)[A]
    rig.check(
        "the ghost was built again: A's body still sits on node-1",
        rig.row(N1, block).get("pilot") == rig.character() and rows["Node"] == N1,
        rows,
    )


def switched_off(rig: Rig, block: int) -> None:
    rig.sit(block)
    rig.seen_seated(block, time.monotonic())
    rig.bench.cluster.handover_config({"ghostCharacter.pilots": "false"})
    empty = rig.seen_empty(block, time.monotonic())
    time.sleep(3)
    still = rig.viewed(block)
    rig.look(block)
    rig.bench.screenshot(B, f"{rig.arm}-pilots-off")
    rig.check(
        "red arm, ghostCharacter.pilots=false: the seat is empty on B's client while A sits on node-1",
        empty["empty"]
        and not still
        and not rig.on_foot()
        and rig.row(N1, block).get("pilot") == rig.character(),
        {**empty, "client": still, "onFoot": rig.on_foot()},
    )
    rig.bench.cluster.handover_config({"ghostCharacter.pilots": "true"})
    view = rig.seen_seated(block, time.monotonic())
    rig.check(
        "switched on again: A is back in the seat",
        view.get("state") == "Sitting",
        view,
    )


def longest(rows: list[dict], missing) -> float:
    """The longest stretch of samples that are all missing, up to the next sample that is not."""
    most, start = 0.0, None
    for row in rows:
        if missing(row):
            start = row["t"] if start is None else start
        if start is not None:
            most = max(most, row["t"] - start)
        if not missing(row):
            start = None
    return round(most, 2)


def takeover(
    rig: Rig, block: int, source: str, target: str, puppet: bool = True
) -> None:
    """The ship and A go from source to target; B is on node-2 all along."""
    bench = rig.bench
    unit = _unit_of(bench, source, rig.ship["grid"])
    character = rig.character()
    controller = rig.row(source, block).get("controller")
    bench.cluster.post(f"/registry/units/pin?unit={unit}&node={target}")
    asked = time.monotonic()
    rows, done = [], None
    while time.monotonic() - asked < 60 and (
        done is None or time.monotonic() - done < 6
    ):
        rows.append(
            {
                "t": round(time.monotonic() - asked, 2),
                "seat": _try(lambda: on_client(rig.api_b, block)),
                "onFoot": len(_try(rig.on_foot, None) or []),
            }
        )
        here = _try(lambda: rig.seats(target), None) or {}
        if done is None and here.get("present") and not here.get("ghost"):
            done = time.monotonic()
    bench.record(f"{rig.arm}-takeover-{target}", rows)
    here, there = rig.row(target, block), rig.seats(source)
    a = _character_rows(bench)[A]
    rig.timings[f"takeover-{target}"] = {
        # The client's ship was gone (None) or there with an empty seat ({}).
        "longestWithoutShip": longest(rows, lambda row: row["seat"] is None),
        "longestEmptySeat": longest(rows, lambda row: row["seat"] == {}),
        "extraFigures": max(row["onFoot"] for row in rows),
    }
    print(f"  to {target}: {json.dumps(rig.timings[f'takeover-{target}'])}", flush=True)
    if puppet:
        rig.check(
            f"to {target}: the seat is never empty for more than 1.5 s on B's client",
            max(
                rig.timings[f"takeover-{target}"][key]
                for key in ("longestWithoutShip", "longestEmptySeat")
            )
            <= 1.5,
            rig.timings[f"takeover-{target}"],
        )
    rig.check(
        f"{target} takes the ship over: A's own body is in the seat there and has the control",
        done
        and here.get("pilot") == character
        and not here.get("puppet")
        and here.get("controller") == controller != 0
        and a["Node"] == target
        and a["Character"] == character,
        {"seat": here, "row": a, "controllerBefore": controller},
    )
    state = _poll(
        lambda: (rig.api_a.get_character() or {}).get("state") == "sitting",
        20,
        interval=0.5,
    )
    rig.check(f"{target} took the ship: A's client still sits", state)
    view = _poll(lambda: (v := rig.viewed(block)).get("state") == "Sitting" and v, 15)
    if target == N2:
        rig.check(
            "node-2 took the ship: B's client has A's own body in the seat, nobody beside it",
            view and view["entity"] == character and not rig.on_foot(),
            {"client": view, "onFoot": rig.on_foot()},
        )
        rig.check(
            "node-2 took the ship: no puppet is left there",
            not [s for s in rig.pilots()["seats"] if s["entity"]],
            rig.pilots(),
        )
    elif not puppet:
        rig.check(
            "node-1 took the ship back: the seat is empty on B's client", not view
        )
    else:
        rig.check(
            "node-1 took the ship back: B's client has a puppet in the seat",
            view and view["entity"] not in (0, character),
            view,
        )
        rig.one_pilot("taken back", block)
    copies = [
        s
        for s in [*(there.get("seats") or []), *(there.get("standing") or [])]
        if (s.get("pilot") or s.get("entity")) == character
    ]
    rig.check(f"{source} kept no copy of A's body", not copies, copies)


def hops(rig: Rig, block: int) -> None:
    """A gets up and goes over to node-2 at once (its body moves alone, to B's station), then back into the seat."""
    bench = rig.bench
    rig.sit(block)
    rig.seen_seated(block, time.monotonic())
    character = rig.character()
    bench.cluster.handover_config(
        {"character.hopMeters": None, "character.hopAtMeters": None}
    )
    x, y, z = SITE

    def go(source: str, target: str, dy: float, dz: float) -> bool:
        def there():
            row = _character_rows(bench).get(A) or {}
            return row.get("Node") == target and not row.get("Transit")

        node(
            bench,
            source,
            f"/teleport?client={A}&x={x - 5}&y={y + dy}&z={z + dz}",
            "POST",
        )
        return bool(_poll(there, 45, interval=0.2))

    try:
        node(bench, N1, f"/pilot-test-leave?block={block}", "POST")
        over = go(N1, N2, 2, 11)
        time.sleep(3)
        here = rig.seats(N2)
        figures = rig.on_foot()
        rig.check(
            "A gets up and moves to node-2: its own body is there once, no puppet, no ghost of it",
            over
            and not [s for s in here["seats"] if s["pilot"]]
            and [
                s["entity"] for s in here["standing"] if s["identity"] == rig.identity()
            ]
            == [character]
            and [f["entityId"] for f in figures] == [character]
            and not rig.viewed(block),
            {"over": over, "node-2": here, "client": figures},
        )
        back = go(N2, N1, 5, 0)
        time.sleep(1)
    finally:
        bench.cluster.handover_config(
            {
                key: CONFIG[key]
                for key in ("character.hopMeters", "character.hopAtMeters")
            }
        )
    view = rig.seen_seated(block, rig.sit(block))
    rig.check(
        "A moves back to node-1 and sits down: B's client has a puppet in the seat again",
        back and view.get("state") == "Sitting" and view["entity"] != character,
        {"back": back, "client": view},
    )
    rig.one_pilot("back from node-2", block)


def logs_off(rig: Rig, block: int) -> None:
    """A's client goes away while A sits, and joins again."""
    bench = rig.bench
    rig.sit(block)
    rig.seen_seated(block, time.monotonic())
    character = rig.character()
    bench.kill_client(A)
    samples, left = [], time.monotonic()
    while time.monotonic() - left < 40:
        here = rig.seats(N2)
        samples.append(
            {
                "t": round(time.monotonic() - left, 1),
                "puppets": len([s for s in here["seats"] if s["pilot"]]),
                "standing": len(
                    [s for s in here["standing"] if s["identity"] == rig.identity()]
                ),
                "client": bool(rig.viewed(block)),
                "onFoot": len(rig.on_foot()),
                "body": rig.row(N1, block).get("pilot"),
            }
        )
        time.sleep(1)
    bench.record(f"{rig.arm}-logoff", samples)
    print(f"  logged off: {json.dumps([samples[0], samples[-1]])}", flush=True)
    rig.check(
        "A logs off in the seat: its body keeps the seat on node-1, node-2 never has two figures or a loose one",
        all(
            s["puppets"] <= 1
            and s["standing"] == 0
            and s["onFoot"] == 0
            and s["body"] == character
            for s in samples
        ),
        samples[-1],
    )
    rig.check(
        "A logged off in the seat: its body is still seen there after 40 s",
        samples[-1]["puppets"] == 1 and samples[-1]["client"],
        [s for s in samples if s["puppets"] != 1 or not s["client"]][:6],
    )
    rig.api_a = bench.start_client(A)
    bench.wait_spawned(A)
    bench.ensure_gameplay_focus(A)
    seated = _poll(
        lambda: rig.row(N1, block).get("pilot") == character
        and rig.row(N1, block).get("controller"),
        30,
    )
    view = _poll(lambda: (v := rig.viewed(block)).get("state") == "Sitting" and v, 30)
    rig.check(
        "A joins again: it sits in its seat with the control, and B's client has a puppet there",
        seated and view and view["entity"] != character,
        {"node-1": rig.row(N1, block), "client": view},
    )
    rig.one_pilot("joined again", block)


def npc(rig: Rig) -> None:
    """An NPC sits on a station of node-1 near the ship; node-2 shows it, then takes the station over."""
    bench = rig.bench
    x, y, z = SITE
    made = node(
        bench,
        N1,
        f"/ghost-character-test-seat?x={x + 20}&y={y}&z={z}&npc=true",
        "POST",
    )
    block, pilot = made["block"], made["pilot"]
    unit = wait_until(lambda: _unit_of(bench, N1, made["grid"]), 30, "the NPC's unit")
    bench.cluster.post(f"/registry/units/pin?unit={unit}&node={N1}")

    def seats(name: str) -> dict:
        return node(bench, name, f"/pilot-test-seats?grid={made['grid']}")

    view = rig.seen_seated(block, time.monotonic(), 30)
    first, seen = view.get("state"), time.monotonic()
    # The client can get the figure a moment before its movement state; "Standing" is left out of the builder.
    sitting = _poll(
        lambda: (v := rig.viewed(block)).get("state") == "Sitting" and v,
        SITTING_SECONDS,
        0.05,
    )
    took = round(time.monotonic() - seen, 2)
    view = {**view, **(sitting or {}), "firstState": first, "sittingAfter": took}
    bench.record(f"{rig.arm}-npc-sitting", view)
    print(f"NPC figure: first state {first}, Sitting after {took} s", flush=True)
    here = seats(N2)
    rig.check(
        "an NPC in a seat of node-1: B's client has a puppet of it there",
        view.get("state") == "Sitting"
        and view["entity"] != pilot
        and here["seats"][0]["puppet"]
        and here["seats"][0]["controller"] == 0,
        {"client": view, "node-2": here},
    )
    bench.cluster.post(f"/registry/units/pin?unit={unit}&node={N2}")
    taken = _poll(
        lambda: (s := seats(N2)).get("present") and not s["ghost"] and s, 45, 0.2
    )
    own = _poll(lambda: (v := rig.viewed(block)).get("entity") == pilot and v, 15, 0.2)
    rig.check(
        "node-2 takes the NPC's station over: its own body is in the seat, one figure, none loose",
        taken
        and own
        and [s["pilot"] for s in taken["seats"]] == [pilot]
        and not taken["seats"][0]["puppet"]
        and not [s for s in seats(N2)["standing"] if s["entity"] == pilot]
        and not rig.on_foot(),
        {"node-2": taken, "client": own, "onFoot": rig.on_foot()},
    )


def crowd(bench) -> None:
    """30 NPCs in the seats of a platform of node-1: what they cost node-2, which shows it to B, against empty seats."""
    count, seconds = 30, 15
    rig = setup(bench)
    rig.arm = "crowd"
    rig.move_station(N2)
    x, y, z = SITE
    made = node(
        bench,
        N1,
        f"/pilot-test-crowd?x={x}&y={y}&z={z - 30}&count={count}",
        "POST",
    )
    grid = made["grid"]
    unit = wait_until(lambda: _unit_of(bench, N1, grid), 30, "the platform's unit")
    bench.cluster.post(f"/registry/units/pin?unit={unit}&node={N1}")

    def here() -> dict:
        return node(bench, N2, f"/pilot-test-seats?grid={grid}")

    def seated() -> int:
        return len([s for s in here().get("seats") or [] if s["pilot"]])

    def switch(on: bool) -> bool:
        bench.cluster.handover_config({"ghostCharacter.pilots": str(on).lower()})
        done = _poll(lambda: seated() == (count if on else 0), 40, 0.25)
        time.sleep(8)
        return bool(done)

    def window(label: str) -> dict:
        lines = len(_lines(bench, N2, r"."))
        ours = len(_lines(bench, N2, r"ghost: characters"))
        for name in (N1, N2):
            node(bench, name, "/ghost-bench-sample?grids=&reset=true")
        node(bench, N2, "/pilot-test-ticks?reset=true")
        node(bench, N2, "/pilot-test-phases?reset=true")
        time.sleep(seconds)
        phases = node(bench, N2, "/pilot-test-phases")
        ticks = node(bench, N2, "/pilot-test-ticks")
        row = {
            "label": label,
            "pilotUsPerFrame": round(ticks["pilotUs"] / max(1, ticks["frames"]), 1),
            "pilotFrames": ticks["frames"],
            "maxPilotUs": round(ticks["maxPilotUs"]),
            "logLines": len(_lines(bench, N2, r".")) - lines,
            "characterLines": len(_lines(bench, N2, r"ghost: characters")) - ours,
        }
        for name in (N1, N2):
            sample = node(bench, name, "/ghost-bench-sample?grids=")
            row[name] = {
                "busyUsPerFrame": round(sample["busyUs"] / max(1, sample["frames"]), 1),
                "replicationUsPerFrame": round(
                    sample["replicationUs"] / max(1, sample["frames"]), 1
                ),
                "simSpeed": round(sample["frames"] / sample["seconds"] / 60, 3),
                "heapMB": sample["heapBytes"] // 1_000_000,
            }
        print(f"  {json.dumps(row)}", flush=True)
        frames = max(1, ticks["frames"])
        row["phases"] = {k: round(v["us"] / frames, 1) for k, v in phases.items()}
        row["calls"] = {k: round(v["calls"] / frames, 2) for k, v in phases.items()}
        return row

    wait_until(lambda: here().get("ghost"), 60, "node-2 has a ghost of the platform")
    all_seated = _poll(lambda: seated() == count, 40, 0.25)
    rig.check(f"node-2 has {count} puppets in the seats", all_seated, str(seated()))
    rows = []
    for label, on in (("off", False), ("on", True)) * 6:
        rig.check(f"the seats follow the switch: {label}", switch(on), str(seated()))
        rows.append(window(label))
    # The same state later on: what grows with time shows here.
    for _ in range(3):
        time.sleep(30)
        rows.append(window("on, later"))
    status = rig.pilots()
    ours = len(_lines(bench, N2, r"ghost: characters"))
    for _ in range(10):
        built = rig.pilots()["built"]
        node(bench, N2, f"/ghost-watch?source={N1}&grid={grid}&detail=full", "POST")
        _poll(lambda: rig.pilots()["built"] >= built + count, 20, 0.1)
    back = _poll(lambda: seated() == count, 20, 0.25)
    rebuilt = {
        "characterLines": len(_lines(bench, N2, r"ghost: characters")) - ours,
        "before": {k: v for k, v in status.items() if k != "seats"},
        "after": {k: v for k, v in rig.pilots().items() if k != "seats"},
    }
    rows.append(window("on, after 10 rebuilds"))
    bench.record("crowd", {"windows": rows, "rebuilt": rebuilt})
    print("  rebuilt: " + json.dumps(rebuilt), flush=True)

    # The host's other tests are in the whole frame's time, so the seat step is judged by itself.
    rig.check(
        "the timer of the seat step ran in every window",
        all(r["pilotFrames"] > 60 * seconds / 2 for r in rows),
        [r["pilotFrames"] for r in rows],
    )
    steps = [r["pilotUsPerFrame"] for r in rows if r["label"].startswith("on")]

    # Off and on alternate, so what the host's other tests add is in both; the later windows are not compared.
    def middle(label: str, value) -> float:
        return round(
            statistics.median(value(r) for r in rows if r["label"] == label), 1
        )

    busy = {on: middle(on, lambda r: r[N2]["busyUsPerFrame"]) for on in ("off", "on")}
    busy["perPuppet"] = round((busy["on"] - busy["off"]) / count, 1)
    names = sorted({name for r in rows for name in r["phases"]})
    phases = {
        name: [middle(on, lambda r: r["phases"].get(name, 0)) for on in ("off", "on")]
        + [middle("on", lambda r: r["calls"].get(name, 0))]
        for name in names
    }
    phases["replication"] = [
        middle(on, lambda r: r[N2]["replicationUsPerFrame"]) for on in ("off", "on")
    ]
    print("  phases [off us, on us, calls on]: " + json.dumps(phases), flush=True)
    rig.check(
        f"the seat step for {count} pilots: at most 1 ms a frame on average, no frame above 10 ms, no growth",
        max(steps) <= 1000
        and max(r["maxPilotUs"] for r in rows) <= 10_000
        and max(steps[-2:]) <= max(steps[:3]) * 1.5 + 20,
        {"average": steps, "worst": [r["maxPilotUs"] for r in rows]},
    )
    rig.check(
        f"{count} puppets add at most 1 ms to node-2's frame, by the medians of the alternating windows",
        busy["on"] - busy["off"] <= 1000,
        busy,
    )
    rig.check(
        "no log flood: at most 5 lines of the ghost characters in a window, 20 for 10 rebuilds",
        max(r["characterLines"] for r in rows) <= 5 and rebuilt["characterLines"] <= 20,
        {"windows": [r["characterLines"] for r in rows], "rebuilt": rebuilt},
    )
    after = rebuilt["after"]
    rig.check(
        "after 10 rebuilds every seat has one puppet, nothing failed, nobody stands around",
        back
        and after["built"] - after["closed"] == count
        and not any(
            after[key] for key in ("attachFailures", "attachTimeouts", "errors")
        )
        and not [
            s
            for s in node(bench, N2, f"/pilot-test-seats?grid={grid}")["standing"]
            if s["ghost"] and s["identity"] != rig.identity()
        ],
        after,
    )
    bench.exercised(ship=grid, arms=["crowd"])


def off_from_the_start(bench) -> None:
    """ghostCharacter.pilots=false before anybody sat down: the seat part does nothing at all."""
    CONFIG["ghostCharacter.pilots"] = "false"
    rig = setup(bench)
    rig.arm = "pilots off"
    rig.move_station(N2)
    fighter = rig.seat("LargeBlockCockpitSeat")["block"]
    for seat in rig.ship["seats"]:
        rig.sit(seat["block"])
        time.sleep(4)
        here = rig.seats(N2)
        rig.check(
            f"{seat['subtype']}: the ghost's seats are empty on node-2 and B's client, A sits on node-1",
            not [s for s in here["seats"] if s["pilot"]]
            and not here["standing"][1:]
            and not rig.viewed(seat["block"])
            and not rig.on_foot()
            and rig.row(N1, seat["block"]).get("pilot") == rig.character(),
            here,
        )
    rig.sit(fighter)
    takeover(rig, fighter, N1, N2)
    takeover(rig, fighter, N2, N1, puppet=False)
    status = rig.pilots()
    rig.check(
        "no puppet was ever built or closed",
        not any(status.values()),
        status,
    )
    bench.record("timings", rig.timings)
    bench.exercised(ship=rig.ship["grid"], arms=["pilots off"])


def run(bench) -> None:
    rig = setup(bench)
    rig.name = rig.api_a.get_character().get("displayName") or f"Bench-{A % 10000}"
    open_seat = rig.seat("OpenCockpitLarge")["block"]
    fighter = rig.seat("LargeBlockCockpitSeat")["block"]
    try:
        for arm, home in (("one node", N1), ("two nodes", N2)):
            rig.arm = arm
            rig.move_station(home)
            ghost = home == N2
            each_seat(rig, ghost)
            rig.sit(open_seat)
            rig.seen_seated(open_seat, time.monotonic())
            taken_seat(rig, open_seat, fighter, ghost)
            leaves(rig, open_seat, ghost)
            if ghost:
                rebuilt(rig, fighter)
                switched_off(rig, fighter)
                takeover(rig, fighter, N1, N2)
                takeover(rig, fighter, N2, N1)
                hops(rig, open_seat)
                logs_off(rig, fighter)
                npc(rig)
            dies(rig, open_seat, ghost)
            shot(rig, open_seat, home)
            if ghost:
                rig.check(
                    "A's body was never taken for two",
                    not [
                        line
                        for name in ("gateway", N1, N2)
                        for line in _lines(
                            bench,
                            name,
                            r"duplicate_character|two living copies|characters: .*failed",
                        )
                    ],
                )
                ticks = node(bench, N2, "/pilot-test-ticks")
                rig.check(
                    "a puppet that stands before it sits has no body: nothing can hit it or be pushed by it",
                    ticks["standingFrames"] > 0 and ticks["solidFrames"] == 0,
                    ticks,
                )
                status = rig.pilots()
                rig.check(
                    "no puppet failed or timed out",
                    not any(
                        status[key]
                        for key in ("attachFailures", "attachTimeouts", "errors")
                    ),
                    status,
                )
    finally:
        bench.record("timings", rig.timings)
        print("  timings: " + json.dumps(rig.timings), flush=True)
        bench.record(
            "final-status", _try(lambda: node(bench, N2, "/ghost-characters")) or {}
        )
    bench.exercised(ship=rig.ship["grid"], arms=["one node", "two nodes"])


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-ghost-pilot")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    scenario = run
    if "--off" in sys.argv[1:]:
        scenario = off_from_the_start
    elif "--crowd" in sys.argv[1:]:
        scenario = crowd
    elif "--guns" in sys.argv[1:]:
        scenario = gun_lines
    elif "--guns-home" in sys.argv[1:]:
        scenario = guns_home
    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-GHOST-PILOT",
        "SE-3032: the pilot in a ghost's seat, seen from another node",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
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
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
