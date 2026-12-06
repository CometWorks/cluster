"""SE-2330 / SE-2387: a handover with a player aboard whose source is hung while the region link is cut.

``P2-REGION-HUNG-RELEASE`` needs the two-region rig with the delay on and the live hold (``CLUSTER_MR_REGIONS=1
CLUSTER_MR_HOLD_SECONDS=180``). Client 2 joins through the region relay and plays on node-2 (the region host); client 1
joins through the main relay. Client 2's partition is handed from node-2 to node-1 (main host) twice:

- "cut, then a hung release": a 60 s cut 0.3 s into the handover (the rehearsal's cut 2c), then, after the return, the
  same handover again with node-2's game thread stalled for ``SE2330_STALL_S`` (default 60) from the moment the
  handover is ``prepared``, so the source's release after the commit waits for the stall (the SE-2387 freeze);
- "hung across the cut": the handover with node-2's game thread stalled from ``prepared`` and the link cut at the same
  moment for 60 s.

After each: no "INVARIANT VIOLATION duplicate" on the Gateway (the registry's audit: two nodes report the partition with
members for longer than 30 s), the handover committed or was aborted and retried, client 2 plays again or is cleanly
disconnected and rejoins, and its character is in exactly one partition. For "after" the woken source must also hold the
partition with every member frozen until its release takes them, register no save of it after its pre-commit tee save,
and get no client resolved to it; the handover ends ``released`` or ``restart-complete``. The stall is the test route
/test-stall-then-look, whose stalled frame records what the source holds the moment it wakes, before anything queued
behind it (the release) runs; /test-partition-frozen then follows the source until its release.

The source is the region host's serving node at the start of each case, read from the registry: an "after" case may
end ``restart-complete``, and node control then replaces node-2 on the region host (node-3).

Knobs: ``SE2330_STALL_S`` (default 60), ``SE2330_CASES`` (default ``after,across``). A case may carry its own stall:
``after@25`` wakes the source 25 s in, inside the Gateway's release retry and restart.
"""

from __future__ import annotations

import json
import os
import re
import threading
import time

from cluster import wait_until
from scenarios_core import _handover_url, _lines, _log_files, _nodes
from scenarios_region_link_loss import in_game

import netem
import remote as multiregion
from rigconfig import load

STALL_S = int(os.environ.get("SE2330_STALL_S", "60"))
CASES = [c for c in os.environ.get("SE2330_CASES", "after,across").split(",") if c]
CUT_S = 60
SETTLE_S = 120
DUPLICATE = r"INVARIANT VIOLATION duplicate"
CLIENT = 2


def _quietly(function):
    try:
        return function()
    except Exception:  # noqa: BLE001 - recorded as None
        return None


class _GatewayTail:
    """New Gateway lines since construction, read incrementally (the full log is too big to re-read every 50 ms)."""

    def __init__(self, bench) -> None:
        self.path = _log_files(bench, "gateway")[-1]
        self.offset = self.path.stat().st_size

    def wait(self, pattern: str, timeout: float) -> str | None:
        expression = re.compile(pattern)
        deadline = time.time() + timeout
        buffer = ""
        while time.time() < deadline:
            with self.path.open("r", errors="replace") as handle:
                handle.seek(self.offset)
                chunk = handle.read()
                self.offset = handle.tell()
            buffer += chunk
            *lines, buffer = buffer.split("\n")
            for line in lines:
                if expression.search(line):
                    return line
            time.sleep(0.05)
        return None


