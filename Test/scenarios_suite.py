"""Suite self-checks: the machinery the scenarios stand on, asserted like any other scenario.

SUITE-TPL-01 covers the test utility plugin (``ClusterTestPlugin/``, CleanupPlan step 2):

* with the plugin, every node role answers its test routes, and a moved route runs the plugin's
  handler (a positive control that changes nothing, and a negative control that must fail inside
  the handler, not in route lookup);
* without it, the same deployment still answers every production route of
  ``Docs/Gateway/NodeAPI.md`` and none of the routes that have moved out of the product.
"""

from __future__ import annotations

from collections import Counter
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import random
import time
import uuid
import re

import bench as bench_module
from bench import HOST
from cluster import ClusterError, wait_until
from scenarios_core import _lines

#: Routes the test plugin serves that still exist in the product as well (none should): the self-check
#: skips them in the "moved routes are gone" leg.
STILL_IN_PRODUCT: set[str] = set()
NODE_API = HOST.package / "docs/NodeAPI.md"
UNKNOWN_ROUTE = "unknown cluster control route"


def production_get_routes() -> list[str]:
    """GET routes of NodeAPI.md that need no query parameter (so a 404 can only mean 'no route').
    A table cell lists routes as `GET /cluster/a`, `GET|POST /cluster/b`, `/c` (same verb as the
    previous one) or `GET /cluster/d?x=` (skipped: it needs a parameter)."""
    routes = set()
    for line in NODE_API.read_text().splitlines():
        if not line.startswith("| `"):
            continue
        method = None
        for code in re.findall(r"`([^`]*)`", line.split(" | ")[0]):
            match = re.fullmatch(r"(?:([A-Z|]+) )?(/[A-Za-z0-9/_-]+)(\?.*)?", code.strip())
            if not match:
                continue
            verbs, path, query = match.groups()
            method = verbs or method
            if method and "GET" in method.split("|") and not query:
                routes.add(path.removeprefix("/cluster"))
    return sorted(routes)


def route_state(bench, node_id: str, method: str, path: str) -> tuple[str, str]:
    """('ok' | 'missing' | 'error', detail) for one route on one node."""
    try:
        return "ok", json.dumps(bench.cluster.node(node_id, path, method=method, timeout=30))[:200]
    except ClusterError as error:
        text = str(error)
        if f"-> 404: {UNKNOWN_ROUTE}" in text:
            return "missing", text[:200]
        return "error", text[:200]


def some_entity(bench, timeout: float = 90) -> int:
    """A grid node-1 simulates: a unit is named by the entity id of a grid it was made from. With no player near, a
    unit stays offline, so the fixture's Start Beacon is pinned to node-1 first."""
    from scenarios_core import _move_unit
    from scenarios_saves import START_BEACON

    _move_unit(bench, START_BEACON, "node-1")
    deadline = time.monotonic() + timeout
    while True:
        units = bench.cluster.node("node-1", "/units")
        for row in units or []:
            if row.get("role") == "sim":
                return int(row["unit"])
        if time.monotonic() >= deadline:
            raise ClusterError("node-1 simulates no unit: " + json.dumps(units)[:300])
        time.sleep(2)


def suite_tpl_01(bench) -> None:
    bench.check("the suite built and installed the test plugin", bench_module.TEST_PLUGIN is not None,
                json.dumps({role: str(path) for role, path in (bench_module.TEST_PLUGIN or {}).items()}))
    bench.start_cluster(nodes=["node-1", "wa-1"])
    moved: dict[str, list[str]] = {}
    for node_id, assembly in (("node-1", "ClusterNode"), ("wa-1", "WorldAuthority")):
        try:
            answer = bench.cluster.node(node_id, "/test-plugin")
        except ClusterError as error:
            answer = {"error": str(error)[:200]}
        bench.check(f"{node_id} serves the test plugin built for {assembly}",
                    answer.get("clusterAssembly") == assembly, json.dumps(answer)[:200])
        moved[node_id] = [route for route in answer.get("routes") or [] if route not in STILL_IN_PRODUCT]
    bench.record("test-plugin-routes", moved)
    bench.check("the plugin serves the moved route set (more than the trash group)",
                len(moved.get("node-1") or []) > 50, str(len(moved.get("node-1") or [])))

    entity = some_entity(bench)
    # The unit's role is "sim" before its grids have loaded.
    deadline = time.monotonic() + 30
    while True:
        state, detail = route_state(bench, "node-1", "POST", f"/test-position?entity={entity}&relativeTo={entity}")
        if "Unknown entity" not in detail and "ArgumentExcept" not in detail or time.monotonic() >= deadline:
            break
        time.sleep(1)
    bench.check("a moved route runs: /test-position with a zero offset answers 'positioned'",
                state == "ok" and "positioned" in detail, detail)
    state, detail = route_state(bench, "node-1", "POST", "/test-position?entity=1&relativeTo=2")
    bench.check("the moved route's own handler rejects an unknown entity (negative control)",
                state == "error" and "Unknown entity" in detail, detail)

    # The same deployment without the plugin: production routes stay, moved routes are gone.
    bench.cluster.kill()
    bench.cluster.config.extra_plugins = {"node": [], "wa": []}
    bench.start_cluster(nodes=["node-1", "wa-1"])
    routes = production_get_routes()
    bench.check("NodeAPI.md lists parameterless GET routes to probe", len(routes) >= 10, ", ".join(routes))
    for node_id in ("node-1", "wa-1"):
        missing = {}
        for path in routes:
            state, detail = route_state(bench, node_id, "GET", path)
            if state == "missing":
                missing[path] = detail
        bench.check(f"{node_id} without the plugin serves every production GET route of NodeAPI.md",
                    not missing, json.dumps(missing)[:400])
        # No query parameters: a route that exists answers 400/500 on them, a missing one 404s first.
        present = {}
        for route in moved.get(node_id) or []:
            method, path = route.split(" ", 1)
            method = "GET" if method == "*" else method
            state, detail = route_state(bench, node_id, method, path)
            if state != "missing":
                present[route] = detail
        bench.check(f"{node_id} without the plugin serves none of the {len(moved.get(node_id) or [])} moved routes",
                    bool(moved.get(node_id)) and not present, json.dumps(present)[:400])
    bench.exercised(productionRoutes=len(routes), movedRoutes=len(moved.get("node-1") or []))


