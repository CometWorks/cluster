"""Phase 1 core: the former run-cluster.sh lanes `control`, `manual`, `clientless`, `handover` and
`automatic`, as native scenarios.

Every one of them boots node-1, node-2 and the World Authority on a split world, joins one headless
client on node-1 and ends with the same client-side proof: the client's character is alive, the
survival kit near it is replicated, and a power change the client makes to it replicates back. What
differs is the move in between:

* ``P1-CTL``     - nothing moves (the control run);
* ``P1-MANUAL``  - the Gateway hands the client's own partition to node-2 on request;
* ``P1-HND-03``  - a clientless partition outside the client's view moves to node-2; the client stays;
* ``P1-HND-01``  - the client flies a cockpit, and the Gateway hands the moving ship over mid-flight;
* ``P1-AUTO``    - the client flies a cockpit, and the automatic §7.1 co-location moves a partition.
"""

from __future__ import annotations

import json
import math
import re
import time
import uuid
from pathlib import Path

from cluster import ClusterError, wait_until

CLIENT_ID = 1234567890
HANDOVER_TIMEOUT = 75


# -- shared plumbing ------------------------------------------------------------------------


def _nodes(bench) -> dict:
    return {node.node_id: node for node in bench.cluster.config.nodes}


def _log(bench, name: str) -> Path:
    return bench.run_root / f"{name}.log"


def _log_files(bench, name: str) -> list[Path]:
    """Where a process's lines land: its stdout log, and for a node also the game log in its data
    dir - plugin loggers such as DirectTransport's write only there. Rotated stdout logs of an
    earlier start of the same node are included (oldest first), and so are the game logs of a
    warm restart onto a fresh data root (``<name>-data-restart``)."""
    files = sorted(bench.run_root.glob(f"{name}.log.*")) + [_log(bench, name)]
    for data in (f"{name}-data", f"{name}-data-restart"):
        files += sorted((bench.run_root / data).glob("SpaceEngineersDedicated_*.log"))
    return [path for path in files if path.is_file()]


def _lines(bench, name: str, pattern: str) -> list[str]:
    expression = re.compile(pattern)
    return [line for path in _log_files(bench, name)
            for line in path.read_text(errors="replace").splitlines() if expression.search(line)]


def _wait_line(bench, name: str, pattern: str, timeout: float = HANDOVER_TIMEOUT) -> str:
    return wait_until(lambda: next(iter(_lines(bench, name, pattern)), None), timeout,
                      f"{name}.log line /{pattern}/")


def _handover_url(bench, partition: int, clientless: bool = False, source: str = "node-1",
                  target: str = "node-2", target_control: str | None = None,
                  client: int | None = None) -> str:
    """`client` names the session whose partition moves. The gateway only infers it when EXACTLY
    one client is connected (DirectGateway.ResolveSession), so a scenario that starts a second one
    must name it or the call comes back 400 Missing query parameter 'client'."""
    nodes = _nodes(bench)
    return (f"/handover?source={nodes[source].control}&target={target_control or nodes[target].control}"
            f"&backend={nodes[target].backend}&partition={partition}"
            + (f"&client={client}" if client is not None else "")
            + ("&clientless=true" if clientless else ""))


def _partitions(bench, node_id: str) -> list[dict]:
    return bench.cluster.node(node_id, "/partitions")["partitions"]


def _owners(bench) -> list[dict]:
    return bench.cluster.get("/registry/partitions")


def _client_partition(partitions: list[dict]) -> int | None:
    return next((p["id"] for p in partitions if CLIENT_ID in (p.get("clients") or [])), None)


def _character(api) -> dict | None:
    try:
        character = api.get_character()
    except Exception:  # noqa: BLE001 - no local character is an answer, not an error
        return None
    return character if character and character.get("state") != "dead" else None


def _join(bench, api_name: str = "01-spawned", client_id: int = CLIENT_ID):
    bench.start_cluster(nodes=["node-1", "node-2", "wa-1"])
    api = bench.start_client(client_id)
    bench.wait_spawned(client_id)
    bench.ensure_gameplay_focus(client_id)
    bench.screenshot(client_id, api_name)
    return api


def _grid_ops(api, body: dict) -> dict:
    return api._post("/v1/grids/ops", body)


