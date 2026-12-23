"""Node crashes around a contract's acceptance and settlement.

* ``P3-CON-SETTLE-CRASH`` - SE-2334, clientless. Two mod contracts accepted on node-1, which holds their block. Node-1
  finishes the first and is killed the moment the World Authority's admission arrives (the test plugin drops that
  answer and kills the process), so vanilla's transition never ran there. After the restart the node finds the
  settlement in its journal, asks again under the same operation and pays. Then it finishes the second and is killed as
  the answer to its reward leg arrives: the reward applied at the World Authority, the collateral leg did not. The
  replayed transition sends the reward under the same operation id, so it is paid once. Both: the acceptor gets reward
  and collateral exactly once. Red before SE-2334: the first is never paid.
* ``P3-CON-COURIER-ROLLBACK`` - SE-1923, one headless client. The player accepts a courier while periodic unit saves
  are paused, so the newest save of the player is from before the grant, and the origin is killed. The recovered
  character gets the package back. A second recovery, from a save taken after that, finds the package in the save and
  adds none. The player then delivers it once and is paid once. Red before SE-1923: the recovered character has no
  package. It runs with the default settings.
* ``P3-CON-COURIER-ALONE`` - SE-2849: the same with the player's body alone in space, 500 m from its ship. The Registry
  keeps the save of such a body itself and a serving node loads it when the player joins again.
* ``P3-CON-COURIER-PUT-AWAY`` - SE-2849: the player gives the package away, the cluster stops cleanly and stays down for
  a minute. The save is from after the grant, so no second package comes. Red while the grant was on the cluster clock,
  which stands still in a downtime.
* ``P3-CON-COURIER-FLIP``, ``-CLOSE`` and ``-STOP`` - the same acceptance, but the player's ship changes nodes, its node
  is closed, or the cluster stops cleanly, before the next periodic save. The package is still there and pays once.
"""

from __future__ import annotations

import json
import random
import time

from cluster import wait_until
from scenarios_blocks import _identity
from scenarios_contract_origin import _capture
from scenarios_contracts import (
    CLIENT_ID,
    COLLATERAL,
    FUNDS,
    REGULAR,
    REWARD,
    _block_grid,
    _client_node,
    _client_partition,
    _disable_contract_fixture_trash,
    _hand_over,
    _Ledger,
    _node_line,
    _restart,
)
from scenarios_core import _character, _lines, _move_unit
from scenarios_ext import node_self_test
from scenarios_recovery import RECOVERY_TIMEOUT, _epoch, _wait_exit
from scenarios import _all_partitions
from scenarios_saves import unit_stamp
from scenarios_wa_ops import _poll, _require, _try


