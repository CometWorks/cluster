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
# On the multi-region rig (CLUSTER_MR=1) netem on the link between the hosts is the delay: the scenario's node is the
# remote host's node-2, the World Authority and node-1 stay on the main host, and the test knob stays off.
MR = os.environ.get("CLUSTER_MR") == "1"
NODE = "node-2" if MR else "node-1"
KNOB_MS = 0 if MR else LINK_DELAY_MS


def _accounts(bench) -> tuple[int, int]:
    payer = 921930000000000000 + random.randrange(1_000_000) * 2
    for owner, start in ((payer, START_BALANCE), (payer + 1, 0)):
        bench.cluster.node(
            "wa-1", f"/banking-test-create?ownerId={owner}&balance={start}", "POST"
        )
        _require(
            bench,
            f"account {owner} exists at the WA and on {NODE}",
            bool(
                _poll(
                    lambda: all(
                        (
                            _try(
                                bench.cluster.node,
                                n,
                                f"/banking-test-status?ownerId={owner}",
                            )
                            or {}
                        ).get("balance")
                        == start
                        for n in ("wa-1", NODE)
                    ),
                    60,
                )
            ),
        )
    # /banking-test-status answers 0 for an account it lacks: also require node-1's replica to hold both, as vanilla's
    # Transfer_Internal does before it reaches the cluster's transfer seam.
    _require(
        bench,
        f"{NODE}'s replica holds both accounts",
        bool(
            _poll(
                lambda: (
                    _try(
                        bench.cluster.node,
                        NODE,
                        f"/test-remote-workload-check?identities={payer},{payer + 1}",
                    )
                    or {}
                ).get("accounts")
                == 2,
                60,
            )
        ),
    )
    return payer, payer + 1


def _wa_wait_hitches(bench) -> int:
    """The scenario node's hitch lines so far that name a World Authority wait."""
    return len(_lines(bench, NODE, r"hitch ms=.*wa_wait="))


def _phase(bench, label: str, asynchronous: bool) -> dict:
    bench.record(
        f"config-{label}",
        bench.cluster.handover_config(
            {"wa.asyncCommands": "true" if asynchronous else "false"}
        ),
    )
    time.sleep(3)  # the config reaches node-1
    payer, payee = _accounts(bench)
    hitch_lines = _wa_wait_hitches(bench)
    bench.cluster.node(
        NODE,
        f"/test-remote-workload?payerId={payer}&payeeId={payee}&ms={WORKLOAD_MS}",
        "POST",
    )
    result = _poll(
        lambda: (lambda answer: answer if answer.get("done") else None)(
            _try(bench.cluster.node, NODE, "/test-remote-workload")
        ),
        WORKLOAD_MS / 1000 + 240,
        2,
    )
    _require(bench, f"{label}: the workload finished", bool(result), json.dumps(result))
    result["waWaitHitchLines"] = _wa_wait_hitches(bench) - hitch_lines
    bench.record(f"workload-{label}", result)
    _require(
        bench,
        f"{label}: {NODE} ran with the link delay and the asked mode",
        result["linkDelayMs"] == KNOB_MS and result["asyncCommands"] == asynchronous,
        json.dumps(result)[:300],
    )
    ops = result["ops"]
    changes = ops["bank-change"]
    transfers = ops["bank-transfer"]
    # Every change node-1 made must end at the WA: alternating -1/+1 from the debit, and one SC per transfer.
    changed = -(changes["succeeded"] % 2) if changes["failed"] == 0 else None
    expected = (
        (START_BALANCE - transfers["succeeded"] + changed, transfers["succeeded"])
        if changed is not None
        else None
    )
    started = time.monotonic()
    settled = _poll(
        lambda: (_wa_money(bench, payer), _wa_money(bench, payee)) == expected,
        SETTLE_TIMEOUT,
        2,
    )
    balances = {
        "payer": _wa_money(bench, payer),
        "payee": _wa_money(bench, payee),
        "expected": expected,
        "seconds": round(time.monotonic() - started, 1),
    }
    bench.record(f"settle-{label}", balances)
    bench.check(
        f"{label}: no balance change was refused or threw",
        changes["failed"]
        == changes["threw"]
        == transfers["failed"]
        == transfers["threw"]
        == 0,
        json.dumps(ops),
    )
    bench.check(
        f"{label}: every balance change and transfer settled at the WA exactly once",
        bool(settled),
        json.dumps(balances),
    )
    ids = ",".join(str(i) for i in result["identities"])
    query = f"/test-remote-workload-check?identities={ids}&identityId={result['identity']}&factionId={result['faction']}"
    agreed = _poll(
        lambda: (
            lambda wa, node: (
                wa
                if wa.get("known") == len(result["identities"])
                and wa.get("accounts") == len(result["identities"])
                and wa.get("reputation") == node.get("reputation")
                else None
            )
        )(
            _try(bench.cluster.node, "wa-1", query),
            _try(bench.cluster.node, NODE, query),
        ),
        SETTLE_TIMEOUT,
        2,
    )
    check = {
        "wa": _try(bench.cluster.node, "wa-1", query),
        "node": _try(bench.cluster.node, NODE, query),
        "identities": len(result["identities"]),
    }
    bench.record(f"identities-{label}", check)
    bench.check(
        f"{label}: the WA has every identity {NODE} created, with its account, and {NODE}'s reputation",
        bool(agreed),
        json.dumps(check),
    )
    return result


