"""SE-3439: a start divides the units loaded at the stop over the region's nodes (P2-START-SPLIT).

    python Test/start_split_scenario.py [--ships 30] [--blocks 3000] [--watch 240] [--clients 2] [--old]

WA and three nodes (Test/'s virtualenv, host.env; run it alone on the host). Every node gets a third of the ships, each
with a script that burns BURN ms in every frame: the nodes run at full speed, one node alone can't. Beside them:

  blocks   a static cube of --blocks armor blocks for each ship, far from it: what a start has to load
  close    ships 1 and 2, 3 and 4, 5 and 6 are 300 m apart (within unit.nearMeters)
  docked   three ships docked to a station by their connector
  players  client 1 sits in the cockpit of its ship, client 2 is on foot beside its own; both log off before the stop

Then the cluster stops and starts twice, its nodes STAGGER s apart as on a host that starts many, first with
unit.startSplit off, then on, and joins the players again. Each of these starts is sampled every 2 s: who owns and who
simulates each unit, and each node's sim speed and load. Prints for each start the blocks per node, the seconds until
every unit is loaded and until every node stays at 0.95 or more, and the moves after it. In a third start two nodes
serve LATE s after they registered, and client 2, whose ship is on one of them, asks to join before (not with --old or
fewer clients). --old is for a Gateway without the switch: both starts are then the same.
"""

from __future__ import annotations

import argparse
import json
import threading
import time
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from group_crowd_scenario import BURNER, CLIENTS, Crowd, post
from rotation_aboard_scenario import row
from scenarios_wa_ops import _try

NODES = ["node-1", "node-2", "node-3"]
BURN = 0.9  # ms in every frame
APART = 40_000.0
CLOSE = 3  # pairs of ships
DOCKED = 3
LATE = 50  # s after its registration a late node of the third start serves
STEADY = 15  # s at full speed
STAGGER = 8  # s


class Start:
    """Samples a start from before the first process runs."""

    def __init__(self, bench, blocks: dict[int, int]):
        self.bench, self.blocks = bench, blocks
        self.samples: list[dict] = []
        self.stop = threading.Event()
        self.began = time.monotonic()
        self.thread = threading.Thread(target=self.watch, daemon=True)
        self.thread.start()

    def sample(self, pool) -> dict:
        at = round(time.monotonic() - self.began, 1)

        def node(name: str, path: str):
            return _try(self.bench.cluster.node, name, path)

        reports = list(pool.map(lambda n: node(n, "/partitions") or {}, NODES))
        units = list(pool.map(lambda n: node(n, "/units") or [], NODES))
        # After the nodes: a unit one of them has loaded got its owner before that.
        rows = _try(self.bench.cluster.get, "/registry/units") or []
        return {
            "t": at,
            "owners": {
                r["Unit"]: f"{r['Owner']['Node']}@{r['Epoch']}"
                for r in rows
                if isinstance(r, dict) and not r.get("Offline")
            },
            "sims": [[u["unit"] for u in here if u["role"] == "sim"] for here in units],
            "sim": [round(r.get("simulationRatio") or 0, 2) for r in reports],
            "load": [round((r.get("unitsLoadUs") or 0) / 1000) for r in reports],
        }

    def watch(self) -> None:
        with ThreadPoolExecutor(6) as pool:
            while not self.stop.is_set():
                begun = time.monotonic()
                try:
                    self.samples.append(self.sample(pool))
                except Exception as error:  # noqa: BLE001 - the next one
                    print(f"INFO sample: {error}", flush=True)
                self.stop.wait(max(0.0, 2 - (time.monotonic() - begun)))

    def end(self) -> dict:
        self.stop.set()
        self.thread.join()
        wanted = set(self.blocks)
        loaded = next(
            (s for s in self.samples if wanted <= {u for n in s["sims"] for u in n}),
            None,
        )
        result = {
            "twice": sorted(
                {
                    u
                    for s in self.samples
                    for u, n in Counter(u for n in s["sims"] for u in n).items()
                    if n > 1
                }
            ),
            "loaded s": loaded and loaded["t"],
        }
        if loaded is None:
            return result
        first = {u: o.split("@")[0] for u, o in loaded["owners"].items()}
        result["units"] = {n: sum(first.get(u) == n for u in wanted) for n in NODES}
        result["blocks"] = {
            n: sum(b for u, b in self.blocks.items() if first.get(u) == n)
            for n in NODES
        }
        result["first"] = first
        after = [s for s in self.samples if s["t"] >= loaded["t"]]
        slow = [s["t"] for s in after if min(s["sim"]) < 0.95]
        end = after[-1]["t"]
        steady = (slow[-1] if slow else loaded["t"]) + 2
        result["full speed s"] = steady if end - steady >= STEADY else None
        result["slowest"] = min(min(s["sim"]) for s in after)
        result["moves"] = sum(
            a["owners"].get(u) != b["owners"].get(u)
            for a, b in zip(after, after[1:])
            for u in wanted
            if u in a["owners"] and u in b["owners"]
        )
        for s in after[::10]:
            print(
                f"TIME {s['t']:5.0f} s  sim {s['sim']}  load {s['load']} ms/s",
                flush=True,
            )
        return result


