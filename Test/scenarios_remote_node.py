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
        lambda: (_try(bench.cluster.node, "node-1", f"/test-remote-workload-check?identities={payer},{payer + 1}") or {}).get("accounts") == 2, 60)))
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




# -- P2-REMOTE-WAIT-PATHS: SE-2200, SE-2201, SE-2202 ------------------------------------------------------------------

PATH_KINDS = ("wa:ship-storage", "wa:ship-storage-blueprint", "wa:contracts", "wa:offline-accounting-clock")


def _waits(bench) -> dict:
    return bench.cluster.node("node-1", "/test-game-thread-waits")


def _path_phase(bench, label: str, asynchronous: bool, fx: dict, part: str) -> dict:
    """One pass over the three paths on node-1: a ship stored and retrieved, a mod contract accepted, a grid taken
    offline and woken. Each must end as the blocking path ends it; the game-thread waits are counted per WA subsystem."""
    from scenarios_blocks import _request_result
    from scenarios_contracts import COLLATERAL, REWARD, _Ledger
    from scenarios_offline import _offline_row, _put_config

    bench.record(f"config-{label}", bench.cluster.handover_config({"wa.asyncCommands": "true" if asynchronous else "false"}))
    time.sleep(3)
    bench.cluster.node("node-1", "/test-game-thread-waits", "POST")
    timings = {}
    if part == "offline":
        return _offline_phase(bench, label, timings)

    # SE-2200: store, then retrieve, the phase's own ship.
    ship, terminal, owner = fx["ships"][label], fx["terminal"], fx["owner"]
    started = time.monotonic()
    request = bench.cluster.node("node-1", f"/block-test-store-grid?terminal={terminal}&grid={ship}&owner={owner}",
                                 "POST")["request"]
    stored = _request_result(bench, "node-1", request, 120)
    timings["storeS"] = round(time.monotonic() - started, 2)
    bench.check(f"{label}: the ship was stored", stored == "Success", str(stored))
    listing = {row["name"]: row["id"] for row in bench.cluster.node("node-1", "/block-test-stored-grids")["grids"]}
    stored_id = next((sid for name, sid in listing.items() if name == f"blk-{label}"), None)
    bench.check(f"{label}: the terminal lists the stored ship once", stored_id is not None, json.dumps(listing))
    grid_gone = _poll(lambda: not bench.entity_owner(bench.diag("entities"), ship) or None, 60, 2)
    bench.check(f"{label}: the stored ship's grid left the world", bool(grid_gone))
    bench.record(f"store-{label}", {"result": stored, "listing": listing, "gridGone": bool(grid_gone)})
    if stored_id:
        started = time.monotonic()
        request = bench.cluster.node("node-1", f"/block-test-retrieve-grid?terminal={terminal}&id={stored_id}"
                                               f"&owner={owner}", "POST")["request"]
        retrieved = _request_result(bench, "node-1", request, 120)
        timings["retrieveS"] = round(time.monotonic() - started, 2)
        bench.check(f"{label}: the ship was retrieved", retrieved == "Success", str(retrieved))
        gone = _poll(lambda: f"blk-{label}" not in {row["name"] for row in
                                                     bench.cluster.node("node-1", "/block-test-stored-grids")["grids"]}
                     or None, 30, 2)
        bench.check(f"{label}: after its retrieval the terminal no longer lists it", bool(gone))

    # SE-2201: a mod contract accepted through the non-player activation.
    ledger = _Ledger(bench)
    contract = ledger.post("node-1", fx["block"])
    before = ledger.balance(fx["acceptor"])
    started = time.monotonic()
    ledger.accept("node-1", contract, fx["acceptor"], fx["block"])
    timings["acceptS"] = round(time.monotonic() - started, 2)
    listed = _poll(lambda: ledger.active(ledger.wa, contract, fx["acceptor"]).get("active") or None, 120)
    bench.check(f"{label}: the World Authority holds the accepted contract", bool(listed))
    paid = _poll(lambda: ledger.balance(fx["acceptor"]) == before - COLLATERAL or None, 120)
    bench.check(f"{label}: the acceptor paid the collateral once ({COLLATERAL})", bool(paid),
                json.dumps({"before": before, "now": ledger.balance(fx["acceptor"])}))
    bench.record(f"contract-{label}", {"contract": contract, "reward": REWARD})
    waits = _waits(bench)
    bench.record(f"waits-{label}-{part}", {"waits": waits, "timings": timings})
    return {"waits": waits, "timings": timings}