def p3_con_settle_crash(bench) -> None:
    """SE-2334 - a node killed after the World Authority admitted its Finish pays the reward once after its restart."""
    bench.start_cluster()
    bench.quiesce()
    bench.cluster.post("/automatic/pause")
    ledger = _Ledger(bench)
    suffix = random.randrange(10**6)
    poster = _identity(bench, f"se2334-poster-{suffix}")
    acceptor = _identity(bench, f"se2334-acceptor-{suffix}")
    paid = {poster: ledger.balance(poster), acceptor: ledger.balance(acceptor)}
    bench.record("start-balances", paid)

    def expect(label: str, poster_delta: int, acceptor_delta: int) -> None:
        paid[poster] += poster_delta
        paid[acceptor] += acceptor_delta
        ledger.wait_balance(
            f"{label}: the poster's balance is {paid[poster]}", poster, paid[poster]
        )
        ledger.wait_balance(
            f"{label}: the acceptor's balance is {paid[acceptor]}",
            acceptor,
            paid[acceptor],
        )

    def once(label: str) -> None:
        """Nothing more arrives over a retry period of the node (15 s)."""
        time.sleep(20)
        for who, name in ((poster, "poster"), (acceptor, "acceptor")):
            bench.check(
                f"{label}: the {name} was paid once",
                ledger.balance(who) == paid[who],
                f"balance {ledger.balance(who)}, expected {paid[who]}",
            )

    def crash(label: str, contract: int, subsystem: str) -> None:
        """Finish on the block's node, which dies as the World Authority's first answer of `subsystem` arrives."""
        node = _all_partitions(bench)[partition]
        # the restart serves the block's partition from this save
        _capture(bench, node, partition)
        ledger.node(
            node,
            f"/test-drop-command-responses?subsystem={subsystem}&count=1&kill=1",
            "POST",
        )
        answer = _try(
            lambda: ledger.node(
                node, f"/contract-test-finish-custom?contract={contract}", "POST"
            )
        )
        bench.record(f"{label}-finish", {"node": node, "answer": answer})
        process = bench.cluster.processes.get(node)
        died = _poll(
            lambda: process is not None and process.poll() is not None or None, 60
        )
        _require(
            bench,
            f"{label}: {node} died as its {subsystem} answer arrived",
            died is not None,
            str(answer),
        )
        _restart(bench, node, partition)
        restored = _node_line(
            bench,
            node,
            f"contract_settle_(restored|recovered) id={contract} kind=Finish",
            120,
        )
        bench.check(
            f"{label}: the restarted {node} restored the journaled settlement",
            restored is not None,
            restored or "",
        )

    try:
        _, block, partition = _block_grid(bench, ledger, poster, 892000)
        first = ledger.post("node-1", block)
        second = ledger.post("node-1", block)
        expect("posted", -2 * REWARD, 0)
        ledger.accept("node-1", first, acceptor, block)
        ledger.accept("node-1", second, acceptor, block)
        expect("accepted", 0, -2 * COLLATERAL)
        ledger.wait_listed(
            "accept: every node and the World Authority list the first contract",
            first,
            acceptor,
            True,
        )
        ledger.wait_listed(
            "accept: the second contract is listed everywhere too",
            second,
            acceptor,
            True,
        )

        # -- the World Authority admitted the Finish; node-1 dies before the transition --
        crash("admitted", first, "contracts")
        expect("admitted before the crash", 0, REWARD + COLLATERAL)
        ledger.wait_listed(
            "admitted: no node lists the finished contract any more",
            first,
            acceptor,
            False,
        )
        once("admitted")

        # -- the transition paid the reward; node-1 dies before the collateral --
        crash("reward leg", second, "banking")
        expect("reward leg answered before the crash", 0, REWARD + COLLATERAL)
        ledger.wait_listed(
            "reward leg: no node lists the finished contract any more",
            second,
            acceptor,
            False,
        )
        once("reward leg")
    finally:
        _try(lambda: bench.cluster.post("/automatic/resume"))
    bench.exercised(
        block=block,
        contracts=[first, second],
        legs="killed after the admission, killed after the reward leg",
    )


def _courier_flips(bench, origin: str, unit: int) -> None:
    _move_unit(bench, unit, next(n for n in REGULAR if n != origin), timeout=300)


def _courier_node_closes(bench, origin: str, unit: int) -> None:
    epoch = _epoch(bench, origin)
    bench.cluster.post(
        f"/registry/nodes/close?node={origin}&epoch={epoch}&forceAfterSeconds=30",
        timeout=120,
    )
    _wait_exit(bench, origin, 240)


def _courier_cluster_stops(bench, origin: str, unit: int, down: int = 0) -> None:
    stopped = bench.cluster.stop(grace=240)
    bench.check("the cluster stops cleanly", bool(stopped))
    bench.kill_client(CLIENT_ID)
    time.sleep(down)
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)


def p3_con_courier_rollback(bench) -> None:
    """SE-1923 - a courier recovered from a save older than its acceptance gets its package back, once."""
    _courier(bench, blocking=False)


def p3_con_courier_alone(bench) -> None:
    """SE-2849 - a courier whose body was alone when its node died gets its package back with the body's save, once."""
    _courier(bench, blocking=False, alone=True)


def p3_con_courier_put_away(bench) -> None:
    """SE-2849 - a package the player gave away before a downtime of the cluster doesn't come back."""

    def stops(bench, origin: str, unit: int) -> None:
        _courier_cluster_stops(bench, origin, unit, down=60)

    _courier(bench, stops, blocking=False, put_away=True)


def p3_con_courier_flip(bench) -> None:
    """SE-1923 - the ship under the courier changes nodes right after the acceptance: the package goes along."""
    _courier(bench, _courier_flips)


