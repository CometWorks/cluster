"""SE-2199: real-client freeze case 2 on one host. A handover's target freezes after 'imported', and the next handover
to it must give the client a character there.

``P2-FREEZE-REHANDOVER``: node-2 is a region node (``CLUSTER_NODE_HOST=eu1``, a 60 s link-loss window) that holds its
clients through a lost relay link, as a node on another host does (``CLUSTER_TEST_LINK_HOLD_LOCAL=1``). One client
plays on node-1; automatic balancing is paused.

1. A pinned balance migration node-1 -> node-2 with the client, node-2 answering adopt-ready "not ready" (``/debug/hold-adopt``). When
   the Gateway logs 'imported', node-2 is SIGSTOPped. It stays frozen
   until the handover rolled back with the client re-adopted on node-1, and the Gateway's node link to node-2 timed
   out. Then SIGCONT: node-2 finds its link lost and holds the client; the link comes back and the Gateway sends it the
   client's stale detach.
2. The next handover node-1 -> node-2 (retried while the first one's record is still open). Checks: it commits, the
   client has a living character on node-2 and its session was never ended, node-2 let the held client go on the
   detach, and nothing on node-2 resumed the old binding.

On package q this lost the client's character (no character and no respawn screen for 180 s). On 0.3.50 the paused
line reached the re-adopted client only after the target came back; the scenario reads the client's chat for it.
"""

from __future__ import annotations

import json
import os
import signal
import threading
import time

import remote as multiregion

from cluster import ClusterError, wait_until
from scenarios_core import _handover_url, _lines, _unadopted_clients

HOLD_SECONDS = 60
CLIENT = 1
TARGET = "node-2"


def _hud_lines(api) -> list[str]:
    try:
        return [
            h.get("text") or ""
            for h in (api.get_chat_messages(0) or {}).get("hud") or []
        ]
    except Exception:  # noqa: BLE001 - a failed read is an empty one
        return []


def _paused_line(
    api, after: int, timeout: float, text: str = "is paused", hud_before: int = 0
) -> float | None:
    """When the client showed a held-partition line (time.time()), or None within the timeout. The node sends it as
    "Server" with SendChatMessage, which the client shows in the HUD chat (the ``hud`` list), not in the multiplayer
    chat log (``messages``); both are read. ``hud_before`` is how many HUD lines the client had at the start.
    """
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            body = api.get_chat_messages(after) or {}
        except Exception:  # noqa: BLE001 - a failed read is retried until the deadline
            body = {}
        lines = [m.get("Text") or "" for m in body.get("messages") or []]
        lines += [h.get("text") or "" for h in (body.get("hud") or [])[hud_before:]]
        if any(text in line for line in lines):
            return time.time()
        time.sleep(0.2)
    return None


