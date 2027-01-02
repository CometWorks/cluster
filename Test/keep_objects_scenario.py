"""SE-3072: a client keeps the safe zones, floating objects and bags around it when its node changes.

    python Test/keep_objects_scenario.py [--legs ship,zone,...]   (Test/'s venv, host.env)

WA + node-1 + node-2 and two clients, as keep_view_scenario.py. Client A sits in a ship with ore and bags beside it, or
stands on a station inside its safe zone; client B stands on a ship at rest on node-2. A placement pin moves the units.

  ship       the ship goes to node-2 and back with five pieces of ore, two bags and a loot bag
  refused    node-2 never gets the final state: node-1 resumes the ship, which goes to node-2 later
  zone       the station with the zone goes there and back while both clients stay where they are
  inside     A stands on the station, inside the zone, and goes with it there and back
  changes    while A is on its way, one piece of ore is picked up on the new node, one is moved and one gets more
  waits      A waits for the new node longer than usual on the station, and nothing changes meanwhile
  resized    while A is on its way with the station, the zone gets another radius
  switched   the same, and the zone is switched off; then on again
  many       the ship alone and then with 200 pieces of ore: how long both nodes and the clients pause
  off        flip.carryLoose off: the ore and the bags stay on node-1, as before SE-3072
  crossing   the ship goes to node-2 while the ship at rest comes to node-1, with ore between the two
  overlap    a station of node-2 stands in the ship: node-2 answers "overlap" until it is moved away
  turned     the same, and node-2 finds the overlap only at the start: node-1 takes the ship and the objects back
  swapped    the same, and node-2's station is sent to node-1 while the ship is stopped there: node-1 holds it back
             until the ship is settled (SE-3105)
  buried     the ore, then the bags, are inside a station of node-2 when they are built there
  rock       ore and bags are inside rock that only node-2 has yet; the game itself removes ore from rock
  crash      node-1 is killed after it stopped the ship and saved it, before node-2 has the state (ends A's session)
  crashed    node-2 is killed 5 s after it took the ship over

A leg passes when nothing that is still there left a client's scene or became another entity, the clients show every
object as its node has it, and each object is on one node, once. A client that stays doesn't keep the loose objects that
leave its node with the ship. Prints an OBJECTS line per leg, then PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import threading
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from character_units_scenario import CONFIG
from flip_scenario import entity, fault, flips, station, wait_up
from keep_view_scenario import A, B, N1, N2, PROBE, Probe, Rig
from scenarios_core import _character
from scenarios_wa import _session as _session_of
from scenarios_wa_ops import _poll

LEGS = (
    "ship",
    "refused",
    "zone",
    "inside",
    "seated",
    "changes",
    "waits",
    "resized",
    "switched",
    "many",
    "off",
    "crossing",
    "overlap",
    "turned",
    "swapped",
    "buried",
    "rock",
    "crash",
    "crashed",
)
TITLE = "SE-3072: a client keeps zones, floating objects and bags when its node changes"


def near(a: list, b: list, meters: float) -> bool:
    return math.dist(a, b) <= meters


class Objects:
    """What a client's probe wrote about zones, floating objects and bags."""

    def __init__(self, probe: Probe, since: float):
        # The file may still have the lines of an earlier run on this host.
        self.probe, self.since = probe, since

    def events(self) -> list[dict]:
        return [row for row in self.probe.events() if row["t"] >= self.since]

    def now(self) -> dict[int, dict]:
        there: dict[int, dict] = {}
        for row in self.events():
            if row["e"] in ("object+", "object"):
                there[row["id"]] = there.get(row["id"], {}) | row
            elif row["e"] == "object-":
                there.pop(row["id"], None)
        return there

    def lost(self, begin: float, end: float, watched: dict[int, str]) -> dict:
        """{name: ms it was away, -1: it never came back} between two times (Unix ms)."""
        gone: dict[int, float] = {}
        result: dict[str, int] = {}
        for row in self.probe.events():
            if row.get("id") not in watched or not begin <= row["t"] <= end:
                continue
            if row["e"] == "object-":
                gone[row["id"]] = row["t"]
            elif row["e"] == "object+" and row["id"] in gone:
                name = watched[row["id"]]
                away = round(row["t"] - gone.pop(row["id"]))
                result[name] = max(result.get(name, 0), away)
        return result | {watched[one]: -1 for one in gone}


