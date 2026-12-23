"""SE-2849: requests that move money or items, made at another node's station.

    python Test/ghost_money_scenario.py [--expect-old] [--only PART,PART of the cases' names]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 in space, one stock client whose body stays on node-2 (hop off). Every case runs twice: at a
station node-2 simulates, where it must work as in the game, and at the ghost of a station node-1 simulates, where
nothing may change: neither money, nor the body's items, nor the station on either node. The requests run the block's
own server handler with the client as the sender; grinding and welding are the client's own hand tools.
--expect-old only prints the results of a build without the refusal, and always ends with PASS.
"""

from __future__ import annotations

import json
import random
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from ghost_character_hits_scenario import IN_HAND, equip
from ghost_seat_request_scenario import CONFIG, N1, N2, SITE, Rig as SeatRig
from scenarios_blocks import _identity
from scenarios_core import _join, _unit_of
from scenarios_planet import CLIENT_ID, _poll

GRINDER, WELDER = "AngleGrinderItem", "WelderItem"
IN_HAND[WELDER] = "/Welder"
REWARD = 1000
# A million unlocks a Steam achievement, which disconnects a test client without Steam.
FUNDS = 100_000
#: How long a refused request gets to change something after all.
SETTLE_SECONDS = 4
TOOL_SECONDS = 3


class Rig(SeatRig):
    poster = 0

    def station(self, name: str) -> dict:
        self.sites += 1
        x, y, z = SITE[0] + 2000 * self.sites, SITE[1], SITE[2]
        station = self.node(
            name,
            f"/ghost-money-test-station?x={x}&y={y}&z={z}&owner={self.row()['Identity']}"
            f"&poster={self.poster}",
            "POST",
        )
        unit = wait_until(
            lambda: _unit_of(self.bench, name, station["grid"]),
            30,
            "the station's unit",
        )
        self.bench.cluster.post(f"/registry/units/pin?unit={unit}&node={name}")
        return {**station, "unit": unit, "node": name}

    def stand(self, station: dict, at: list) -> None:
        """The body an arm's length before a block of the station, on node-2."""
        self.move(at[0], at[1] - 1.0, at[2] + 2.6)
        wait_until(
            lambda: self.state_of(N2, station).get("present"),
            60,
            "node-2 has the station",
        )
        time.sleep(2)

    def state_of(self, name: str, station: dict) -> dict:
        return self.node(
            name, f"/ghost-money-test-state?grid={station['grid']}&client={CLIENT_ID}"
        )

    def balance(self, identity: int) -> int:
        return self.node("wa-1", f"/banking-test-status?ownerId={identity}")["balance"]

    def everything(self, station: dict) -> dict:
        """All a request can change: the money, the body's items and the station on its node and on node-2."""
        return {
            "money": self.balance(self.row()["Identity"]),
            "poster": self.balance(self.poster),
            "owner": self.state_of(station["node"], station),
            "here": self.state_of(N2, station),
        }

    def request(self, station: dict, op: str) -> None:
        self.node(
            N2,
            f"/ghost-money-test-request?client={CLIENT_ID}&grid={station['grid']}&op={op}"
            f"&contract={station['contract']}",
            "POST",
        )

    def tool(self, station: dict, subtype: str, at: list) -> None:
        self.stand(station, at)
        equip(self.bench, N2, self.api, CLIENT_ID, subtype)
        self.api.character_look_at(*at, tolerance=1)
        time.sleep(0.2)
        self.api.character_primary_action(True)
        time.sleep(TOOL_SECONDS)
        self.api.character_primary_action(False)


def body(state: dict, item: str) -> float:
    return (state["here"]["body"] or {}).get(item, 0)


def posted(b: dict, a: dict) -> bool:
    return (
        a["money"] == b["money"] - REWARD
        and a["here"]["contracts"] == b["here"]["contracts"] + 1
    )


def listed(b: dict, a: dict) -> bool:
    return (
        a["money"] < b["money"] and a["here"]["listings"] == b["here"]["listings"] + 1
    )


def finished(b: dict, a: dict) -> bool:
    return (
        a["money"] == b["money"] + REWARD
        and body(a, "SteelPlate") == body(b, "SteelPlate") - 3
        and a["here"]["postersGoods"] == 3
    )


def sold(b: dict, a: dict) -> bool:
    return (
        a["money"] > b["money"]
        and body(a, "Construction") == body(b, "Construction") - 5
        and a["here"]["shop"].get("Construction", 0) == 5
    )


def bought(b: dict, a: dict) -> bool:
    return (
        a["money"] < b["money"]
        and body(a, "SteelPlate") == body(b, "SteelPlate") + 5
        and a["here"]["shop"]["SteelPlate"] == b["here"]["shop"]["SteelPlate"] - 5
    )


def withdrawn(b: dict, a: dict) -> bool:
    return (
        a["money"] == b["money"] - 500
        and a["here"]["cargo"].get("SpaceCredit", 0) == 500
    )


def built(b: dict, a: dict) -> bool:
    return a["here"]["blocks"] == b["here"]["blocks"] + 1 and body(
        a, "SteelPlate"
    ) < body(b, "SteelPlate")


def ground(b: dict, a: dict) -> bool:
    return a["here"]["grind"] < b["here"]["grind"] and body(a, "SteelPlate") > body(
        b, "SteelPlate"
    )


def welded(b: dict, a: dict) -> bool:
    return a["here"]["weld"] > b["here"]["weld"] and body(a, "SteelPlate") < body(
        b, "SteelPlate"
    )