def _survival_kit_round_trip(bench, api) -> None:
    """The common ending: alive, the survival kit replicated, and a power change replicates back."""
    bench.check("the client's character is alive", _character(api) is not None)
    kit = wait_until(lambda: next(iter(api.find_nearby_blocks(block_type="SurvivalKit", max_distance=100, limit=1)), None),
                     HANDOVER_TIMEOUT, "a replicated survival kit near the client")
    bench.record("survival-kit", kit)
    result = _grid_ops(api, {"sets": [{"type": "enabled", "gridId": kit["gridId"], "min": kit["min"], "value": False}]})
    bench.record("disable-kit", result)
    bench.check("the survival kit power action succeeds", bool(result["sets"][0].get("success")), json.dumps(result)[:300])
    # 45 s: the change must replicate, and under load the replication stream lags past 15 s.
    read = {"gets": [{"type": "block", "gridId": kit["gridId"], "min": kit["min"]}]}
    last = {}

    def disabled():
        nonlocal last
        last = _grid_ops(api, read)["gets"][0]
        return last.get("success") and last.get("data", {}).get("enabled") is False

    try:
        wait_until(disabled, 45, "the survival kit to read back disabled")
        replicated = True
    except ClusterError:
        replicated = False
    bench.record("read-kit", last)
    bench.check("the survival kit power change replicates back to the client", replicated, json.dumps(last)[:300])
    bench.screenshot(CLIENT_ID, "99-after")


def _client_moved_to_node2(bench) -> None:
    node2 = _nodes(bench)["node-2"]
    for label, name, pattern in (
            ("the Gateway connected the client's backend on node-2", "gateway",
             rf"Connected backend {re.escape(node2.backend)} as client {CLIENT_ID}"),
            ("node-2 accepted the client", "node-2", rf"Accepted client {CLIENT_ID}"),
            ("the Gateway committed the transfer", "gateway", r"state=committed"),
            ("node-2 adopted the client view", "node-2", rf"client-view adopt client={CLIENT_ID}")):
        try:
            line = _wait_line(bench, name, pattern)
            bench.check(label, True, line[-200:])
        except ClusterError as error:
            bench.check(label, False, str(error))


def _no_reconnect(bench, label: str) -> None:
    bench.check(f"{label}: the Gateway accepted the client exactly once",
                len(_lines(bench, "gateway", rf"Accepted client {CLIENT_ID}\b")) == 1)
    bench.check(f"{label}: the client never disconnected",
                not _lines(bench, "gateway", rf"Client {CLIENT_ID} disconnected"))


def _enter_nearest_cockpit(bench, api, speed: str = "walk") -> dict:
    cockpit = next(iter(api.find_nearby_blocks(block_type="Cockpit", max_distance=10, limit=1)), None)
    if cockpit is None:
        raise ClusterError("no cockpit within 10 m of the client")
    x, y, z = cockpit["worldPosition"]
    move = api.character_move_to(x, y, z, speed=speed, timeout=30)
    bench.record("cockpit-move", move)
    # Arriving is not aiming: `use` raycasts from the camera. Look, use, and retry - a character still
    # bobbing on its jetpack at the 2 m reach boundary legitimately misses a single attempt.
    for _ in range(5):
        api.character_look_at(x, y, z)
        api.character_use()
        try:
            wait_until(lambda: (_character(api) or {}).get("state") == "sitting", 8, "the character to sit")
            break
        except ClusterError:
            continue
    state = (_character(api) or {}).get("state")
    if state != "sitting":
        raise ClusterError(f"the character did not enter the cockpit (state={state}, cockpit={cockpit}, move={move})")
    bench.check("the client entered the cockpit", True, json.dumps({k: cockpit[k] for k in ("entityId", "gridId")}))
    return cockpit


# -- scenarios ------------------------------------------------------------------------------


def p1_ctl(bench) -> None:
    """Control run: the client joins node-1 and stays there."""
    api = _join(bench)
    _survival_kit_round_trip(bench, api)
    bench.check("the client stayed on node-1", _client_partition(_partitions(bench, "node-1")) is not None)
    _no_reconnect(bench, "control")
    bench.exercised(route="node-1 only")


def p1_manual(bench) -> None:
    """The Gateway hands the client's own partition to node-2 on request."""
    api = _join(bench)
    partitions = _partitions(bench, "node-1")
    partition = _client_partition(partitions) or next((p["id"] for p in partitions if not p.get("anchored")), None)
    if partition is None:
        raise ClusterError("no client or movable partition on node-1: " + json.dumps(partitions)[:300])
    bench.record("handover", bench.cluster.post(_handover_url(bench, partition), timeout=300))
    _client_moved_to_node2(bench)
    _survival_kit_round_trip(bench, api)
    bench.exercised(route="node-1 -> node-2 (manual)", partition=partition)


SCENARIOS_CORE = {
    "P1-CTL": (p1_ctl, "client control run on node-1", "3"),
}