def p2_remote_wait(bench) -> None:
    """SE-2193, see the module docstring."""
    if MR:
        bench.start_cluster()
    else:
        bench.cluster.config.node_env_by_id[NODE] = {
            **bench.cluster.config.node_env_by_id.get(NODE, {}),
            "CLUSTER_TEST_LINK_DELAY_MS": str(LINK_DELAY_MS),
        }
        bench.start_cluster(["wa-1", NODE])
    before = _phase(bench, "blocking", asynchronous=False)
    after = _phase(bench, "async", asynchronous=True)
    waits = before["gameThreadWaits"]
    bench.check(
        f"blocking: {NODE}'s game thread waited on the WA at least one delay ({LINK_DELAY_MS} ms) at a time",
        before["gameThreadWaitCount"] > 0
        and max(kind["maxMs"] for kind in waits.values()) >= LINK_DELAY_MS * 0.9,
        json.dumps(waits),
    )
    bench.check(
        f"async: no cross-host wait on {NODE}'s game thread",
        after["gameThreadWaitCount"] == 0,
        json.dumps(after["gameThreadWaits"]),
    )
    slow = {
        name: op["maxMs"]
        for name, op in after["ops"].items()
        if op["maxMs"] >= LINK_DELAY_MS * 0.5
    }
    bench.check(
        f"async: no workload operation held the game thread for half a delay ({LINK_DELAY_MS // 2} ms)",
        not slow,
        json.dumps(slow),
    )
    bench.check(
        f"async: {NODE} kept its simulation speed (mean >= 0.95)",
        after["simSpeedMean"] >= 0.95,
        json.dumps({"before": before["simSpeedMean"], "after": after["simSpeedMean"]}),
    )
    # The paths SE-2193 moved onto the outbox and the prefetch thread keep their offline checks.
    for section in (
        "store-payment-settle",
        "store-payment-async",
        "network-id-prefetch",
        "network-id-lockfree",
        "ship-storage-retry",
    ):
        answer = _try(bench.cluster.node, NODE, f"/self-test?section={section}")
        bench.check(
            f"node self-test `{section}` passes",
            bool(answer.get("ok")) and section in (answer.get("ran") or []),
            json.dumps(answer)[:300],
        )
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
            "ops": {
                name: {
                    k: op[k] for k in ("count", "p50Ms", "p90Ms", "maxMs", "totalMs")
                }
                for name, op in result["ops"].items()
            },
        }
        for label, result in (("blocking", before), ("async", after))
    }
    bench.record("summary", summary)
    print(json.dumps(summary, indent=1))
    bench.exercised(
        before=summary["blocking"], after=summary["async"], delayMs=LINK_DELAY_MS
    )


# -- P2-REMOTE-WAIT-PATHS: SE-2200, SE-2201, SE-2202 ------------------------------------------------------------------

