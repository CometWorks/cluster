#!/usr/bin/env python3
"""Fault drills for the planned maintenance pause (World Authority and Gateway swaps), on a disposable bench.

The scenarios reuse the mixed bench's swap machinery (mixed_bench.py) with the old build serving and the new
one as the replacement:

  * ``DRILL-HOLD-95``      the standby is stopped (SIGSTOP) for 95 s right after the swap request: a healthy hold
                           past the 45 s stall drain and the 90 s stall kill. Nothing is drained or killed, frames
                           stay fixed, the swap succeeds inside its 120 s budget.
  * ``DRILL-LINK-130``     the same for 130 s, past the budget. The swap fails, simulation stays held while no
                           authority serves, and play resumes only once the standby is back and serving.
  * ``DRILL-PROMOTE-FAIL`` the standby is killed 1 s into the swap, before the old WA closes: the swap aborts and
                           the old World Authority keeps serving.
  * ``DRILL-ACK-STALL``    node-2's game thread sleeps 150 s from just before the request, so it never acknowledges:
                           no handoff without its acknowledgment, and the watchdog still drains and kills it.
  * ``DRILL-GW-INTERRUPT`` the replacement Gateway is killed (SIGKILL) while it holds the freeze; a restarted one
                           reads the marker and thaws with every node linked, no node restarted.
  * ``DRILL-GW-START-FAIL`` the replacement Gateway fails to start; the old build's Gateway (the restored spec)
                           reads the marker and thaws.
  * ``DRILL-REPL-DELAY``   the regular nodes report the Final's copy 50 s late (CLUSTER_TEST_GLOBAL_REPLICA_DELAY_MS):
                           the fleet holds without a drain and the swap succeeds.
  * ``DRILL-SPARE-RESTART`` SE-2830: a hot spare with no partition restarts (as a rotation recycles a node into
                           the spare slot) 5 s before a WA swap: the pause holds no player for its world load.
  * ``SCOPE-RESTARTS``     an ordinary node restart, a forced rotation and a plain Gateway restart start no pause.
  * ``SCOPE-EMPTY``        a WA swap and a Gateway swap with no player connected.

    uv run python maint_drills.py --old A --new B [DRILL-...]
"""

from __future__ import annotations

import argparse
import json
import os
import re
import signal
import sys
import threading
import time
import uuid
from pathlib import Path

if __name__ == "__main__":
    # The old package is the bench's package; hostenv reads it when mixed_bench is first imported.
    _old = argparse.ArgumentParser(add_help=False)
    _old.add_argument("--old")
    os.environ["CLUSTER_PACKAGE"] = str(
        Path(_old.parse_known_args()[0].old).expanduser().resolve()
    )

import mixed_bench as mb  # noqa: E402
from cluster import ClusterError, wait_until  # noqa: E402
from scenarios_core import CLIENT_ID, _character, _join  # noqa: E402

OLD, NEW = mb.OLD, mb.NEW
REGULARS = ("node-1", "node-2")


class _Frames:
    """Each regular node's /node-state once a second: frame, simulationHeld and maintenanceId."""

    def __init__(self, bench, nodes=REGULARS):
        self.bench, self.nodes, self.rows, self.stop = (
            bench,
            nodes,
            [],
            threading.Event(),
        )
        self.thread = threading.Thread(target=self._run, daemon=True)

    def _run(self):
        while not self.stop.is_set():
            row = {"t": round(time.time(), 2)}
            for node in self.nodes:
                try:
                    state = self.bench.cluster.node(node, "/node-state", timeout=2)
                    row[node] = [
                        state.get("frame"),
                        state.get("simulationHeld"),
                        state.get("maintenanceId"),
                    ]
                except (
                    Exception
                ):  # noqa: BLE001 - a stalled or dead node does not answer
                    row[node] = None
            self.rows.append(row)
            time.sleep(1)

    def __enter__(self):
        self.thread.start()
        return self

    def __exit__(self, *_):
        self.stop.set()
        self.thread.join(timeout=10)

    def held_between(self, start: float, end: float, node: str) -> tuple[bool, str]:
        """Whether the node's frame stayed fixed and held from start to end (rows it answered)."""
        rows = [r[node] for r in self.rows if start <= r["t"] <= end and r.get(node)]
        frames = {r[0] for r in rows}
        return (
            bool(rows) and len(frames) == 1 and all(r[1] for r in rows),
            f"{len(rows)} samples, frames {sorted(frames)[:5]}",
        )

    def advancing_after(self, start: float, node: str) -> bool:
        frames = [
            r[node][0]
            for r in self.rows
            if r["t"] >= start and r.get(node) and not r[node][1]
        ]
        return len(frames) >= 2 and frames[-1] > frames[0]


def _node_states(bench) -> dict:
    try:
        return {
            n["node"]: n["state"]
            for n in mb._admin(bench, "GET", "/status").get("nodes", [])
        }
    except Exception as error:  # noqa: BLE001
        return {"error": str(error)[:120]}