def _plugin_services_ready(bench, processes: list[str], timeout: float = 90) -> None:
    """Wait until every process's plugin roster (NodesAsync) lists all of them. start_cluster returns once each node
    logs Serving, but the registry counts a node ready only after its next heartbeat says so; plugin calls in that
    window answer Unavailable/Fenced (T-0256 SDK-02/07 first bench run, 2026-09-26 18:44)."""
    want = sorted(processes)
    seen: dict = {}

    def ready():
        for node_id in processes:
            seen[node_id] = sorted(r["node"] for r in (bench.cluster.node(node_id, "/plugin-nodes").get("nodes") or []))
        return all(v == want for v in seen.values()) or None

    try:
        wait_until(ready, timeout, "every process's plugin roster to list all processes")
    finally:
        bench.record("plugin-roster-ready", seen)


def suite_sdk_01(bench) -> None:
    """T-0256: PluginSdk's PluginStorage.GetSharedDirectory is ONE directory for the whole cluster.

        The launcher sets CLUSTER_SHARED_ROOT=<root>/shared on every node and the WA. The test plugin is
        one plugin id ("cluster-test") on every role, as a real plugin is. node-1 writes a file through the
        SDK; node-2 and wa-1 must resolve the same directory and read the same bytes, and the file is on the
        host at that path. CONTROL: before the write, node-2 reads the file as absent - the read reflects the
        file, not a constant - and a name nobody wrote stays absent everywhere afterwards. Another plugin's id
        is refused (loader identity), and an id that is not a valid name is refused as an argument.
    """
    bench.start_cluster(nodes=["node-1", "node-2", "wa-1"])
    _plugin_services_ready(bench, ["node-1", "node-2", "wa-1"])
    name, token = "marker-" + uuid.uuid4().hex[:8], uuid.uuid4().hex
    plugins = bench.cluster.config.root / "shared" / "plugins"
    before = bench.cluster.node("node-2", f"/plugin-storage?read={name}")
    bench.record("sdk-before", before)
    bench.check("CONTROL: node-2 reads the marker as absent before node-1 writes it", before.get("read") is None
                and before.get("error") is None, json.dumps(before)[:300])
    wrote = bench.cluster.node("node-1", f"/plugin-storage?write={name}&text={token}&read={name}")
    bench.record("sdk-node-1", wrote)
    plugin, expected = wrote.get("ownId"), wrote.get("directory")
    bench.check("node-1 is a cluster process and its shared directory is <root>/shared/plugins/<folder>",
                plugin == "cluster-test" and wrote.get("isClusterShared") is True and expected is not None
                and Path(expected).parent == plugins, json.dumps(wrote)[:300])
    bench.check("node-1 reads back what it wrote", wrote.get("read") == token, json.dumps(wrote)[:300])
    on_host = Path(expected or "/nonexistent") / name
    bench.check("the marker is on the host filesystem at that path", on_host.is_file() and on_host.read_text() == token, str(on_host))
    for node_id in ("node-2", "wa-1"):
        seen = bench.cluster.node(node_id, f"/plugin-storage?read={name}")
        bench.record(f"sdk-{node_id}", seen)
        bench.check(f"{node_id} is bound to the same plugin id and resolves the same directory",
                    seen.get("ownId") == plugin and seen.get("directory") == expected, json.dumps(seen)[:300])
        bench.check(f"{node_id} reads node-1's marker", seen.get("read") == token, json.dumps(seen)[:300])
        unwritten = bench.cluster.node(node_id, "/plugin-storage?read=never-written")
        bench.check(f"CONTROL: {node_id} reads a file nobody wrote as absent", unwritten.get("read") is None
                    and unwritten.get("directory") == expected, json.dumps(unwritten)[:300])
    foreign = bench.cluster.node("node-1", "/plugin-storage?plugin=cluster-node")
    bench.check("another plugin's id is refused (loader identity)", foreign.get("error") == "InvalidOperationException",
                json.dumps(foreign)[:300])
    bad = bench.cluster.node("node-1", "/plugin-storage?plugin=bad%5Cid")
    bench.check("an id that is not a valid name is refused", bad.get("error") == "ArgumentException", json.dumps(bad)[:300])
    bench.exercised(directory=expected, processes=["node-1", "node-2", "wa-1"])