PATH_KINDS = (
    "wa:ship-storage",
    "wa:ship-storage-blueprint",
    "wa:contracts",
    "wa:offline-accounting-clock",
)


def _waits(bench) -> dict:
    return bench.cluster.node("node-1", "/test-game-thread-waits")


def _path_phase(bench, label: str, asynchronous: bool, fx: dict, part: str) -> dict:
    """One pass over the three paths on node-1: a ship stored and retrieved, a mod contract accepted, a grid taken
    offline and woken. Each must end as the blocking path ends it; the game-thread waits are counted per WA subsystem.
    """
    from scenarios_blocks import _request_result
    from scenarios_contracts import COLLATERAL, REWARD, _Ledger

    bench.record(
        f"config-{label}",
        bench.cluster.handover_config(
            {"wa.asyncCommands": "true" if asynchronous else "false"}
        ),
    )
    time.sleep(3)
    bench.cluster.node("node-1", "/test-game-thread-waits", "POST")
    timings = {}
    if part == "offline":
        return _offline_phase(bench, label, timings)

    # SE-2200: store, then retrieve, the phase's own ship.
    ship, terminal, owner = fx["ships"][label], fx["terminal"], fx["owner"]
    started = time.monotonic()
    request = bench.cluster.node(
        "node-1",
        f"/block-test-store-grid?terminal={terminal}&grid={ship}&owner={owner}",
        "POST",
    )["request"]
    stored = _request_result(bench, "node-1", request, 120)
    timings["storeS"] = round(time.monotonic() - started, 2)
    bench.check(f"{label}: the ship was stored", stored == "Success", str(stored))
    listing = {
        row["name"]: row["id"]
        for row in bench.cluster.node("node-1", "/block-test-stored-grids")["grids"]
    }
    stored_id = next(
        (sid for name, sid in listing.items() if name == f"blk-{label}"), None
    )
    bench.check(
        f"{label}: the terminal lists the stored ship once",
        stored_id is not None,
        json.dumps(listing),
    )
    grid_gone = _poll(
        lambda: not bench.entity_owner(bench.diag("entities"), ship) or None, 60, 2
    )
    bench.check(f"{label}: the stored ship's grid left the world", bool(grid_gone))
    bench.record(
        f"store-{label}",
        {"result": stored, "listing": listing, "gridGone": bool(grid_gone)},
    )
    if stored_id:
        started = time.monotonic()
        request = bench.cluster.node(
            "node-1",
            f"/block-test-retrieve-grid?terminal={terminal}&id={stored_id}"
            f"&owner={owner}",
            "POST",
        )["request"]
        retrieved = _request_result(bench, "node-1", request, 120)
        timings["retrieveS"] = round(time.monotonic() - started, 2)
        bench.check(
            f"{label}: the ship was retrieved", retrieved == "Success", str(retrieved)
        )
        gone = _poll(
            lambda: f"blk-{label}"
            not in {
                row["name"]
                for row in bench.cluster.node("node-1", "/block-test-stored-grids")[
                    "grids"
                ]
            }
            or None,
            30,
            2,
        )
        bench.check(
            f"{label}: after its retrieval the terminal no longer lists it", bool(gone)
        )

    # SE-2201: a mod contract accepted through the non-player activation.
    ledger = _Ledger(bench)
    contract = ledger.post("node-1", fx["block"])
    before = ledger.balance(fx["acceptor"])
    started = time.monotonic()
    ledger.accept("node-1", contract, fx["acceptor"], fx["block"])
    timings["acceptS"] = round(time.monotonic() - started, 2)
    listed = _poll(
        lambda: ledger.active(ledger.wa, contract, fx["acceptor"]).get("active")
        or None,
        120,
    )
    bench.check(
        f"{label}: the World Authority holds the accepted contract", bool(listed)
    )
    paid = _poll(
        lambda: ledger.balance(fx["acceptor"]) == before - COLLATERAL or None, 120
    )
    bench.check(
        f"{label}: the acceptor paid the collateral once ({COLLATERAL})",
        bool(paid),
        json.dumps({"before": before, "now": ledger.balance(fx["acceptor"])}),
    )
    bench.record(f"contract-{label}", {"contract": contract, "reward": REWARD})
    timings.update(_settle_paths(bench, label, fx, ledger, contract))
    waits = _waits(bench)
    bench.record(f"waits-{label}-{part}", {"waits": waits, "timings": timings})
    return {"waits": waits, "timings": timings}


