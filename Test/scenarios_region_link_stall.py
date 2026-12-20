"""SE-2503: a region node that simulated through a link cut longer than the 90 s simulation stall is not declared Dead.

``P2-REGION-LINK-STALL`` needs the two-region rig with the delay on, ``CLUSTER_MR_REGIONS=1``, four region nodes
(``CLUSTER_MR_REMOTE_SERVING=4``) and a hold of at least the cut plus 30 s (``CLUSTER_MR_HOLD_SECONDS=150``). The
lease TTL is 10 s, so the window opens 10 s into the cut. The cut has to be longer than the Registry's
SimulationStallKill (90 s), which is a fixed constant; ``SE2503_CUT_S`` (default 100).

One region node is SIGKILLed right before the cut, as node-36 was in the 0.3.63 live world. On the return the live
region nodes report again. Before SE-2503 a node whose liveness heartbeat (no frame) came first renewed its lease,
the window held nothing for a live lease, and the next lease sweep read the cut as a game-thread stall and declared
the node Dead (node-37). Its partitions went back to older saves.

Which heartbeat comes first after a cut is a race (one node of three lost it on the live world, none did in the
first rig run). The test plugin's ``/persistence-heartbeat-hold`` holds the frame heartbeat of every surviving region
node from right before the cut until ``HOLD_AFTER_S`` after it, so the liveness heartbeat is first on every one.

Checks: the window opens during the cut and the link comes back inside it; within three lease TTLs of the return the
killed node is Dead and every other node of the region host is Active with the same epoch, with no "failed holding"
line for it.
"""

from __future__ import annotations

import json
import os
import re
import signal
import time
import urllib.request

from cluster import JOIN_TOKEN, wait_until
from scenarios_core import _lines

import netem
import remote as multiregion
from rigconfig import load

CUT_S = int(os.environ.get("SE2503_CUT_S", "100"))
STALL_KILL_S = 90  # GatewayRegistry.SimulationStallKill
LEASE_TTL_S = 10
REGION_NODES = 4
HOLD_AFTER_S = (
    8  # the frame heartbeat waits this long after the return: several lease sweeps
)
FAILED = r"Node control: (node-\d+) @\S+ failed holding"
STATES = (
    "Active",
    "Closed",
    "Dead",
    "Empty",
)  # NodeState, serialized as a number or a name


def _state(row: dict | None) -> str | None:
    value = (row or {}).get("State")
    return (
        STATES[value] if isinstance(value, int) and 0 <= value < len(STATES) else value
    )


def _try(function, default=None):
    try:
        return function()
    except Exception:  # noqa: BLE001 - a polled read that fails is "not yet"
        return default


LEAK_AT_S = 14  # P2-REGION-LINK-LEAK: one liveness heartbeat of each surviving region node this far into the cut,
# so the nodes' first heartbeat after the cut (about 2 s after it ends) comes under 90 s after it, as on the live hosts
LEAKED = r"(node-\d+) epoch=\d+ reported again after (\d+\.\d) s of silence"


def p2_region_link_stall(bench) -> None:
    """SE-2503, see the module docstring."""
    _link_stall(bench, leak=False)


def p2_region_link_leak(bench) -> None:
    """SE-2509 (LINK-STALL on 0.3.65): as P2-REGION-LINK-STALL, with one liveness heartbeat of each surviving region
    node getting through LEAK_AT_S into the cut. On the live hosts node-3's did; it used up the Registry's
    once-per-90-s forgiveness of a silence, and on the return, about 89 s later, the liveness heartbeat carried no frame
    and was not forgiven: the stall branch declared node-3 Dead before its frame heartbeat came. Since SE-2509 the
    liveness heartbeat carries the frame. Lifting the netem cut for a moment does not let a heartbeat through on time
    (the nodes' requests sit in 10 s timeouts), so the bench sends that one heartbeat to the Registry for each node,
    as the 0.3.65 node sent it: liveness, no frame, with the join token. The return is the nodes' own.
    """
    _link_stall(bench, leak=True)


def _leak(cluster, node: str, epoch) -> str:
    """One liveness heartbeat for ``node`` as a 0.3.65 node sends it, straight to the Gateway on the main host."""
    secrets = getattr(cluster.config, "secrets", None)
    secret = secrets / "join.token" if secrets else None
    token = secret.read_text().strip() if secret and secret.exists() else JOIN_TOKEN
    request = urllib.request.Request(
        f"http://{cluster.config.gateway_bind}/registry/nodes/heartbeat",
        data=json.dumps(
            {"Node": node, "Epoch": epoch, "Ownerships": [], "Liveness": True}
        ).encode(),
        method="POST",
        headers={
            "Authorization": "Bearer " + token,
            "Content-Type": "application/json",
        },
    )
    try:
        with urllib.request.urlopen(request, timeout=10) as response:
            response.read()
        return "ok"
    except (
        Exception
    ) as error:  # noqa: BLE001 - recorded, and the check below fails on it
        return str(error)[:200]