def suite_sdk_02(bench) -> None:
    """T-0256: PluginSdk BroadcastAsync reaches the plugin's topic handler on every node and the WA, once.

        The test plugin ("cluster-test" on every role) subscribes a process on its first /plugin-broadcast call.
        CONTROL: node-2 is left unsubscribed for the first broadcast and must show as Unsupported with the
        others Success - the per-node result reflects the handler, not a constant - and it must not receive
        that message later. Then broadcasts from node-2 and from the WA reach all three; wa=0 leaves the WA out.
    """
    bench.start_cluster(nodes=["node-1", "node-2", "wa-1"])
    _plugin_services_ready(bench, ["node-1", "node-2", "wa-1"])
    everyone = {"node-1", "node-2", "wa-1"}

    def call(node_id: str, query: str = "") -> dict:
        reply = bench.cluster.node(node_id, "/plugin-broadcast" + query)
        bench.record(f"broadcast-{node_id}{query[:24]}", reply)
        return reply

    for node_id in ("node-1", "wa-1"):
        sub = call(node_id)
        bench.check(f"{node_id} subscribes as cluster-test", sub.get("subscribed") is True and sub.get("pluginId") == "cluster-test",
                    json.dumps(sub)[:300])

    def codes(reply: dict) -> dict:
        return {node: entry.get("code") for node, entry in ((reply.get("broadcast") or {}).get("nodes") or {}).items()}

    first = call("node-1", "?send=first")
    bench.check("CONTROL: first broadcast - node-1 and wa-1 Success, unsubscribed node-2 Unsupported",
                codes(first) == {"node-1": "Success", "wa-1": "Success", "node-2": "Unsupported"}, json.dumps(first)[:400])
    bench.check("replies carry each handler's own node id",
                (((first.get("broadcast") or {}).get("nodes") or {}).get("wa-1") or {}).get("reply") == "wa-1:first", json.dumps(first)[:400])
    sub = call("node-2")
    bench.check("node-2 subscribes", sub.get("subscribed") is True, json.dumps(sub)[:300])
    second = call("node-2", "?send=second")
    bench.check("a broadcast from node-2 reaches all three handlers", codes(second) == {n: "Success" for n in everyone}
                and (second.get("broadcast") or {}).get("code") == "Success", json.dumps(second)[:400])
    third = call("wa-1", "?send=third")
    bench.check("a broadcast from the WA reaches all three handlers", codes(third) == {n: "Success" for n in everyone},
                json.dumps(third)[:400])
    fourth = call("node-1", "?send=fourth&wa=0")
    bench.check("wa=0 leaves the WA out", codes(fourth) == {"node-1": "Success", "node-2": "Success"}, json.dumps(fourth)[:400])
    ops = {text: (reply.get("broadcast") or {}).get("operation") for text, reply in
           (("first", first), ("second", second), ("third", third), ("fourth", fourth))}
    expect = {"node-1": ["first", "second", "third", "fourth"], "node-2": ["second", "third", "fourth"],
              "wa-1": ["first", "second", "third"]}
    for node_id, texts in expect.items():
        got = call(node_id).get("received") or []
        seen = [entry.get("text") for entry in got if entry.get("operation") in ops.values()]
        bench.check(f"{node_id} received exactly {texts}, once each", sorted(seen) == sorted(texts), json.dumps(got)[:400])
        bench.check(f"{node_id}: every copy carries its broadcast's operation id and ran on the game thread",
                    all(entry.get("operation") == ops.get(entry.get("text")) and entry.get("gameThread") is True for entry in got),
                    json.dumps(got)[:400])
    bench.exercised(processes=sorted(everyone), operations=ops)