def _offline_phase(bench, label: str, timings: dict) -> dict:
    """SE-2202: a quiet grid goes offline (freeze) and is woken on node-1 (wake). Runs after both online phases: the
    sweep takes every quiet partition offline, the storage terminal's too. The grid is spawned here, so the blocking
    phase's sweep cannot take the async phase's grid."""
    from scenarios_ext import _wait_partition
    from scenarios_offline import _offline_row, _put_config

    spawned = bench.cluster.node("node-1", f"/trash-test-spawn?x={-900000 if label == 'blocking' else -960000}"
                                           f"&y=0&z=0&builtBy=0&static=true&blocks=20", "POST")
    grid = spawned["grid"]
    partition = _wait_partition(bench, "node-1", grid)
    bench.cluster.node("node-1", "/test-game-thread-waits", "POST")
    # offline.retrySeconds 5: a refused attempt comes round again within the poll (SE-2211: a late clock reply under
    # the delay can refuse one).
    _put_config(bench, "node-1", {"offline.enabled": "true", "offline.minOnlineSeconds": "0",
                                  "offline.graceSeconds": "0", "offline.settleFrames": "0",
                                  "offline.retrySeconds": "5"})
    started = time.monotonic()
    row = _poll(lambda: _offline_row(bench, partition), 180, 2)
    timings["offlineS"] = round(time.monotonic() - started, 2)
    bench.record(f"offline-status-{label}", bench.cluster.node("node-1", "/offline"))
    _put_config(bench, "node-1", {"offline.enabled": "false"})
    bench.check(f"{label}: the grid went offline", bool(row), str(partition))
    if row:
        bench.cluster.post(f"/registry/partitions/offline/load?partition={partition}&node=node-1&reason=remote")
        started = time.monotonic()
        back = _poll(lambda: bench.entity_owner(bench.diag("entities"), grid) or None, 180, 2)
        timings["wakeS"] = round(time.monotonic() - started, 2)
        bench.check(f"{label}: the grid woke on node-1", bool(back))
        bench.check(f"{label}: the offline row was removed by the wake",
                    bool(_poll(lambda: _offline_row(bench, partition) is None or None, 60, 2)))
    waits = _waits(bench)
    bench.record(f"waits-{label}-offline", {"waits": waits, "timings": timings})
    return {"waits": waits, "timings": timings}


def p2_remote_wait_paths(bench) -> None:
    """SE-2200..2202: ship storage, a mod's contract acceptance and the offline accounting clock on a node 220 ms from
    the WA: blocking before, no game-thread wait after, the same outcomes."""
    from scenarios_blocks import TERMINAL, _identity, _storage_fixtures
    from scenarios_contracts import _block_grid, _Ledger
    from scenarios_ext import _wait_partition

    bench.cluster.config.node_env_by_id["node-1"] = {
        **bench.cluster.config.node_env_by_id.get("node-1", {}),
        "CLUSTER_TEST_LINK_DELAY_MS": str(LINK_DELAY_MS),
    }
    # The automatic loop stays on: its partition reports are what the Registry checks before it takes a partition offline.
    bench.start_cluster(["wa-1", "node-1"])
    for name in ("node-1",):
        from scenarios_offline import _put_config
        _put_config(bench, name, {"offline.wakeMeters": "0", "offline.leadSeconds": "0", "offline.quietMeters": "0",
                                  "offline.enabled": "false"})
    owner = _identity(bench, f"se2200-owner-{random.randrange(10 ** 6)}")
    acceptor = _identity(bench, f"se2201-acceptor-{random.randrange(10 ** 6)}")
    storage = _storage_fixtures(bench, ["blocking", "async"], owner)
    ledger = _Ledger(bench)
    _, block, _ = _block_grid(bench, ledger, owner, 890000)
    fx = {"owner": owner, "acceptor": acceptor, "terminal": storage.rows[TERMINAL]["block"],
          "ships": {label: storage.rows[label]["grid"] for label in ("blocking", "async")},
          "block": block}
    bench.record("fixtures", fx)
    phases = {(label, part): _path_phase(bench, label, label == "async", fx, part)
              for part in ("online", "offline") for label in ("blocking", "async")}

    def merged(label):
        kinds_, total, timings = {}, 0, {}
        for part in ("online", "offline"):
            result = phases[(label, part)]
            total += result["waits"]["total"]
            timings.update(result["timings"])
            for kind, row in result["waits"]["kinds"].items():
                kinds_.setdefault(kind, {"count": 0})["count"] += (row or {}).get("count", 0)
        return {"waits": {"total": total, "kinds": kinds_}, "timings": timings}

    before, after = merged("blocking"), merged("async")

    def kinds(result):
        return {kind: (result["waits"]["kinds"].get(kind) or {}).get("count", 0) for kind in PATH_KINDS}

    summary = {"blocking": {"waits": kinds(before), "total": before["waits"]["total"], "timings": before["timings"]},
               "async": {"waits": kinds(after), "total": after["waits"]["total"], "timings": after["timings"],
                         "all": after["waits"]["kinds"]}}
    bench.record("summary", summary)
    print(json.dumps(summary, indent=1))
    bench.check("blocking: each path waited on the WA on node-1's game thread (the rig works)",
                all(summary["blocking"]["waits"][kind] > 0 for kind in
                    ("wa:ship-storage", "wa:contracts", "wa:offline-accounting-clock")), json.dumps(summary["blocking"]))
    bench.check("async: no cross-host wait on node-1's game thread", after["waits"]["total"] == 0,
                json.dumps(after["waits"]["kinds"]))
    bench.exercised(before=summary["blocking"], after=summary["async"], delayMs=LINK_DELAY_MS)