def p3_con_courier_close(bench) -> None:
    """SE-1923 - the courier's node is closed right after the acceptance: its final saves hold the package."""
    _courier(bench, _courier_node_closes)


def p3_con_courier_stop(bench) -> None:
    """SE-1923 - the cluster stops cleanly right after the acceptance: its final saves hold the package."""
    _courier(bench, _courier_cluster_stops)


def _body_save(bench) -> dict:
    """The Registry's save of the player's body, which it keeps while the body is aboard no unit."""
    saves = bench.cluster.get("/registry/character-units")["saves"]
    return next((save for save in saves if save["Client"] == CLIENT_ID), {})


def _new_body_save(bench) -> dict:
    asked = time.time() * 1000
    bench.cluster.handover_config({"unit.saveSeconds": "2"})
    return wait_until(
        lambda: (save := _body_save(bench)).get("At", 0) > asked and save,
        RECOVERY_TIMEOUT,
        "a new save of the player's body",
    )


def _courier(
    bench,
    leave=None,
    blocking: bool = True,
    put_away: bool = False,
    alone: bool = False,
) -> None:
    """A player accepts a courier and its node goes away before the next periodic save: by a crash, or by ``leave``.

    ``blocking``: with the blocking deposit instead of the default settings. ``alone``: the player's body is aboard no
    unit."""
    bench.start_cluster(nodes=[*REGULAR, "wa-1"])
    if blocking:
        bench.record(
            "config-sync-deposit",
            bench.cluster.handover_config({"store.asyncPayments": "false"}),
        )
    if put_away:
        selftest = node_self_test(bench, "contract-package-time")
        bench.check(
            "node self-test contract-package-time (which saves lost the package)",
            selftest.get("ok") is True
            and selftest.get("ran") == ["contract-package-time"],
            json.dumps(selftest)[:400],
        )
    ledger = _Ledger(bench)
    poster = _identity(bench, f"se1923-poster-{random.randrange(10**6)}")
    api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    origin, partition = wait_until(
        lambda: _client_partition(bench, CLIENT_ID),
        RECOVERY_TIMEOUT,
        "player partition",
    )
    bench.cluster.post("/automatic/pause")
    contract = 0
    try:
        _disable_contract_fixture_trash(ledger)
        payer = int(
            ledger.node(origin, f"/respawn-test-player?userId={CLIENT_ID}")[
                "identityId"
            ]
        )
        starting = ledger.balance(payer)
        _require(bench, "payer's opening balance is known", isinstance(starting, int))
        ledger.node(
            origin, f"/banking-test-change?ownerId={payer}&amount={FUNDS}", "POST"
        )
        balance = starting + FUNDS
        wait_until(
            lambda: ledger.balance(payer) == balance, RECOVERY_TIMEOUT, "funded payer"
        )
        _, start, sp = _block_grid(bench, ledger, poster, 900000, origin, anyone=True)
        _, end, ep = _block_grid(bench, ledger, poster, 930000, origin, anyone=True)
        posted = ledger.node(
            origin,
            f"/contract-test-post-hauling?block={start}&end={end}&reward={REWARD}&collateral={COLLATERAL}&minutes=60",
            "POST",
        )
        _require(bench, "courier posted", posted.get("success") is True, str(posted))
        contract = int(posted["contractId"])
        query = f"&userId={CLIENT_ID}&contract={contract}"

        def rpc(node: str, op: str, block: int) -> dict:
            return ledger.node(
                node, f"/contract-test-rpc?op={op}{query}&block={block}", "POST"
            )

        def reattach(label: str) -> tuple[str, dict]:
            bench.kill_client(CLIENT_ID)
            bench.start_client(CLIENT_ID, label=label)
            bench.wait_spawned(CLIENT_ID)
            node = wait_until(
                lambda: _client_node(bench, CLIENT_ID),
                RECOVERY_TIMEOUT,
                f"{label}: reattached player",
            )
            return node, rpc(node, "status", start)

        def restored_lines() -> list[str]:
            """On both nodes: the player can be on the other one by now. Each line is in two logs of its node."""
            return sorted(
                {
                    line[line.index("contract_package_restored") :]
                    for node in ("node-1", "node-2")
                    for line in _lines(
                        bench, node, rf"contract_package_restored id={contract} "
                    )
                }
            )

        def deliver(serving: str) -> None:
            """Delivered once, paid once."""
            for part in {sp, ep}:
                _hand_over(bench, part, serving)

            def delivered():
                answer = rpc(serving, "finish", end)
                return (
                    answer
                    if not (answer.get("contract") or {}).get("active")
                    and answer.get("packagesAfter") == 0
                    else None
                )

            answer = _poll(delivered, 60, interval=5)
            bench.check(
                "the player delivered the package",
                answer is not None,
                json.dumps(answer)[:500],
            )
            ledger.wait_balance(
                "delivered: reward and collateral paid once",
                payer,
                paid + COLLATERAL + REWARD,
            )
            replay = rpc(serving, "finish", end)
            bench.record("finish-replay", replay)
            time.sleep(5)
            bench.check(
                "a second delivery request pays nothing more",
                ledger.balance(payer) == paid + COLLATERAL + REWARD,
                f"balance {ledger.balance(payer)}",
            )

        before = rpc(origin, "status", start)
        character = before["character"]
        _require(
            bench,
            "the character starts with no package for this contract",
            character != 0
            and before["identity"] == payer
            and before["packagesAfter"] == 0,
            str(before),
        )
        for part in {partition, sp, ep}:
            _capture(bench, origin, part)
        if alone:
            if (_character(api) or {}).get("state") == "sitting":
                api.character_use()
                wait_until(
                    lambda: (_character(api) or {}).get("state")
                    not in (None, "sitting"),
                    15,
                    "the character stands up",
                )
            ledger.node(
                origin,
                f"/test-position?entity={character}&relativeTo={partition}&x=500",
                "POST",
            )
            # The first report aboard a unit brings a save of the body too, so the row says when it is alone.
            wait_until(
                lambda: bench.cluster.get("/registry/character-units")["rows"][
                    str(CLIENT_ID)
                ]["Carrier"]
                == 0,
                RECOVERY_TIMEOUT,
                "the player's body is alone",
            )
            _new_body_save(bench)

        def newest_save() -> int:
            return _body_save(bench)["At"] if alone else unit_stamp(bench, partition)

        # -- accepted while periodic unit saves are paused: the newest player save predates the grant --
        if leave is None:
            # 0 pauses the saves of the units, but a body alone would go along with every report.
            bench.cluster.handover_config({"unit.saveSeconds": "600" if alone else "0"})
            time.sleep(3)
        baseline = newest_save()
        queued = rpc(origin, "queue-accept", start)
        _require(
            bench,
            "queued the attached player's acceptance",
            queued.get("queued") == contract,
            str(queued),
        )
        local = wait_until(
            lambda: (
                lambda row: (
                    row
                    if row.get("packagesAfter") == 1
                    and row.get("character") == character
                    else None
                )
            )(rpc(origin, "status", start)),
            RECOVERY_TIMEOUT,
            "the character received exactly one package",
        )
        paid = balance - COLLATERAL
        wait_until(
            lambda: ledger.balance(payer) == paid,
            RECOVERY_TIMEOUT,
            "one collateral debit",
        )
        wait_until(
            lambda: (
                lambda row: (
                    row
                    if row.get("active") is True and row.get("owners") == [payer]
                    else None
                )
            )(ledger.active(ledger.wa, contract, payer)),
            RECOVERY_TIMEOUT,
            "the World Authority holds the paid contract",
        )
        _require(
            bench,
            "the player's newest save still predates the acceptance",
            newest_save() == baseline,
        )
        bench.record(
            "before-crash",
            {"local": local, "baselineSave": baseline, "playerPartition": partition},
        )

        if leave is not None:
            if put_away:
                gone = rpc(origin, "put-away", start)
                _require(
                    bench,
                    "the player gave the package away",
                    gone["packagesBefore"] == 1 and gone["packagesAfter"] == 0,
                    str(gone),
                )
            _try(lambda: bench.cluster.post("/automatic/resume"))
            leave(bench, origin, partition)
            serving, after = reattach("courier-moved")
            bench.record("after-leave", {"local": after, "serving": serving})
            if put_away:
                time.sleep(
                    15
                )  # the check runs once the ledger and the character are here
                now = rpc(serving, "status", start)
                bench.check(
                    "the contract is still open and no second package came",
                    now["character"] == character
                    and now["packagesAfter"] == 0
                    and bool(now["contract"].get("active"))
                    and not restored_lines(),
                    json.dumps(now)[:500] + str(restored_lines()),
                )
                bench.exercised(contract=contract, origin=origin, down=60)
                return
            bench.check(
                "the same character still holds exactly one package",
                after["identity"] == payer
                and after["character"] == character
                and after["packagesAfter"] == 1,
                json.dumps(after)[:500],
            )
            # The World Authority settles the payments of a gone node 30 s after it last saw them.
            time.sleep(45)
            bench.check(
                "the collateral stays debited once",
                ledger.balance(payer) == paid,
                f"balance {ledger.balance(payer)}",
            )
            deliver(serving)
            return
        _restart(bench, origin, partition)
        bench.cluster.handover_config({"unit.saveSeconds": None})
        serving, after = reattach("courier-recovered")
        # The unit recovers on either node, and may follow the player to another one before this looks.
        read = (
            _lines(
                bench,
                "gateway",
                rf"character {character} was alone on lost node .*loading its save",
            )
            if alone
            else [
                line
                for node in ("node-1", "node-2")
                for line in _lines(
                    bench,
                    node,
                    rf"unit {partition} simulated here from .*\(stamp {baseline}[^0-9]",
                )
            ]
        )
        _require(
            bench,
            "the recovery read the save from before the grant",
            bool(read),
            str(read),
        )
        _poll(restored_lines, 15)  # the log is written a little later
        bench.record(
            "after-crash",
            {"local": after, "serving": serving, "restored": restored_lines()},
        )
        bench.check(
            "recovered from before the grant: the same character holds exactly one package",
            after["identity"] == payer
            and after["character"] == character
            and after["packagesAfter"] == 1,
            json.dumps(after)[:500],
        )
        bench.check(
            "the package was restored by the ledger",
            bool(restored_lines()),
            str(restored_lines()),
        )
        bench.check(
            "the collateral stays debited once",
            ledger.balance(payer) == paid,
            f"balance {ledger.balance(payer)}",
        )

        # -- a save after the restored package, then another crash: the save has it, nothing is added --
        if alone:
            now = partition
            bench.record("second-save", _new_body_save(bench))
        else:
            serving, now = wait_until(
                lambda: _client_partition(bench, CLIENT_ID),
                RECOVERY_TIMEOUT,
                "player partition again",
            )
            _capture(bench, serving, now)
        restored_before = len(restored_lines())
        _restart(bench, serving, now)
        serving, again = reattach("courier-recovered-again")
        bench.record("after-second-crash", {"local": again, "serving": serving})
        bench.check(
            "recovered from a save after the grant: still exactly one package",
            again["character"] == character and again["packagesAfter"] == 1,
            json.dumps(again)[:500],
        )
        time.sleep(5)
        bench.check(
            "no package added from a save that had it",
            len(restored_lines()) <= restored_before,
            str(restored_lines()),
        )

        deliver(serving)
    finally:
        _try(lambda: bench.cluster.post("/automatic/resume"))
    bench.exercised(
        contract=contract,
        origin=origin,
        legs="accept, crash before the save, crash after a save, deliver",
    )