def _wa_setup(bench, extra: dict | None = None):
    """As the mixed bench's WA standby scenario: wa-1 on the old build serves, wa-2 on the new one waits.
    ``extra`` names the builds of nodes the drill adds later."""
    cluster = bench.cluster
    mb.assign(
        bench, {"wa-1": OLD, "wa-2": NEW, "node-1": NEW, "node-2": NEW, **(extra or {})}
    )
    api = _join(bench)
    source = mb._account(bench, "drill source", "node-1", REGULARS, 1_000_000)
    sink = mb._account(bench, "drill sink", "node-2", REGULARS, 1)
    spec = cluster.config.node_spec(
        "wa-2", max(node.epoch for node in cluster.config.nodes) + 1, role="WA"
    )
    cluster.config.nodes.append(spec)
    cluster.config.node_env_by_id["wa-2"] = {"CLUSTER_WA_STANDBY": "1"}
    cluster.start_node("wa-2")
    wait_until(
        lambda: mb._standby(bench) == "wa-2",
        300,
        "wa-2 waiting as the standby World Authority",
    )
    return api, source, sink


def _transfer(bench, node: str, source: int, sink: int) -> bool:
    """One journaled banking transfer from ``node``, as the mixed bench's load sends them."""
    op = str(uuid.uuid4())
    try:
        bench.cluster.node(
            node,
            f"/banking-test-command?from={source}&to={sink}&amount=1&operationId={op}"
            f"&timeoutMs=5000&async=1",
            "POST",
            timeout=60,
        )
    except Exception:  # noqa: BLE001
        return False
    outcome = wait_until(
        lambda: (lambda a: a if a.get("done") else None)(
            bench.cluster.node(node, f"/test-async-result?op={op}", timeout=30)
        ),
        180,
        "a transfer's outcome",
    )
    return (outcome.get("result") or {}).get("success") is True


def _operation(bench, operation_id: str) -> dict | None:
    try:
        row = mb._admin(bench, "GET", f"/operations/{operation_id}")
    except Exception:  # noqa: BLE001 - the Gateway is busy or away
        return None
    return row if row["state"] in ("Succeeded", "Failed") else None


def _serving_wa(bench) -> str | None:
    try:
        return (bench.cluster.get("/registry/world-authority") or {}).get("Node")
    except Exception:  # noqa: BLE001
        return None


def _held_standby(bench, seconds: float, label: str) -> None:
    """Request the swap and stop the standby process for ``seconds`` once wa-1 has closed, so the fleet holds with no
    serving World Authority; check what it does meanwhile."""
    api, source, sink = _wa_setup(bench)
    cluster = bench.cluster
    pids = {node: cluster.processes[node].pid for node in REGULARS}
    moved = sum(_transfer(bench, "node-1", source, sink) for _ in range(3))
    standby = [
        cluster._node_pid("wa-2")
    ]  # the node itself, not its bash launch wrapper
    with _Frames(bench) as frames:
        time.sleep(3)
        started = time.time()
        operation = mb._admin(
            bench, "POST", "/world-authority/swap", {"standby": "wa-2"}
        )
        # After wa-1 closes: a standby gone before the close only aborts the swap (it must poll since the freeze).
        wait_until(
            lambda: _node_states(bench).get("wa-1") in ("Closed", "Empty") or None,
            60,
            "wa-1 to close for the swap",
            interval=0.1,
        )
        for pid in standby:
            os.kill(pid, signal.SIGSTOP)
        states = []
        try:
            while time.time() < started + seconds:
                states.append(
                    {"t": round(time.time() - started), **_node_states(bench)}
                )
                time.sleep(5)
        finally:
            for pid in standby:
                os.kill(pid, signal.SIGCONT)
        resumed = time.time()
        result = wait_until(
            lambda: _operation(bench, operation["operationId"]),
            240,
            f"the swap {label}",
        )
        wait_until(
            lambda: frames.advancing_after(time.time() - 2, "node-1") or None,
            240,
            "play to resume",
            interval=2,
        )
        thawed = time.time()
        moved += sum(_transfer(bench, "node-2", source, sink) for _ in range(3))
        time.sleep(3)
    bench.record(
        f"drill-{label}",
        {
            "operation": result,
            "states": states,
            "frames": frames.rows,
            "resumedS": round(resumed - started, 1),
            "thawedS": round(thawed - started, 1),
        },
    )
    for node in REGULARS:
        ok, detail = frames.held_between(started + 8, resumed - 1, node)
        bench.check(
            f"{label}: {node} held its frame from 8 s until the standby came back",
            ok,
            detail,
        )
    bench.check(
        f"{label}: no regular node was drained, killed or restarted",
        all(
            cluster.processes[n].pid == pid and cluster.processes[n].poll() is None
            for n, pid in pids.items()
        )
        and all(s.get(n) == "Active" for s in states for n in REGULARS),
        json.dumps(states[-3:]),
    )
    bench.check(
        f"{label}: wa-2 serves after the drill",
        _serving_wa(bench) == "wa-2",
        str(_serving_wa(bench)),
    )
    try:
        wait_until(
            lambda: mb._balance(bench, "wa-2", sink) == 1 + moved,
            60,
            "every transfer on wa-2",
        )
        exact = True
    except ClusterError:
        exact = False
    bench.check(
        f"{label}: wa-2 holds every transfer exactly once ({moved})",
        exact,
        str(mb._balance(bench, "wa-2", sink)),
    )
    bench.check(
        f"{label}: the client's character is alive", _character(api) is not None
    )
    return result, thawed - started


