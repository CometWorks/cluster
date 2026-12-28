"""SE-3306: a world with more than 4096 antennas, most of them on offline units, keeps chat fast and nodes in step.

    python Test/antenna_cap_scenario.py [--below 150] [--stations 200] [--lines 20]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, and one client at the end. Every station has 25 radio antennas. Node-1 spawns --below stations (3750 antennas) and
the Registry unloads them all, so their antennas stay in the graph as offline ones. Then it does the same up to
--stations (5000 antennas). Each time --lines chat lines go through the World Authority. At the end node-2 restarts and
gets the whole graph as one snapshot, with chat going on. Then a client joins and chats.

Before SE-3306 both nodes refused every antenna message above 4096 and asked for the whole graph again without end. On
live those snapshots filled the World Authority's queue and chat came 37 s late. The delay depends on the link: on one
host it can stay short on an old build too, so the refusals and the nodes' antenna counts are what tells the builds apart.

PASS when both nodes have every antenna, no node refused an antenna message, every chat line reached both nodes within
2 s (5 s while a node restarts), and no frame of a node took longer than --limit ms once the graph was there. The restarted node's longest frame, its
slowest chat line and the memory of every process are reported. --no-client leaves the client out.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
import time
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
from pathlib import Path

import bench as bench_module
from cluster import ClusterError, wait_until
from scenarios_core import CLIENT_ID, _lines
from unit_antennas_scenario import utc

NODES = ("node-1", "node-2")
WA = "wa-1"
PER_STATION = 25
CHAT_LIMIT_MS = 2000
# While a node starts, chat waits behind the snapshot of the whole graph that the node asked for.
RESTART_CHAT_LIMIT_MS = 5000
# Beyond the antennas' range of 1 km. Side by side, every antenna reaches every other and each frame takes half a second.
SPACING = 3000
REFUSED = r"(?i)(invalid antenna graph|antenna graph delta|exceeds the entry cap)"
SENDER = 76561190000003306


def antennas(bench, name: str) -> int:
    try:
        return len(bench.cluster.node(name, "/antenna-graph", timeout=120)["entries"])
    except ClusterError as error:
        print(f"[antennas] {name}: {error}", flush=True)
        return -1


def memory(bench, names=(*NODES, WA)) -> dict[str, int]:
    """Resident MB of each process of this cluster; others may run on the host."""
    result = {}
    for name in names:
        data = re.escape(str(bench.run_root / f"{name}-data"))
        pids = subprocess.run(
            ["pgrep", "-f", "--", f"-path {data}( |$)"], capture_output=True, text=True
        ).stdout.split()
        # The shell that started the node carries the same command line and is small.
        result[name] = max(
            int(
                re.search(r"VmRSS:\s+(\d+)", Path(f"/proc/{pid}/status").read_text())[1]
            )
            // 1024
            for pid in pids
        )
    return result


def rows(bench) -> list[dict]:
    return bench.cluster.get("/registry/units")


def add_offline(bench, first: int, last: int) -> None:
    """Stations FIRST to LAST on node-1, all unloaded once their antennas are reported and saved."""

    def spawn(n: int) -> int:
        x, y, z = n % 15 - 7, n // 15 % 15 - 7, n // 225
        path = (
            f"/antenna-station-spawn?x={x * SPACING}&y={y * SPACING}&z={60000 + z * SPACING}"
            f"&size=8&more={PER_STATION - 1}"
        )
        return int(bench.cluster.node(NODES[0], path, "POST", timeout=120)["grid"])

    with ThreadPoolExecutor(8) as pool:
        made = set(pool.map(spawn, range(first, last)))
    wait_until(
        lambda: made <= {int(r["Unit"]) for r in rows(bench)},
        240,
        f"the {len(made)} stations are units",
    )
    # Their first save, and the report of their antennas that stays with an offline unit (every 5 s).
    time.sleep(30)

    def unloaded() -> bool:
        left = [r for r in rows(bench) if int(r["Unit"]) in made and not r["Offline"]]
        for row in left:
            try:
                bench.cluster.post(f"/registry/units/unload?unit={row['Unit']}")
            except ClusterError:
                pass  # its unload is on the way, or its save isn't: the next round looks again
        return not left

    wait_until(unloaded, 600, f"the {len(made)} stations are offline", interval=5)
    try:
        wait_until(
            lambda: antennas(bench, WA) >= last * PER_STATION,
            120,
            f"the World Authority has {last * PER_STATION} antennas",
            interval=5,
        )
    except ClusterError as error:
        print(f"[antennas] {error}", flush=True)  # the phase's check fails on it
    time.sleep(15)


def chat(bench, label: str, count: int, names=NODES) -> dict:
    """COUNT lines two seconds apart, and how long each took from the World Authority to each node."""
    pattern = rf"chat relayed .*sender={SENDER} .*sinceAcceptMs="
    before = {name: len(_lines(bench, name, pattern)) for name in names}
    for n in range(count):
        bench.cluster.node(
            WA, f"/chat-send?sender={SENDER}&text={label}-{n}", "POST", timeout=60
        )
        time.sleep(2)

    def delays(name: str) -> list[int]:
        lines = _lines(bench, name, pattern)[before[name] :]
        return [int(re.search(r"sinceAcceptMs=(-?\d+)", line)[1]) for line in lines]

    try:
        wait_until(
            lambda: all(len(delays(name)) >= count for name in names),
            90,
            "every line arrived",
        )
    except ClusterError:
        pass  # the check below shows the count
    result = {
        name: {"lines": len(d), "maxMs": max(d, default=None)}
        for name in names
        for d in [delays(name)]
    }
    bench.record(f"chat-{label}", result)
    return result


def frames(bench, name: str, since: float) -> list[int]:
    """NAME's frames over 50 ms since then, longest first."""
    found = bench.cluster.node(name, "/hitches", timeout=120)["hitches"]
    return sorted(
        (round(r["Ms"]) for r in found if utc(r["Utc"]) >= since), reverse=True
    )