def p3_con_settle_async_crash(bench) -> None:
    """SE-2209 - an async Finish whose admission arrives before its transition journaled the payments, and the node dies
    right then: the restarted node still pays the reward and the collateral, once.

    The test plugin holds the game thread 12 s after the settlement was queued (a slow disk under the journal's
    fsync), longer than the 10 s that 24411081 waited for the journal, and kills node-1 as the World Authority's
    admission arrives. 0.3.62 sent the settlement at once and 24411081 after 10 s, so the WA admitted it during the
    hold, node-1 died with no payment journaled, and nobody paid. Now the settlement is queued only when the
    transition ended, so the payments are on disk when the admission comes.
    """
    bench.start_cluster()
    bench.quiesce()
    bench.cluster.post("/automatic/pause")
    ledger = _Ledger(bench)
    suffix = random.randrange(10**6)
    poster = _identity(bench, f"se2209-poster-{suffix}")
    acceptor = _identity(bench, f"se2209-acceptor-{suffix}")
    paid = {poster: ledger.balance(poster), acceptor: ledger.balance(acceptor)}
    bench.record("start-balances", paid)
    try:
        _, block, partition = _block_grid(bench, ledger, poster, 893000)
        contract = ledger.post("node-1", block)
        ledger.accept("node-1", contract, acceptor, block)
        paid[poster] -= REWARD
        paid[acceptor] -= COLLATERAL
        ledger.wait_balance(
            "accepted: the acceptor paid the collateral", acceptor, paid[acceptor]
        )
        ledger.wait_listed(
            "accept: every node lists the contract", contract, acceptor, True
        )
        node = _all_partitions(bench)[partition]
        _capture(bench, node, partition)
        ledger.node(node, "/test-hold-settle-transition?ms=12000", "POST")
        ledger.node(
            node,
            "/test-drop-command-responses?subsystem=contracts&count=1&kill=1",
            "POST",
        )
        answer = _try(
            lambda: ledger.node(
                node, f"/contract-test-finish-custom?contract={contract}", "POST"
            )
        )
        process = bench.cluster.processes.get(node)
        died = _poll(
            lambda: process is not None and process.poll() is not None or None, 60
        )
        _require(
            bench,
            f"{node} died as the admission arrived",
            died is not None,
            str(answer),
        )
        journaled = _lines(bench, node, r"contract_settle_leg|store payment .*settle=")
        bench.record(
            "before-restart", {"answer": answer, "journaledLines": journaled[-3:]}
        )
        _restart(bench, node, partition)
        paid[acceptor] += REWARD + COLLATERAL
        ledger.wait_balance(
            f"after the restart the acceptor got the reward and the collateral ({paid[acceptor]})",
            acceptor,
            paid[acceptor],
        )
        time.sleep(20)
        bench.check(
            "the acceptor was paid once",
            ledger.balance(acceptor) == paid[acceptor],
            f"balance {ledger.balance(acceptor)}, expected {paid[acceptor]}",
        )
        recovered = _node_line(
            bench, node, f"contract_settle_recovered id={contract} kind=Finish", 30
        )
        bench.check(
            "[INFO] the restarted node asked the WA again under the same operation",
            True,
            recovered or "",
        )
    finally:
        _try(lambda: bench.cluster.post("/automatic/resume"))
    bench.exercised(
        block=block,
        contract=contract,
        hold="12 s after the settlement was queued, killed at the admission",
    )