REPUTATION, FAIL_REPUTATION = 10, 5


def _reputation(bench, identity: int, faction: int) -> int:
    return int(
        bench.cluster.node(
            "wa-1",
            f"/test-remote-workload-check?identityId={identity}"
            f"&factionId={faction}",
        ).get("reputation")
        or 0
    )


def _settle_paths(bench, label: str, fx: dict, ledger, finished: int) -> dict:
    """SE-2209: node-1 finishes the contract it just accepted and fails a second one, both with a faction, then loses a
    race for a third to node-2 (node-1's outbox held, so its settlement reaches the WA second). Each ends with the money
    and reputation the blocking path pays, once; the outcome is recorded for the comparison of the two modes.
    """
    from scenarios_contracts import COLLATERAL, REWARD

    acceptor, poster, timings, outcome = fx["acceptor"], fx["owner"], {}, {}

    def settle(kind: str, contract: int, node: str = "node-1") -> dict:
        answer = ledger.node(
            node, f"/contract-test-{kind}-custom?contract={contract}", "POST"
        )
        bench.record(f"{kind}-{label}-{contract}-{node}", answer)
        return answer

    def steady(read, expected, seconds: float = 120):
        """The value reaches `expected` and is still there 8 s later: paid once, not again by a replay."""
        if _poll(lambda: read() == expected or None, seconds) is None:
            return False
        time.sleep(8)
        return read() == expected

    faction = (
        ledger.node(
            "node-1",
            f"/contract-test-set-faction?contract={finished}&reputation={REPUTATION}"
            f"&failReputation={FAIL_REPUTATION}",
            "POST",
        ).get("faction")
        or 0
    )
    bench.check(f"{label}: the accepted contract got a faction on node-1", faction > 0)
    money, reputation = ledger.balance(acceptor), _reputation(bench, acceptor, faction)
    started = time.monotonic()
    answer = settle("finish", finished)
    timings["finishS"] = round(time.monotonic() - started, 2)
    bench.check(
        f"{label}: node-1 finished the contract",
        bool(answer.get("finished")),
        json.dumps(answer),
    )
    paid = steady(lambda: ledger.balance(acceptor), money + REWARD + COLLATERAL)
    bench.check(
        f"{label}: finish paid the reward and the deposit back once ({REWARD + COLLATERAL})",
        paid,
        json.dumps({"before": money, "now": ledger.balance(acceptor)}),
    )
    gained = steady(
        lambda: _reputation(bench, acceptor, faction), reputation + REPUTATION
    )
    bench.check(
        f"{label}: finish gave the reputation once ({REPUTATION})",
        gained,
        json.dumps(
            {"before": reputation, "now": _reputation(bench, acceptor, faction)}
        ),
    )
    bench.check(
        f"{label}: no node lists the finished contract",
        _poll(
            lambda: not any(
                state.get("active")
                for state in ledger.everywhere(finished, acceptor).values()
            )
            or None,
            120,
        )
        is not None,
    )
    outcome["finish"] = {
        "money": ledger.balance(acceptor) - money,
        "reputation": _reputation(bench, acceptor, faction) - reputation,
    }

    failed = ledger.post("node-1", fx["block"])
    ledger.accept("node-1", failed, acceptor, fx["block"])
    _poll(lambda: ledger.active(ledger.wa, failed, acceptor).get("active") or None, 120)
    _poll(lambda: ledger.active("node-1", failed, acceptor).get("active") or None, 60)
    ledger.node(
        "node-1",
        f"/contract-test-set-faction?contract={failed}&reputation={REPUTATION}"
        f"&failReputation={FAIL_REPUTATION}",
        "POST",
    )
    time.sleep(3)
    money = {who: ledger.balance(who) for who in (acceptor, poster)}
    reputation = _reputation(bench, acceptor, faction)
    started = time.monotonic()
    answer = settle("fail", failed)
    timings["failS"] = round(time.monotonic() - started, 2)
    bench.check(
        f"{label}: node-1 failed the contract",
        bool(answer.get("failed")),
        json.dumps(answer),
    )
    # Settled: the money stops moving; the poster gets the escrowed reward back and, punished, the collateral.
    _poll(
        lambda: not any(
            state.get("active")
            for state in ledger.everywhere(failed, acceptor).values()
        )
        or None,
        120,
    )
    time.sleep(10)
    outcome["fail"] = {
        "poster": ledger.balance(poster) - money[poster],
        "acceptor": ledger.balance(acceptor) - money[acceptor],
        "reputation": _reputation(bench, acceptor, faction) - reputation,
    }
    bench.check(
        f"{label}: fail moved money once (the poster got its escrow and no more than the collateral)",
        outcome["fail"]["poster"] in (REWARD, REWARD + COLLATERAL)
        and outcome["fail"]["acceptor"] in (0, COLLATERAL),
        json.dumps(outcome["fail"]),
    )
    bench.check(
        f"{label}: fail took the reputation once ({FAIL_REPUTATION})",
        outcome["fail"]["reputation"] == -FAIL_REPUTATION,
        json.dumps(outcome["fail"]),
    )

    # The race: node-1 finishes first but its settlement waits behind an 8 s outbox hold; node-2 settles it meanwhile.
    raced = ledger.post("node-1", fx["block"])
    ledger.accept("node-1", raced, acceptor, fx["block"])
    _poll(
        lambda: all(
            ledger.active(node, raced, acceptor).get("active")
            for node in ("wa-1", "node-1", "node-2")
        )
        or None,
        120,
    )
    time.sleep(3)
    money = {who: ledger.balance(who) for who in (acceptor, poster)}
    skipped_before = len(
        _lines(
            bench, "node-1", r"store payment .* skipped .*contract settlement refused"
        )
    )
    ledger.node("node-1", "/test-wa-outbox-hold?ms=8000", "POST")
    first = settle("finish", raced)
    second = settle("finish", raced, "node-2")
    bench.record(f"race-{label}", {"node-1": first, "node-2": second})
    bench.check(
        f"{label}: race: exactly one finish paid the acceptor ({REWARD + COLLATERAL})",
        steady(
            lambda: ledger.balance(acceptor), money[acceptor] + REWARD + COLLATERAL, 180
        ),
        json.dumps(
            {
                "before": money[acceptor],
                "now": ledger.balance(acceptor),
                "node-1": first,
                "node-2": second,
            }
        ),
    )
    bench.check(
        f"{label}: race: the poster's balance did not move",
        ledger.balance(poster) == money[poster],
        json.dumps({"before": money[poster], "now": ledger.balance(poster)}),
    )
    replica = _poll(
        lambda: (lambda here: here if here == ledger.balance(acceptor) else None)(
            _try(
                lambda: ledger.node(
                    "node-1", f"/banking-test-status?ownerId={acceptor}"
                )
            ).get("balance")
        ),
        120,
        2,
    )
    bench.check(
        f"{label}: race: node-1's replica shows the WA's balance again",
        replica is not None,
        json.dumps(
            {
                "node-1": _try(
                    lambda: ledger.node(
                        "node-1", f"/banking-test-status?ownerId={acceptor}"
                    )
                ),
                "wa": ledger.balance(acceptor),
            }
        ),
    )
    skipped = _lines(
        bench, "node-1", r"store payment .* skipped .*contract settlement refused"
    )[skipped_before:]
    outcome["race"] = {
        "node-1": bool(first.get("finished")),
        "node-2": bool(second.get("finished")),
        "skippedLegs": len(skipped),
    }
    if label == "async":
        bench.check(
            "async: race: node-1 finished at once, the WA refused it late and its payment legs were skipped",
            bool(first.get("finished")) and bool(second.get("finished")) and skipped,
            json.dumps(outcome["race"]),
        )
    bench.record(f"outcome-{label}", outcome)
    fx.setdefault("outcomes", {})[label] = outcome
    return timings