def suite_sdk_08(bench) -> None:
    """SE-852: on a healthy cluster with no fence changing, the plugin bus never answers Fenced.

        Steady: every process broadcasts in a loop, so messages land at any point of a node's update. Burst: more
        messages at once than one handler pump takes. Stall: messages reach a node during a long game-thread frame.
        CONTROL: a reply counts as Success only with the node's own name and the text sent, so it came from the handler.
    """
    processes = ["node-1", "node-2", "wa-1"]
    bench.start_cluster(nodes=processes)
    _plugin_services_ready(bench, processes)
    for node_id in processes:
        bench.cluster.node(node_id, "/plugin-broadcast")
    tally: dict[str, Counter] = {"steady": Counter(), "burst": Counter(), "stall": Counter()}

    def broadcast(phase: str, source: str, text: str) -> None:
        nodes = (bench.cluster.node(source, "/plugin-broadcast?send=" + text).get("broadcast") or {}).get("nodes") or {}
        for node_id, entry in nodes.items():
            good = entry.get("code") != "Success" or entry.get("reply") == f"{node_id}:{text}"
            tally[phase][(entry.get("code") if good else "WrongReply")] += 1

    loops = int(os.environ.get("CLUSTER_SDK08_BROADCASTS", "100"))
    bursts = int(os.environ.get("CLUSTER_SDK08_BURSTS", "5"))
    stalls = int(os.environ.get("CLUSTER_SDK08_STALLS", "10"))

    def steady(source: str) -> None:
        for i in range(loops):
            time.sleep(random.uniform(0, 0.25))  # A reply leaves right after an update: without this the next message keeps one phase
            broadcast("steady", source, f"steady-{source}-{i}")

    with ThreadPoolExecutor(len(processes)) as pool:
        list(pool.map(steady, processes))
    for _ in range(bursts):
        time.sleep(random.uniform(0, 0.25))
        for codes in bench.cluster.node("node-1", "/plugin-broadcast-burst?count=24")["nodes"].values():
            tally["burst"].update(codes)
    for round_id in range(stalls):
        bench.cluster.node("node-2", "/game-thread-stall?ms=600")
        time.sleep(0.1)
        broadcast("stall", "wa-1", f"stall-{round_id}")

    counts = {phase: dict(codes) for phase, codes in tally.items()}
    bench.record("bus-codes", counts)
    for phase, codes in tally.items():
        bench.check(f"{phase}: every message of {sum(codes.values())} answered Success", set(codes) == {"Success"}, json.dumps(codes))
    bench.exercised(processes=processes, codes=counts)


def suite_sdk_12(bench) -> None:
    """SE-1853: a burst of plugin messages near the 64 KiB payload limit is answered Success, every one.

        A node link refuses a send while its reliable queue holds over 256 packets, and such a message is about 60 of
        them, so a few at once used to fill it: the sender failed the request as Unavailable, and a full queue on the
        answering node dropped its reply, which the sender timed out. Both counted in PluginServiceDiagnostics Failures.
        node-1 broadcasts 16 messages of 60 KiB at once to all three processes, whose handlers echo them back.
        CONTROL: a burst of small messages answers Success too, so a failure is the size, not the bus.
    """
    processes = ["node-1", "node-2", "wa-1"]
    bench.start_cluster(nodes=processes)
    _plugin_services_ready(bench, processes)
    for node_id in processes:
        bench.cluster.node(node_id, "/plugin-broadcast")
    count = int(os.environ.get("CLUSTER_SDK12_COUNT", "16"))
    codes = {}
    for label, size in (("small", 0), ("large", 60 * 1024)):
        nodes = bench.cluster.node("node-1", f"/plugin-broadcast-burst?count={count}&size={size}", timeout=120)["nodes"]
        codes[label] = nodes
        bench.check(f"{label}: all {count * len(processes)} answers Success",
                    nodes and all(c == {"Success": count} for c in nodes.values()) and set(nodes) == set(processes),
                    json.dumps(nodes))
    bench.record("burst-codes", codes)
    bench.exercised(processes=processes, codes=codes)


VIEW_CLIENT_ID = 76561199500009256
VIEW_REMOTE_PORT = 24158