def grid_unit(bench, grid: int) -> int:
    for node in NODES:
        found = (
            _try(bench.cluster.node, node, f"/partition-of?entity={grid}") or {}
        ).get("unit")
        if found:
            return found
    raise RuntimeError(f"no node knows grid {grid}")


def dock(bench, node: str, at: list[float]) -> tuple[int, int]:
    """A ship docked to a station, as group_crowd_scenario does."""
    pair = bench.cluster.node(
        node,
        f"/lifecycle-test-pair?x={at[0]}&y={at[1]}&z={at[2]}&lift=10",
        "POST",
    )
    time.sleep(3)
    bench.cluster.node(
        node, f"/lifecycle-test-move?grid={pair['ship']}&dx=0&dy=-10.15&dz=0", "POST"
    )
    path = f"/lifecycle-test-connect?connector={pair['shipConnector']}"
    wait_until(
        lambda: bench.cluster.node(node, path, "POST").get("connected") is True,
        60,
        "the connectors lock",
    )
    return pair["station"], pair["ship"]


def start_nodes(bench, label: str) -> None:
    cluster = bench.cluster
    cluster.start(["wa-1", NODES[0]])
    # The stop drained the slots. A managed deployment's start plans all of them before a node registers.
    for node in NODES:
        slot = {"SlotKey": node, "Host": "host", "Role": "Regular"}
        wait_until(
            lambda: "error"
            not in _try(
                cluster.post,
                "/registry/node-plan",
                body=slot | {"Desired": "Wanted"},
            ),
            30,
            f"{label}: {node} is planned",
        )
    bench.record(f"plan {label}", cluster.get("/registry/node-plan"))
    for node in NODES[1:]:
        time.sleep(STAGGER)
        cluster.start_node(node)