def hold_95(bench) -> None:
    result, thawed = _held_standby(bench, 95, "hold-95")
    bench.check(
        "hold-95: the swap succeeded inside its budget",
        result["state"] == "Succeeded",
        json.dumps(result)[:400],
    )
    bench.exercised(
        freezeMs=(result.get("result") or {}).get("freezeMs"), thawedS=round(thawed, 1)
    )


def link_130(bench) -> None:
    result, thawed = _held_standby(bench, 130, "link-130")
    bench.check(
        "link-130: the swap reports the timeout as a failure",
        result["state"] == "Failed",
        json.dumps(result)[:400],
    )
    bench.check(
        "link-130: play resumed only after the standby came back",
        thawed > 130,
        f"{thawed:.0f} s",
    )
    bench.exercised(operation=result, thawedS=round(thawed, 1))


def promote_fail(bench) -> None:
    """The standby dies 1 s into the swap. The swap must see no standby poll since its freeze and abort while wa-1
    can still serve. If it closes wa-1 anyway, simulation stays held with no authority; the drill then starts wa-1
    by hand so the run ends cleanly, and fails."""
    api, source, sink = _wa_setup(bench)
    cluster = bench.cluster
    moved = sum(_transfer(bench, "node-1", source, sink) for _ in range(3))
    recovered = None
    with _Frames(bench) as frames:
        time.sleep(3)
        operation = mb._admin(
            bench, "POST", "/world-authority/swap", {"standby": "wa-2"}
        )
        time.sleep(1)
        cluster.kill("wa-2")
        killed = time.time()
        result = wait_until(
            lambda: _operation(bench, operation["operationId"]), 240, "the swap to end"
        )
        ended = time.time()
        serving = _serving_wa(bench)
        if serving is None or cluster.processes["wa-1"].poll() is not None:
            time.sleep(20)
            held = {
                n: frames.held_between(killed + 8, time.time(), n) for n in REGULARS
            }
            for node, (ok, detail) in held.items():
                bench.check(
                    f"promote-fail: {node} stayed held while no World Authority served",
                    ok,
                    detail,
                )
            recovered = time.time()
            cluster.config.node_env_by_id.pop("wa-1", None)
            cluster.start_node("wa-1")
        wait_until(
            lambda: frames.advancing_after(time.time() - 2, "node-1") or None,
            600,
            "play to resume",
            interval=2,
        )
        resumed = time.time()
        moved += sum(_transfer(bench, "node-2", source, sink) for _ in range(3))
    wa = _serving_wa(bench)
    bench.record(
        "drill-promote-fail",
        {
            "operation": result,
            "frames": frames.rows,
            "servingAfterSwap": serving,
            "endedS": round(ended - killed, 1),
            "recoveredS": round(recovered - killed, 1) if recovered else None,
            "resumedS": round(resumed - killed, 1),
        },
    )
    bench.check(
        "promote-fail: the swap failed",
        result["state"] == "Failed",
        json.dumps(result)[:400],
    )
    bench.check(
        "promote-fail: the swap aborted before closing wa-1, within 10 s of the kill",
        recovered is None
        and ended - killed <= 10
        and "stopped asking" in json.dumps(result),
        f"ended {ended - killed:.1f} s after the kill, WA {'started by hand' if recovered else 'kept serving'}",
    )
    bench.check(
        "promote-fail: play resumed within 15 s of the kill",
        resumed - killed <= 15,
        f"{resumed - killed:.1f} s",
    )
    bench.check(
        "promote-fail: one World Authority serves at the end", wa in ("wa-1",), str(wa)
    )
    bench.check(
        "promote-fail: play resumed only under a serving World Authority",
        recovered is None or resumed > recovered,
        f"resumed {resumed - killed:.0f} s, WA started {recovered - killed if recovered else 0:.0f} s after the kill",
    )
    try:
        wait_until(
            lambda: mb._balance(bench, wa, sink) == 1 + moved,
            120,
            f"every transfer on {wa}",
        )
        exact = True
    except ClusterError:
        exact = False
    bench.check(
        f"promote-fail: {wa} holds every transfer exactly once ({moved})",
        exact,
        str(mb._balance(bench, wa, sink)),
    )
    bench.check(
        "promote-fail: the client's character is alive", _character(api) is not None
    )
    bench.exercised(
        operation=result,
        servingAfterSwap=serving,
        aborted=recovered is None,
        resumedS=round(resumed - killed, 1),
    )