def p2_region_hung_release(bench) -> None:
    """SE-2330 / SE-2387, see the module docstring."""
    hold = int(os.environ.get("CLUSTER_MR_HOLD_SECONDS", "0"))
    ready = (
        multiregion.regions()
        and multiregion.remote_share(2) == 1
        and hold >= CUT_S + 20
        and os.environ.get("CLUSTER_MR_DELAYED") == "1"
    )
    bench.check(
        f"runs on the two-region rig with one region node, a hold of at least {CUT_S + 20} s and the delay on",
        ready,
        json.dumps({"regions": multiregion.regions(), "hold": hold}),
    )
    if not ready:
        return
    config = load()
    bench.start_cluster()
    bench.quiesce(timeout=120)
    region_gateway = multiregion.region_listen()
    for client_id in (1, CLIENT):
        bench.start_client(
            client_id,
            remote_port=24157 + client_id,
            gateway=region_gateway if client_id == CLIENT else None,
        )
        bench.check(f"client {client_id} spawned", bool(bench.wait_spawned(client_id)))

    def place(client_id):
        entity = bench._server_character(client_id)
        rows = bench.entity_owner(bench.diag("entities"), entity) if entity else []
        return rows[0] if len(rows) == 1 else None

    remote = config.remotes[0].side.address

    def region_node() -> str:
        # The registry's Active node on the region host, with endpoints from both hosts' current node sets.
        def find():
            bench.cluster.config.nodes = multiregion.node_specs(
                bench.cluster, bench.run_root
            )
            active = {
                row["Node"]
                for row in bench.cluster.get("/registry/nodes")
                if row.get("State") in (0, "Active")
            }
            found = [
                spec.node_id
                for spec in bench.cluster.config.nodes
                if spec.role != "WA"
                and spec.node_id in active
                and spec.control.startswith(remote + ":")
            ]
            return found[0] if len(found) == 1 else None

        return wait_until(find, 300, "the region host's serving node")

    def move_to(node: str) -> tuple:
        where = wait_until(
            lambda: place(CLIENT), 120, f"client {CLIENT}'s character owner"
        )
        if where[0] != node:
            bench.cluster.post(
                _handover_url(
                    bench, where[1], source=where[0], target=node, client=CLIENT
                ),
                timeout=300,
            )
            where = wait_until(
                lambda: (place(CLIENT) or ("",))[0] == node and place(CLIENT),
                300,
                f"on {node}",
            )
        return where

    def on_source(path: str) -> str:
        # Over ssh on the region host: the node control port is cut with the link.
        control = _nodes(bench)[source].control
        token = bench.cluster.config.admin_token()
        script = f"curl -s -m 10 -H 'Authorization: Bearer {token}' 'http://{control}/cluster{path}'"
        return multiregion.ssh(config, script, timeout=30, check=False)

    def stall_source(seconds: int, partition: int) -> dict:
        try:
            answer = on_source(
                f"/test-stall-then-look?ms={seconds * 1000}&partition={partition}"
            )
            return {"answer": answer[:200], "at": time.time()}
        except Exception as error:  # noqa: BLE001 - recorded
            return {"error": str(error)[:200], "at": time.time()}

    def handover(where, answers: dict) -> threading.Thread:
        def run():
            try:
                answers["ok"] = bench.cluster.post(
                    _handover_url(
                        bench, where[1], source=source, target="node-1", client=CLIENT
                    ),
                    timeout=400,
                )
            except (
                Exception
            ) as error:  # noqa: BLE001 - the cut or the stall may fail it; recorded
                answers["error"] = str(error)[:300]

        worker = threading.Thread(target=run)
        worker.start()
        return worker

    def settle(returned: float, duplicates0: int, stall_s: int) -> dict:
        state = None
        deadline = returned + SETTLE_S
        while time.time() < deadline and state is None:
            if not in_game(bench, CLIENT):
                state = "disconnected"
                break
            report = _quietly(lambda: bench.move_probe(CLIENT)) or {}
            if (
                report.get("ran")
                and report.get("legs")
                and all(leg["moved"] for leg in report["legs"].values())
            ):
                state = "playing"
                break
            time.sleep(5)
        # The audit needs its 30 s grace: wait out the stall plus the grace before reading it.
        time.sleep(max(0.0, returned + stall_s + 35 - time.time()))
        if state == "disconnected":
            bench.kill_client(CLIENT)
            bench.start_client(
                CLIENT, remote_port=24157 + CLIENT, gateway=region_gateway
            )
            state = "rejoined" if bench.wait_spawned(CLIENT) else "lost"
        return {
            "client": state,
            "afterS": round(time.time() - returned, 1),
            "duplicates": _lines(bench, "gateway", DUPLICATE)[duplicates0:][:5],
            "place": _quietly(
                lambda: wait_until(lambda: place(CLIENT), 90, "client 2's character")
            ),
        }

    def watch_source(partition: int, seen: list, stop: threading.Event) -> None:
        # The source's own view of the partition from its wake to its release. The route runs on the game thread,
        # so it answers only once the stall ends.
        deadline = time.time() + 240
        while time.time() < deadline and not stop.is_set():
            view = _quietly(
                lambda: bench.cluster.node(
                    source, f"/test-partition-frozen?partition={partition}", timeout=5
                )
            )
            if view is not None:
                seen.append({"at": round(time.time(), 1), **view})
                if not view.get("members"):
                    return
            time.sleep(0.5)

    def source_saves(partition: int) -> list[str]:
        return _lines(
            bench,
            source,
            rf"partition save registered: partition {partition} generation",
        )

    bench.cluster.post("/automatic/pause")
    results: dict = {}
    for case in CASES:
        kind, _, given = case.partition("@")
        stall_s = int(given) if given else STALL_S
        source = region_node()
        where = move_to(source)
        result: dict = {"source": source}
        bench.quiesce(timeout=120)
        duplicates0 = len(_lines(bench, "gateway", DUPLICATE))
        tail = _GatewayTail(bench)
        result["from"] = where
        if kind == "after":
            first: dict = {}
            worker = handover(where, first)
            time.sleep(0.3)
            netem.cut(config, True)
            time.sleep(CUT_S)
            netem.cut(config, False)
            worker.join(420)
            result["cutHandover"] = first
            time.sleep(10)
            where = wait_until(
                lambda: place(CLIENT), 120, "client 2's character after the cut"
            )
            result["afterCut"] = where
            if where[0] == source:
                second: dict = {}
                tail = _GatewayTail(bench)
                worker = handover(where, second)
                prepared = tail.wait(rf"partition={where[1]} state=prepared", 60)
                result["prepared"] = (prepared or "")[:200]
                result["stall"] = stall_source(stall_s, where[1]) if prepared else None
                transfer = (
                    re.search(r"transferId=(\S+)", prepared or "") or [None, None]
                )[1]
                committed = (
                    tail.wait(rf"{transfer} partition={where[1]} state=committed", 30)
                    if transfer
                    else None
                )
                result["committed"] = (committed or "")[:120]
                after_commit = tail.offset
                seen: list = []
                stop = threading.Event()
                watcher = threading.Thread(
                    target=watch_source, args=(where[1], seen, stop)
                )
                if committed:
                    watcher.start()
                worker.join(420)
                result["retryHandover"] = second
                if committed:
                    watcher.join(260)
                stop.set()
                # What the source held the moment its stall ended, recorded inside the stalled frame itself.
                look = _quietly(
                    lambda: json.loads(on_source("/test-stall-look")).get("look")
                )
                result["sourceAtWake"] = look or {}
                result["sourceView"] = seen[:20]
                if transfer:
                    tail.wait(rf"{transfer} .*state=(released|restart-\S+)", 120)
                with tail.path.open("r", errors="replace") as handle:
                    handle.seek(after_commit)
                    later = handle.read().splitlines()
                result["endState"] = [
                    m.group(1)
                    for line in later
                    if transfer and (m := re.search(rf"{transfer} .*state=(\S+)", line))
                ]
                result["resolvedToSource"] = [
                    line[:160]
                    for line in later
                    if re.search(rf"partition {where[1]} to {source} ", line)
                ][:5]
                saves = source_saves(where[1])
                tee = max(
                    (i for i, line in enumerate(saves) if "kind HandoverTee" in line),
                    default=-1,
                )
                result["sourceSavesAfterTee"] = (
                    [line[-160:] for line in saves[tee + 1 :]] if tee >= 0 else None
                )
            returned = time.time()
        else:
            answers: dict = {}
            worker = handover(where, answers)
            prepared = tail.wait(rf"partition={where[1]} state=prepared", 60)
            result["prepared"] = (prepared or "")[:200]
            result["stall"] = stall_source(stall_s, where[1]) if prepared else None
            netem.cut(config, True)
            time.sleep(CUT_S)
            netem.cut(config, False)
            returned = time.time()
            worker.join(420)
            result["handover"] = answers
        result.update(settle(returned, duplicates0, stall_s))
        results[case] = result
        detail = json.dumps(result, default=str)
        bench.record(f"hung-release-{case}", result)
        bench.check(
            f"{case}: the source's game thread was stalled from prepared",
            bool(result.get("prepared"))
            and "stalledMs" in str((result.get("stall") or {}).get("answer")),
            detail,
        )
        bench.check(
            f"{case}: no partition reported by two nodes (no INVARIANT duplicate)",
            not result["duplicates"],
            detail,
        )
        bench.check(
            f"{case}: client 2 plays again or rejoins ({result['client']})",
            result["client"] in ("playing", "rejoined"),
            detail,
        )
        bench.check(
            f"{case}: client 2's character is in exactly one partition",
            bool(result["place"]),
            detail,
        )
        if kind == "after":
            bench.check(
                f"{case}: the retry committed with the source stalled",
                bool(result.get("committed")),
                detail,
            )
        if kind == "after" and result.get("committed"):
            view = result["sourceView"]
            bench.check(
                f"{case}: the woken source held every member frozen until its release took them",
                result["sourceAtWake"].get("members", 0) > 0
                and result["sourceAtWake"].get("frozen")
                == result["sourceAtWake"].get("members")
                and bool(view)
                and all(v["frozen"] == v["members"] for v in view)
                and not view[-1]["members"],
                detail,
            )
            bench.check(
                f"{case}: the source saved nothing for the partition after its pre-commit tee save",
                result["sourceSavesAfterTee"] == [],
                detail,
            )
            bench.check(
                f"{case}: no client was resolved to the source after the commit",
                not result["resolvedToSource"],
                detail,
            )
            bench.check(
                f"{case}: the handover ended released or restart-complete ({result['endState'][-1:]})",
                bool(result["endState"])
                and result["endState"][-1] in ("released", "restart-complete"),
                detail,
            )
    bench.record("hung-release", results)


SCENARIOS_REGION_HUNG_RELEASE = {
    "P2-REGION-HUNG-RELEASE": (
        p2_region_hung_release,
        "SE-2330/SE-2387: a handover with a region player aboard whose source is hung in its release, with a 60 s cut",
        "2",
    ),
}