def suite_sdk_03(bench) -> None:
    """T-0256: PluginSdk cluster views - online players, positions, entity placement - agree on two nodes and the WA.

    CONTROL: before the client joins, every process lists NO players (an empty list, not null) - the view
    reflects the cluster, not a constant. After it spawns, all three list the same player on the same node
    and its character at its position. A standing character and a floating object are Local on the node that
    holds them (SE-2995).
    A newly simulated grid has an ownership fence, and ResolveOwnerAsync must confirm it from the other node.
    """
    bench.start_cluster(nodes=["node-1", "node-2", "wa-1"])
    _plugin_services_ready(bench, ["node-1", "node-2", "wa-1"])
    processes = ["node-1", "node-2", "wa-1"]

    def views(node_id: str, query: str = "") -> dict:
        return bench.cluster.node(node_id, "/plugin-views" + query)

    before = {n: views(n) for n in processes}
    bench.record("views-before", before)
    bench.check("CONTROL: before the client joins every process lists no players (empty, not null)",
                all(v.get("players") == [] and v.get("positions") == [] for v in before.values()), json.dumps(before)[:500])
    api = bench.start_client(VIEW_CLIENT_ID, VIEW_REMOTE_PORT)
    character = bench.wait_spawned(VIEW_CLIENT_ID)
    bench.record("character", character)
    steam = str(VIEW_CLIENT_ID)
    deadline, seen = time.time() + 60, {}
    while time.time() < deadline:
        seen = {n: views(n) for n in processes}
        if all(any(p.get("steamId") == steam for p in (v.get("players") or [])) and
               any(p.get("steamId") == steam and p.get("EntityId") for p in (v.get("positions") or [])) for v in seen.values()):
            break
        time.sleep(2)
    bench.record("views-joined", seen)
    entries = {n: next((p for p in (v.get("players") or []) if p.get("steamId") == steam), None) for n, v in seen.items()}
    host = (entries.get("node-1") or {}).get("Node")
    bench.check("all three list the client, attached to the same node", host in ("node-1", "node-2")
                and all((e or {}).get("Node") == host for e in entries.values()), json.dumps(entries)[:500])
    positions = {n: next((p for p in (v.get("positions") or []) if p.get("steamId") == steam), None) for n, v in seen.items()}
    body = (positions.get(host) or {}).get("EntityId")
    bench.check("all three give the same entity for the client's position", body and all((p or {}).get("EntityId") == body
                for p in positions.values()), json.dumps(positions)[:500])
    placed = {n: views(n, f"?entity={body}").get("placement") for n in processes}
    bench.record("views-placement", placed)
    hosted = placed.get(host) or {}
    bench.check(
        f"LocateEntity: the standing body is Local on {host}, which holds it (SE-2995)",
        hosted.get("residence") == "Local"
        and hosted.get("EntityId") == body
        and hosted.get("Node") == host,
        json.dumps(placed)[:500],
    )
    bench.check("LocateEntity: Absent on the other node and the WA",
                all((placed.get(n) or {}).get("residence") == "Absent" for n in processes if n != host), json.dumps(placed)[:500])
    other = next(n for n in ("node-1", "node-2") if n != host)
    x, y, z = (positions.get(host) or {}).get("position") or [0, 0, 0]
    # SE-2995: a floating object is Local on the node it is on, and nowhere else.
    before_ore = set(bench.cluster.node(host, f"/test-floating?x={x + 12}&y={y}&z={z}&radius=10").get("floating") or [])
    bench.cluster.node(host, f"/test-spawn-floating?x={x + 12}&y={y}&z={z}", method="POST")
    ore = wait_until(
        lambda: next(iter(set(bench.cluster.node(host, f"/test-floating?x={x + 12}&y={y}&z={z}&radius=10").get("floating") or []) - before_ore), None),
        30,
        "the floating object to appear",
    )
    ore_placed = {n: views(n, f"?entity={ore}").get("placement") for n in processes}
    bench.record("views-floating", ore_placed)
    bench.check(
        f"LocateEntity: the floating object is Local on {host} and Absent elsewhere (SE-2995)",
        (ore_placed.get(host) or {}).get("residence") == "Local"
        and (ore_placed.get(host) or {}).get("EntityId") == ore
        and all((ore_placed.get(n) or {}).get("residence") == "Absent" for n in processes if n != host),
        json.dumps(ore_placed)[:500],
    )
    grid = bench.cluster.node(host, f"/trash-test-spawn?x={x + 30}&y={y}&z={z}&blocks=27", method="POST").get("grid")
    wait_until(
        lambda: (views(host, f"?entity={grid}").get("placement") or {}).get("residence")
        == "Local",
        60,
        "the host to simulate the new grid",
    )
    grid_placed = {n: views(n, f"?entity={grid}").get("placement") for n in processes}
    bench.record("views-grid", grid_placed)
    local = grid_placed[host]
    unit = int(local["partition"])
    bench.check(
        f"LocateEntity: only {host} may change the new grid",
        local["residence"] == "Local"
        and local["Node"] == host
        and unit == grid
        and grid_placed[other]["residence"] in ("Absent", "Unowned")
        and grid_placed["wa-1"]["residence"] == "Absent",
        json.dumps(grid_placed)[:500],
    )
    owner = views(other, f"?resolve={unit}").get("owner") or {}
    bench.check(
        f"ResolveOwnerAsync from {other}: the grid's owner is {host}",
        owner.get("code") == "Success" and owner.get("node") == host,
        json.dumps(owner),
    )
    bench.exercised(host=host, body=body, unit=unit, grid=grid, api=bool(api))


def suite_sdk_05(bench) -> None:
    """T-0256: PluginSdk cluster clock - node-1, node-2 and the WA read one clock and one game time.

        Each read pairs the SDK clock with the host's uptime Stopwatch in the same game-thread call, so
        (clock - uptime) is time-invariant and compares across processes read one after another. CONTROL:
        that offset is far from zero - the processes agree on the WA's clock, not merely on the shared host
        Stopwatch. Only the WA is authoritative; all are synchronized; the clock advances with real time.
    """
    bench.start_cluster(nodes=["node-1", "node-2", "wa-1"])
    _plugin_services_ready(bench, ["node-1", "node-2", "wa-1"])
    processes = ["node-1", "node-2", "wa-1"]
    deadline, first = time.time() + 60, {}
    while time.time() < deadline:
        first = {n: bench.cluster.node(n, "/plugin-clock") for n in processes}
        if all(r.get("synchronized") for r in first.values()):
            break
        time.sleep(2)
    bench.record("clock-first", first)
    bench.check("every process has the clock and is synchronized", all(r.get("available") and r.get("synchronized")
                for r in first.values()), json.dumps(first)[:500])
    bench.check("only the WA is authoritative", {n: r.get("authoritative") for n, r in first.items()}
                == {"node-1": False, "node-2": False, "wa-1": True}, json.dumps(first)[:500])
    clock = {n: r["clockMs"] - r["uptimeMs"] for n, r in first.items() if r.get("clockMs") is not None}
    game = {n: r["gameTimeMs"] - r["uptimeMs"] for n, r in first.items() if r.get("gameTimeMs") is not None}
    bench.record("clock-offsets", {"clock": clock, "game": game})
    bench.check("CONTROL: the clock is not the host uptime (|clock - uptime| > 60 s on the WA)",
                abs(clock.get("wa-1", 0)) > 60000, json.dumps(clock))
    bench.check("the three clocks agree within 250 ms", len(clock) == 3 and max(clock.values()) - min(clock.values()) < 250,
                json.dumps(clock))
    bench.check("the three game times agree within 250 ms", len(game) == 3 and max(game.values()) - min(game.values()) < 250,
                json.dumps(game))
    time.sleep(5)
    later = bench.cluster.node("node-2", "/plugin-clock")
    advance = later["clockMs"] - first["node-2"]["clockMs"]
    real = later["uptimeMs"] - first["node-2"]["uptimeMs"]
    bench.check("the clock advances with real time (within 5 %)", abs(advance - real) < 0.05 * real,
                f"clock +{advance:.0f} ms over {real:.0f} ms")
    bench.exercised(offsets={"clock": clock, "game": game})