def ack_stall(bench) -> None:
    """node-2's game thread sleeps 150 s from just after the swap request, so it stops acknowledging the pause.
    The handoff must not happen while node-2 is Active and silent, and the stall watchdog (drain at 45 s, kill at
    90 s) must still take node-2 out although the fleet is paused."""
    api, source, sink = _wa_setup(bench)
    cluster = bench.cluster
    with _Frames(bench, ("node-1",)) as frames:
        started = time.time()
        operation = mb._admin(
            bench, "POST", "/world-authority/swap", {"standby": "wa-2"}
        )
        cluster.node("node-2", "/game-thread-stall?ms=150000", timeout=10)
        stalled = time.time()
        states, result = [], None
        while time.time() < stalled + 160:
            states.append(
                {
                    "t": round(time.time() - stalled),
                    "wa": _serving_wa(bench),
                    **_node_states(bench),
                }
            )
            result = result or _operation(bench, operation["operationId"])
            time.sleep(3)
        wait_until(
            lambda: frames.advancing_after(time.time() - 2, "node-1") or None,
            240,
            "play to resume on node-1",
            interval=2,
        )
        resumed = time.time()
    bench.record(
        "drill-ack-stall",
        {
            "operation": result,
            "states": states,
            "frames": frames.rows,
            "resumedS": round(resumed - started, 1),
        },
    )
    caught = next((s for s in states if s.get("node-2") not in ("Active", None)), None)
    bench.check(
        "ack-stall: the watchdog took node-2 out within 100 s of the stall",
        caught is not None and caught["t"] <= 100,
        json.dumps(caught or states[-1:]),
    )
    early = [s for s in states if s.get("node-2") == "Active" and s["wa"] == "wa-2"]
    bench.check(
        "ack-stall: no handoff to wa-2 while node-2 was Active and silent",
        not early,
        json.dumps(early[:2]),
    )
    bench.check(
        "ack-stall: the swap ended",
        result is not None,
        json.dumps(result)[:300] if result else "still running",
    )
    bench.check(
        "ack-stall: a World Authority serves and node-1 plays",
        _serving_wa(bench) in ("wa-1", "wa-2"),
        f"{_serving_wa(bench)}, resumed {resumed - started:.0f} s after the request",
    )
    bench.exercised(
        operation=result, caught=caught, resumedS=round(resumed - started, 1)
    )


def _gw_setup(bench):
    cluster = bench.cluster
    mb.assign(bench, {"wa-1": NEW, "node-1": NEW, "node-2": NEW})
    launch: dict = {}
    spawn = cluster._spawn

    def capture(name, argv, env, cwd=None):
        if name == "gateway" and not launch:
            launch.update(argv=list(argv), env=dict(env))
        return spawn(name, argv, env, cwd)

    cluster._spawn = capture
    api = _join(bench)
    source = mb._account(bench, "drill source", "node-1", REGULARS, 1_000_000)
    sink = mb._account(bench, "drill sink", "node-2", REGULARS, 1)
    return api, launch, source, sink


def _gw_argv(launch: dict, build: str) -> list[str]:
    dll = str(Path(mb.BUILDS[build][0]).parent / "registry/ClusterRegistry.dll")
    return [
        dll if a.endswith("registry/ClusterRegistry.dll") else a
        for a in launch["argv"]
        if a != "--paused"
    ]