SCENARIOS_CONTRACT_CRASH = {
    "P3-CON-SETTLE-CRASH": (
        p3_con_settle_crash,
        "SE-2334: a Finish the WA admitted before the node died is paid once after its restart",
        "3",
    ),
    "P3-CON-SETTLE-ASYNC-CRASH": (
        p3_con_settle_async_crash,
        "SE-2209: an async Finish admitted before its payments were journaled is paid once after the node dies",
        "3",
    ),
    "P3-CON-COURIER-ROLLBACK": (
        p3_con_courier_rollback,
        "SE-1923: a courier recovered from a save before its acceptance gets its package back once",
        "3",
    ),
    "P3-CON-COURIER-ALONE": (
        p3_con_courier_alone,
        "SE-2849: a courier recovered from the save of its body alone gets its package back once",
        "3",
    ),
    "P3-CON-COURIER-PUT-AWAY": (
        p3_con_courier_put_away,
        "SE-2849: a package the player gave away doesn't come back after a downtime of the cluster",
        "3",
    ),
    "P3-CON-COURIER-FLIP": (
        p3_con_courier_flip,
        "SE-1923: a courier whose ship changes nodes right after the acceptance keeps its package",
        "3",
    ),
    "P3-CON-COURIER-CLOSE": (
        p3_con_courier_close,
        "SE-1923: a courier whose node is closed right after the acceptance keeps its package",
        "3",
    ),
    "P3-CON-COURIER-STOP": (
        p3_con_courier_stop,
        "SE-1923: a courier keeps its package over a clean stop right after the acceptance",
        "3",
    ),
}
