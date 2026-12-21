"""SE-2943: the maintenance pause on a cluster of units alone (P2-UNITS-PAUSE).

    python Test/units_pause_scenario.py [--hold 30]   (Test/'s venv, host.env)

WA + node-1 + node-2, one client. The setup is P2-ROTATION-ABOARD's ``--partitions off``: the client sits in the
fixture ship by the station, logs off, the cluster stops and the offline converter turns the world into units; the
cluster starts again with ``partitions.enabled`` false and the client joins in its ship. Units save every second. A
standby World Authority wa-2 starts, and the ship is pushed to fly (``/fast-test-velocity``) just before the swap.

A World Authority swap pauses the world. Once wa-1 has closed, wa-2 is stopped (SIGSTOP) for ``--hold`` seconds, so
the fleet holds with no authority (as DRILL-HOLD-95). Before SE-2943 the pause waited for no regular node with
partitions off: the swap went on while the nodes still simulated and saved units.

Sampled through the swap: each regular node's frame, simulationHeld and unit save count (``/ghosts``), every 0.5 s;
the Registry's unit rows, each online unit's newest save stamp and the client's character row, every second.

Checks: the swap's ``paused`` mark came after every node owning a unit or holding the body was held; from then until
wa-2 came back no node simulated a frame or finished a unit save, and no unit's save, owner, epoch, grant or offline
flag changed in the Registry, nor the character row; the swap succeeded inside its budget; afterwards the frames
advance, the ship's save moves on, and the client kept its session and its ship. Prints a line per check and PASS or
FAIL.

The precise race, a save captured before the hold that lands after the acknowledgment, is the self-test
``maintenance-pause-units`` and ``Models/Maintenance`` (``NoLateWrite``); a rig cannot time it.
"""

from __future__ import annotations

import argparse
import json
import os
import signal
import threading
import time
import urllib.request
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from rotation_aboard_scenario import node_at, owner, row, session, setup_off
from scenarios_core import CLIENT_ID, _character
from scenarios_wa_ops import _poll, _try

REGULARS = ("node-1", "node-2")
CONFIG = {"unit.saveSeconds": "1", "unit.saveMaxSeconds": "2"}


def admin(bench, method: str, path: str, body: dict | None = None):
    headers = {"Idempotency-Key": os.urandom(16).hex()} if method != "GET" else None
    return bench.cluster._request(
        method,
        "/admin/v1" + path,
        bench.cluster.config.gateway_control,
        60,
        body=body,
        headers=headers,
    )["data"]


def units(bench) -> dict:
    return {
        r["Unit"]: r
        for r in _try(bench.cluster.get, "/registry/units") or []
        if isinstance(r, dict)
    }


def stamp(bench, unit: int) -> int | None:
    """The unit's newest save stamp in the Registry (X-Unit-Stamp), without parsing the body."""
    config = bench.cluster.config
    request = urllib.request.Request(
        f"http://{config.gateway_bind}/registry/units/save?unit={unit}"
    )
    token = config.admin_token()
    if token:
        request.add_header("Authorization", "Bearer " + token)
    try:
        with urllib.request.urlopen(request, timeout=10) as response:
            return int(response.headers.get("X-Unit-Stamp") or 0)
    except Exception:  # noqa: BLE001 - no save yet, or the Gateway is busy
        return None


def view(rows: dict) -> dict:
    """What a pause must not change of a unit row."""
    return {
        u: [
            (r.get("Owner") or {}).get("Node"),
            r.get("Epoch"),
            json.dumps(r.get("Grant")),
            r.get("Offline"),
        ]
        for u, r in rows.items()
    }