def _offline_phase(bench, label: str, timings: dict) -> dict:
    """SE-2202: a quiet grid goes offline (freeze) and is woken on node-1 (wake). Runs after both online phases: the
    sweep takes every quiet partition offline, the storage terminal's too. The grid is spawned here, so the blocking
    phase's sweep cannot take the async phase's grid."""
    from scenarios_ext import _wait_partition
    from scenarios_offline import _offline_row, _put_config

    # SE-2579: the idle rebalancer may move this one-grid partition to node-2 before node-1 takes it offline. A
    # tolerance no imbalance reaches stops balance moves; the automatic loop keeps running, the offline needs its reports.
    tolerance = bench.cluster.get("/balance/cost-model")["BalanceRiskTolerance"]
    bench.cluster.post("/balance/cost-model?BalanceRiskTolerance=1000")
    try:
        spawned = bench.cluster.node(
            "node-1",
            f"/trash-test-spawn?x={-900000 if label == 'blocking' else -960000}"
            f"&y=0&z=0&builtBy=0&static=true&blocks=20",
            "POST",
        )
        grid = spawned["grid"]
        partition = _wait_partition(bench, "node-1", grid)
        bench.cluster.node("node-1", "/test-game-thread-waits", "POST")
        # offline.retrySeconds 5: a refused attempt comes round again within the poll (SE-2211: a late clock reply
        # under the delay can refuse one).
        _put_config(
            bench,
            "node-1",
            {
                "offline.enabled": "true",
                "offline.minOnlineSeconds": "0",
                "offline.graceSeconds": "0",
                "offline.settleFrames": "0",
                "offline.retrySeconds": "5",
            },
        )
        started = time.monotonic()
        row = _poll(lambda: _offline_row(bench, partition), 180, 2)
        timings["offlineS"] = round(time.monotonic() - started, 2)
        bench.record(
            f"offline-status-{label}", bench.cluster.node("node-1", "/offline")
        )
        _put_config(bench, "node-1", {"offline.enabled": "false"})
    finally:
        bench.cluster.post(f"/balance/cost-model?BalanceRiskTolerance={tolerance}")
    bench.check(f"{label}: the grid went offline", bool(row), str(partition))
    if row:
        bench.cluster.post(
            f"/registry/partitions/offline/load?partition={partition}&node=node-1&reason=remote"
        )
        started = time.monotonic()
        back = _poll(
            lambda: bench.entity_owner(bench.diag("entities"), grid) or None, 180, 2
        )
        timings["wakeS"] = round(time.monotonic() - started, 2)
        bench.check(f"{label}: the grid woke on node-1", bool(back))
        bench.check(
            f"{label}: the offline row was removed by the wake",
            bool(_poll(lambda: _offline_row(bench, partition) is None or None, 60, 2)),
        )
    waits = _waits(bench)
    bench.record(f"waits-{label}-offline", {"waits": waits, "timings": timings})
    return {"waits": waits, "timings": timings}