# Name, what is asked, the effect at the owner, and whether the player is told at a ghost.
CASES = (
    ("contract post by a mod", "mod-post", posted, False),
    ("contract post, deliver", "deliver", posted, True),
    ("contract post, obtain", "obtain", posted, True),
    ("contract post, repair", "repair", posted, True),
    ("contract post, find", "find", posted, True),
    ("contract finish", "finish", finished, True),
    ("store offer", "offer", listed, True),
    ("store order", "order", listed, True),
    ("sell to a player's store", "sell", sold, True),
    ("buy at a player's store", "buy", bought, True),
    ("cash withdrawal into cargo", "cash", withdrawn, True),
    ("place a block", "place", built, True),
    ("weld a projected block", "project", built, False),
    ("hand grinder", GRINDER, ground, False),
    ("hand welder", WELDER, welded, False),
    # Last: a zone stops the tools around it.
    (
        "safe zone",
        "zone",
        lambda b, a: not b["here"]["zone"] and a["here"]["zone"],
        True,
    ),
)


def case(rig: Rig, station: dict, name: str, op: str, effect, told: bool) -> None:
    ghost = station["node"] != N2
    tool = {GRINDER: station["grind"], WELDER: station["weld"]}.get(op)
    if tool:
        # Equipped beforehand: the tool is an item of the body too.
        rig.stand(station, tool)
        equip(rig.bench, N2, rig.api, CLIENT_ID, op)
        time.sleep(1)
    elif op == "finish":
        accepted = rig.node(
            station["node"],
            f"/contract-test-accept?contract={station['contract']}&identity={rig.row()['Identity']}"
            f"&block={station['contractBlock']}",
            "POST",
        )
        rig.check(f"{name}: SETUP the contract is accepted", accepted.get("accepted"))
        _poll(
            lambda: rig.node(
                N2,
                f"/contract-test-active?contract={station['contract']}&identity={rig.row()['Identity']}",
            ).get("active"),
            30,
        )
        time.sleep(2)
    time.sleep(3)  # one line every 3 s at most: each case gets its own
    before = rig.everything(station)
    seen = rig.api.get_hud_notifications().get("latest", 0)
    if tool:
        rig.tool(station, op, tool)
    else:
        rig.request(station, op)
        if op == "finish":
            # The first push of an item only makes the game look for a conveyor path.
            time.sleep(1.5)
            rig.request(station, op)
    if ghost:
        time.sleep(SETTLE_SECONDS)
    else:
        _poll(lambda: effect(before, rig.everything(station)), 20)
    after = rig.everything(station)
    notes = [
        n["text"]
        for n in rig.api.get_hud_notifications(after=seen).get("notifications") or []
        if "on another server" in n["text"]
    ]
    changed = {
        key: [before[key], after[key]] for key in before if before[key] != after[key]
    }
    rig.windows.append(
        {"case": name, "ghost": ghost, "changed": changed, "notes": notes}
    )
    if not ghost:
        rig.check(f"{name}, at the owner: works", effect(before, after), changed)
        rig.check(f"{name}, at the owner: no refusal is shown", not notes, notes)
        return
    rig.check(f"{name}, at the ghost: nothing changes", not changed, changed)
    rig.check(
        f"{name}, at the ghost: the player is "
        + ("told once" if told else "not bothered"),
        len(notes) == (1 if told else 0),
        notes,
    )


def run(bench) -> None:
    rig = Rig(bench)
    rig.api = _join(bench)
    bench.record("config", bench.cluster.handover_config(CONFIG))
    wait_until(lambda: rig.row().get("Node"), 60, "the client's character row")
    rig.to_node2()
    # The world is creative, where building costs nothing.
    for name in (N1, N2):
        rig.node(name, "/body-blast-test-mode?survival=true", "POST")
    rig.poster = _identity(bench, f"se2849-poster-{random.randrange(10**6)}")
    me = rig.row()["Identity"]
    rig.node(N1, f"/banking-test-change?ownerId={me}&amount={FUNDS}", "POST")
    wait_until(
        lambda: all(
            (rig.node(n, f"/banking-test-status?ownerId={me}").get("balance") or 0)
            >= FUNDS
            for n in (N1, N2, "wa-1")
        ),
        60,
        "the player's money on every node",
    )
    wanted = sys.argv[sys.argv.index("--only") + 1] if "--only" in sys.argv else ""
    try:
        for name in (N2, N1):
            station = rig.station(name)
            rig.stand(station, station["grind"])
            copy = rig.state_of(N2, station)
            rig.check(
                f"SETUP: node-2 {'simulates the station' if name == N2 else 'has a ghost of the station'}",
                copy.get("copy") == (name != N2) and rig.row()["Node"] == N2,
                copy,
            )
            rig.request(station, "give")
            for label, op, effect, told in CASES:
                if not any(part in label for part in wanted.split(",")):
                    continue
                try:
                    case(rig, station, label, op, effect, told)
                except (
                    Exception
                ) as exception:  # noqa: BLE001 - the other cases stand alone
                    rig.check(
                        f"{label} on {name}: the case ran to its end",
                        False,
                        repr(exception),
                    )
    finally:
        bench.record("cases", rig.windows)
    bench.exercised(cases=len(rig.windows))


run.regular_nodes = 2


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-ghost-money")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-GHOST-MONEY",
        "SE-2849: money and items at another node's station",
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