class Sampler:
    """Node frames every 0.5 s, Registry units and saves every second, each row with its wall time."""

    def __init__(self, bench):
        self.bench, self.nodes, self.registry = bench, [], []
        self.stop = threading.Event()
        self.threads = [
            threading.Thread(target=self._nodes, daemon=True),
            threading.Thread(target=self._registry, daemon=True),
        ]

    def _nodes(self):
        while not self.stop.is_set():
            sample = {"t": time.time()}
            for node in REGULARS:
                try:
                    state = self.bench.cluster.node(node, "/node-state", timeout=2)
                    shadow = self.bench.cluster.node(node, "/ghosts", timeout=2)["shadow"]
                    sample[node] = [
                        state.get("frame"),
                        bool(state.get("simulationHeld")),
                        state.get("maintenanceId"),
                        shadow.get("unitSaves"),
                    ]
                except Exception:  # noqa: BLE001 - a busy node misses a sample
                    sample[node] = None
            self.nodes.append(sample)
            time.sleep(0.5)

    def _registry(self):
        while not self.stop.is_set():
            started = time.time()
            rows = units(self.bench)
            self.registry.append(
                {
                    "t": started,
                    "rows": view(rows),
                    "stamps": {
                        u: stamp(self.bench, u)
                        for u, r in rows.items()
                        if not r.get("Offline")
                    },
                    "character": row(self.bench),
                }
            )
            time.sleep(max(0.0, 1 - (time.time() - started)))

    def __enter__(self):
        for thread in self.threads:
            thread.start()
        return self

    def __exit__(self, *_):
        self.stop.set()
        for thread in self.threads:
            thread.join(timeout=15)


