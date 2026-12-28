"""SE-3067: a world the build under test has played and saved starts on the previous build again, without a backup.

    CONVERT_SOURCE_BUILD=/path/to/cluster-0.4.44 python Test/old_build_return_scenario.py [--stop clean|kill] [--minutes 10]
    (Test/'s virtualenv, host.env done; CONVERT_SOURCE_BUILD: an unpacked package with its test plugin in test-plugin/)

WA + node-1 + node-2 and two clients. Quasar isn't part of this: the start script is the one of the build under test.

1. The old build makes the world: one fixture per functional block type, a station and a ship of armor, a docked pair,
   bank accounts, contracts. One player sits in a ship, the other logs off. Clean stop.
2. The build under test plays on: every unit moves to the other node, blocks are added and removed, texts, items and
   accounts change, a new ship gets random changes, contracts are posted and accepted. Clean stop, or (kill) a save of
   everything, a config key the old build doesn't know, then SIGKILL of every process.
3. The old build starts on the same folder. Every grid is on one node and equal to what the build under test had, field by
   field; accounts, contracts, both bodies and what they carry are there. After --minutes the grids are still there and
   the logs have no kind of error that step 1 didn't have.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import sys
import time
from datetime import datetime, timezone
from urllib.parse import quote

import bench as bench_module
from bench import LEGACY_REMOTE_PORT
from cluster import ClusterError, wait_until
from convert_units_scenario import source_build, use_source_build
from scenarios_blocks import _setup, grid_diffs, partitions_of, states, wait_settled
from scenarios_contracts import _disable_contract_fixture_trash, _Ledger
from scenarios_core import CLIENT_ID, _character, _move_unit, _owners

N1, N2 = "node-1", "node-2"
SECOND = CLIENT_ID + 1
MARK = ("Ingot", "Gold")
#: A turning rotor and the pose of a pilot; an integrity is saved rounded.
RUNS_ON = re.compile(r"/(CurrentAngle|PilotRelativeWorld)\b")
ERROR = re.compile(r"\bERROR\b|\bCRITICAL\b|Exception|node_state=Failed")


class World:
    def __init__(self, bench):
        self.bench = bench
        self.ledger = _Ledger(bench)
        self.fixtures = None
        self.grids: dict[str, int] = {}
        self.accounts: dict[int, int] = {}
        self.offered: list[int] = []
        self.active: dict[int, int] = {}
        self.bodies: dict[int, int] = {}
        self.carried: dict[int, float] = {}
        self.texts: dict[int, str] = {}

    def node(self, name: str, path: str, method: str = "GET"):
        return self.bench.cluster.node(name, path, method, timeout=120)

    def keep_unpowered(self) -> None:
        """The game removes idle grids without power after a few minutes."""
        for name in ("wa-1", N1, N2):
            self.node(name, "/contract-test-trash?enabled=0", "POST")

    def holder(self, grid: int) -> str:
        """The node that simulates the grid."""

        def one():
            found = [
                n
                for n, rows in states(self.bench, [grid], ob=False).items()
                if grid in rows
            ]
            return found[0] if len(found) == 1 else None

        return wait_until(one, 120, f"one node to simulate grid {grid}")

    def all_grids(self) -> list[int]:
        return [*self.fixtures.grids, *self.grids.values()]

    def row(self, client: int) -> dict:
        rows = (self.bench.cluster.get("/registry/character-units") or {}).get(
            "rows"
        ) or {}
        return rows.get(str(client)) or {}

    def marks(self, client: int) -> float | None:
        row = self.row(client)
        if not row.get("Character") or not row.get("Node"):
            return None
        state = self.node(
            row["Node"],
            f"/inv-dupe-test-state?entity={row['Character']}&client={client}",
        )
        return sum(
            i.get("amount", 0)
            for i in state.get("items") or []
            if i.get("subtype") == MARK[1]
        )

    def give(self, client: int, amount: int) -> None:
        row = self.row(client)
        self.node(
            row["Node"],
            f"/inv-dupe-test-add?entity={row['Character']}&client={client}&type={MARK[0]}&subtype={MARK[1]}"
            f"&amount={amount}",
            "POST",
        )

    def join(self, client: int):
        api = self.bench.start_client(
            client, remote_port=LEGACY_REMOTE_PORT + client - CLIENT_ID
        )
        self.bench.wait_spawned(client, timeout=420)
        return api

    def pay(self, owner: int, amount: int, node: str) -> None:
        self.node(node, f"/banking-test-change?ownerId={owner}&amount={amount}", "POST")
        self.accounts[owner] = self.accounts.get(owner, 0) + amount

    def contract(self, accept: bool) -> None:
        """One more contract at the fixture block, taken by the acceptor when asked."""
        row = self.fixtures.rows["ContractBlock"]
        node = self.holder(row["grid"])
        contract = self.ledger.post(node, row["block"])
        if accept:
            self.ledger.accept(node, contract, self.acceptor, row["block"])
            self.active[contract] = self.acceptor
        else:
            self.offered.append(contract)

    def money(self) -> dict[int, int | None]:
        return {
            owner: self.ledger.balance(owner)
            for owner in (self.fixtures.owner, self.acceptor)
        }

    def snapshot(self) -> dict[int, dict]:
        """grid -> its row with the whole object builder, and the nodes that simulate it."""
        self.bench.quiesce(timeout=180)
        wait_settled(self.bench, self.all_grids())
        time.sleep(5)
        seen = states(self.bench, self.all_grids())
        return {
            grid: {
                "nodes": [n for n, rows in seen.items() if grid in rows],
                **next((r[grid] for r in seen.values() if grid in r), {}),
            }
            for grid in self.all_grids()
        }


def warm(bench, label: str, expected: bool) -> None:
    status = bench.cluster.get("/registry/status").get("lifecycle") or {}
    text = f"Startup {status.get('Startup')}, dirty {json.dumps(status.get('DirtyReasons'))}"
    if expected:
        bench.check(f"{label} starts Warm", status.get("Startup") == 0, text)
    else:
        bench.record(f"startup-{label}", text)


def stop(bench, label: str) -> None:
    bench.check(f"{label} stops cleanly", bool(bench.cluster.stop(grace=300)))
    for client in (CLIENT_ID, SECOND):
        bench.kill_client(client)


def errors(bench, since: dict[str, int] | None = None) -> dict[str, str]:
    """Kind of error line (its numbers left out) -> an example, from every process of the cluster."""
    found = {}
    for name in ("wa-1", N1, N2, "gateway"):
        path = bench.cluster.config.root / f"{name}.log"
        data = path.read_bytes()
        start = (since or {}).get(name, 0)
        text = data[start if start <= len(data) else 0 :].decode(errors="replace")
        for line in text.splitlines():
            if ERROR.search(line):
                kind = re.sub(r"[0-9a-f]{8}-[0-9a-f-]{27}|\d+", "#", line)
                found.setdefault(f"{name.rstrip('12-')}: {kind[:160]}", line[:300])
    return found


def make(world: World) -> None:
    bench = world.bench
    _, skipped, world.fixtures, failed, _ = _setup(bench)
    bench.record(
        "fixtures",
        {"skipped": skipped, "failed": failed, "count": len(world.fixtures.rows)},
    )
    # The sweep removes unowned grids that nobody visits for five minutes, such as the armor ship.
    bench.cluster.handover_config({"offline.enabled": "false", "npc.sweepSeconds": "0"})
    _disable_contract_fixture_trash(world.ledger)
    for key, z, static in (("station", 0, "true"), ("ship", 3000, "false")):
        world.grids[key] = world.node(
            N1,
            f"/trash-test-spawn?x=700000&y=0&z={z}&static={static}&blocks=27",
            "POST",
        )["grid"]
    pair = world.node(
        N1, "/lifecycle-test-pair?x=700000&y=0&z=9000&name=return-pair", "POST"
    )
    bench.record("pair", pair)
    time.sleep(3)
    world.node(N1, f"/lifecycle-test-connect?connector={pair['shipConnector']}", "POST")
    world.grids["pair-station"], world.grids["pair-ship"] = (
        pair["station"],
        pair["ship"],
    )
    acceptor = world.node(N1, "/identity-test-create?name=return-acceptor", "POST")[
        "identityId"
    ]
    world.acceptor = acceptor
    wait_until(
        lambda: all(
            world.node(n, f"/identity-test-status?identityId={acceptor}").get("exists")
            for n in (N1, N2, "wa-1")
        ),
        120,
        "the acceptor on every node",
    )
    world.node(N1, f"/banking-test-change?ownerId={acceptor}&amount=250000", "POST")
    time.sleep(5)
    world.contract(accept=False)
    world.contract(accept=True)
    api = world.join(CLIENT_ID)
    wait_until(
        lambda: world.row(CLIENT_ID).get("Character"), 60, "the first body's row"
    )
    here = world.row(CLIENT_ID)["Node"]
    x, y, z = world.node(
        here, f"/fast-test-velocity?entity={world.row(CLIENT_ID)['Character']}"
    )["position"]
    y += 5000  # clear of the fixture whose medical room the player came from
    world.node(here, f"/teleport?client={CLIENT_ID}&x={x}&y={y + 8}&z={z}", "POST")
    ship = world.node(
        here, f"/pilot-test-ship?x={x}&y={y}&z={z}&owner={world.fixtures.owner}", "POST"
    )
    bench.record("piloted", ship)
    world.grids["piloted"] = ship["grid"]
    time.sleep(8)  # the client has the ship
    seat = next(s for s in ship["seats"] if s["subtype"] == "LargeBlockCockpitSeat")[
        "block"
    ]
    world.node(here, f"/pilot-test-seat?client={CLIENT_ID}&block={seat}", "POST")
    wait_until(
        lambda: (_character(api) or {}).get("state") == "sitting", 30, "the pilot sits"
    )
    world.join(SECOND)
    wait_until(lambda: world.row(SECOND).get("Character"), 60, "the second body's row")
    world.give(CLIENT_ID, 11)
    world.give(SECOND, 22)
    time.sleep(5)
    bench.kill_client(SECOND)
    for client in (CLIENT_ID, SECOND):
        world.bodies[client] = world.row(client)["Character"]


def play(world: World) -> None:
    bench = world.bench
    world.keep_unpowered()
    bench.cluster.handover_config(
        {
            "unit.idleSeconds": "3600",
            "dormant.enabled": "false",
            "offline.enabled": "false",
        }
    )
    bench.cluster.post("/automatic/pause")
    wait_settled(bench, world.all_grids())
    api = world.join(CLIENT_ID)
    bench.check(
        "the build under test has the pilot in the seat",
        (_character(api) or {}).get("state") == "sitting",
    )
    owned = {
        grid: unit
        for grid, (_, unit) in partitions_of(bench, world.all_grids()).items()
    }
    before = {row["Unit"]: row["Node"] for row in _owners(bench)}
    todo = sorted(set(owned.values()))
    for unit in todo:
        bench.cluster.post(
            f"/registry/units/pin?unit={unit}&node={N2 if before.get(unit) == N1 else N1}"
        )

    def moved():
        rows = {row["Unit"]: row for row in _owners(bench)}
        roles = {name: bench.node_units(name) for name in (N1, N2)}
        return all(
            rows[unit]["Node"] != before[unit]
            and not rows[unit]["Grant"]
            and roles[rows[unit]["Node"]].get(unit, {}).get("role") == "sim"
            for unit in todo
        )

    wait_until(moved, 600, "every unit on the other node")
    bench.check(
        "every unit changed its node on the build under test",
        True,
        f"{len(todo)} units",
    )
    for key, row in world.fixtures.rows.items():
        if key in ("TextPanel", "LCDPanelsBlock", "CargoContainer", "Beacon"):
            text = f"written by the new build on {key}"
            world.node(
                world.holder(row["grid"]),
                f"/return-test-text?block={row['block']}&text={quote(text)}",
                "POST",
            )
            world.texts[row["grid"]] = text
    for key in ("station", "ship"):
        answer = world.node(
            world.holder(world.grids[key]),
            f"/return-test-blocks?grid={world.grids[key]}",
            "POST",
        )
        bench.check(
            f"{key}: a block removed and one added",
            answer["before"] == answer["after"] == 27,
            json.dumps(answer),
        )
    changed = world.node(N1, "/changes-ship?x=700000&y=0&z=20000&armor=300", "POST")[
        "grid"
    ]
    world.grids["changed"] = changed
    time.sleep(2)
    world.node(N1, f"/rich-test-act?grid={changed}&action=top", "POST")
    world.node(N1, f"/changes-run?grid={changed}&mode=all&every=10&seed=3067", "POST")
    time.sleep(30)
    bench.record("changes", world.node(N1, f"/changes-stop?grid={changed}", "POST"))
    _move_unit(bench, changed, N2, timeout=300)
    world.contract(accept=False)
    world.contract(accept=True)
    world.node(N2, f"/banking-test-change?ownerId={world.acceptor}&amount=777", "POST")
    world.give(CLIENT_ID, 100)
    time.sleep(10)


def leave(world: World, how: str) -> dict:
    """The state the old build has to have again, then the end of the build under test."""
    bench = world.bench
    grid = world.grids["changed"]
    holder = world.holder(grid)
    for block in states(bench, [grid], ob=False)[holder][grid]["fat"]:
        if "queue" in block["facts"] and block["facts"].get("enabled"):
            world.node(
                holder,
                f"/block-test-act?block={block['entityId']}&action=toggle",
                "POST",
            )
    before = world.snapshot()
    world.expected = {
        "money": world.money(),
        "marks": {CLIENT_ID: world.marks(CLIENT_ID), SECOND: world.marks(SECOND)},
        "pair": world.node(world.holder(world.grids["pair-ship"]), pair_query(world)),
    }
    bench.record("expected", {"grids": before, **world.expected})
    if how == "clean":
        stop(bench, "the build under test")
        return before
    bench.cluster.handover_config(
        {"ghost.buildMs": "4", "unit.saveSeconds": "5", "unit.saveMaxSeconds": "20"}
    )
    time.sleep(
        140
    )  # the next save of a unit is up to 120 s away, planned before the change
    bench.cluster.node("wa-1", "/global-save-capture", "POST", timeout=120)
    time.sleep(15)
    bench.cluster.kill()
    # The old Gateway starts only when the killed nodes' leases are over: until then they count as running on a node link
    # it can't read ("This Gateway build cannot take over the running nodes").
    time.sleep(2 * int(os.environ["CLUSTER_LEASE_TTL_SECONDS"]))
    for client in (CLIENT_ID, SECOND):
        bench.kill_client(client)
    return before


def runs_on(entry: str) -> bool:
    if RUNS_ON.search(entry):
        return True
    values = re.search(r"/IntegrityPercent: ([\d.]+) != ([\d.]+)$", entry)
    return bool(values) and abs(float(values[1]) - float(values[2])) < 0.0001


def pair_query(world: World) -> str:
    station, ship = world.grids["pair-station"], world.grids["pair-ship"]
    return f"/dock-handover-test-state?grids={station},{ship}&base={station}"


def back(
    world: World, before: dict, minutes: float, known: dict[str, str], how: str
) -> None:
    bench = world.bench
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    warm(bench, "the old build on the new build's data", how == "clean")
    bench.cluster.handover_config({"offline.enabled": "false", "npc.sweepSeconds": "0"})
    world.keep_unpowered()
    began = time.time()
    bench.record(
        "trash", {n: world.node(n, "/admin-sync-trash") for n in ("wa-1", N1, N2)}
    )
    bench.cluster.post("/automatic/pause")
    try:
        after = world.snapshot()
    except ClusterError as error:
        bench.check("every grid settled on the old build", False, str(error)[:400])
        seen = states(bench, world.all_grids())
        after = {
            g: {
                "nodes": [n for n, r in seen.items() if g in r],
                **next((r[g] for r in seen.values() if g in r), {}),
            }
            for g in world.all_grids()
        }
    bench.record("after", after)
    missing = {
        grid: row["nodes"] for grid, row in after.items() if len(row["nodes"]) != 1
    }
    bench.check(
        f"every one of {len(before)} grids is on one node",
        not missing,
        json.dumps(missing)[:400],
    )
    names = {world.fixtures.rows[k]["grid"]: k for k in world.fixtures.rows} | {
        g: k for k, g in world.grids.items()
    }
    both = [g for g in before if g not in missing and before[g].get("sector")]
    counts = {
        names.get(g, g): (before[g]["blocks"], after[g]["blocks"])
        for g in both
        if before[g]["blocks"] != after[g]["blocks"]
    }
    bench.check("every grid has its block count", not counts, json.dumps(counts)[:400])
    diffs = grid_diffs(
        bench,
        [(before[g]["sector"], after[g]["sector"]) for g in both],
        [str(names.get(g, g)) for g in both],
    )
    differs = {
        str(names.get(g, g)): kept
        for g, d in zip(both, diffs)
        if (kept := [e for e in d if not runs_on(e)])
    }
    bench.record("diffs", differs)
    bench.check(
        f"{len(both)} grids are equal field by field (inventories included)",
        not differs,
        json.dumps(differs)[:1500],
    )
    texts = {names[g]: t in after[g].get("sector", "") for g, t in world.texts.items()}
    bench.check(
        "the new build's texts are there",
        bool(texts) and all(texts.values()),
        json.dumps(texts),
    )

    pair = world.node(world.holder(world.grids["pair-ship"]), pair_query(world))
    bench.record("pair-after", {"before": world.expected["pair"], "after": pair})
    connected = json.dumps(world.expected["pair"]).count("Connected"), json.dumps(
        pair
    ).count("Connected")
    bench.check(
        "the docked pair is still docked",
        connected[0] > 0 and connected[0] == connected[1],
        str(connected),
    )
    money = world.money()
    bench.check(
        "the bank accounts are the same",
        money == world.expected["money"],
        json.dumps([world.expected["money"], money]),
    )
    row = world.fixtures.rows["ContractBlock"]
    offers = world.node(
        world.holder(row["grid"]), f"/contract-test-offers?block={row['block']}"
    )
    bench.record("offers", offers)
    bench.check(
        "the open contracts are offered",
        all(str(c) in json.dumps(offers) for c in world.offered),
        f"{world.offered}",
    )
    for contract, identity in world.active.items():
        world.ledger.wait_listed(
            f"accepted contract {contract} is active on every node",
            contract,
            identity,
            True,
        )

    for client, label in (
        (CLIENT_ID, "the pilot"),
        (SECOND, "the player who was offline"),
    ):
        bench.check(
            f"{label}: the body is known before the login",
            world.row(client).get("Character") == world.bodies[client],
            json.dumps(world.row(client))[:300],
        )
    apis = {client: world.join(client) for client in (CLIENT_ID, SECOND)}
    time.sleep(10)
    for client, label in (
        (CLIENT_ID, "the pilot"),
        (SECOND, "the player who was offline"),
    ):
        marks, wanted = world.marks(client), world.expected["marks"][client]
        same = world.row(client).get("Character") == world.bodies[client]
        bench.check(
            f"{label}: the same body with the same items",
            same and wanted and marks == wanted,
            f"{wanted} -> {marks}, {json.dumps(world.row(client))[:200]}",
        )
    bench.check(
        "the pilot still sits in the ship",
        (_character(apis[CLIENT_ID]) or {}).get("state") == "sitting",
        json.dumps(_character(apis[CLIENT_ID]))[:200],
    )

    time.sleep(max(0, minutes * 60 - (time.time() - began)))
    later = states(bench, world.all_grids(), ob=False)
    lost = [
        names.get(g, g)
        for g in world.all_grids()
        if sum(g in rows for rows in later.values()) != 1
    ]
    bench.check(
        f"every grid is still on one node after {minutes:g} minutes",
        not lost,
        str(lost)[:300],
    )
    bench.check(
        "both players are still in the game",
        all(_character(api) for api in apis.values()),
    )
    fresh = {
        kind: line
        for kind, line in errors(bench, world.sizes).items()
        if kind not in known
    }
    bench.record("new-errors", fresh)
    bench.check(
        "no kind of error the old build didn't have before",
        not fresh,
        json.dumps(list(fresh.values()))[:1500],
    )
    stop(bench, "the old build at the end")


def scenario(bench, how: str, minutes: float) -> None:
    source = source_build()
    seed = bench.cluster.config.units_seed
    under_test = use_source_build(bench, source)
    bench.cluster.config.units_seed = seed
    world = World(bench)
    make(world)
    known = errors(bench)
    stop(bench, "the old build")
    known |= errors(bench)
    bench.record("known-errors", known)
    under_test()
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    warm(bench, "the build under test", True)
    play(world)
    before = leave(world, how)
    bench.record("errors-under-test", errors(bench))
    root = bench.cluster.config.root
    world.sizes = {
        n: (root / f"{n}.log").stat().st_size for n in ("wa-1", N1, N2, "gateway")
    }
    use_source_build(bench, source)
    bench.cluster.config.units_seed = seed
    back(world, before, minutes, known, how)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--stop", choices=("clean", "kill"), default="clean")
    parser.add_argument("--minutes", type=float, default=10)
    args = parser.parse_args()
    source_build()
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime(
        f"%Y%m%d-%H%M%SZ-return-{args.stop}"
    )
    results.mkdir(parents=True, exist_ok=True)

    def run(bench):
        scenario(bench, args.stop, args.minutes)

    run.regular_nodes = 2
    outcome = bench_module.run_scenario(
        run,
        "P2-OLD-BUILD-RETURN",
        "SE-3067: the old build starts on what the build under test saved",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    for item in outcome.checks:
        print(
            ("ok     " if item.passed else "FAILED ")
            + item.label
            + (f" - {item.detail}" if item.detail else "")
        )
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    os.environ.setdefault("CLUSTER_LEASE_TTL_SECONDS", "6")
    sys.exit(main())