def longest(bench, name: str) -> list[dict]:
    """NAME's five longest frames since its start, with what the recorder knows of each."""
    found = bench.cluster.node(name, "/hitches", timeout=120)["hitches"]
    return sorted(found, key=lambda r: -r["Ms"])[:5]


def client(bench, lines: int) -> None:
    """A client joins the full graph, sends LINES chat lines and must see as many of the cluster's own."""
    bench.cluster.handover_config({"unit.placement": "true"})
    api = bench.start_client(CLIENT_ID, render=False)
    bench.wait_spawned(CLIENT_ID)
    api.get_chat_messages(0)  # Remote logs received chat from its first chat call on
    pattern = rf"chat relayed .*sender={CLIENT_ID} .*sinceAcceptMs=(-?\d+)"
    received = []

    def sent(name: str) -> list[int]:
        return [int(re.search(pattern, x)[1]) for x in _lines(bench, name, pattern)]

    def seen(text: str) -> bool:
        messages = api.get_chat_messages(0).get("messages") or []
        return any(text in (m.get("Text") or "") for m in messages)

    for n in range(lines):
        api.send_chat(f"SE-3306 from the client {n}")
        text = f"SE-3306-to-the-client-{n}"
        begin = time.time()
        bench.cluster.node(
            WA, f"/chat-send?sender={SENDER}&text={text}", "POST", timeout=60
        )
        try:
            wait_until(lambda: seen(text), 60, text, interval=0.2)
            received.append(round((time.time() - begin) * 1000))
        except ClusterError:
            received.append(None)
        time.sleep(3)  # the game drops a player's next line when it comes too soon
    try:
        wait_until(lambda: all(len(sent(n)) >= lines for n in NODES), 60, "its lines")
    except ClusterError:
        pass
    delays = {name: sent(name) for name in NODES}
    result = {"sentSinceAcceptMs": delays, "receivedAfterMs": received}
    bench.record("client", result)
    print("ROW client " + json.dumps(result), flush=True)
    bench.check(
        f"client: its {lines} chat lines reached both nodes within {CHAT_LIMIT_MS} ms",
        all(len(d) == lines and max(d) <= CHAT_LIMIT_MS for d in delays.values()),
        json.dumps(delays),
    )
    bench.check(
        f"client: it received {lines} lines, each within {CHAT_LIMIT_MS + 1000} ms",
        all(ms is not None and ms <= CHAT_LIMIT_MS + 1000 for ms in received),
        json.dumps(received),
    )