def p2_remote_wait_paths(bench) -> None:
    """SE-2200..2202: ship storage, a mod's contract acceptance and the offline accounting clock on a node 220 ms from
    the WA: blocking before, no game-thread wait after, the same outcomes."""
    from scenarios_blocks import TERMINAL, _identity, _storage_fixtures
    from scenarios_contracts import _block_grid, _Ledger

    bench.cluster.config.node_env_by_id["node-1"] = {
        **bench.cluster.config.node_env_by_id.get("node-1", {}),
        "CLUSTER_TEST_LINK_DELAY_MS": str(LINK_DELAY_MS),
    }
    # The automatic loop stays on: its partition reports are what the Registry checks before it takes a partition offline.
    bench.start_cluster(["wa-1", "node-1", "node-2"])
    bench.cluster.post("/automatic/pause")
    for name in ("node-1",):
        from scenarios_offline import _put_config

        _put_config(
            bench,
            name,
            {
                "offline.wakeMeters": "0",
                "offline.leadSeconds": "0",
                "offline.quietMeters": "0",
                "offline.enabled": "false",
            },
        )
    owner = _identity(bench, f"se2200-owner-{random.randrange(10 ** 6)}")
    acceptor = _identity(bench, f"se2201-acceptor-{random.randrange(10 ** 6)}")
    storage = _storage_fixtures(bench, ["blocking", "async"], owner)
    ledger = _Ledger(bench)
    _, block, _ = _block_grid(bench, ledger, owner, 890000)
    fx = {
        "owner": owner,
        "acceptor": acceptor,
        "terminal": storage.rows[TERMINAL]["block"],
        "ships": {
            label: storage.rows[label]["grid"] for label in ("blocking", "async")
        },
        "block": block,
    }
    bench.record("fixtures", fx)
    # The online paths need their fixtures to stay on node-1: no balancing move to node-2 meanwhile. The offline paths
    # need the automatic loop's partition reports.
    phases = {}
    bench.cluster.post("/automatic/pause")
    for label in ("blocking", "async"):
        phases[(label, "online")] = _path_phase(
            bench, label, label == "async", fx, "online"
        )
    bench.cluster.post("/automatic/resume")
    for label in ("blocking", "async"):
        phases[(label, "offline")] = _path_phase(
            bench, label, label == "async", fx, "offline"
        )

    def merged(label):
        kinds_, total, timings = {}, 0, {}
        for part in ("online", "offline"):
            result = phases[(label, part)]
            total += result["waits"]["total"]
            timings.update(result["timings"])
            for kind, row in result["waits"]["kinds"].items():
                kinds_.setdefault(kind, {"count": 0})["count"] += (row or {}).get(
                    "count", 0
                )
        return {"waits": {"total": total, "kinds": kinds_}, "timings": timings}

    before, after = merged("blocking"), merged("async")

    def kinds(result):
        return {
            kind: (result["waits"]["kinds"].get(kind) or {}).get("count", 0)
            for kind in PATH_KINDS
        }

    summary = {
        "blocking": {
            "waits": kinds(before),
            "total": before["waits"]["total"],
            "timings": before["timings"],
        },
        "async": {
            "waits": kinds(after),
            "total": after["waits"]["total"],
            "timings": after["timings"],
            "all": after["waits"]["kinds"],
        },
    }
    bench.record("summary", summary)
    print(json.dumps(summary, indent=1))
    bench.check(
        "blocking: each path waited on the WA on node-1's game thread (the rig works)",
        all(
            summary["blocking"]["waits"][kind] > 0
            for kind in (
                "wa:ship-storage",
                "wa:contracts",
                "wa:offline-accounting-clock",
            )
        ),
        json.dumps(summary["blocking"]),
    )
    bench.check(
        "async: no cross-host wait on node-1's game thread",
        after["waits"]["total"] == 0,
        json.dumps(after["waits"]["kinds"]),
    )
    outcomes = fx.get("outcomes", {})
    bench.check(
        "Finish and Fail: the same money and reputation in both modes",
        {key: outcomes.get("blocking", {}).get(key) for key in ("finish", "fail")}
        == {key: outcomes.get("async", {}).get(key) for key in ("finish", "fail")},
        json.dumps(outcomes),
    )
    bench.exercised(
        before=summary["blocking"], after=summary["async"], delayMs=LINK_DELAY_MS
    )


