"""SE-2193: a node on a remote host, about 220 ms from the Gateway, Registry and World Authority, whose game thread must
never wait for them.

``P2-REMOTE-WAIT`` boots wa-1 and node-1 with ``CLUSTER_TEST_LINK_DELAY_MS`` on node-1, so every World Authority answer
and every Registry call of node-1 takes that much longer (no tc, no root). node-1's game thread then runs the same
player-like mix twice (``/test-remote-workload``: balance changes, transfers, reputation, a faction setting, NPC
identities, one-block grids): once with ``wa.asyncCommands=false``, the blocking commands from before SE-2193, and
once with the default. The first phase must show the delay on the game thread (it proves the rig works), the second
must show no game-thread cross-host wait at all, and every change of both must end at the World Authority as node-1
made it.
"""

from __future__ import annotations

import json
import os
import random
import time

from scenarios_core import _lines
from scenarios_wa_ops import _poll, _require, _try, _wa_money

LINK_DELAY_MS = int(os.environ.get("SE2193_LINK_DELAY_MS", "220"))
WORKLOAD_MS = int(os.environ.get("SE2193_WORKLOAD_MS", "30000"))
START_BALANCE = 1_000_000
SETTLE_TIMEOUT = 240


def _accounts(bench) -> tuple[int, int]:
    payer = 921930000000000000 + random.randrange(1_000_000) * 2
    for owner, start in ((payer, START_BALANCE), (payer + 1, 0)):
        bench.cluster.node("wa-1", f"/banking-test-create?ownerId={owner}&balance={start}", "POST")
        _require(bench, f"account {owner} exists at the WA and on node-1", bool(_poll(
            lambda: all((_try(bench.cluster.node, n, f"/banking-test-status?ownerId={owner}") or {}).get("balance") == start
                        for n in ("wa-1", "node-1")), 60)))
    # /banking-test-status answers 0 for an account it lacks: also require node-1's replica to hold both, as vanilla's
    # Transfer_Internal does before it reaches the cluster's transfer seam.
    _require(bench, "node-1's replica holds both accounts", bool(_poll(
        lambda: (_try(bench.cluster.node, "node-1", f"/test-remote-workload-check?identities={payer},{payer + 1}"
                      "&identityId=0&factionId=0") or {}).get("accounts") == 2, 60)))
    return payer, payer + 1


def _wa_wait_hitches(bench) -> int:
    """node-1's hitch lines so far that name a World Authority wait."""
    return len(_lines(bench, "node-1", r"hitch ms=.*wa_wait="))


def _phase(bench, label: str, asynchronous: bool) -> dict:
    bench.record(f"config-{label}", bench.cluster.handover_config({"wa.asyncCommands": "true" if asynchronous else "false"}))
    time.sleep(3)  # the config reaches node-1
    payer, payee = _accounts(bench)
    hitch_lines = _wa_wait_hitches(bench)
    bench.cluster.node("node-1", f"/test-remote-workload?payerId={payer}&payeeId={payee}&ms={WORKLOAD_MS}", "POST")
    result = _poll(lambda: (lambda answer: answer if answer.get("done") else None)(
        _try(bench.cluster.node, "node-1", "/test-remote-workload")), WORKLOAD_MS / 1000 + 240, 2)
    _require(bench, f"{label}: the workload finished", bool(result), json.dumps(result))
    result["waWaitHitchLines"] = _wa_wait_hitches(bench) - hitch_lines
    bench.record(f"workload-{label}", result)
    _require(bench, f"{label}: node-1 ran with the link delay and the asked mode",
             result["linkDelayMs"] == LINK_DELAY_MS and result["asyncCommands"] == asynchronous, json.dumps(result)[:300])
    ops = result["ops"]
    changes = ops["bank-change"]
    transfers = ops["bank-transfer"]
    # Every change node-1 made must end at the WA: alternating -1/+1 from the debit, and one SC per transfer.
    changed = -(changes["succeeded"] % 2) if changes["failed"] == 0 else None
    expected = (START_BALANCE - transfers["succeeded"] + changed, transfers["succeeded"]) if changed is not None else None
    started = time.monotonic()
    settled = _poll(lambda: (_wa_money(bench, payer), _wa_money(bench, payee)) == expected, SETTLE_TIMEOUT, 2)
    balances = {"payer": _wa_money(bench, payer), "payee": _wa_money(bench, payee), "expected": expected,
                "seconds": round(time.monotonic() - started, 1)}
    bench.record(f"settle-{label}", balances)
    bench.check(f"{label}: no balance change was refused or threw",
                changes["failed"] == changes["threw"] == transfers["failed"] == transfers["threw"] == 0, json.dumps(ops))
    bench.check(f"{label}: every balance change and transfer settled at the WA exactly once", bool(settled), json.dumps(balances))
    ids = ",".join(str(i) for i in result["identities"])
    query = f"/test-remote-workload-check?identities={ids}&identityId={result['identity']}&factionId={result['faction']}"
    agreed = _poll(lambda: (lambda wa, node: wa if wa.get("known") == len(result["identities"])
                            and wa.get("accounts") == len(result["identities"])
                            and wa.get("reputation") == node.get("reputation") else None)(
        _try(bench.cluster.node, "wa-1", query), _try(bench.cluster.node, "node-1", query)), SETTLE_TIMEOUT, 2)
    check = {"wa": _try(bench.cluster.node, "wa-1", query), "node": _try(bench.cluster.node, "node-1", query),
             "identities": len(result["identities"])}
    bench.record(f"identities-{label}", check)
    bench.check(f"{label}: the WA has every identity node-1 created, with its account, and node-1's reputation",
                bool(agreed), json.dumps(check))
    return result