def p2_freeze_rehandover(bench) -> None:
    """SE-2199, see the module docstring."""
    bench.cluster.config.gateway_env["CLUSTER_REGION_LINK_HOSTS"] = (
        f"eu1={HOLD_SECONDS}"
    )
    bench.cluster.config.node_env_by_id[TARGET] = {
        **bench.cluster.config.node_env_by_id.get(TARGET, {}),
        "CLUSTER_NODE_HOST": "eu1",
        "CLUSTER_TEST_LINK_HOLD_LOCAL": "1",
    }
    bench.start_cluster()
    bench.cluster.post("/automatic/pause")
    bench.quiesce(timeout=120)
    bench.start_client(CLIENT, render=False)
    bench.wait_spawned(CLIENT)

    def place():
        entity = bench._server_character(CLIENT)
        rows = bench.entity_owner(bench.diag("entities"), entity) if entity else []
        return rows[0] if len(rows) == 1 else None

    def handover(source: str, target: str, partition: int) -> None:
        bench.cluster.post(
            _handover_url(
                bench, partition, source=source, target=target, client=CLIENT
            ),
            timeout=300,
        )

    source, partition = wait_until(place, 120, "the client's character owner")
    if source == TARGET:
        handover(TARGET, "node-1", partition)
        source, partition = wait_until(
            lambda: (lambda p: p if p and p[0] == "node-1" else None)(place()),
            120,
            "the character on node-1",
        )
    gateway_lines = lambda pattern: _lines(bench, "gateway", pattern)  # noqa: E731
    node_lines = lambda pattern: _lines(bench, TARGET, pattern)  # noqa: E731
    unadopted_before = len(_unadopted_clients(bench))
    ended_before = len(
        gateway_lines(rf"Ending client {CLIENT}\b|Client {CLIENT} disconnected")
    )
    imported_before = len(gateway_lines(rf"partition={partition} state=imported"))
    restored_before = len(
        gateway_lines(
            rf"partition={partition} state=source-restored-without-target-ack"
        )
    )
    readopted_before = len(
        gateway_lines(rf"partition={partition} state=source-readopted")
    )
    link_down_before = len(
        gateway_lines(r"Node link \S+ (of region relay \S+ )?disconnected")
    )
    stale_before = len(
        gateway_lines(
            rf"Detaching client {CLIENT} from handover target .* \(stale binding\)"
        )
    )

    # 1. The first handover, its target frozen after 'imported'. As in the rig's case it is a pinned balance migration:
    # its readiness budget is 15 s (BalanceReadinessBudget), so the rollback's detach goes out while the Gateway's link
    # to the frozen target is still up and goes unacked; the link times out about 30 s into the freeze. The target
    # answers adopt-ready "not ready" until it is frozen: a real target takes about 80 ms from its import answer to the
    # adoption, faster than this scenario sees the 'imported' line.
    first: dict = {}
    bench.cluster.node(TARGET, "/cluster/debug/hold-adopt?on=true", "POST")
    bench.cluster.post("/automatic/resume")

    def migrate():
        try:
            return bench.cluster.post(
                f"/balance/migrate?partition={partition}&target={TARGET}"
            ) or {"ok": True}
        except (
            ClusterError
        ) as error:  # 503 until the resumed loop has a fresh partition report
            first.setdefault("refusals", []).append(str(error)[:160])
            time.sleep(2)
            return None

    api = bench.apis[CLIENT]
    chat_from = (api.get_chat_messages(0) or {}).get(
        "latest", 0
    )  # Remote logs chat from its first chat call on
    hud_from = len(_hud_lines(api))
    first["migrate"] = wait_until(migrate, 90, "the pinned migration to be accepted")
    wait_until(
        lambda: len(gateway_lines(rf"partition={partition} state=imported"))
        > imported_before
        or None,
        60,
        "the first handover's import",
    )
    print("[scenario] SIGSTOP", multiregion.signal_node(bench, TARGET, signal.SIGSTOP))
    frozen_at = time.time()
    try:
        wait_until(
            lambda: len(gateway_lines(rf"partition={partition} state=source-readopted"))
            > readopted_before
            or None,
            120,
            "the rollback's re-adopt on the source",
            interval=0.2,
        )
        # SE-2199 (0.3.48/0.3.50 case 1, case 2): the paused line reaches the re-adopted client while the target is
        # still frozen, not with the notice pass after it returns (42 s).
        readopted_at = time.time()
        paused = _paused_line(api, chat_from, 10, hud_before=hud_from)
        first["pausedAfterReadoptS"] = (
            None if paused is None else round(paused - readopted_at, 1)
        )
        wait_until(
            lambda: len(
                gateway_lines(r"Node link \S+ (of region relay \S+ )?disconnected")
            )
            > link_down_before
            or None,
            90,
            "the Gateway's node link to the frozen target to time out",
        )
        time.sleep(2)
    finally:
        multiregion.signal_node(bench, TARGET, signal.SIGCONT)
    frozen = round(time.time() - frozen_at, 1)
    wait_until(
        lambda: bench.cluster.node(
            TARGET, "/cluster/debug/hold-adopt?on=false", "POST"
        ),
        60,
        "the target to answer",
    )
    bench.cluster.post("/automatic/pause")
    restored = (
        len(
            gateway_lines(
                rf"partition={partition} state=source-restored-without-target-ack"
            )
        )
        > restored_before
    )
    wait_until(
        lambda: len(
            gateway_lines(
                rf"Detaching client {CLIENT} from handover target .* \(stale binding\)"
            )
        )
        > stale_before
        or None,
        90,
        "the stale detach to the returning target",
    )

    # 2. The next handover to the same target. The frozen one's adoption timeout is expected; count from here.
    unadopted_before = len(_unadopted_clients(bench))
    attempts = []
    deadline = time.time() + 180
    while True:
        # On two hosts the balancer can re-run the first, pinned migration about 1 s after the thaw and commit it
        # before this step (mr-rig, 0.3.54, 220 ms): that is the next handover to the same target too.
        now_on = place()
        if now_on and now_on[0] == TARGET:
            attempts.append("committed")
            first["nextBy"] = "balancer"
            break
        try:
            handover(source, TARGET, partition)
            attempts.append("committed")
            break
        except ClusterError as error:
            attempts.append(str(error)[:200])
            if time.time() > deadline:
                break
            time.sleep(5)
    placed = (
        wait_until(
            lambda: (lambda p: p if p and p[0] == TARGET else None)(place()),
            120,
            "the character on the target",
        )
        if attempts[-1] == "committed"
        else None
    )
    time.sleep(10)
    character = bench.living_character(CLIENT)
    held = node_lines(rf"holding client {CLIENT} ")
    let_go = node_lines(
        rf"Client {CLIENT} held after link loss was detached by the Gateway"
    )
    resumed = node_lines(
        rf"Resumed client {CLIENT} through cluster node link after link loss"
    )
    detached = node_lines(r"Gateway detached client")
    ended = gateway_lines(rf"Ending client {CLIENT}\b|Client {CLIENT} disconnected")[
        ended_before:
    ]
    unadopted = _unadopted_clients(bench, unadopted_before)
    bench.record(
        "freeze-rehandover",
        {
            "partition": partition,
            "frozenSeconds": frozen,
            "first": first,
            "restoredWithoutAck": restored,
            "attempts": attempts,
            "placed": placed,
            "character": character,
            "path": "held" if held else "detached",
            "held": held[-3:],
            "letGo": let_go[-3:],
            "detached": detached[-3:],
            "resumed": resumed[-3:],
            "ended": ended[-5:],
            "unadopted": unadopted[-5:],
        },
    )
    bench.check(
        "the first handover rolled back with the client re-adopted on the source",
        len(gateway_lines(rf"partition={partition} state=source-readopted"))
        > readopted_before,
        json.dumps(first)[:300],
    )
    bench.check("the client went back without the frozen target's detach ack", restored)
    bench.check(
        "the re-adopted client read the paused line within 2 s, while the target was frozen",
        first.get("pausedAfterReadoptS") is not None
        and first["pausedAfterReadoptS"] <= 2,
        str(first.get("pausedAfterReadoptS")),
    )
    # Two paths, by a race on one host: after SIGCONT the node either times its old link out first and holds the
    # client (the rig's case, which lost the character before the fix), or reads the rollback's detach queued on that
    # link first and lets the client go at once.
    bench.check(
        "the target held the client through its lost link, or took the rollback's detach first",
        bool(held) or bool(detached),
        json.dumps(detached[-3:]),
    )
    bench.check(
        "the next handover to the same target committed",
        attempts[-1] == "committed",
        json.dumps(attempts),
    )
    bench.check(
        "the client's character is on the target",
        placed is not None and placed[0] == TARGET,
        str(placed),
    )
    bench.check(
        "the client has a living character",
        character is not None,
        json.dumps(character),
    )
    bench.check(
        "the stale detach ended the target's hold of the client",
        bool(let_go) or not held,
    )
    bench.check(
        "the target resumed no stale binding of the client",
        not resumed,
        json.dumps(resumed[-3:]),
    )
    bench.check(
        "the client's session was never ended", not ended, json.dumps(ended[-5:])
    )
    bench.check(
        "the client was adopted wherever a handover took it",
        not unadopted,
        json.dumps(unadopted[-5:]),
    )
    bench.exercised(
        frozenSeconds=frozen,
        attempts=len(attempts),
        path="held" if held else "detached",
    )