def scenario(bench, hold: float) -> None:
    api, ship = setup_off(bench)
    if not api or not ship:
        return
    cluster = bench.cluster
    bench.record("config-pause", cluster.handover_config(CONFIG))
    spec = cluster.config.node_spec(
        "wa-2", max(node.epoch for node in cluster.config.nodes) + 1, role="WA"
    )
    cluster.config.nodes.append(spec)
    cluster.config.node_env_by_id["wa-2"] = {"CLUSTER_WA_STANDBY": "1"}
    cluster.start_node("wa-2")
    wait_until(
        lambda: (
            (_try(cluster.get, "/registry/world-authority/standby") or {}).get(
                "Standby"
            )
            or {}
        ).get("Node")
        == "wa-2",
        300,
        "wa-2 waiting as the standby World Authority",
    )
    time.sleep(10)  # saves at the new pace
    home = owner(bench, ship)
    start = session(bench)
    working = sorted(
        {
            (r.get("Owner") or {}).get("Node")
            for r in units(bench).values()
            if not r.get("Offline")
        }
        | {row(bench).get("Node")}
        - {None}
    )
    bench.record("before", {"units": units(bench), "row": row(bench), "session": start})
    pids = {node: cluster.processes[node].pid for node in REGULARS}
    standby = cluster._node_pid("wa-2")
    with Sampler(bench) as sampler:
        time.sleep(3)
        pushed = _try(
            cluster.node,
            home,
            f"/fast-test-velocity?entity={ship}&vx=15&vy=0&vz=0&wx=0&wy=0&wz=0",
            "POST",
        )
        bench.check(
            "setup: the ship flies when the swap starts",
            isinstance(pushed, dict) and "error" not in pushed,
            json.dumps(pushed)[:200],
        )
        asked = time.time()
        operation = admin(bench, "POST", "/world-authority/swap", {"standby": "wa-2"})
        wait_until(
            lambda: next(
                (
                    n["state"]
                    for n in _try(admin, bench, "GET", "/status").get("nodes", [])
                    if n["node"] == "wa-1"
                ),
                None,
            )
            in ("Closed", "Empty"),
            90,
            "wa-1 to close for the swap",
            interval=0.1,
        )
        os.kill(standby, signal.SIGSTOP)
        try:
            time.sleep(hold)
        finally:
            os.kill(standby, signal.SIGCONT)
        back = time.time()

        def ended():
            found = _try(admin, bench, "GET", f"/operations/{operation['operationId']}")
            return found if found.get("state") in ("Succeeded", "Failed") else None

        result = wait_until(ended, 240, "the swap to end")
        resumed = wait_until(
            lambda: (
                lambda s: s
                and all(
                    s[-1].get(n) and not s[-1][n][1] for n in REGULARS
                )
                and time.time()
            )(sampler.nodes),
            240,
            "play to resume",
        )
        time.sleep(15)
    phases = result.get("result") or {}
    paused_at = asked + float(phases.get("pausedMs", 0)) / 1000
    bench.record(
        "pause",
        {
            "operation": result,
            "working": working,
            "pausedAt": paused_at - asked,
            "backAt": back - asked,
            "resumedAt": resumed - asked,
            "nodes": [{**s, "t": round(s["t"] - asked, 2)} for s in sampler.nodes],
            "registry": [
                {**s, "t": round(s["t"] - asked, 2)} for s in sampler.registry
            ],
        },
    )
    bench.check(
        "the swap succeeded inside its budget",
        result.get("state") == "Succeeded",
        json.dumps(result)[:400],
    )
    bench.check(
        "the swap recorded its paused mark",
        "pausedMs" in phases,
        json.dumps(phases)[:300],
    )
    # The first sample after the paused mark: the mark needs every working node held.
    first = next(
        (s for s in sampler.nodes if s["t"] > paused_at + 0.6),
        None,
    )
    bench.check(
        f"the pause waited for the nodes with units or the body ({', '.join(working)})",
        first is not None
        and all(first.get(n) and first[n][1] for n in working if n in REGULARS),
        json.dumps(first),
    )
    during = [s for s in sampler.nodes if paused_at + 0.6 < s["t"] < back - 0.5]
    for node in REGULARS:
        answered = [s[node] for s in during if s.get(node)]
        frames = {s[0] for s in answered}
        saves = {s[3] for s in answered}
        bench.check(
            f"{node} held one frame through the pause",
            bool(answered) and len(frames) == 1 and all(s[1] for s in answered),
            f"{len(answered)} samples, frames {sorted(frames)[:5]}",
        )
        bench.check(
            f"{node} finished no unit save through the pause",
            bool(answered) and len(saves) == 1,
            f"unitSaves {sorted(x for x in saves if x is not None)[:5]}",
        )
    registry = [s for s in sampler.registry if paused_at + 0.6 < s["t"] < back - 0.5]
    changed = [
        {"t": round(b["t"] - asked, 2), "rows": b["rows"], "stamps": b["stamps"]}
        for a, b in zip(registry, registry[1:])
        if a["rows"] != b["rows"] or a["stamps"] != b["stamps"]
    ]
    bench.check(
        "no unit's save, owner, epoch, grant or offline flag changed through the pause",
        len(registry) >= max(3, hold / 2) and not changed,
        f"{len(registry)} samples; changes {json.dumps(changed)[:400]}",
    )
    bench.check(
        "the character row did not change through the pause",
        bool(registry)
        and all(s["character"] == registry[0]["character"] for s in registry),
        json.dumps(registry[0]["character"] if registry else None),
    )
    held_stamp = registry[-1]["stamps"].get(ship) if registry else None
    later = _poll(
        lambda: (s := stamp(bench, ship)) and held_stamp and s > held_stamp and s, 60
    )
    bench.check(
        "the ship saves again after the pause",
        bool(later),
        json.dumps([held_stamp, later]),
    )
    end = session(bench)
    bench.check(
        "the client kept its session and its ship",
        end.get("connectedAt") == start.get("connectedAt")
        and row(bench).get("Carrier") == ship
        and _character(api) is not None,
        json.dumps({"start": start, "end": end, "row": row(bench)})[:400],
    )
    bench.check(
        "the session is on the ship's node",
        node_at(bench, end.get("backend")) == owner(bench, ship),
        json.dumps({"owner": owner(bench, ship), "backend": end.get("backend")}),
    )
    bench.check(
        "no regular node restarted",
        all(
            cluster.processes[n].pid == pid and cluster.processes[n].poll() is None
            for n, pid in pids.items()
        ),
        json.dumps(pids),
    )
    bench.exercised(
        working=working,
        pausedS=round(paused_at - asked, 2),
        heldS=round(back - paused_at, 1),
        resumedS=round(resumed - asked, 1),
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--hold", type=float, default=30)
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-units-pause")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def run(bench):
        scenario(bench, args.hold)

    outcome = bench_module.run_scenario(
        run,
        "P2-UNITS-PAUSE",
        "SE-2943: a maintenance pause with partitions off",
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
    for c in outcome.checks:
        print(
            ("PASS " if c.passed else "FAIL ")
            + c.label
            + (f"  [{c.detail[:200]}]" if c.detail else "")
        )
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