def phase(bench, label: str, stations: int, lines: int, limit: int) -> None:
    begin = time.time()
    refused = {name: len(_lines(bench, name, REFUSED)) for name in NODES}
    delays = chat(bench, label, lines)
    # Before /antenna-graph, which itself takes a long frame.
    slow = {name: frames(bench, name, begin)[:8] for name in (*NODES, WA)}
    result = {
        "antennas": {name: antennas(bench, name) for name in (*NODES, WA)},
        "refused": {
            name: len(_lines(bench, name, REFUSED)) - refused[name] for name in NODES
        },
        "chat": delays,
        "slowFrames": slow,
        "memoryMb": memory(bench),
        "hostLoad": os.getloadavg(),  # 1, 5 and 15 minutes
    }
    bench.record(label, result)
    print(f"ROW {label} " + json.dumps(result), flush=True)
    check(bench, label, result, stations, lines, NODES)
    bench.check(
        f"{label}: no frame of a process took longer than {limit} ms",
        all(max(ms, default=0) <= limit for ms in result["slowFrames"].values()),
        json.dumps(result["slowFrames"]),
    )
    bench.check(
        f"{label}: every chat line reached both nodes within {CHAT_LIMIT_MS} ms",
        all((d["maxMs"] or 0) <= CHAT_LIMIT_MS for d in delays.values()),
        json.dumps(delays),
    )


def check(bench, label: str, result: dict, stations: int, lines: int, chatting) -> None:
    """CHATTING: the nodes that must have relayed every line."""
    bench.check(
        f"{label}: every node has all {stations * PER_STATION} antennas",
        all(result["antennas"][name] == stations * PER_STATION for name in NODES),
        json.dumps(result["antennas"]),
    )
    bench.check(
        f"{label}: no node refused an antenna message",
        not any(result["refused"].values()),
        json.dumps(result["refused"]),
    )
    bench.check(
        f"{label}: all {lines} chat lines arrived on {', '.join(chatting)}",
        all(result["chat"][name]["lines"] == lines for name in chatting),
        json.dumps(result["chat"]),
    )


def run(bench, args) -> None:
    bench.start_cluster()
    # Nobody is near. The Registry must neither unload a station early nor load it again.
    bench.cluster.handover_config(
        {
            "unit.placement": "false",
            "unit.savesPerSecond": "1000",
            "unit.saveBytesPerSecond": "200000000",
            "hitch.thresholdMs": "50",
        }
    )
    add_offline(bench, 0, args.below)
    phase(bench, "below-4096", args.below, args.lines, args.limit)
    add_offline(bench, args.below, args.stations)
    phase(bench, "above-4096", args.stations, args.lines, args.limit)

    # node-2 gets the whole graph at once.
    joining = NODES[1]
    bench.cluster.restart_node(joining)
    bench.cluster.wait_node_log(joining, "Game ready", 600)
    begin = time.time()
    delays = chat(bench, "restart", args.lines)
    # Before /antenna-graph, which itself takes a long frame.
    slow = {name: frames(bench, name, begin)[:8] for name in (*NODES, WA)}
    since_start = longest(bench, joining)
    result = {
        "antennas": {name: antennas(bench, name) for name in (*NODES, WA)},
        # The restart begins a new log, the old one is kept beside it: these are the refusals of the whole run.
        "refused": {name: len(_lines(bench, name, REFUSED)) for name in NODES},
        "chat": delays,
        "slowFrames": slow,
        "memoryMb": memory(bench),
        "hostLoad": os.getloadavg(),  # 1, 5 and 15 minutes
    }
    result["longestSinceStart"] = since_start
    bench.record("restart", result)
    print("ROW restart " + json.dumps(result), flush=True)
    # The restarted node relays no line before it has caught up with the chat (nobody is on it yet), so its count is
    # only reported.
    check(bench, "restart", result, args.stations, args.lines, NODES[:1])
    bench.check(
        f"restart: every chat line that was relayed took at most {RESTART_CHAT_LIMIT_MS} ms",
        all((d["maxMs"] or 0) <= RESTART_CHAT_LIMIT_MS for d in delays.values()),
        json.dumps(delays),
    )
    if not args.no_client:
        client(bench, 5)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--below", type=int, default=150)
    parser.add_argument("--stations", type=int, default=200)
    parser.add_argument("--lines", type=int, default=20)
    parser.add_argument("--limit", type=int, default=500)
    parser.add_argument("--no-client", action="store_true")
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-antenna-cap")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, args)

    outcome = bench_module.run_scenario(
        scenario,
        "P2-ANTENNA-CAP",
        "SE-3306: chat stays fast and nodes keep up with more than 4096 antennas",
        "1",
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
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