def _link_stall(bench, leak: bool) -> None:
    hold = int(os.environ.get("CLUSTER_MR_HOLD_SECONDS", "0"))
    ready = (
        multiregion.regions()
        and multiregion.remote_share(REGION_NODES + 1) == REGION_NODES
        and CUT_S > STALL_KILL_S
        and hold >= CUT_S + 30
        and os.environ.get("CLUSTER_MR_DELAYED") == "1"
    )
    bench.check(
        f"runs on the two-region rig with {REGION_NODES} region nodes, a cut over {STALL_KILL_S} s, a hold of at "
        f"least the cut plus 30 s and the delay on",
        ready,
        json.dumps({"regions": multiregion.regions(), "hold": hold, "cut": CUT_S}),
    )
    if not ready:
        return
    config = load()
    host = config.remote.name
    bench.cluster.config.lease_ttl_seconds = LEASE_TTL_S
    bench.start_cluster()
    bench.quiesce(timeout=120)
    cluster = bench.cluster
    cluster.post("/automatic/pause")

    def region_rows() -> dict:
        rows = _try(lambda: cluster.get("/registry/nodes"), []) or []
        return {
            r["Node"]: r
            for r in rows
            if r.get("Host") == host and r.get("Role", 0) in (0, "Regular")
        }

    def link() -> dict:
        answer = _try(lambda: cluster.get("/admin/v1/regions"), {}) or {}
        rows = answer.get("data", answer).get("linkLoss") or []
        return next((row for row in rows if row.get("host") == host), {})

    before = region_rows()
    bench.check(
        f"{REGION_NODES} region nodes are Active before the cut",
        len(before) == REGION_NODES
        and all(_state(r) == "Active" for r in before.values()),
        json.dumps({n: _state(r) for n, r in before.items()}),
    )
    # Let every region node report a frame, so the stall clock runs from a known start.
    time.sleep(5)
    victim = sorted(before)[0]
    failed0 = len(_lines(bench, "gateway", FAILED))
    hold_ms = (CUT_S + HOLD_AFTER_S) * 1000
    armed = {
        n: _try(
            lambda n=n: cluster.node(
                n, f"/persistence-heartbeat-hold?ms={hold_ms}", "POST"
            )
        )
        for n in before
        if n != victim
    }
    killed = multiregion.signal_node(bench, victim, signal.SIGKILL)
    netem.cut(config, True)
    cut_at = time.time()
    leaked0 = len(_lines(bench, "gateway", LEAKED))
    try:
        if leak:
            time.sleep(max(0.0, LEAK_AT_S - (time.time() - cut_at)))
            injected = {
                n: _leak(cluster, n, before[n].get("Epoch"))
                for n in before
                if n != victim
            }
        held = _try(
            lambda: wait_until(
                lambda: link() if link().get("state") == "held" else None,
                60,
                "the window to open",
            ),
            {},
        )
        time.sleep(max(0.0, CUT_S - (time.time() - cut_at)))
        leaked = [line for line in _lines(bench, "gateway", LEAKED)[leaked0:]]
    finally:
        netem.cut(config, False)
    returned = time.time()
    back = _try(
        lambda: wait_until(
            lambda: link() if link().get("state") == "up" else None,
            60,
            "the link to come back",
        ),
        {},
    )
    time.sleep(3 * LEASE_TTL_S)
    after = region_rows()
    waited = {
        n: _try(lambda n=n: cluster.node(n, "/persistence-heartbeat-hold"))
        for n in armed
    }
    failed = [line for line in _lines(bench, "gateway", FAILED)[failed0:]]
    survivors = sorted(n for n in before if n != victim)
    result = {
        "victim": victim,
        "killed": killed,
        "armed": armed,
        "waited": waited,
        "cutS": round(returned - cut_at, 1),
        "held": held,
        "back": back,
        "before": {n: [r.get("Epoch"), _state(r)] for n, r in before.items()},
        "after": {n: [r.get("Epoch"), _state(r)] for n, r in after.items()},
        "failed": failed[:8],
        "leaked": leaked[:8],
        "injected": injected if leak else None,
    }
    bench.record("link-stall", result)
    detail = json.dumps(result)
    bench.check(
        "the frame heartbeat hold was armed on every surviving region node",
        all(isinstance(a, dict) and a.get("until") for a in armed.values()),
        detail,
    )
    bench.check(
        "the hold kept back a frame heartbeat on every surviving region node that is still up",
        all(
            (w or {}).get("held")
            for n, w in waited.items()
            if _state(after.get(n)) == "Active"
        ),
        detail,
    )
    if leak:
        through = {
            m.group(1) for m in (re.search(LEAKED, line) for line in leaked) if m
        }
        bench.check(
            f"one liveness heartbeat of every surviving region node reached the Registry {LEAK_AT_S} s into the cut and "
            f"was forgiven (forgiven: {sorted(through)})",
            all(injected.get(n) == "ok" for n in survivors)
            and set(survivors) <= through,
            detail,
        )
    bench.check(
        "the link-loss window opened during the cut",
        held.get("state") == "held",
        detail,
    )
    bench.check(
        "the link came back inside the window", back.get("state") == "up", detail
    )
    bench.check(
        f"the killed {victim} is Dead after the return",
        _state(after.get(victim)) in ("Dead", None)
        or (after.get(victim) or {}).get("Epoch") != before[victim].get("Epoch"),
        detail,
    )
    dead = [
        n
        for n in survivors
        if _state(after.get(n)) != "Active"
        or (after.get(n) or {}).get("Epoch") != before[n].get("Epoch")
    ]
    bench.check(
        f"within {3 * LEASE_TTL_S} s of the return every other region node is Active on the same epoch "
        f"(not: {dead})",
        not dead,
        detail,
    )
    bench.check(
        "no other region node failed",
        not [
            line
            for line in failed
            if re.search(FAILED, line) and re.search(FAILED, line).group(1) != victim
        ],
        detail,
    )
    bench.exercised(cutS=result["cutS"], victim=victim)


