"""SE-2413: the node's offline sweep leaves the dedicated lobby partition alone.

``P2-OFFLINE-LOBBY-IDLE``: WA + node-1, no client. A static probe becomes the lobby station (``PUT /admin/v1/lobby``
with its grid id and no position, so the cluster moves it to a clear site alone in a dedicated partition), and a
second probe stays an ordinary partition. Offline is then switched on with no grace and ``offline.retrySeconds`` at 5 s.

Before SE-2413 the Gateway refused the lobby partition's offer (lobby mode, PR 289), but only after the node had read a
fresh accounting clock, frozen the station and registered a Final with an unpaid profile; it thawed on the 409 and tried
again every retry period. With SE-2413 the heartbeat answer names the lobby partition and the node's OfflineBlocker
returns "lobby": no offer, no refusal. The ordinary probe goes offline in the same window, so the sweep is running.
"""

from __future__ import annotations

import json
import time
import uuid

from cluster import ClusterError, wait_until

from scenarios_core import _partitions

NODE = "node-1"
FAR = 800_000.0
WINDOW_S = 45


def _require(bench, label: str, passed, detail: str = "") -> None:
    if not bench.check(label, bool(passed), detail[:1500]):
        raise ClusterError(f"{label}: {detail[:1500]}")


def _members(bench) -> dict[int, int]:
    return {
        m["id"]: int(row["id"])
        for row in _partitions(bench, NODE)
        for m in row.get("members") or []
    }


def _offline(bench) -> dict[int, list[int]]:
    return {
        int(row["Partition"]): [int(x) for x in row.get("Members") or []]
        for row in bench.cluster.get("/registry/partitions/offline").get(
            "Partitions", []
        )
    }


def _admin(bench, path: str, method: str = "GET", body=None) -> dict:
    """The Gateway admin contract (as mixed_bench drives it); the answer's data."""
    headers = {"Idempotency-Key": str(uuid.uuid4())} if method != "GET" else None
    answer = bench.cluster._request(
        method,
        "/admin/v1" + path,
        bench.cluster.config.gateway_control,
        60,
        body=body,
        headers=headers,
    )
    return answer.get("data", answer) if isinstance(answer, dict) else answer


def _spawn(bench, x: float) -> int:
    probe = bench.cluster.node(
        NODE, f"/trash-test-spawn?x={x}&y=0&z=0&static=true&blocks=27", "POST"
    )
    bench.record(f"probe-{x:.0f}", probe)
    return int(probe["grid"])


def p2_offline_lobby_idle(bench) -> None:
    bench.start_cluster(nodes=[NODE, "wa-1"])
    bench.record(
        "config-setup", bench.cluster.handover_config({"offline.enabled": "false"})
    )
    lobby_grid, other_grid = _spawn(bench, FAR), _spawn(bench, FAR + 100_000)
    wait_until(
        lambda: {lobby_grid, other_grid} <= _members(bench).keys(),
        120,
        "both probes in node-1 partitions",
    )
    # No position: an explicit site must clear every partition by 101 km, the cluster finds one itself.
    started = _admin(
        bench, "/lobby", "PUT", {"expectedRevision": 0, "gridId": lobby_grid}
    )
    bench.record("lobby-set", started)

    def finished():
        operation = _admin(bench, "/operations/" + started["operationId"])
        return operation if operation.get("state") != "Running" else None

    try:
        operation = wait_until(finished, 330, "the lobby-set operation finished")
    except ClusterError:
        operation = _admin(bench, "/operations/" + started["operationId"])
    bench.record("lobby-operation", operation)
    lobby = _admin(bench, "/lobby")
    bench.record("lobby", lobby)
    anchor = lobby.get("anchor") or {}
    _require(
        bench,
        "setup: the probe is the dedicated lobby station",
        anchor.get("gridId") == lobby_grid and anchor.get("dedicated"),
        json.dumps({"operation": operation, "lobby": lobby}),
    )
    lobby_partition = int(lobby["anchor"]["partition"])
    other_partition = _members(bench).get(other_grid)
    _require(
        bench,
        "setup: the other probe is in another partition",
        other_partition and other_partition != lobby_partition,
    )

    before = bench.cluster.node(NODE, "/offline")["owner"]
    bench.record(
        "config-offline",
        bench.cluster.handover_config(
            {
                "offline.enabled": "true",
                "offline.minOnlineSeconds": "0",
                "offline.graceSeconds": "0",
                "offline.retrySeconds": "5",
            }
        ),
    )
    lobby_offline = False
    deadline = time.time() + WINDOW_S
    while time.time() < deadline:
        lobby_offline |= lobby_partition in _offline(bench)
        time.sleep(2)
    after = bench.cluster.node(NODE, "/offline")["owner"]
    bench.record("offline-status", {"before": before, "after": after})
    bench.record(
        "config-offline-off",
        bench.cluster.handover_config({"offline.enabled": "false"}),
    )

    refused = int(after.get("refused") or 0) - int(before.get("refused") or 0)
    bench.check(
        "the ordinary probe's partition went offline in the window (the sweep runs)",
        other_partition in _offline(bench),
        json.dumps(sorted(_offline(bench)))[:300],
    )
    bench.check("the lobby partition stayed online", not lobby_offline)
    bench.check(
        f"no offline offer of the lobby partition in {WINDOW_S} s (none refused)",
        refused == 0,
        json.dumps({"refused": refused, "lastRefusal": after.get("lastRefusal")})[:400],
    )
    bench.check(
        "the node's sweep names the lobby as its blocker",
        (after.get("blockers") or {}).get("lobby", 0) >= 1,
        json.dumps(after.get("blockers")),
    )
    bench.exercised(lobbyPartition=lobby_partition, refused=refused, windowS=WINDOW_S)


SCENARIOS_OFFLINE_LOBBY = {
    "P2-OFFLINE-LOBBY-IDLE": (
        p2_offline_lobby_idle,
        "SE-2413: the offline sweep does not freeze, save and offer the idle dedicated lobby partition",
        "2",
    ),
}