p2_remote_wait_paths.regular_nodes = 2


def p2_clock_late_reply(bench) -> None:
    """SE-2211: a WA clock reply that arrives after a newer sample must not refuse an offline freeze. node-1's next reply
    of the offline-accounting-clock subsystem is held 4 s on arrival (under the 5 s command timeout); meanwhile node-2 has the WA commit a newer sample,
    which node-1's next Registry heartbeat brings. Before the fix the held reply threw "moved backwards" and the freeze
    was refused for offline.retrySeconds. Runs blocking and async."""
    from scenarios_core import _lines
    from scenarios_ext import _wait_partition
    from scenarios_offline import _offline_row, _put_config

    bench.start_cluster(["wa-1", "node-1", "node-2"])
    refusal = r"moved backwards|accounting clock fresh read failed"
    for index, mode in enumerate(("blocking", "async")):
        applied = len(
            _lines(bench, "node-1", r"config revision=\d+ changed .*wa\.asyncCommands=")
        )
        bench.record(
            f"config-{mode}",
            bench.cluster.handover_config(
                {"wa.asyncCommands": "true" if mode == "async" else "false"}
            ),
        )
        # The Gateway pushes the whole document: wait for it, or it resets the offline knobs set below.
        _poll(
            lambda: len(
                _lines(
                    bench, "node-1", r"config revision=\d+ changed .*wa\.asyncCommands="
                )
            )
            > applied
            or None,
            30,
            1,
        )
        time.sleep(2)
        _put_config(
            bench,
            "node-1",
            {
                "offline.enabled": "false",
                "offline.wakeMeters": "0",
                "offline.leadSeconds": "0",
                "offline.quietMeters": "0",
            },
        )
        grid = bench.cluster.node(
            "node-1",
            f"/trash-test-spawn?x={-700000 - index * 60000}&y=0&z=0&builtBy=0"
            f"&static=true&blocks=20",
            "POST",
        )["grid"]
        partition = _wait_partition(bench, "node-1", grid)
        held_before = len(
            _lines(
                bench,
                "node-1",
                r"command-response-drop held subsystem=offline-accounting-clock",
            )
        )
        # A refusal is logged twice (console and game log), not always flushed together: compare by timestamp.
        refused_before = {line[:23] for line in _lines(bench, "node-1", refusal)}
        bench.cluster.node(
            "node-1",
            "/test-drop-command-responses?subsystem=offline-accounting-clock&count=1"
            "&delayMs=4000",
            "POST",
        )
        _put_config(
            bench,
            "node-1",
            {
                "offline.enabled": "true",
                "offline.minOnlineSeconds": "0",
                "offline.graceSeconds": "0",
                "offline.settleFrames": "0",
            },
        )
        held = _poll(
            lambda: len(
                _lines(
                    bench,
                    "node-1",
                    r"command-response-drop held subsystem="
                    r"offline-accounting-clock",
                )
            )
            > held_before
            or None,
            120,
            1,
        )
        newer = (
            bench.cluster.node("node-2", "/test-accounting-clock-read", "POST")
            if held
            else None
        )
        row = _poll(lambda: _offline_row(bench, partition), 90, 2)
        _put_config(bench, "node-1", {"offline.enabled": "false"})
        refused = [
            line
            for line in _lines(bench, "node-1", refusal)
            if line[:23] not in refused_before
        ]
        bench.record(
            f"late-reply-{mode}",
            {
                "partition": partition,
                "newer": newer,
                "refused": refused[:3],
                "offline": bool(row),
            },
        )
        bench.check(
            f"{mode}: node-1's clock reply was held while node-2 had a newer sample committed",
            bool(held) and bool(newer),
            json.dumps(newer),
        )
        bench.check(
            f"{mode}: the late reply refused nothing",
            not refused,
            json.dumps(refused[:3]),
        )
        bench.check(f"{mode}: the grid went offline", bool(row), str(partition))
        if row:
            bench.cluster.post(
                f"/registry/partitions/offline/load?partition={partition}&node=node-1&reason=remote"
            )
            _poll(
                lambda: bench.entity_owner(bench.diag("entities"), grid) or None, 180, 2
            )
    bench.exercised(heldMs=4000)


p2_clock_late_reply.regular_nodes = 2

SCENARIOS_REMOTE_NODE = {
    "P2-REMOTE-WAIT": (
        p2_remote_wait,
        "SE-2193: a node 220 ms from the WA never waits for it on its game thread",
        "2",
    ),
    "P2-CLOCK-LATE-REPLY": (
        p2_clock_late_reply,
        "SE-2211: a late WA clock reply refuses no offline freeze",
        "2",
    ),
    "P2-REMOTE-WAIT-PATHS": (
        p2_remote_wait_paths,
        "SE-2200..2202, SE-2209: ship storage, mod contract accept, finish and fail, and the offline "
        "clock without a game-thread WA wait",
        "2",
    ),
}