p2_region_link_stall.regular_nodes = REGION_NODES + 1

p2_region_link_leak.regular_nodes = REGION_NODES + 1

SLOW_LOAD_S = (
    110  # P2-SLOW-LOAD: past the 90 s stall kill, from the first heartbeat with a frame
)


def p2_slow_load(bench) -> None:
    """SE-2511: a node whose world load outlasts the stall kill is not declared Dead while it loads.

    The 0.3.66 live world loaded for over 90 s. Its liveness heartbeat now sent the frame, which sits at 0 through the
    load, so the Registry's stall clock ran and every new node was declared Dead about 97 s in, again and again. Here
    the test plugin holds every node's load ``SLOW_LOAD_S`` after ``MySession.LoadDataComponents``.
    """
    cluster = bench.cluster
    cluster.config.node_env["CLUSTER_TEST_SLOW_LOAD_S"] = str(SLOW_LOAD_S)
    started = _try(lambda: bench.start_cluster() or True, False)
    rows = _try(lambda: cluster.get("/registry/nodes"), []) or []
    regular = {
        r["Node"]: [r.get("Epoch"), _state(r)]
        for r in rows
        if r.get("Role", 0) in (0, "Regular")
    }
    held = {
        node.node_id: len(_lines(bench, node.node_id, r"slow load: done"))
        for node in cluster.config.nodes
    }
    result = {"started": started, "regular": regular, "held": held}
    bench.record("slow-load", result)
    detail = json.dumps(result)
    bench.check(
        f"every node held its load {SLOW_LOAD_S} s", held and all(held.values()), detail
    )
    bench.check("the cluster started and its nodes serve", started, detail)
    bench.check(
        "every regular node is Active on epoch 1, none declared Dead and replaced",
        regular and all(v == [1, "Active"] for v in regular.values()),
        detail,
    )
    bench.exercised(nodes=len(regular))


p2_slow_load.regular_nodes = 2

SCENARIOS_REGION_LINK_STALL = {
    "P2-REGION-LINK-STALL": (
        p2_region_link_stall,
        "SE-2503: region nodes that simulated through a cut longer than the 90 s stall stay Active",
        "2",
    ),
    "P2-REGION-LINK-LEAK": (
        p2_region_link_leak,
        "SE-2509: a heartbeat that leaks through the cut does not make the return a stall",
        "2",
    ),
    "P2-SLOW-LOAD": (
        p2_slow_load,
        "SE-2511: a world load longer than the 90 s stall kill does not get the node declared Dead",
        "2",
    ),
}