def _gw_drill(bench, label: str, first_argv) -> None:
    """Swap the Gateway; the first replacement is ``first_argv(launch)``, which this drill breaks; then the
    Gateway that should recover (the new build after an interruption, the old build after a failed start).
    """
    api, launch, source, sink = _gw_setup(bench)
    cluster = bench.cluster
    nodes = ("wa-1",) + REGULARS
    pids = {node: cluster.processes[node].pid for node in nodes}
    moved = sum(_transfer(bench, "node-1", source, sink) for _ in range(3))
    before = mb._admin(bench, "GET", "/gateway/swap")
    package = Path(mb.BUILDS[NEW][0]).parent
    with _Frames(bench) as frames:
        time.sleep(3)
        mb._admin(
            bench,
            "POST",
            "/gateway/swap",
            {"compatibility": mb._contract_text(package)},
        )
        code = cluster.processes["gateway"].wait(timeout=130)
        exited = time.time()
        broken, recover = first_argv(launch)
        process = cluster._spawn("gateway", broken, launch["env"])
        if label == "gw-interrupt":
            # The replacement resumes the freeze from the marker and thaws about 2 s later: kill it in between.
            log = cluster.config.root / "gateway.log"
            wait_until(
                lambda: "gateway_swap resumed frozen" in log.read_text(errors="replace")
                or None,
                120,
                "the replacement Gateway to resume the freeze",
                interval=0.02,
            )
            for pid in cluster._pgrep(
                f"Cluster(Registry|Gateway).*{re.escape(str(cluster.config.root))}/"
            ):
                os.kill(pid, signal.SIGKILL)
            process.wait(timeout=30)
            bench.check(
                f"{label}: the replacement was killed before it thawed",
                "gateway_swap thawed" not in log.read_text(errors="replace"),
                "",
            )
        else:
            try:
                process.wait(timeout=60)
            except Exception:  # noqa: BLE001
                process.kill()
        broke = time.time()
        time.sleep(10)
        held = {n: frames.held_between(exited + 2, time.time(), n) for n in REGULARS}
        cluster._spawn("gateway", recover, launch["env"])

        def thawed():
            try:
                row = mb._admin(bench, "GET", "/gateway/swap")
            except Exception:  # noqa: BLE001
                return None
            return (
                row
                if row["instance"] != before["instance"]
                and not row["frozen"]
                and not row["running"]
                else None
            )

        status = wait_until(thawed, 180, f"the {label} Gateway to thaw", interval=0.5)
        thaw = time.time()
        wait_until(
            lambda: frames.advancing_after(thaw, "node-1") or None,
            60,
            "frames to advance",
            interval=1,
        )
        bench.wait_spawned(CLIENT_ID, timeout=600)
        back = time.time()
        moved += sum(_transfer(bench, "node-2", source, sink) for _ in range(3))
    phases = status.get("lastSwap") or {}
    bench.record(
        f"drill-{label}",
        {
            "status": status,
            "frames": frames.rows,
            "oldExit": code,
            "brokeS": round(broke - exited, 1),
            "thawS": round(thaw - exited, 1),
            "clientBackS": round(back - exited, 1),
        },
    )
    bench.check(
        f"{label}: the old Gateway exited with 0 for the swap", code == 0, str(code)
    )
    for node, (ok, detail) in held.items():
        bench.check(
            f"{label}: {node} held its frame while no Gateway served", ok, detail
        )
    bench.check(
        f"{label}: the recovering Gateway thawed with every node linked",
        phases.get("linksBack") == "true",
        json.dumps(phases),
    )
    bench.check(
        f"{label}: no node restarted",
        all(
            cluster.processes[n].pid == pid and cluster.processes[n].poll() is None
            for n, pid in pids.items()
        ),
        json.dumps(pids),
    )
    try:
        wait_until(
            lambda: mb._balance(bench, "wa-1", sink) == 1 + moved,
            60,
            "every transfer on wa-1",
        )
        exact = True
    except ClusterError:
        exact = False
    bench.check(
        f"{label}: wa-1 holds every transfer exactly once ({moved})",
        exact,
        str(mb._balance(bench, "wa-1", sink)),
    )
    bench.check(
        f"{label}: the client is back in its character", _character(api) is not None
    )
    bench.exercised(
        phases=phases,
        thawS=round(thaw - exited, 1),
        clientBackS=round(back - exited, 1),
    )


def _frozen(bench) -> bool:
    try:
        return bool(mb._admin(bench, "GET", "/gateway/swap").get("frozen"))
    except Exception:  # noqa: BLE001
        return False


def gw_interrupt(bench) -> None:
    _gw_drill(
        bench,
        "gw-interrupt",
        lambda launch: (_gw_argv(launch, NEW), _gw_argv(launch, NEW)),
    )


def gw_start_fail(bench) -> None:
    def argv(launch):
        broken = [
            (
                a
                if not a.endswith("registry/ClusterRegistry.dll")
                else a.replace("ClusterRegistry.dll", "Missing.dll")
            )
            for a in _gw_argv(launch, NEW)
        ]
        return broken, _gw_argv(launch, OLD)

    _gw_drill(bench, "gw-start-fail", argv)


def _no_pause(bench, frames: _Frames, label: str) -> None:
    """Nothing started the maintenance pause: no node reported a pause ID or a held simulation, the Gateway
    logged no maintenance request and wrote no marker."""
    root = bench.cluster.config.root
    held = [
        r
        for r in frames.rows
        for n in frames.nodes
        if r.get(n) and (r[n][1] or r[n][2])
    ]
    bench.check(
        f"{label}: no node reported a maintenance pause", not held, json.dumps(held[:2])
    )
    logs = [
        f
        for f in root.glob("gateway.log*")
        if "maintenance requested" in f.read_text(errors="replace")
    ]
    bench.check(
        f"{label}: the Gateway logged no maintenance request", not logs, str(logs[:2])
    )
    markers = list(root.rglob("maintenance-pause.id"))
    bench.check(f"{label}: no pause marker was written", not markers, str(markers[:2]))


def _close_and_restart(bench, node: str, query: str) -> float:
    cluster = bench.cluster
    started = time.time()

    def close():  # the Gateway closes it, as Quasar does; it refuses while no other node can take its partitions
        try:
            return cluster.post(f"/close-node?node={node}&{query}", timeout=30)
        except ClusterError as error:
            if "No active replacement" not in str(error):
                raise
            return None

    wait_until(close, 300, f"the Gateway to accept closing {node}", interval=5)
    cluster.processes[node].wait(timeout=300)
    cluster.restart_node(node)
    wait_until(
        lambda: _node_states(bench).get(node) == "Active" or None,
        600,
        f"{node} back",
        interval=2,
    )
    return round(time.time() - started, 1)