def p2_freeze_tee_wait(bench) -> None:
    """SE-2199 (0.3.48/0.3.50 case 6): the source's control endpoint stops answering tee-status after the client is
    adopted on the target (``/debug/hold-tee``). The Gateway waits for the source with the client frozen on the target
    and must tell it so: the paused line in the client's chat within 2 s of tee-waits-for-source, the resumed line once
    the source answers and the handover commits."""
    bench.start_cluster()
    bench.cluster.post("/automatic/pause")
    bench.quiesce(timeout=120)
    bench.start_client(CLIENT, render=False)
    bench.wait_spawned(CLIENT)

    def place():
        entity = bench._server_character(CLIENT)
        rows = bench.entity_owner(bench.diag("entities"), entity) if entity else []
        return rows[0] if len(rows) == 1 else None

    source, partition = wait_until(place, 120, "the client's character owner")
    target = "node-2" if source == "node-1" else "node-1"
    gateway_lines = lambda pattern: _lines(bench, "gateway", pattern)  # noqa: E731
    waits_before = len(
        gateway_lines(rf"partition={partition} state=tee-waits-for-source")
    )
    api = bench.apis[CLIENT]
    chat_from = (api.get_chat_messages(0) or {}).get(
        "latest", 0
    )  # Remote logs chat from its first chat call on
    hud_from = len(_hud_lines(api))
    result: dict = {}

    def handover():
        try:
            result["answer"] = bench.cluster.post(
                _handover_url(
                    bench, partition, source=source, target=target, client=CLIENT
                ),
                timeout=300,
            )
        except ClusterError as error:
            result["error"] = str(error)[:300]

    bench.cluster.node(source, "/cluster/debug/hold-tee?on=true", "POST")
    worker = threading.Thread(target=handover, daemon=True)
    try:
        worker.start()
        wait_until(
            lambda: len(
                gateway_lines(rf"partition={partition} state=tee-waits-for-source")
            )
            > waits_before
            or None,
            150,
            "the Gateway to wait for the silent source's tee",
            interval=0.2,
        )
        waiting_at = time.time()
        # Short: the bench caps the wait for a silent source at 15 s, and the source must answer before that.
        paused = _paused_line(api, chat_from, 5, hud_before=hud_from)
        result["pausedAfterWaitS"] = (
            None if paused is None else round(paused - waiting_at, 1)
        )
    finally:
        bench.cluster.node(source, "/cluster/debug/hold-tee?on=false", "POST")
    worker.join(300)
    resumed = _paused_line(api, chat_from, 20, "is running again", hud_from)
    owner = place()
    # Every line the client shows after the start, in order: a paused line that only arrives with the resumed one was
    # held back on the way, one that never arrives was dropped.
    hud = (api.get_chat_messages(0) or {}).get("hud") or []
    bench.record(
        "freeze-tee-wait",
        {
            "source": source,
            "target": target,
            "partition": partition,
            **result,
            "resumed": resumed is not None,
            "owner": owner,
            "hud": hud[hud_from:],
        },
    )
    # Known limit of this release (SE-2270): the open switch holds every server packet until the commit, the paused
    # line included, so the client shows it only together with the resumed line. The check guards that it still
    # arrives; CLUSTER_EXPECT_TEE_WAIT_LINE=1 asks for the 2 s the fix will deliver.
    if os.environ.get("CLUSTER_EXPECT_TEE_WAIT_LINE") == "1":
        bench.check(
            "the client adopted on the target read the paused line within 2 s of the tee wait",
            result.get("pausedAfterWaitS") is not None
            and result["pausedAfterWaitS"] <= 2,
            str(result.get("pausedAfterWaitS")),
        )
    else:
        bench.check(
            "the client read the paused line by the commit (late in the tee wait: SE-2270)",
            any("is paused" in (h.get("text") or "") for h in hud[hud_from:]),
            json.dumps(hud[hud_from:])[:300],
        )
    bench.check(
        "the handover committed once the source answered",
        "answer" in result and owner is not None and owner[0] == target,
        json.dumps(result)[:300],
    )
    bench.check("the client read the resumed line", resumed is not None)
    bench.exercised(pausedAfterWaitS=result.get("pausedAfterWaitS"))


p2_freeze_tee_wait.regular_nodes = 2

p2_freeze_rehandover.regular_nodes = 2

SCENARIOS_FREEZE_REHANDOVER = {
    "P2-FREEZE-REHANDOVER": (
        p2_freeze_rehandover,
        "SE-2199: a target frozen after 'imported', then the next handover to it",
        "2",
    ),
    "P2-FREEZE-TEE-WAIT": (
        p2_freeze_tee_wait,
        "SE-2199: the paused line while the Gateway waits for a silent source's tee",
        "2",
    ),
}