class ObjectRig(Rig):
    def build(self) -> None:
        bench = self.bench
        x, y, z = _character(bench.apis[A])["position"]
        y += 400
        self.at = (x, y, z)
        self.ship = self.spawn("ship", self.at)
        self.rest = self.spawn("rest", (x - 60, y - 20, z))
        self.zoned = self.node(
            N1,
            f"/shadow-test-spawn?x={x + 200}&y={y}&z={z}&owner=0&pb=0&static=1&safezone=1&gravity=1&room=1&name=zoned",
            "POST",
        )
        wait_until(lambda: self.owner(self.zoned["grid"]), 30, "the station is a unit")
        self.pin(self.zoned["grid"], N1)
        self.switch_on(N1)
        self.stand(B, self.rest["grid"], z=0.5)
        self.pin(self.rest["grid"], N2)
        self.follow(B, N2)
        self.sit()
        self.seen = {
            client: Objects(
                Probe(bench.clients[client].data / "keep-view-probe.jsonl"),
                self.begun,
            )
            for client in self.clients
        }
        bench.record("scene", {"ship": self.ship, "zoned": self.zoned})
        for client in self.clients:
            self.sees_zone(client)

    # -- helpers ------------------------------------------------------

    def switch_on(self, node: str) -> None:
        answer = self.node(
            node, f"/block-test-safezone-on?block={self.zoned['safezone']}", "POST"
        )
        if not answer["enabled"]:
            # A block that was off has no power before its next update.
            time.sleep(1)
            self.node(
                node,
                f"/block-test-safezone-enable?block={self.zoned['safezone']}",
                "POST",
            )
        self.bench.check(
            "the zone is on",
            [zone["enabled"] for zone in self.zones(node)] == [True],
            json.dumps([answer, self.zones(node)]),
        )
        self.zone = answer["zone"]

    def sees_zone(self, client: int) -> None:
        wait_until(
            lambda: any(o["kind"] == "zone" for o in self.seen[client].now().values()),
            60,
            f"{client} sees the zone",
        )

    def loose(self) -> dict[int, list[tuple[str, dict]]]:
        """Every loose object by id, with each node that has it."""
        rows: dict[int, list] = {}
        for node in (N1, N2):
            for one in self.node(node, "/loose-state")["objects"]:
                rows.setdefault(one["id"], []).append((node, one))
        return rows

    def zones(self, node: str) -> list[dict]:
        rows = self.node(node, "/block-test-safezones")["zones"]
        return [r for r in rows if r["block"] == self.zoned["safezone"]]

    def clear(self) -> None:
        for one, places in self.loose().items():
            for node, _ in places:
                self.node(node, f"/loose-change?id={one}&op=close", "POST")

    def home(self) -> None:
        """A sits in the ship on node-1, B is on node-2, nothing lies around."""
        self.clear()
        for grid, node in (
            (self.ship["grid"], N1),
            (self.zoned["grid"], N1),
            (self.rest["grid"], N2),
        ):
            if self.owner(grid) != node:
                self.pin(grid, node)
        if self.session(A) != N1:
            self.follow(A, N1)
        for attempt in range(3):
            if (_character(self.bench.apis[A]) or {}).get("state") == "sitting":
                break
            try:
                self.sit()
            except Exception:  # noqa: BLE001 - a body that floats may miss the seat
                if attempt == 2:
                    raise
        self.follow(B, N2)
        time.sleep(3)

    def scatter(self, ore: int = 5, bags: int = 2, dx: float = -8) -> dict[int, str]:
        x, y, z = self.at
        made: dict[int, str] = {}
        if ore:
            ids = self.node(
                N1,
                f"/loose-spawn?x={x + dx}&y={y + 12}&z={z}&count={ore}",
                "POST",
            )["ids"]
            made |= {one: f"ore{n}" for n, one in enumerate(ids)}
        if bags:
            ids = self.node(
                N1,
                f"/bag-test-spawn?x={x + dx}&y={y + 16}&z={z}&count={bags}",
                "POST",
            )
            made |= {
                one: f"bag{n}" for n, one in enumerate(ids.get("ids") or ids["bags"])
            }
            ids = self.node(
                N1,
                f"/loose-spawn?x={x + dx}&y={y + 20}&z={z}&count=1&loot=true",
                "POST",
            )["ids"]
            made |= {ids[0]: "loot"}
        assert len(made) == ore + bags + bool(bags), made
        wait_until(
            lambda: set(made) <= set(self.seen[A].now()), 60, "A sees the objects"
        )
        time.sleep(2)
        return made

    # -- a leg --------------------------------------------------------

    def watch(
        self,
        name: str,
        move,
        loose: dict[int, str],
        away: tuple = (),
        clients: tuple = (A, B),
        zone: bool = True,
        nodes: bool = True,
    ) -> dict:
        """Runs ``move`` and compares. ``away``: the names that shall be gone at the end."""
        watched = dict(loose) | ({self.zone: "zone"} if zone else {})
        # What a client had before: B may be on a node that doesn't have the objects.
        had = {c: set(self.seen[c].now()) for c in clients}
        connected = {
            c: (_session_of(self.bench, c) or {}).get("connectedAt") for c in clients
        }
        before = {c: self.session(c) for c in clients}
        begin = time.time() * 1000
        time.sleep(0.5)
        move()
        time.sleep(7)  # longer than what is given up is held (KeptView.ZoneHoldMs)
        end = time.time() * 1000
        time.sleep(0.5)
        places = self.loose()
        row: dict = {"leg": name, "clients": {}}
        row["nodes"] = {
            label: [node for node, _ in places.get(one, [])]
            for one, label in loose.items()
        }
        for client in clients:
            mine = {one: n for one, n in watched.items() if one in had[client]}
            lost = self.seen[client].lost(begin, end, mine)
            left = []
            if self.session(client) == before[client]:
                # A client that stays loses what left its node with the unit: no node shows another one's loose objects.
                left = [
                    n
                    for one, n in loose.items()
                    if n in lost
                    and self.session(client)
                    not in [node for node, _ in places.get(one, [])]
                ]
                lost = {n: ms for n, ms in lost.items() if n not in left}
            there = self.seen[client].now()
            differs = {}
            for one, places_of in places.items():
                on = next(
                    (o for node, o in places_of if node == self.session(client)), None
                )
                shown = there.get(one)
                if on is None:
                    continue
                if (
                    shown is None
                    or not near(shown["at"], on["at"], 1.5)
                    or "amount" in shown
                    and abs(shown["amount"] - on["amount"]) > 0.01
                ):
                    differs[loose.get(one, str(one))] = [shown, on]
            phantoms = [
                loose.get(one, str(one))
                for one, shown in there.items()
                if shown["kind"] != "zone"
                and self.session(client)
                not in [node for node, _ in places.get(one, [])]
            ]
            zones = [
                [z["enabled"], round(z["radius"], 1)]
                for z in self.zones(self.session(client))
            ]
            shows = [
                [z["enabled"], z["radius"]]
                for z in there.values()
                if z["kind"] == "zone"
            ]
            row["clients"]["AB"[client - A]] = {
                "watched": len(mine),
                "lost": lost,
                "leftWithTheUnit": left,
                "differs": differs,
                "phantoms": phantoms,
                "zones": [zones, shows],
                "reconnected": (_session_of(self.bench, client) or {}).get(
                    "connectedAt"
                )
                != connected[client],
            }
        body = _character(self.bench.apis[A]) or {}
        row["body"] = {k: body.get(k) for k in ("state", "position", "jetpack")}
        row["carrier"] = self.body(A).get("Carrier")
        self.bench.record(f"objects-{name}", row)
        print("OBJECTS " + json.dumps(row), flush=True)
        check = self.bench.check
        for who, seen in row["clients"].items():
            blinked = {n: ms for n, ms in seen["lost"].items() if n not in away}
            check(f"{name}: {who} keeps every object", not blinked, json.dumps(blinked))
            check(
                f"{name}: {who} shows the objects as its node has them",
                not seen["differs"] and not seen["phantoms"],
                json.dumps([seen["differs"], seen["phantoms"]])[:400],
            )
            check(
                f"{name}: {who} shows the zone as its node has it",
                sorted(zones := seen["zones"][0]) == sorted(seen["zones"][1]),
                json.dumps([zones, seen["zones"][1]]),
            )
            check(f"{name}: {who} isn't reconnected", not seen["reconnected"])
        if nodes:
            stay = {o: n for o, n in loose.items() if n not in away}
            self.once(
                name,
                stay,
                {o: at for o, at in places.items() if loose.get(o) not in away},
            )
        return row

    def once(self, name: str, loose: dict[int, str], places=None) -> None:
        places = self.loose() if places is None else places
        wrong = {
            label: [node for node, _ in places.get(one, [])]
            for one, label in loose.items()
            if len(places.get(one, [])) != 1
        }
        extra = [one for one in places if one not in loose]
        self.bench.check(
            f"{name}: each object is on one node, once",
            not wrong and not extra,
            json.dumps([wrong, extra])[:400],
        )

    def go(self, grid: int, target: str, during=None, traveler: bool = True) -> None:
        """Pins the unit to the node. ``during``: runs when the unit is there and A isn't yet."""
        if during:
            self.node(target, "/debug/hold-adopt?on=true", "POST")
        try:
            self.pin(grid, target)
            if during:
                wait_until(
                    lambda: not flips(self.bench, self.other(target))["stopped"],
                    20,
                    "the old node let go",
                )
                during()
        finally:
            if during:
                self.node(target, "/debug/hold-adopt?on=false", "POST")
        if traveler:
            self.follow(A, target)

    @staticmethod
    def other(node: str) -> str:
        return N2 if node == N1 else N1

    # -- cases --------------------------------------------------------

    def leg_ship(self) -> None:
        loose = self.scatter()
        for target in (N2, N1):
            self.watch(
                f"ship>{target}", lambda: self.go(self.ship["grid"], target), loose
            )

    def leg_zone(self) -> None:
        for target in (N2, N1):
            self.watch(
                f"zone>{target}",
                lambda: self.go(self.zoned["grid"], target, traveler=False),
                {},
            )

    def on_station(self) -> None:
        # In its closed room: the deck is one block wide, and a body slides off it.
        self.stand(A, self.zoned["grid"], x=27.5, z=0)

    def leg_inside(self) -> None:
        self.on_station()
        for target in (N2, N1):
            self.watch(
                f"inside>{target}", lambda: self.go(self.zoned["grid"], target), {}
            )

    def leg_seated(self) -> None:
        """SE-3261: A sits on the station while it changes its node and comes back, with its zone on and then without
        power. A stays in the seat, and only the station's node has the zone itself.
        """
        check, station, block = (
            self.bench.check,
            self.zoned["grid"],
            self.zoned["safezone"],
        )
        self.on_station()
        # The zone lets nobody build. The seat goes into the room with A.
        self.node(N1, f"/block-test-safezone-off?block={block}", "POST")
        time.sleep(2)
        at = f"/keep-view-passenger-seat?grid={station}&x=12&y=1&z=0"
        seat = self.node(N1, at, "POST")["block"]
        self.switch_on(N1)
        for client in self.clients:
            self.sees_zone(client)
        sat = self.node(N1, f"/keep-view-seat?client={A}&block={seat}", "POST")
        time.sleep(5)

        def shows() -> dict:
            events = self.seen[A].events()
            return next((e for e in reversed(events) if e["e"] == "control"), {})

        check(
            "seated: A sits in the seat",
            seat != 0 and shows().get("camera") == "MyCockpit",
            json.dumps([seat, sat, shows()]),
        )

        def own(node: str) -> list[bool]:
            """The block's own zone; a copy of another node's has an id of its own."""
            return [
                z["enabled"] for z in self.zones(node) if z["entityId"] == self.zone
            ]

        def move(name: str, target: str, zone: bool) -> None:
            before, begin = shows(), time.time() * 1000
            self.watch(name, lambda: self.go(station, target), {}, zone=zone)
            during = [
                e["camera"]
                for e in self.seen[A].events()
                if e["e"] == "control" and e["t"] >= begin
            ]
            after = shows()
            check(
                f"{name}: A stays in the seat",
                before.get("camera") == after.get("camera") == "MyCockpit"
                and set(during) <= {"MyCockpit"}
                and before["body"] == after["body"]
                and before["uses"] == after["uses"],
                json.dumps([before, during, after])[:1200],
            )
            here = [own(target), own(self.other(target))]
            check(
                f"{name}: "
                + (
                    "the zone is on, once, on the station's node only"
                    if zone
                    else "no node has a zone"
                ),
                here == [[True] if zone else [], []],
                json.dumps([here, self.zones(target), self.zones(self.other(target))]),
            )

        for target in (N2, N1):
            move(f"seated>{target}", target, True)

        def without_power(name: str, away, after=None) -> None:
            """The zone goes with the power, and comes on again with it, after the game's own countdown."""
            self.node(N1, f"/keep-view-power?grid={station}&on=false", "POST")
            check(
                f"{name}: the zone goes with the power",
                bool(_poll(lambda: not self.zones(N1) and not self.zones(N2), 20)),
                json.dumps([self.zones(N1), self.zones(N2)]),
            )
            away()
            on = f"/keep-view-power?grid={station}&on=true&countdown=20"
            self.node(N1, on, "POST")
            begin, seen, after = time.monotonic(), [], after or (lambda: N1)
            home = after()
            while time.monotonic() - begin < 90:
                now = [[z["enabled"] for z in self.zones(node)] for node in (N1, N2)]
                if not seen or seen[-1][1] != now:
                    seen.append([round(time.monotonic() - begin, 1), now])
                if now == [[True], [True]]:
                    break
                time.sleep(0.5)
            there = [self.zones(node) for node in (home, self.other(home))]
            self.zone = next((z["entityId"] for z in there[0]), 0)
            self.bench.record(name, seen)
            print(f"POWERBACK {name} {json.dumps(seen)}", flush=True)
            check(
                f"{name}: with power the zone comes back on, once, on the station's node",
                [z["enabled"] for z in there[0]] == [True]
                and len(there[1]) <= 1
                and own(self.other(home)) == [],
                json.dumps([seen, there]),
            )

        # The game alone first: what the station does whose node stays the same.
        without_power("power, no change", lambda: time.sleep(20))
        without_power(
            "power, there and back",
            lambda: [
                move(f"seated, no power>{target}", target, False) for target in (N2, N1)
            ],
        )

        def move_in_countdown() -> str:
            time.sleep(5)
            self.go(station, N2)
            return N2

        without_power(
            "power, to node-2 in the countdown", lambda: None, move_in_countdown
        )
        self.go(station, N1)
        self.node(N1, f"/keep-view-seat?client={A}", "POST")
        self.node(N1, f"/block-test-safezone-off?block={block}", "POST")
        time.sleep(2)
        self.switch_on(N1)
        for client in self.clients:
            self.sees_zone(client)

    def leg_changes(self) -> None:
        loose = self.scatter()
        ids = {name: one for one, name in loose.items()}

        def change() -> None:
            for name, op in (
                ("ore0", "op=close"),
                ("bag0", "op=close"),
                ("ore1", "op=move&value=-6"),
                ("bag1", "op=move&value=-6"),
                ("ore2", "op=amount&value=5"),
            ):
                self.node(N2, f"/loose-change?id={ids[name]}&{op}", "POST")

        self.watch(
            "changes",
            lambda: self.go(self.ship["grid"], N2, change),
            loose,
            away=("ore0", "bag0"),
        )
        shown = self.seen[A].now()
        self.bench.check(
            "changes: A shows neither the ore nor the bag that was picked up",
            not {ids["ore0"], ids["bag0"]} & set(shown),
        )
        self.bench.check(
            "changes: A shows the new amount",
            shown.get(ids["ore2"], {}).get("amount") == 15,
            json.dumps(shown.get(ids["ore2"])),
        )

    def leg_waits(self) -> None:
        """The control of resized and switched: A stands on the station and waits, and nothing changes."""
        self.on_station()
        self.watch("waits", lambda: self.go(self.zoned["grid"], N2, lambda: None), {})

    def leg_resized(self) -> None:
        self.on_station()
        block = self.zoned["safezone"]
        self.watch(
            "resized",
            lambda: self.go(
                self.zoned["grid"],
                N2,
                lambda: self.node(
                    N2, f"/loose-zone-radius?block={block}&radius=32", "POST"
                ),
            ),
            {},
        )
        shows = [
            o["radius"] for o in self.seen[A].now().values() if o["kind"] == "zone"
        ]
        self.bench.check(
            "resized: A shows the new radius", shows == [32], json.dumps(shows)
        )

    def leg_switched(self) -> None:
        self.on_station()
        block = self.zoned["safezone"]
        self.watch(
            "switched",
            lambda: self.go(
                self.zoned["grid"],
                N2,
                lambda: self.node(
                    N2, f"/block-test-safezone-off?block={block}", "POST"
                ),
            ),
            {},
            away=("zone",),
        )
        self.bench.check(
            "switched: A shows no zone",
            not any(o["kind"] == "zone" for o in self.seen[A].now().values()),
        )
        self.switch_on(N2)
        for client in self.clients:
            self.sees_zone(client)

    def leg_crossing(self) -> None:
        loose = self.scatter(ore=5, bags=1, dx=-30)

        def cross() -> None:
            moves = [
                threading.Thread(target=self.pin, args=(grid, node))
                for grid, node in ((self.ship["grid"], N2), (self.rest["grid"], N1))
            ]
            for move in moves:
                move.start()
            for move in moves:
                move.join()
            self.follow(A, N2)
            self.follow(B, N1)

        # Whoever ends up without them on its node loses them, so only the nodes and the final picture count here.
        self.watch("crossing", cross, loose, away=tuple(loose.values()), zone=False)
        self.once("crossing", loose)

    def leg_refused(self) -> None:
        loose = self.scatter()
        fault(self.bench, N1, end=1000)
        resumes = flips(self.bench, N1)["resumes"]

        def refuse() -> None:
            self.bench.cluster.post(
                f"/registry/units/pin?unit={self.ship['grid']}&node={N2}"
            )
            wait_until(
                lambda: flips(self.bench, N1)["resumes"] > resumes,
                90,
                "node-1 resumes the ship",
            )
            self.once("refused, resumed", loose)
            fault(self.bench, N1, end=0)
            wait_until(lambda: self.owner(self.ship["grid"]) == N2, 90, "it goes later")
            self.follow(A, N2)

        try:
            self.watch("refused", refuse, loose)
        finally:
            fault(self.bench, N1, end=0)

    # node-2's station: a row of armor 40 m along +x from where it is put, 1 m around its center line.
    def obstacle(self, dx: float, dy: float, dz: float = 0) -> int:
        x, y, z = self.at
        return self.node(
            N2,
            f"/shadow-test-spawn?x={x + dx}&y={y + dy}&z={z + dz}&owner=0&pb=0&static=0&name=obstacle",
            "POST",
        )["grid"]

    def clear_of(self, grid: int) -> None:
        self.node(N2, f"/lifecycle-test-move?grid={grid}&dx=0&dy=600&dz=0", "POST")

    def apart(self, body) -> None:
        """Grids at rest side by side stay two units: with the default they would join."""
        self.bench.cluster.handover_config(
            {"unit.restJoinMeters": "0", "flip.overlapWaitSeconds": "3"}
        )
        time.sleep(2)
        try:
            body()
        finally:
            self.bench.cluster.handover_config(
                {"unit.restJoinMeters": None, "flip.overlapWaitSeconds": None}
            )

    def ask(self) -> None:
        self.bench.cluster.post(
            f"/registry/units/pin?unit={self.ship['grid']}&node={N2}"
        )

    def leg_overlap(self) -> None:
        self.apart(self.overlap)

    def overlap(self) -> None:
        loose = self.scatter()
        placed = self.loose()
        other = self.obstacle(-10, 0.6, 0.4)
        holds, resumes = (
            flips(self.bench, N2)["overlapHolds"],
            flips(self.bench, N1)["resumes"],
        )

        def held() -> None:
            self.ask()
            wait_until(
                lambda: flips(self.bench, N2)["overlapHolds"] > holds + 5,
                60,
                "node-2 answers overlap",
            )
            time.sleep(6)
            now = self.loose()
            self.once("overlap, held", loose, now)
            self.bench.check(
                "overlap, held: the ship and every object stay on node-1, where they were",
                self.owner(self.ship["grid"]) == N1
                and flips(self.bench, N1)["resumes"] == resumes
                and all(
                    [n for n, _ in now[one]] == [N1]
                    and near(now[one][0][1]["at"], placed[one][0][1]["at"], 0.5)
                    for one in loose
                ),
                json.dumps(now)[:400],
            )
            self.clear_of(other)
            self.pin(self.ship["grid"], N2)
            self.follow(A, N2)

        self.watch("overlap", held, loose)

    def leg_turned(self) -> None:
        self.apart(self.turned)

    def turned(self) -> None:
        loose = self.scatter()
        other = self.obstacle(-10, 0.6, 0.4)
        refusals = flips(self.bench, N2)["overlapRefusals"]
        resumes = flips(self.bench, N1)["resumes"]

        def turn() -> None:
            fault(self.bench, N2, blindAnnounce=1)
            try:
                self.ask()
                wait_until(
                    lambda: flips(self.bench, N2)["overlapRefusals"] > refusals,
                    60,
                    "node-2 doesn't start the ship",
                    interval=0.1,
                )
            finally:
                fault(self.bench, N2, blindAnnounce=0)
            wait_until(
                lambda: flips(self.bench, N1)["resumes"] > resumes,
                60,
                "node-1 resumes the ship",
            )
            time.sleep(1)
            self.once("turned, resumed", loose)
            self.clear_of(other)
            self.pin(self.ship["grid"], N2)
            self.follow(A, N2)

        self.watch("turned", turn, loose)

    def leg_swapped(self) -> None:
        self.apart(self.swapped)

    def swapped(self) -> None:
        loose = self.scatter()
        other = self.obstacle(-10, 0.6, 0.4)
        ship = self.ship["grid"]
        wait_until(lambda: self.owner(other) == N2, 30, "the station is a unit")
        blocks = station(self.bench, N1, ship)["blocks"]
        before = flips(self.bench, N1)

        def swap() -> None:
            # The ship stays stopped for flip.queryMs: node-2 never gets its final state.
            fault(self.bench, N2, blindAnnounce=1)
            fault(self.bench, N1, end=1000)
            try:
                self.ask()
                wait_until(
                    lambda: any(
                        s["unit"] == ship for s in flips(self.bench, N1)["stopped"]
                    ),
                    60,
                    "node-1 stops the ship",
                    interval=0.05,
                )
                self.bench.cluster.post(f"/registry/units/pin?unit={other}&node={N1}")
                wait_until(
                    lambda: flips(self.bench, N1)["resumes"] > before["resumes"],
                    60,
                    "node-1 resumes the ship",
                    interval=0.1,
                )
            finally:
                fault(self.bench, N2, blindAnnounce=0)
                fault(self.bench, N1, end=0)
            time.sleep(3)
            now = flips(self.bench, N1)
            owners = [self.owner(ship), self.owner(other)]
            held = now["overlapHolds"] - before["overlapHolds"]
            self.bench.check(
                "swapped: node-1 has the ship and not the station inside it",
                owners == [N1, N2] and held > 0,
                json.dumps({"ship, station": owners, "held": held}),
            )
            self.bench.check(
                "swapped: the ship is whole",
                station(self.bench, N1, ship)["blocks"] == blocks,
                f"{blocks} blocks before",
            )
            self.once("swapped, resumed", loose)
            self.bench.cluster.post(f"/registry/units/pin?unit={other}&node={N2}")
            self.clear_of(other)
            self.pin(ship, N2)
            self.follow(A, N2)

        self.watch("swapped", swap, loose)

    def undisturbed(self, name: str, grids: dict[int, str], move) -> None:
        """Nothing that is built with the ship pushes one of the grids."""
        before = {g: station(self.bench, on, g)["blocks"] for g, on in grids.items()}
        at = {g: entity(self.bench, on, g)["position"] for g, on in grids.items()}
        move()
        for grid in grids:
            now = entity(self.bench, N2, grid)
            moved = round(math.dist(now["position"], at[grid]), 2)
            blocks = station(self.bench, N2, grid)["blocks"]
            label = "ship" if grid == self.ship["grid"] else "station"
            self.bench.check(
                f"{name}: the {label} isn't pushed or damaged",
                moved < 0.5 and now["speed"] < 0.1 and blocks == before[grid],
                json.dumps([moved, now["speed"], now["spin"], before[grid], blocks]),
            )

    def leg_buried(self) -> None:
        self.apart(self.buried)

    def buried(self) -> None:
        # Its armor lies over the row of ore, then over the bags.
        for what, dy in (("ore", 12), ("bag", 16)):
            self.home()
            loose = self.scatter()
            placed = self.loose()
            other = self.obstacle(-18, dy)
            name = f"buried {what}"

            def move() -> None:
                self.watch(name, lambda: self.go(self.ship["grid"], N2), loose)

            self.undisturbed(name, {self.ship["grid"]: N1, other: N2}, move)
            self.moved(name, placed)
            row = entity(self.bench, N2, other)["position"]
            now = self.loose()
            inside = [
                one
                for one, label in loose.items()
                if label.startswith(what)
                and one in now
                and -1.2 < now[one][0][1]["at"][0] - row[0] < 38.7
                and all(abs(now[one][0][1]["at"][i] - row[i]) < 1.2 for i in (1, 2))
            ]
            print(f"INSIDE {name} {len(inside)} of {len(loose)}", flush=True)

            def wake() -> None:
                # They may sleep where they were built.
                for one in inside:
                    self.node(N2, f"/loose-change?id={one}&op=move&value=0.1", "POST")
                time.sleep(5)

            self.undisturbed(f"{name}, woken", {self.ship["grid"]: N2, other: N2}, wake)
            self.moved(f"{name}, woken", placed)
            self.once(f"{name}, woken", loose)
            self.clear_of(other)

    def moved(self, name: str, placed: dict) -> None:
        """Where the objects went: those that were inside something can't have stayed."""
        now = self.loose()
        far = {
            one: round(math.dist(now[one][0][1]["at"], rows[0][1]["at"]), 1)
            for one, rows in placed.items()
            if one in now
        }
        print(f"MOVED {name} " + json.dumps(list(far.values())), flush=True)

    def leg_rock(self) -> None:
        x, y, z = self.at
        rock = (x - 2, y + 40, z)
        name = self.node(
            "wa-1",
            f"/voxel-test-spawn-asteroid?x={rock[0]}&y={rock[1]}&z={rock[2]}&radius=33",
            "POST",
        )["name"]

        def there(node: str) -> list[dict]:
            path = (
                f"/voxel-test-asteroids?x={rock[0]}&y={rock[1]}&z={rock[2]}&radius=50"
            )
            return [
                r for r in self.node(node, path)["asteroids"] if r["storage"] == name
            ]

        wait_until(lambda: there(N1) and there(N2), 90, "both nodes have the asteroid")
        row = there(N2)[0]
        half = row["halfExtent"] / math.sqrt(3)
        # 16 m of rock around the ore and the bags; the ship is 8 m under it.
        low = [
            max(0, round(p - 8 - (c - half)))
            for p, c in zip((x - 2, y + 16, z), row["center"])
        ]
        box = f"/voxel-test-write?storage={name}&x={low[0]}&y={low[1]}&z={low[2]}&size=16&material=1"
        loose = self.scatter()
        placed = self.loose()
        self.node("wa-1", "/voxel-test-append-delay?ms=20000", "POST")
        try:
            self.node(N2, box + "&content=255", "POST")

            def move() -> None:
                # The game takes ore out of rock, with or without a cluster: the bags have to be there.
                ore = tuple(n for n in loose.values() if n.startswith("ore"))
                self.watch(
                    "rock", lambda: self.go(self.ship["grid"], N2), loose, away=ore
                )

            self.undisturbed("rock", {self.ship["grid"]: N1}, move)
            self.moved("rock", placed)
        finally:
            self.node("wa-1", "/voxel-test-append-delay?ms=0", "POST")
            self.node(N2, box + "&content=0", "POST")

    def leg_many(self) -> None:
        for node in (N1, N2):
            self.node(node, "/loose-limit?max=1000", "POST")
        for ore in (0, 200):
            self.home()
            loose = self.scatter(ore=ore, bags=0, dx=-14) if ore else {}
            for node in (N1, N2):
                self.node(node, "/unit-flips?reset=true")
            begin = time.time() * 1000
            self.watch(f"many{ore}", lambda: self.go(self.ship["grid"], N2), loose)
            gaps = [
                row["gap"]
                for row in self.seen[A].probe.events()
                if row["e"] == "sync" and row["t"] >= begin
            ]
            result = {
                "ore": ore,
                "stopMs": round(flips(self.bench, N1)["stopMaxUs"] / 1000, 1),
                "startMs": round(flips(self.bench, N2)["startMaxUs"] / 1000, 1),
                "clientGapMs": max(gaps, default=0),
            }
            self.bench.record(f"pause-{ore}", result)
            print("PAUSE " + json.dumps(result), flush=True)

    def leg_off(self) -> None:
        self.bench.cluster.handover_config({"flip.carryLoose": "false"})
        time.sleep(3)
        try:
            loose = self.scatter()
            self.go(self.ship["grid"], N2)
            time.sleep(7)
            places = self.loose()
            print(
                "OFF "
                + json.dumps(
                    {n: [p for p, _ in places.get(o, [])] for o, n in loose.items()}
                )
            )
            self.once("off", loose, places)
            self.bench.check(
                "off: they stay on node-1",
                all([p for p, _ in places.get(one, [])] == [N1] for one in loose),
            )
            self.bench.check(
                "off: A has none of them left", not set(loose) & set(self.seen[A].now())
            )
        finally:
            self.bench.cluster.handover_config({"flip.carryLoose": "true"})
            time.sleep(3)

    def back(self, loose: dict[int, str], name: str) -> None:
        """After a crash: the ship runs somewhere and each object is there once."""
        wait_until(
            lambda: self.owner(self.ship["grid"]) in (N1, N2),
            120,
            "the ship has a node",
        )
        found = _poll(
            lambda: all(len(self.loose().get(one, [])) == 1 for one in loose), 60
        )
        time.sleep(15)  # a second copy would come late
        print(
            f"{name.upper()} "
            + json.dumps(
                {n: [p for p, _ in self.loose().get(o, [])] for o, n in loose.items()}
            )
        )
        self.once(f"{name} (found: {bool(found)})", loose)

    def leg_crash(self) -> None:
        loose = self.scatter()
        fault(self.bench, N1, end=1000)
        self.bench.cluster.post(
            f"/registry/units/pin?unit={self.ship['grid']}&node={N2}"
        )
        wait_until(
            lambda: any(
                s["unit"] == self.ship["grid"] and s["saved"]
                for s in flips(self.bench, N1)["stopped"]
            ),
            60,
            "node-1 stopped the ship and saved it",
            interval=0.1,
        )
        self.bench.cluster.restart_node(N1)
        wait_up(self.bench, N1)
        self.back(loose, "crash")

    def leg_crashed(self) -> None:
        # The crash before took A's session along: the ship goes alone from here.
        self.clear()
        self.pin(self.ship["grid"], N1)
        x, y, z = self.at
        ids = self.node(N1, f"/loose-spawn?x={x - 8}&y={y + 12}&z={z}&count=5", "POST")[
            "ids"
        ]
        loose = {one: f"ore{n}" for n, one in enumerate(ids)}
        self.pin(self.ship["grid"], N2)
        time.sleep(5)
        self.once("crashed, before", loose)
        self.bench.cluster.restart_node(N2)
        wait_up(self.bench, N2)
        self.back(loose, "crashed")

    def verdict(self) -> None:
        for name in (N1, N2):
            status = self.node(name, "/keep-view")
            print(f"KEEP {name} {json.dumps(status)}", flush=True)
            result = self.node(name, "/self-test?section=keep-view")
            self.bench.check(
                f"{name}: self-test keep-view",
                result.get("ok") is True,
                json.dumps(result)[:300],
            )
        for client in self.clients:
            text = "".join(
                p.read_text(errors="replace")
                for p in self.bench.clients[client].game_logs()
                if p.stat().st_mtime * 1000 >= self.begun
            )
            for bad in (
                "Replicated object already exists",
                "Invalid stream terminator",
            ):
                self.bench.check(
                    f"client {client % 10}: no '{bad}'",
                    bad not in text,
                    str(text.count(bad)),
                )