def scope_restarts(bench) -> None:
    """An ordinary node restart, a forced node rotation and a plain Gateway restart start no maintenance pause."""
    api, launch, source, sink = _gw_setup(bench)
    cluster = bench.cluster
    timings = {}
    with _Frames(bench, ("wa-1",) + REGULARS) as frames:
        timings["restart"] = _close_and_restart(bench, "node-2", "forceAfterSeconds=60")
        timings["forcedRotation"] = _close_and_restart(
            bench, "node-1", "forceAfterSeconds=2&forceOnly=true"
        )
        started = time.time()
        # SIGTERM the Gateway itself (processes["gateway"] is its bash launch wrapper) and wait until it is gone.
        pattern = f"Cluster(Registry|Gateway).*{re.escape(str(cluster.config.root))}/"
        for pid in cluster._pgrep(pattern):
            os.kill(pid, signal.SIGTERM)
        wait_until(
            lambda: not cluster._pgrep(pattern) or None,
            120,
            "the Gateway to exit",
            interval=0.5,
        )
        cluster.processes["gateway"].wait(timeout=30)
        cluster._spawn("gateway", _gw_argv(launch, NEW), launch["env"])
        wait_until(
            lambda: _node_states(bench).get("node-1") == "Active" or None,
            180,
            "the Gateway back",
            interval=1,
        )
        timings["gatewayRestart"] = round(time.time() - started, 1)
        bench.wait_spawned(CLIENT_ID, timeout=600)
        moved = sum(_transfer(bench, n, source, sink) for n in REGULARS)
        time.sleep(3)
    bench.record("drill-scope-restarts", {"timings": timings, "frames": frames.rows})
    _no_pause(bench, frames, "scope")
    for node in REGULARS:
        bench.check(
            f"scope: {node} simulates afterwards",
            frames.advancing_after(time.time() - 5, node),
        )
    bench.check("scope: transfers still work", moved == 2, str(moved))
    bench.check(
        "scope: the client is back in its character", _character(api) is not None
    )
    bench.exercised(**timings)


def scope_empty(bench) -> None:
    """A WA swap and a Gateway swap on a cluster with no player: both succeed and simulation resumes."""
    cluster = bench.cluster
    mb.assign(bench, {"wa-1": OLD, "wa-2": NEW, "node-1": NEW, "node-2": NEW})
    launch: dict = {}
    spawn = cluster._spawn

    def capture(name, argv, env, cwd=None):
        if name == "gateway" and not launch:
            launch.update(argv=list(argv), env=dict(env))
        return spawn(name, argv, env, cwd)

    cluster._spawn = capture
    bench.start_cluster(nodes=["node-1", "node-2", "wa-1"])
    spec = cluster.config.node_spec(
        "wa-2", max(node.epoch for node in cluster.config.nodes) + 1, role="WA"
    )
    cluster.config.nodes.append(spec)
    cluster.config.node_env_by_id["wa-2"] = {"CLUSTER_WA_STANDBY": "1"}
    cluster.start_node("wa-2")
    wait_until(
        lambda: mb._standby(bench) == "wa-2",
        300,
        "wa-2 waiting as the standby World Authority",
    )
    with _Frames(bench) as frames:
        operation = mb._admin(
            bench, "POST", "/world-authority/swap", {"standby": "wa-2"}
        )
        wa = wait_until(
            lambda: _operation(bench, operation["operationId"]), 240, "the WA swap"
        )
        before = mb._admin(bench, "GET", "/gateway/swap")
        package = Path(mb.BUILDS[NEW][0]).parent
        mb._admin(
            bench,
            "POST",
            "/gateway/swap",
            {"compatibility": mb._contract_text(package)},
        )
        code = cluster.processes["gateway"].wait(timeout=130)
        cluster._spawn("gateway", _gw_argv(launch, NEW), launch["env"])

        def thawed():
            try:
                row = mb._admin(bench, "GET", "/gateway/swap")
            except Exception:  # noqa: BLE001
                return None
            return (
                row
                if row["instance"] != before["instance"]
                and not row["frozen"]
                and not row["running"]
                else None
            )

        gateway = wait_until(thawed, 180, "the Gateway swap to thaw", interval=0.5)
        time.sleep(5)
    bench.record(
        "drill-scope-empty", {"wa": wa, "gateway": gateway, "frames": frames.rows}
    )
    bench.check(
        "empty: the WA swap succeeded", wa["state"] == "Succeeded", json.dumps(wa)[:300]
    )
    bench.check(
        "empty: wa-2 serves", _serving_wa(bench) == "wa-2", str(_serving_wa(bench))
    )
    bench.check(
        "empty: the old Gateway exited with 0 for the swap", code == 0, str(code)
    )
    bench.check(
        "empty: the Gateway swap thawed with every node linked",
        (gateway.get("lastSwap") or {}).get("linksBack") == "true",
        json.dumps(gateway.get("lastSwap")),
    )
    for node in REGULARS:
        bench.check(
            f"empty: {node} simulates afterwards",
            frames.advancing_after(time.time() - 4, node),
        )
    bench.exercised(wa=wa.get("result"), gateway=gateway.get("lastSwap"))