p2_remote_wait_paths.regular_nodes = 1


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
        applied = len(_lines(bench, "node-1", r"config revision=\d+ changed .*wa\.asyncCommands="))
        bench.record(f"config-{mode}", bench.cluster.handover_config(
            {"wa.asyncCommands": "true" if mode == "async" else "false"}))
        # The Gateway pushes the whole document: wait for it, or it resets the offline knobs set below.
        _poll(lambda: len(_lines(bench, "node-1", r"config revision=\d+ changed .*wa\.asyncCommands=")) > applied
              or None, 30, 1)
        time.sleep(2)
        _put_config(bench, "node-1", {"offline.enabled": "false", "offline.wakeMeters": "0",
                                      "offline.leadSeconds": "0", "offline.quietMeters": "0"})
        grid = bench.cluster.node("node-1", f"/trash-test-spawn?x={-700000 - index * 60000}&y=0&z=0&builtBy=0"
                                            f"&static=true&blocks=20", "POST")["grid"]
        partition = _wait_partition(bench, "node-1", grid)
        held_before = len(_lines(bench, "node-1", r"command-response-drop held subsystem=offline-accounting-clock"))
        # A refusal is logged twice (console and game log), not always flushed together: compare by timestamp.
        refused_before = {line[:23] for line in _lines(bench, "node-1", refusal)}
        bench.cluster.node("node-1", "/test-drop-command-responses?subsystem=offline-accounting-clock&count=1"
                                     "&delayMs=4000", "POST")
        _put_config(bench, "node-1", {"offline.enabled": "true", "offline.minOnlineSeconds": "0",
                                      "offline.graceSeconds": "0", "offline.settleFrames": "0"})
        held = _poll(lambda: len(_lines(bench, "node-1", r"command-response-drop held subsystem="
                                                         r"offline-accounting-clock")) > held_before or None, 120, 1)
        newer = bench.cluster.node("node-2", "/test-accounting-clock-read", "POST") if held else None
        row = _poll(lambda: _offline_row(bench, partition), 90, 2)
        _put_config(bench, "node-1", {"offline.enabled": "false"})
        refused = [line for line in _lines(bench, "node-1", refusal) if line[:23] not in refused_before]
        bench.record(f"late-reply-{mode}", {"partition": partition, "newer": newer, "refused": refused[:3],
                                            "offline": bool(row)})
        bench.check(f"{mode}: node-1's clock reply was held while node-2 had a newer sample committed",
                    bool(held) and bool(newer), json.dumps(newer))
        bench.check(f"{mode}: the late reply refused nothing", not refused, json.dumps(refused[:3]))
        bench.check(f"{mode}: the grid went offline", bool(row), str(partition))
        if row:
            bench.cluster.post(f"/registry/partitions/offline/load?partition={partition}&node=node-1&reason=remote")
            _poll(lambda: bench.entity_owner(bench.diag("entities"), grid) or None, 180, 2)
    bench.exercised(heldMs=4000)


p2_clock_late_reply.regular_nodes = 2

SCENARIOS_REMOTE_NODE = {
    "P2-REMOTE-WAIT": (p2_remote_wait, "SE-2193: a node 220 ms from the WA never waits for it on its game thread", "2"),
    "P2-CLOCK-LATE-REPLY": (p2_clock_late_reply,
                            "SE-2211: a late WA clock reply refuses no offline freeze", "2"),
    "P2-REMOTE-WAIT-PATHS": (p2_remote_wait_paths, "SE-2200..2202: ship storage, mod contract accepts and the offline "
                                                   "clock without a game-thread WA wait", "2"),
}