def run(bench, legs: list[str]) -> None:
    rig = ObjectRig(bench, "default")
    rig.begun = time.time() * 1000
    bench.start_cluster(nodes=[N1, N2, "wa-1"])
    # The sweep would take the grids nobody owns away after a few minutes.
    config = {**CONFIG, "npc.sweepSeconds": "0"}
    bench.record("config", bench.cluster.handover_config(config))
    for number, client in enumerate(rig.clients):
        bench.launch_client(client, 24158 + number, dev_plugins=(PROBE,))
    for client in rig.clients:
        bench.attach_api(client)
        bench.wait_spawned(client)
        bench.ensure_gameplay_focus(client)
        wait_until(lambda: rig.body(client).get("Character"), 60, "the body's row")
        if rig.session(client) != N1:
            bench.cluster.post(
                f"/registry/character-units/follow?client={client}&source={N2}&target={N1}&unit=0&grant=-1"
            )
            rig.follow(client, N1)
    rig.build()
    for name in legs:
        print(f"--- {name}", flush=True)
        try:
            if name != "crashed":
                rig.home()
            getattr(rig, f"leg_{name}")()
        except Exception as error:  # noqa: BLE001 - the other legs still tell something
            bench.check(
                f"{name}: ran to the end",
                False,
                f"{type(error).__name__}: {error}"[:400],
            )
    rig.verdict()


def p2_keep_objects(bench) -> None:
    """The suite's entry; CLUSTER_TEST_KEEP_OBJECT_LEGS=a,b chooses the legs."""
    legs = os.environ.get("CLUSTER_TEST_KEEP_OBJECT_LEGS", ",".join(LEGS))
    run(bench, legs.split(","))


p2_keep_objects.regular_nodes = 2
SCENARIOS_KEEP_OBJECTS = {"P2-KEEP-OBJECTS": (p2_keep_objects, TITLE, "2")}


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--legs", default=",".join(LEGS))
    legs = [name for name in parser.parse_args().legs.split(",") if name]
    if unknown := [name for name in legs if name not in LEGS]:
        parser.error(f"unknown legs {unknown}")
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-keep-objects")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, legs)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario, "P2-KEEP-OBJECTS", TITLE, "2", results
    )
    for c in outcome.checks:
        detail = f"  [{c.detail[:500]}]" if c.detail and not c.passed else ""
        print(("PASS " if c.passed else "FAIL ") + c.label + detail)
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