def suite_sdk_06(bench) -> None:
    """T-0256: PluginSdk cluster events - partition acquired/lost across a handover, node down/up across a restart.

        CONTROL: after subscribing and the seeding poll, a quiet cluster raises NO node events (the seed is
        silent) - so the later NodeDown/NodeUp are the restart, not the subscription.
    """
    from scenarios_core import _move_unit

    bench.start_cluster(nodes=["node-1", "node-2", "wa-1"])
    _plugin_services_ready(bench, ["node-1", "node-2", "wa-1"])

    def events(node_id: str) -> dict:
        return bench.cluster.node(node_id, "/plugin-events", timeout=60)

    first = {n: events(n) for n in ("node-1", "node-2")}
    bench.record("events-subscribed", first)
    roster = sorted((r["node"], r["role"]) for r in first["node-1"].get("nodes") or [])
    bench.check("NodesAsync lists node-1, node-2 and the WA with roles", roster ==
                [("node-1", "Regular"), ("node-2", "Regular"), ("wa-1", "WorldAuthority")], json.dumps(roster))
    time.sleep(15)
    quiet = events("node-1")["events"]
    bench.check("CONTROL: a quiet cluster raises no node events after the silent seed",
                not [e for e in quiet if e["kind"] in ("NodeUp", "NodeDown")], json.dumps(quiet)[:400])
    grid = bench.cluster.node("node-1", "/trash-test-spawn?x=660000&y=0&z=0&blocks=27", method="POST").get("grid")
    partition = wait_until(lambda: int((bench.cluster.node("node-1", f"/plugin-views?entity={grid}").get("placement") or {})
                                       .get("partition") or 0) or None, 120, "the probe grid to get a node-1 partition")
    acquired = wait_until(lambda: next((e for e in events("node-1")["events"] if e["kind"] == "PartitionAcquired"
                                        and e["partition"] == str(partition)), None), 30, "PartitionAcquired on node-1")
    bench.check("node-1 raised PartitionAcquired for the new partition", acquired["node"] == "node-1", json.dumps(acquired))
    bench.record("clientless-handover", _move_unit(bench, partition, "node-2", timeout=300))
    lost = wait_until(lambda: next((e for e in events("node-1")["events"] if e["kind"] == "PartitionLost"
                                    and e["partition"] == str(partition)), None), 30, "PartitionLost on node-1")
    gained = wait_until(lambda: next((e for e in events("node-2")["events"] if e["kind"] == "PartitionAcquired"
                                      and e["partition"] == str(partition)), None), 30, "PartitionAcquired on node-2")
    bench.check("handover: PartitionLost on node-1, PartitionAcquired on node-2 at a later generation",
                gained["generation"] > acquired["generation"], json.dumps([acquired, lost, gained]))
    before = next(r for r in first["node-1"]["nodes"] if r["node"] == "node-2")["incarnation"]
    bench.cluster.restart_node("node-2")
    down = wait_until(lambda: next((e for e in events("node-1")["events"] if e["kind"] == "NodeDown"
                                    and e["node"] == "node-2"), None), 240, "NodeDown node-2 on node-1")
    up = wait_until(lambda: next((e for e in events("node-1")["events"] if e["kind"] == "NodeUp"
                                  and e["node"] == "node-2"), None), 400, "NodeUp node-2 on node-1")
    bench.check("restart: NodeDown of the old incarnation, NodeUp of a new one",
                down["incarnation"] == before and up["incarnation"] != before, json.dumps([down, up]))
    every = events("node-1")["events"]
    bench.record("events-node-1", every)
    bench.check("every event was raised on the game thread", all(e["gameThread"] is True for e in every), json.dumps(every)[:400])
    bench.exercised(partition=partition, grid=grid, incarnations=[before, up["incarnation"]])


