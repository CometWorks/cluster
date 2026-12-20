"""SE-2330: a node's control server after a request body that stops arriving, on one host.

``P2-CONTROL-STALL``: a client opens a control connection to node-2, sends the headers of a voxel journal append and the first
kilobyte of a megabyte body, then goes quiet without closing, the way a Gateway that crashed or restarted mid-request
(or a cut link) leaves it. The node control server handles one request at a time, so before SE-2330 every later
control request to node-2 queued behind that read for good, and a clientless handover onto it could not even start.
With the fix the read is given up after ``CLUSTER_CONTROL_BODY_STALL_SECONDS`` (5 s here) without progress:
- node-2 answers a plain control request within the stall period plus slack;
- a clientless handover of a probe grid from node-1 onto node-2 commits;
- no node is declared dead.
No timers to wait out: the stall period is set to 5 s for the run.
"""

from __future__ import annotations

import json
import os
import socket
import time

from scenarios_core import _handover_url, _lines

STALL_S = 5
ANSWER_S = 3 * STALL_S


def _quietly(function):
    try:
        return function()
    except (
        Exception
    ) as error:  # noqa: BLE001 - a timeout is a failed check below, not a crash
        return {"error": str(error)[:300]}


def p2_control_stall(bench) -> None:
    """SE-2330, see the module docstring."""
    previous = os.environ.get("CLUSTER_CONTROL_BODY_STALL_SECONDS")
    os.environ["CLUSTER_CONTROL_BODY_STALL_SECONDS"] = str(STALL_S)
    try:
        _run(bench)
    finally:
        if previous is None:
            os.environ.pop("CLUSTER_CONTROL_BODY_STALL_SECONDS", None)
        else:
            os.environ["CLUSTER_CONTROL_BODY_STALL_SECONDS"] = previous


def _run(bench) -> None:
    bench.start_cluster()
    bench.quiesce(timeout=120)
    bench.cluster.post("/automatic/pause")
    origin = 2_000_000
    probe = bench.cluster.node(
        "node-1",
        f"/trash-test-spawn?x={origin}&y={origin}&z={origin}&builtBy=0&static=true&blocks=20",
        "POST",
    )["grid"]
    partition = None
    deadline = time.time() + 60
    while not partition and time.time() < deadline:
        # 0 is "not in a partition yet": the probe settles into its own registered partition a moment later.
        found = (
            _quietly(
                lambda: bench.cluster.node("node-1", f"/partition-of?entity={probe}")
            )
            or {}
        ).get("partition")
        rows = _quietly(lambda: bench.cluster.get("/registry/partitions")) or []
        if found and any(
            isinstance(r, dict)
            and r.get("Partition") == found
            and r.get("Node") == "node-1"
            for r in rows
        ):
            partition = found
        time.sleep(1)
    bench.check(
        "the probe grid settled into a registered partition on node-1",
        bool(partition),
        str(probe),
    )
    if not partition:
        return
    dead0 = len(_lines(bench, "gateway", r"Declaring node-\S+ epoch \d+ dead"))

    # Half a body to node-2's control port, then silence with the connection open. A voxel journal append reads its
    # body first; an import without a transfer grant is refused with 401 before its body is read, so it never stalls.
    host, port = next(
        n.control for n in bench.cluster.config.nodes if n.node_id == "node-2"
    ).rsplit(":", 1)
    quiet = socket.create_connection((host, int(port)), timeout=10)
    quiet.sendall(
        f"POST /cluster/voxel-journal/append HTTP/1.1\r\nHost: {host}:{port}\r\n"
        "Content-Length: 1000000\r\n\r\n".encode() + bytes(1000)
    )
    sent = time.time()
    time.sleep(1)
    try:
        answer = _quietly(
            lambda: bench.cluster.node(
                "node-2", "/voxel-journal-status", timeout=ANSWER_S + 5
            )
        )
        answered_after = round(time.time() - sent, 1)
        moved = _quietly(
            lambda: bench.cluster.post(
                _handover_url(
                    bench, partition, clientless=True, source="node-1", target="node-2"
                ),
                timeout=120,
            )
        )
        moved_after = round(time.time() - sent, 1)
    finally:
        quiet.close()
    owner = None
    deadline = time.time() + 30
    while owner != "node-2" and time.time() < deadline:
        rows = _quietly(lambda: bench.cluster.get("/registry/partitions")) or []
        owner = next(
            (
                r.get("Node")
                for r in rows
                if isinstance(r, dict) and r.get("Partition") == partition
            ),
            None,
        )
        time.sleep(1)
    declared = _lines(bench, "gateway", r"Declaring node-\S+ epoch \d+ dead")[dead0:]
    detail = json.dumps(
        {
            "answeredAfterS": answered_after,
            "answer": (
                answer if isinstance(answer, dict) and "error" in answer else "ok"
            ),
            "movedAfterS": moved_after,
            "handover": moved if isinstance(moved, dict) and "error" in moved else "ok",
            "owner": owner,
            "declaredDead": declared[:3],
        }
    )
    bench.record("control-stall", json.loads(detail))
    bench.check(
        f"node-2 answers a control request within {ANSWER_S} s of a half-sent body",
        not (isinstance(answer, dict) and "error" in answer)
        and answered_after <= ANSWER_S + 1,
        detail,
    )
    bench.check("a clientless handover onto node-2 commits", owner == "node-2", detail)
    bench.check("no node was declared dead", not declared, detail)
    bench.exercised(stallSeconds=STALL_S)


SCENARIOS_CONTROL_STALL = {
    "P2-CONTROL-STALL": (
        p2_control_stall,
        "SE-2330: a half-sent control request body does not leave a node deaf",
        "2",
    ),
}