REPLICA_DELAY_S = 50


def repl_delay(bench) -> None:
    """Both regular nodes report their copy of a global save 50 s late, so the Final's copy, which the swap waits
    for before it promotes the standby, comes late: the fleet holds, nothing is drained, the swap succeeds.
    """
    for node in REGULARS:
        bench.cluster.config.node_env_by_id.setdefault(node, {})[
            "CLUSTER_TEST_GLOBAL_REPLICA_DELAY_MS"
        ] = str(REPLICA_DELAY_S * 1000)
    api, source, sink = _wa_setup(bench)
    cluster = bench.cluster
    pids = {node: cluster.processes[node].pid for node in REGULARS}
    moved = sum(_transfer(bench, "node-1", source, sink) for _ in range(3))
    with _Frames(bench) as frames:
        time.sleep(3)
        started = time.time()
        operation = mb._admin(
            bench, "POST", "/world-authority/swap", {"standby": "wa-2"}
        )
        states = []
        while not (result := _operation(bench, operation["operationId"])):
            states.append({"t": round(time.time() - started), **_node_states(bench)})
            time.sleep(3)
            if time.time() > started + 240:
                break
        ended = time.time()
        wait_until(
            lambda: frames.advancing_after(ended, "node-1") or None,
            120,
            "play to resume",
            interval=1,
        )
        moved += sum(_transfer(bench, "node-2", source, sink) for _ in range(3))
    phases = (result or {}).get("result") or {}
    bench.record(
        "drill-repl-delay",
        {"operation": result, "states": states, "frames": frames.rows},
    )
    bench.check(
        "repl-delay: the swap succeeded",
        (result or {}).get("state") == "Succeeded",
        json.dumps(result)[:300],
    )
    # The copy starts once the Final is written, before the Registry records the WA Empty (finalMs): count from
    # the close.
    replicated = int(phases.get("replicatedMs", 0)) - int(phases.get("askedMs", 0))
    bench.check(
        f"repl-delay: the swap waited for the late copy (replicated {replicated} ms after the close)",
        replicated >= (REPLICA_DELAY_S - 5) * 1000,
        json.dumps(phases),
    )
    for node in REGULARS:
        ok, detail = frames.held_between(
            started + 8, started + 8 + REPLICA_DELAY_S - 5, node
        )
        bench.check(
            f"repl-delay: {node} held its frame while the copy was late", ok, detail
        )
    bench.check(
        "repl-delay: no regular node was drained, killed or restarted",
        all(s.get(n) == "Active" for s in states for n in REGULARS)
        and all(
            cluster.processes[n].pid == pid and cluster.processes[n].poll() is None
            for n, pid in pids.items()
        ),
        json.dumps(states[-2:]),
    )
    try:
        wait_until(
            lambda: mb._balance(bench, "wa-2", sink) == 1 + moved,
            60,
            "every transfer on wa-2",
        )
        exact = True
    except ClusterError:
        exact = False
    bench.check(f"repl-delay: wa-2 holds every transfer exactly once ({moved})", exact)
    bench.check(
        "repl-delay: the client's character is alive", _character(api) is not None
    )
    bench.exercised(phases=phases)


def _registry_node(bench, name: str) -> dict:
    try:
        return next(
            (
                row
                for row in bench.cluster.get("/registry/nodes")
                if row.get("Node") == name
            ),
            {},
        )
    except Exception:  # noqa: BLE001
        return {}


SPARE_LOAD_S = 40