def suite_sdk_07(bench) -> None:
    """T-0256: PluginSdk idempotent global command - one operation id from two nodes runs ONCE, on the WA.

        The command is registered on wa-1 and ALSO on node-1, whose handler must never run (commands execute on
        the World Authority). CONTROL: a NEW operation id runs again (the counter moves), so the replayed
        answer is the ledger, not a constant.
    """
    bench.start_cluster(nodes=["node-1", "node-2", "wa-1"])
    _plugin_services_ready(bench, ["node-1", "node-2", "wa-1"])

    def glob(node_id: str, query: str) -> dict:
        reply = bench.cluster.node(node_id, "/plugin-global" + query, timeout=60)
        bench.record(f"global-{node_id}-{len(query)}-{time.time():.0f}", reply)
        return reply

    for node_id in ("wa-1", "node-1"):
        reg = glob(node_id, "?register=1")
        bench.check(f"{node_id} registers the global command", reg.get("registered") is True, json.dumps(reg))
    a, b = str(uuid.uuid4()), str(uuid.uuid4())
    first = glob("node-1", f"?run=alpha&op={a}")["result"] or {}
    bench.check("node-1: the command ran on the WA", first.get("code") == "Success" and first.get("payload") == "wa-1:1:alpha",
                json.dumps(first))
    replay = glob("node-2", f"?run=alpha&op={a}")["result"] or {}
    bench.check("node-2 with the same operation id gets the first outcome (not run again)",
                replay.get("code") == "Success" and replay.get("payload") == "wa-1:1:alpha", json.dumps(replay))
    reused = glob("node-2", f"?run=beta&op={a}")["result"] or {}
    bench.check("the same operation id with another payload is a Conflict", reused.get("code") == "Conflict", json.dumps(reused))
    fresh = glob("node-1", f"?run=gamma&op={b}")["result"] or {}
    bench.check("CONTROL: a new operation id runs again", fresh.get("code") == "Success" and fresh.get("payload") == "wa-1:2:gamma",
                json.dumps(fresh))
    wa, n1 = glob("wa-1", ""), glob("node-1", "")
    bench.check("the WA handler ran exactly twice; node-1's never", wa.get("runs") == 2 and n1.get("runs") == 0,
                json.dumps({"wa-1": wa.get("runs"), "node-1": n1.get("runs")}))
    bench.exercised(operations=[a, b])