def p2_remote_wait(bench) -> None:
    """SE-2193, see the module docstring."""
    bench.cluster.config.node_env_by_id["node-1"] = {
        **bench.cluster.config.node_env_by_id.get("node-1", {}),
        "CLUSTER_TEST_LINK_DELAY_MS": str(LINK_DELAY_MS),
    }
    bench.start_cluster(["wa-1", "node-1"])
    before = _phase(bench, "blocking", asynchronous=False)
    after = _phase(bench, "async", asynchronous=True)
    waits = before["gameThreadWaits"]
    bench.check(f"blocking: node-1's game thread waited on the WA at least one delay ({LINK_DELAY_MS} ms) at a time",
                before["gameThreadWaitCount"] > 0
                and max(kind["maxMs"] for kind in waits.values()) >= LINK_DELAY_MS * 0.9, json.dumps(waits))
    bench.check("async: no cross-host wait on node-1's game thread", after["gameThreadWaitCount"] == 0,
                json.dumps(after["gameThreadWaits"]))
    slow = {name: op["maxMs"] for name, op in after["ops"].items() if op["maxMs"] >= LINK_DELAY_MS * 0.5}
    bench.check(f"async: no workload operation held the game thread for half a delay ({LINK_DELAY_MS // 2} ms)",
                not slow, json.dumps(slow))
    bench.check("async: node-1 kept its simulation speed (mean >= 0.95)", after["simSpeedMean"] >= 0.95,
                json.dumps({"before": before["simSpeedMean"], "after": after["simSpeedMean"]}))
    # The paths SE-2193 moved onto the outbox and the prefetch thread keep their offline checks.
    for section in ("store-payment-settle", "store-payment-async", "network-id-prefetch", "network-id-lockfree",
                    "ship-storage-retry"):
        answer = _try(bench.cluster.node, "node-1", f"/self-test?section={section}")
        bench.check(f"node self-test `{section}` passes",
                    bool(answer.get("ok")) and section in (answer.get("ran") or []), json.dumps(answer)[:300])
    summary = {
        label: {
            "simSpeedMean": result["simSpeedMean"],
            "simSpeedMin": result["simSpeedMin"],
            "frameP50Ms": result["frameP50Ms"],
            "frameP99Ms": result["frameP99Ms"],
            "frameMaxMs": result["frameMaxMs"],
            "framesOver100Ms": result["framesOver100Ms"],
            "hitches": result["hitches"],
            "hitchMaxMs": result["hitchMaxMs"],
            "waWaitHitchLines": result["waWaitHitchLines"],
            "gameThreadWaitCount": result["gameThreadWaitCount"],
            "gameThreadWaits": result["gameThreadWaits"],
            "ops": {name: {k: op[k] for k in ("count", "p50Ms", "p90Ms", "maxMs", "totalMs")}
                    for name, op in result["ops"].items()},
        }
        for label, result in (("blocking", before), ("async", after))
    }
    bench.record("summary", summary)
    print(json.dumps(summary, indent=1))
    bench.exercised(before=summary["blocking"], after=summary["async"], delayMs=LINK_DELAY_MS)


SCENARIOS_REMOTE_NODE = {
    "P2-REMOTE-WAIT": (p2_remote_wait, "SE-2193: a node 220 ms from the WA never waits for it on its game thread", "2"),
}