def spare_restart(bench) -> None:
    """A hot spare restarts 5 s before a WA swap, as the SE-2827 rollback rehearsal saw after a rotation recycled a
    node into the spare slot. The spare holds no partition. On a build before SE-2830 the pause waited for it to load
    the world and acknowledge, which froze every player for that load; now the pause completes while it loads.
    """
    api, source, sink = _wa_setup(bench, {"node-3": NEW})
    cluster = bench.cluster
    cluster.post("/registry/nodes/spare?node=node-3&spare=true")
    cluster.config.nodes.append(
        cluster.config.node_spec(
            "node-3", max(n.epoch for n in cluster.config.nodes) + 1
        )
    )
    cluster.start_node("node-3")
    cluster.wait_node_log("node-3", "Game ready", timeout=300)
    log = cluster.config.root / "node-3.log"
    moved = sum(_transfer(bench, "node-1", source, sink) for _ in range(3))
    with _Frames(bench) as frames:
        time.sleep(3)
        epoch = _registry_node(bench, "node-3").get("Epoch")
        # The bench world loads in seconds; the live one took 55 s on the SE-2827 rehearsal.
        cluster.config.node_env_by_id["node-3"] = {
            "CLUSTER_TEST_SLOW_LOAD_S": str(SPARE_LOAD_S)
        }
        cluster.restart_node("node-3")  # a new node-3.log
        spare = wait_until(
            lambda: (
                lambda row: (
                    row
                    if row.get("Epoch") != epoch and row.get("State") in (0, "Active")
                    else None
                )
            )(_registry_node(bench, "node-3")),
            120,
            "node-3 registered again as the spare",
            interval=0.5,
        )
        owned = [
            r["Partition"]
            for r in cluster.get("/registry/partitions")
            if r.get("Node") == "node-3"
        ]
        ready: list[float] = []

        def watch():  # when node-3 has loaded the world again, while the swap runs
            deadline = time.time() + 300
            while not ready and time.time() < deadline:
                if "Game ready" in log.read_text(errors="replace"):
                    ready.append(time.time())
                time.sleep(0.2)

        watcher = threading.Thread(target=watch, daemon=True)
        watcher.start()
        time.sleep(5)
        started = time.time()
        operation = mb._admin(
            bench, "POST", "/world-authority/swap", {"standby": "wa-2"}
        )
        result = wait_until(
            lambda: _operation(bench, operation["operationId"]), 240, "the swap to end"
        )
        watcher.join(timeout=300)
        loaded = ready[0] if ready else time.time()
        wait_until(
            lambda: frames.advancing_after(time.time() - 2, "node-1") or None,
            120,
            "play to resume",
            interval=1,
        )
        moved += sum(_transfer(bench, "node-2", source, sink) for _ in range(3))
    phases = (result or {}).get("result") or {}
    paused = int(phases.get("pausedMs", 0)) / 1000
    load = round(loaded - started, 1)
    bench.record(
        "drill-spare-restart",
        {
            "operation": result,
            "spare": spare,
            "owned": owned,
            "frames": frames.rows,
            "spareLoadedS": load,
        },
    )
    bench.check(
        "spare-restart: the swap succeeded",
        (result or {}).get("state") == "Succeeded",
        json.dumps(result)[:300],
    )
    bench.check(
        "spare-restart: node-3 came back as a spare holding no partition",
        spare.get("Spare") is True and not owned,
        json.dumps({"spare": spare.get("Spare"), "owned": owned}),
    )
    bench.check(
        "spare-restart: every node paused while node-3 was still loading the world",
        paused < load,
        f"paused {paused:.1f} s, node-3 ready {load:.1f} s after the request, freeze {phases.get('freezeMs')} ms",
    )
    freeze = int(phases.get("freezeMs", 0))
    bench.check(
        f"spare-restart: the freeze took {freeze} ms, within the bench's WA swap limit",
        0 < freeze <= 30000,
        json.dumps(phases),
    )
    try:
        wait_until(
            lambda: mb._balance(bench, "wa-2", sink) == 1 + moved,
            60,
            "every transfer on wa-2",
        )
        exact = True
    except ClusterError:
        exact = False
    bench.check(
        f"spare-restart: wa-2 holds every transfer exactly once ({moved})", exact
    )
    bench.check(
        "spare-restart: the client's character is alive", _character(api) is not None
    )
    bench.exercised(phases=phases, spareLoadedS=load)


DRILLS = {
    "DRILL-HOLD-95": (hold_95, "A healthy WA swap hold past 45 and 90 s", "mix"),
    "DRILL-LINK-130": (link_130, "The standby away past the 120 s budget", "mix"),
    "DRILL-PROMOTE-FAIL": (
        promote_fail,
        "The standby dies before the old WA closes",
        "mix",
    ),
    "DRILL-ACK-STALL": (
        ack_stall,
        "A node's game thread never acknowledges the pause",
        "mix",
    ),
    "DRILL-GW-INTERRUPT": (
        gw_interrupt,
        "The replacement Gateway dies while it holds the freeze",
        "mix",
    ),
    "DRILL-GW-START-FAIL": (
        gw_start_fail,
        "The replacement Gateway fails to start",
        "mix",
    ),
    "DRILL-REPL-DELAY": (
        repl_delay,
        "The Final's copy on the regular nodes comes 50 s late",
        "mix",
    ),
    "DRILL-SPARE-RESTART": (
        spare_restart,
        "A hot spare restarts 5 s before a WA swap",
        "mix",
    ),
    "SCOPE-RESTARTS": (
        scope_restarts,
        "A node restart, a forced rotation and a Gateway restart start no pause",
        "mix",
    ),
    "SCOPE-EMPTY": (scope_empty, "A WA swap and a Gateway swap with no player", "mix"),
}

if __name__ == "__main__":
    ARGS = mb._arguments(sys.argv[1:])
    mb.ARGS = ARGS
    mb.SCENARIOS = DRILLS
    sys.exit(mb.main(ARGS))