def suite_sdk_09(bench) -> None:
    """SE-865: the reserved global command cluster.global-save answers only once a recoverable global save holds what
    the World Authority did before it. The ledger of the test's own command shows what a save holds: a replacement WA
    answers an operation id from its restored ledger without running the handler, or runs it again.

    Saves held before registration: no answer, from a node or from the WA itself, while plain commands answer at once.
    The WA killed then: the command is gone. After an answer: killed again, the command is still there. A retry with
    the same operation id ends the wait when the save lands. Saves the Registry refuses: no answer, ever."""
    bench.start_cluster(nodes=["node-1", "wa-1"])
    cluster = bench.cluster
    report: dict = {}

    def ready() -> None:
        cluster.wait_ready(nodes=["wa-1"])
        _plugin_services_ready(bench, ["node-1", "wa-1"])
        cluster.node("wa-1", "/plugin-global?register=1", timeout=60)

    def run(op: str, text: str = "alpha") -> dict:
        return wait_until(
            lambda: (lambda reply: reply if (reply["result"] or {}).get("code") == "Success" else None)(
                cluster.node("node-1", f"/plugin-global?run={text}&op={op}", timeout=60)
            ),
            60,
            f"global command {op}",
        )

    def save(node: str, op: str, ms: int) -> str:
        """The answer to one request of up to ms."""
        started = time.monotonic()
        cluster.node(node, f"/plugin-global-save?op={op}&ms={ms}")
        code = wait_until(lambda: cluster.node(node, f"/plugin-global-save?op={op}")["code"], ms / 1000 + 30, f"the answer to {op}")
        report.setdefault("answers", []).append({"node": node, "op": op, "code": code, "seconds": round(time.monotonic() - started, 2)})
        return code

    def saved(node: str, op: str) -> None:
        """Until the answer, whatever the plugin bus says while the WA starts."""
        wait_until(lambda: save(node, op, 25000) == "Success" or None, 180, "a save")

    def runs() -> int:
        return cluster.node("wa-1", "/plugin-global")["runs"]

    def newest() -> tuple:
        row = cluster.get("/registry/global-saves/recovery?without=wa-1")["SaveId"]
        return row["Generation"], row["Sequence"]

    def hold() -> None:
        cluster.node("wa-1", "/global-save-register-hold?ms=600000", "POST")

    ready()
    wait_until(lambda: cluster.get("/registry/global-saves") or None, 180, "the first global save")
    for node in ("node-1", "wa-1"):
        saved(node, str(uuid.uuid4()))
        bench.check(f"{node}: answered with saves running", report["answers"][-1]["seconds"] < 25, json.dumps(report["answers"][-1]))

    # A held save: no answer, and nothing else waits.
    hold()
    command = str(uuid.uuid4())
    started = time.monotonic()
    first = run(command)
    report["commandSeconds"] = time.monotonic() - started
    bench.check("a plain command answers at once while saves are held", report["commandSeconds"] < 5, str(report["commandSeconds"]))
    bench.check("the command ran", runs() == 1, str(runs()))
    before = None
    for node in ("node-1", "wa-1"):
        answer = save(node, str(uuid.uuid4()), 8000)
        bench.check(f"{node}: no answer while the save is held", answer == "Timeout", answer)
        # The save past the seam when the hold began has been copied by the end of the first wait.
        before = before or newest()
    held = cluster.node("wa-1", "/global-save-register-hold")
    report["held"] = held
    bench.check("the WA holds the answers", held["channel"]["heldResponses"] >= 2, json.dumps(held)[:400])
    bench.check("no newer save is recoverable", newest() == before, str(newest()))

    # Killed then: the command is not in a save, as no answer said it was.
    waiting = str(uuid.uuid4())
    answer = save("node-1", waiting, 2000)
    bench.check("no answer right before the kill", answer == "Timeout", answer)
    cluster.restart_node("wa-1")
    ready()
    again = run(command)
    report["afterKill"] = again
    bench.check("after a kill without an answer the command ran again", runs() == 1, str(again))

    # An answer, then a kill: it stays.
    saved("node-1", waiting)
    held = cluster.node("wa-1", "/global-save-register-hold")
    bench.check("the answer came from the replacement's save", held["channel"]["heldResponses"] == 0, json.dumps(held)[:400])
    cluster.restart_node("wa-1")
    ready()
    replayed = run(command)
    report["afterSecondKill"] = replayed
    bench.check(
        "after a kill past the answer the save holds the command",
        runs() == 0 and replayed["result"]["payload"] == again["result"]["payload"],
        json.dumps(replayed),
    )

    # Slower than the caller's timeout: the same operation id keeps its place.
    wait_until(lambda: newest()[0] > before[0] or None, 120, "a save of the replacement")
    before = newest()
    hold()
    slow = str(uuid.uuid4())
    answer = save("node-1", slow, 2000)
    bench.check("a retry: no answer yet", answer == "Timeout", answer)
    cluster.node("wa-1", "/global-save-register-hold?ms=1", "POST")
    saved("node-1", slow)
    bench.check("the retry is answered once the save lands", newest() > before, f"{newest()} after {before}")

    # Refused saves: a catalogue row ahead of the writer, as in P2-WAR-03. It names no file, so the scenario ends here.
    authority = next(row for row in cluster.get("/registry/nodes") if row["Node"] == "wa-1")
    cluster.post(
        f"/registry/global-saves?node=wa-1&epoch={authority['Epoch']}&generation={newest()[0]}&sequence=1000000"
        "&kind=Periodic&size=1&checksum=forced&clusterTime=0&location=forced-ahead"
    )
    refused = "Global save registration was fenced"
    wait_until(lambda: _lines(bench, "wa-1", refused) or None, 90, "the refusal in the World Authority's log")
    denied = str(uuid.uuid4())
    for attempt in range(3):
        answer = save("wa-1", denied, 10000)
        bench.check(f"no answer while saves are refused ({attempt})", answer == "Timeout", answer)
    started = time.monotonic()
    run(str(uuid.uuid4()), "beta")
    bench.check("a plain command still answers", time.monotonic() - started < 5, str(time.monotonic() - started))
    bench.record("global-save-command", report)
    bench.exercised(route="held -> no answer, killed -> gone; answered, killed -> kept; retry; refused -> no answer")


SCENARIOS_SUITE = {
    "SUITE-TPL-01": (suite_tpl_01, "test utility plugin: test routes installed, product surface intact without it", "1"),
    "SUITE-SDK-01": (suite_sdk_01, "PluginSdk shared directory: one folder seen by two nodes and the WA (T-0256)", "1"),
    "SUITE-SDK-03": (suite_sdk_03, "PluginSdk cluster views: players, positions, entity placement on two nodes and the WA (T-0256)", "1"),
    "SUITE-SDK-05": (suite_sdk_05, "PluginSdk cluster clock: one clock and game time on two nodes and the WA (T-0256)", "1"),
    "SUITE-SDK-06": (suite_sdk_06, "PluginSdk cluster events: partition acquired/lost, node down/up (T-0256)", "1"),
    "SUITE-SDK-07": (suite_sdk_07, "PluginSdk idempotent global command: once on the WA from two nodes (T-0256)", "1"),
    "SUITE-SDK-02": (suite_sdk_02, "PluginSdk broadcast: one message to the topic handler on two nodes and the WA (T-0256)", "1"),
    "SUITE-SDK-09": (suite_sdk_09, "plugin global command cluster.global-save: answered only when a recoverable global save holds what came before (SE-865)", "1"),
    "SUITE-SDK-12": (suite_sdk_12, "plugin bus: a burst of messages near the payload limit is answered Success, every one (SE-1853)", "1"),
    "SUITE-SDK-08": (suite_sdk_08, "plugin bus: no Fenced answer from a healthy node, at any point of its update, in a burst, in a long frame (SE-852)", "1"),
}