def early_join(bench, unit: int) -> dict:
    """Once more, and the node that gets the ship of the player on foot serves late: the player asks to join before."""
    cluster, client = bench.cluster, CLIENTS[1]

    def ship() -> dict:
        return next(r for r in cluster.get("/registry/units") if r["Unit"] == unit)

    def owner() -> str:
        return ship()["Owner"]["Node"]

    time.sleep(40)  # the save of the body alone
    for other in list(bench.clients):
        bench.kill_client(other)
    time.sleep(15)
    # Without this the join waits 120 s for the body's old node first.
    cluster.handover_config({"character.lostNodeSeconds": "5"})
    # Only one node serves at once. The ship can go to any of them: start again until it gets a late one.
    for attempt in range(1, 5):
        first, epoch = next(n for n in NODES if n != owner()), ship()["Epoch"]
        bench.check(f"early {attempt}: stops cleanly", cluster.stop(grace=240))
        for node in NODES:
            env = cluster.config.node_env_by_id.setdefault(node, {})
            env["CLUSTER_TEST_SERVING_DELAY_MS"] = str(
                0 if node == first else LATE * 1000
            )
        start_nodes(bench, f"early {attempt}")
        cluster.wait_ready(serving=True, nodes=[first])
        wait_until(lambda: ship()["Epoch"] > epoch, 60, "the start divides the units")
        if (late := owner()) != first:
            break
        cluster.wait_ready(serving=True)
    bench.check("early: the ship is on a node that serves late", late != first, late)
    bench.launch_client(client, remote_port=24159)
    bench.attach_api(client)
    log, held = cluster.config.root / "gateway.log", f"Holding join for client {client}"
    wait_until(lambda: held in log.read_text(errors="replace"), LATE, held)
    node_log = (cluster.config.root / f"{late}.log").read_text(errors="replace")
    bench.check(
        "early: the player asks to join before that node serves",
        "node_state=Serving" not in node_log,
    )
    bench.wait_spawned(client)
    body = row(bench, client)
    bench.check(
        "early: the player on foot waits for the node of its ship and joins there",
        owner() == late == body.get("Node"),
        json.dumps([body, owner(), late, first]),
    )
    return {"ship": late, "served first": first, "starts": attempt}


def scenario(
    bench, ships: int, blocks: int, watch: float, clients: int, old: bool
) -> None:
    cluster = bench.cluster
    bench.start_cluster()
    cluster.handover_config(
        {
            "offline.enabled": "false",
            "npc.sweepSeconds": "0",
            "unit.idleSeconds": "7200",
            "unit.placement": "false",
        }
    )
    script = BURNER.replace("BURN", str(BURN))
    spawned: dict[str, tuple[int, int]] = {}
    for i in range(ships):
        node = NODES[i % 3]
        # Ships 2k and 2k + 1 of the first CLOSE pairs are neighbors; each pair is on one node.
        pair, second = divmod(i, 2)
        x = APART * (i + 1)
        if i < 2 * CLOSE:
            node, x = NODES[pair], APART * (pair + 1) + 300 * second
        made = post(
            bench,
            node,
            "/flight-test-spawn",
            {"kind": "script", "at": [x, 0.0, 0.0], "route": [], "program": script},
        )
        spawned[f"ship {i + 1}"] = (made["grid"], 10)
        cube = cluster.node(
            node,
            f"/trash-test-spawn?x={APART * (i + 1)}&y={APART}&z=0&static=true&blocks={blocks}",
            "POST",
        )
        spawned[f"cube {i + 1}"] = (cube["grid"], blocks)
    for i in range(DOCKED):
        station, ship = dock(bench, NODES[i], [APART * (i + 1), -APART, 0.0])
        spawned[f"station {i + 1}"], spawned[f"docked {i + 1}"] = (station, 10), (
            ship,
            10,
        )
    crowd = Crowd(bench)
    for i, client in enumerate(CLIENTS[:clients]):
        bench.launch_client(client, remote_port=24158 + i)
        bench.attach_api(client)
        bench.wait_spawned(client)
        at = [APART * (i + 1), 0.0, APART]
        if i == 0:
            spawned["seated"] = (crowd.seat(i, at)["grid"], 10)
            crowd.pin(spawned["seated"][0])
            continue
        body = row(bench, client)
        made = post(
            bench,
            body["Node"],
            "/flight-test-spawn",
            {
                "kind": "script",
                "at": at,
                "route": [],
                "program": "public void Main() {}",
            },
        )
        spawned["on foot"] = (made["grid"], 10)
        px, py, pz = (bench.living_character(client) or {})["position"]
        cluster.node(
            body["Node"],
            f"/test-position?entity={body['Character']}&relativeTo={body['Character']}"
            f"&x={at[0] - px}&y={at[1] + 40 - py}&z={at[2] - pz}",
            "POST",
        )
    time.sleep(40)  # unit saves, load averages and the saves of bodies alone
    units = {name: grid_unit(bench, grid) for name, (grid, _) in spawned.items()}
    sizes: Counter = Counter()
    for name, (_, size) in spawned.items():
        sizes[units[name]] += size
    bench.record("units", units)
    bench.check(
        "setup: each docked ship is one unit with its station",
        all(
            units[f"station {i + 1}"] == units[f"docked {i + 1}"] for i in range(DOCKED)
        ),
    )
    for client in list(bench.clients):
        bench.kill_client(client)
    time.sleep(15)

    results = {}
    for split in (False, True):
        label = "split" if split else "before"
        if not old:
            cluster.handover_config({"unit.startSplit": str(split).lower()})
        cluster.handover_config({"unit.placement": "true"})
        before = Counter(
            r["Owner"]["Node"]
            for r in cluster.get("/registry/units")
            if not r.get("Offline") and r["Unit"] in sizes
        )
        bench.check(f"{label}: the cluster stops cleanly", cluster.stop(grace=240))
        start = Start(bench, dict(sizes))
        start_nodes(bench, label)
        cluster.wait_ready(serving=True)
        ready = round(time.monotonic() - start.began, 1)
        wait_until(
            lambda: start.samples
            and set(sizes) <= {u for n in start.samples[-1]["sims"] for u in n},
            300,
            f"{label}: every unit is loaded",
        )
        time.sleep(watch)
        result = start.end() | {"ready s": ready, "units at the stop": dict(before)}
        bench.record(f"samples {label}", start.samples)
        first = result.pop("first")
        results[label] = result
        print(f"START {label}: {json.dumps(result)}", flush=True)
        bench.check(f"{label}: no unit on two nodes", not result["twice"])
        if not split:
            continue
        counts, size = result["units"].values(), result["blocks"].values()
        bench.check(
            "split: every node gets its share of the blocks",
            max(size) <= 1.34 * sum(size) / 3 and min(counts) > 0,
            json.dumps([result["units"], result["blocks"]]),
        )
        bench.check(
            "split: close ships start on one node",
            all(
                first[units[f"ship {2 * i + 1}"]] == first[units[f"ship {2 * i + 2}"]]
                for i in range(CLOSE)
            ),
        )
        bench.check(
            "split: every node runs at full speed",
            result["full speed s"] is not None,
            json.dumps(result),
        )
        for i, client in enumerate(CLIENTS[:clients]):
            name = ("seated", "on foot")[i]
            bench.launch_client(client, remote_port=24158 + i)
            bench.attach_api(client)
            bench.wait_spawned(client)
            body = row(bench, client)
            owner = next(
                r["Owner"]["Node"]
                for r in cluster.get("/registry/units")
                if r["Unit"] == units[name]
            )
            bench.check(
                f"split: the player {name} joins where its ship is",
                body.get("Node") == owner
                and (i == 1 or body.get("Carrier") == units[name]),
                json.dumps([body, owner]),
            )
    if clients == 2 and not old:
        results["early"] = early_join(bench, units["on foot"])
    bench.exercised(**results)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--ships", type=int, default=30)
    parser.add_argument("--blocks", type=int, default=3000)
    parser.add_argument("--watch", type=float, default=240)
    parser.add_argument("--clients", type=int, default=2, choices=(0, 1, 2))
    parser.add_argument("--old", action="store_true")
    args = parser.parse_args()
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime(
        "%Y%m%d-%H%M%SZ-start-split"
    )
    results.mkdir(parents=True, exist_ok=True)

    def run(bench):
        scenario(bench, args.ships, args.blocks, args.watch, args.clients, args.old)

    run.regular_nodes = len(NODES)
    outcome = bench_module.run_scenario(
        run,
        "P2-START-SPLIT",
        "SE-3439: a start divides the units over the region's nodes",
        "2",
        results,
    )
    for c in outcome.checks:
        print(("PASS " if c.passed else "FAIL ") + c.label + f"  [{c.detail[:700]}]")
    print(
        f"{'PASS' if outcome.passed else 'FAIL'} {outcome.error or ''} results: {results}"
    )
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
