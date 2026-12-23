"""SE-2499: store payments of a node that dies and does not come back on its data root.

The node journals each store payment and settles its legs in the background; only a process started on the same data
root replays an open entry (``P2-STORE-SETTLE-RESTART``). Under node control a failed node id never comes back, so here
node-1 is killed and stays down until the Registry has its epoch as Dead.

* ``P2-STORE-PAY-REPLACED`` (SE-1525 async payments): node-1 makes two store payments of 100 SC from a payer with
  1,000. The first settles its reserve and is killed before the credit (the worker pauses between them); the second is
  killed before either leg. The World Authority finishes the first itself: the payee gets 100
  (``store_payment_orphan_settled``). The second never reached it, so nothing moves for it: payer 900, payee 100.
  Before, the first payment's money was gone: payer 900, payee 0.
* ``P2-STORE-PAY-REPLACED-SYNC`` (``store.asyncPayments=false``, the blocking reserve): node-1 reserves 100 SC and
  finishes the trade, and is killed before its credit (the worker waits). The World Authority refunds the payer, since
  it cannot know whether the node's trade outlived the node: payer 1,000, payee 0. Before: payer 900, payee 0.
* ``P2-STORE-PAY-RESTARTED-LATE``: as the blocking row, but once the World Authority has refunded, node-1 starts again
  on its data root. Its journal has the trade and replays the credit, so the World Authority charges the payer again
  and lets the credit through: payer 900, payee 100. Before, the credit was refused and the buyer kept the goods for
  free: payer 1,000, payee 0 (WaLedger model, MainLiveSameIdReconcile).
* ``P2-STORE-PAY-NO-PAYEE`` (SE-2849, blocking): a payment nobody receives, like a withdrawal at a store block. It ended
  before node-1 is killed, so nothing is refunded: payer 900. Before: payer 1,000 with the goods.

Each row also runs as ``-BLOCKING`` with ``wa.asyncCommands=false`` from the cluster's start on.
"""

from __future__ import annotations

import json
import time

from scenarios_contract_replaced import with_blocking
from scenarios_core import _lines
from scenarios_wa_ops import _poll, _require, _store_accounts, _try, _wa_money

#: How long the World Authority may take after node-1's epoch is Dead (30 s grace, 15 s checks, slack).
SETTLE_SECONDS = 240


def _dead(bench, node: str) -> bool:
    _try(bench.cluster.post, "/registry/leases/expire")
    rows = _try(bench.cluster.get, "/registry/nodes")
    if not isinstance(rows, list):
        return False
    return any(
        isinstance(row, dict) and row.get("Node") == node and row.get("State") in (2, "Dead", 3, "Empty")
        for row in rows
    )


def _kill_for_good(bench, node: str) -> None:
    bench.cluster.kill(slot=node)
    _require(bench, f"the Registry has {node}'s epoch as gone", bool(_poll(lambda: _dead(bench, node) or None, 300)))


def _money(bench, payer: int, payee: int) -> dict:
    return {"payer": _wa_money(bench, payer), "payee": _wa_money(bench, payee)}


def p2_store_pay_replaced(bench) -> None:
    """SE-2499, async payments: see the module docstring."""
    bench.start_cluster()
    payer, payee = _store_accounts(bench, 1000)
    bench.cluster.node("node-1", "/test-store-settle-hold?afterReserveMs=60000", "POST")
    pay = f"/banking-test-store-payment?payerId={payer}&payeeId={payee}&amount=100&commit=true"
    first = bench.cluster.node("node-1", pay, "POST")
    _require(
        bench, "the first trade finished at once", first.get("approved") and first.get("credit"), json.dumps(first)
    )
    _require(
        bench,
        "its reserve reached the WA, its credit not yet",
        bool(_poll(lambda: _money(bench, payer, payee) == {"payer": 900, "payee": 0} or None, 30)),
        json.dumps(_money(bench, payer, payee)),
    )
    second = bench.cluster.node("node-1", pay, "POST")
    _require(
        bench, "the second trade finished at once", second.get("approved") and second.get("credit"), json.dumps(second)
    )
    time.sleep(2)
    before = _money(bench, payer, payee)
    bench.check(
        "before the kill the WA has the first reserve only", before == {"payer": 900, "payee": 0}, json.dumps(before)
    )
    _kill_for_good(bench, "node-1")
    settled = _poll(lambda: _money(bench, payer, payee) == {"payer": 900, "payee": 100} or None, SETTLE_SECONDS)
    after = _money(bench, payer, payee)
    bench.check(
        "SE-2499: the WA finished the payment whose reserve it had: payer 900, payee 100",
        bool(settled),
        json.dumps(after),
    )
    orphaned = _lines(bench, "wa-1", rf"store_payment_orphan_settled .*payer={payer} ")
    bench.check("[INFO] the WA's line: " + " | ".join(orphaned[-2:]), True)
    time.sleep(20)
    final = _money(bench, payer, payee)
    bench.check("the balances hold", final == after, json.dumps(final))
    bench.exercised(before=before, after=after, final=final)


def p2_store_pay_replaced_sync(bench) -> None:
    """SE-2499, the blocking reserve: see the module docstring."""
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config({"store.asyncPayments": "false"}))
    payer, payee = _store_accounts(bench, 1000)
    bench.store_accounts = (payer, payee)
    bench.cluster.node("node-1", "/test-store-settle-hold?ms=120000", "POST")
    pay = f"/banking-test-store-payment?payerId={payer}&payeeId={payee}&amount=100&commit=true"
    trade = bench.cluster.node("node-1", pay, "POST")
    _require(bench, "the trade finished", trade.get("approved") and trade.get("credit"), json.dumps(trade))
    _require(
        bench,
        "its reserve reached the WA, its credit not yet",
        bool(_poll(lambda: _money(bench, payer, payee) == {"payer": 900, "payee": 0} or None, 30)),
        json.dumps(_money(bench, payer, payee)),
    )
    time.sleep(2)
    before = _money(bench, payer, payee)
    _kill_for_good(bench, "node-1")
    settled = _poll(lambda: _money(bench, payer, payee) == {"payer": 1000, "payee": 0} or None, SETTLE_SECONDS)
    after = _money(bench, payer, payee)
    bench.check(
        "SE-2499: the WA refunded the reserve whose credit never came: payer 1000", bool(settled), json.dumps(after)
    )
    orphaned = _lines(bench, "wa-1", rf"store_payment_orphan_settled .*payer={payer} ")
    bench.check("[INFO] the WA's line: " + " | ".join(orphaned[-2:]), True)
    time.sleep(20)
    final = _money(bench, payer, payee)
    bench.check("the balances hold", final == after, json.dumps(final))
    bench.exercised(before=before, after=after, final=final)


def p2_store_pay_no_payee(bench) -> None:
    """SE-2849, a finished blocking payment without a payee: see the module docstring."""
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config({"store.asyncPayments": "false"}))
    payer, payee = _store_accounts(bench, 1000)
    pay = f"/banking-test-store-payment?payerId={payer}&payeeId=0&amount=100&commit=true"
    trade = bench.cluster.node("node-1", pay, "POST")
    _require(bench, "the trade finished", trade.get("approved") and trade.get("debit"), json.dumps(trade))
    time.sleep(5)
    before = _money(bench, payer, payee)
    _require(bench, "the payer paid", before == {"payer": 900, "payee": 0}, json.dumps(before))
    _kill_for_good(bench, "node-1")
    refunded = _poll(lambda: _money(bench, payer, payee) != before or None, 90)
    after = _money(bench, payer, payee)
    bench.check("the WA does not refund a payment that ended: payer 900", not refunded, json.dumps(after))
    orphaned = _lines(bench, "wa-1", rf"store_payment_orphan_settled .*payer={payer} ")
    bench.check("[INFO] the WA's line: " + " | ".join(orphaned[-2:]), True)
    bench.exercised(before=before, after=after)


def p2_store_pay_restarted_late(bench) -> None:
    """SE-2499, a same-root restart after the World Authority refunded: see the module docstring."""
    p2_store_pay_replaced_sync(bench)
    payer, payee = (int(x) for x in bench.store_accounts)
    bench.cluster.restart_node("node-1")
    settled = _poll(lambda: _money(bench, payer, payee) == {"payer": 900, "payee": 100} or None, SETTLE_SECONDS)
    after = _money(bench, payer, payee)
    bench.check(
        "SE-2499: the restarted node's credit went through after the WA charged the payer again: payer 900, payee 100",
        bool(settled),
        json.dumps(after),
    )
    reopened = _lines(bench, "wa-1", r"store_payment_orphan_reopened ")
    bench.check("[INFO] the WA's line: " + " | ".join(reopened[-2:]), True)
    time.sleep(20)
    final = _money(bench, payer, payee)
    bench.check("the balances hold", final == after, json.dumps(final))
    bench.exercised(after_restart=after, final_after_restart=final)


def p2_store_pay_report_game_thread(bench) -> None:
    """SE-2647: a store payment report the World Authority takes on its game thread (a command queued while it
    started) is answered there. Before the fix the game thread waited on itself and the WA hung."""
    from scenarios_ext import assert_node_sections
    assert_node_sections(bench, "a store payment report on the game thread is answered", "store-payment-report")


SCENARIOS_STORE_REPLACED = {
    "P2-STORE-PAY-REPORT-GAME-THREAD": (
        p2_store_pay_report_game_thread,
        "SE-2647: a store payment report taken on the World Authority's game thread is answered, not deadlocked",
        "1",
    ),
} | with_blocking(
    {
        "P2-STORE-PAY-REPLACED": (
            p2_store_pay_replaced,
            "SE-2499: an async store payment of a node that never comes back is finished by the WA",
            "3",
        ),
        "P2-STORE-PAY-REPLACED-SYNC": (
            p2_store_pay_replaced_sync,
            "SE-2499: a blocking store reserve of a node that never comes back is refunded by the WA",
            "3",
        ),
        "P2-STORE-PAY-NO-PAYEE": (
            p2_store_pay_no_payee,
            "SE-2849: a finished blocking payment without a payee is not refunded when its node goes away",
            "3",
        ),
        "P2-STORE-PAY-RESTARTED-LATE": (
            p2_store_pay_restarted_late,
            "SE-2499: a node restarted on its data root after the WA refunded its blocking payment still gets its credit",
            "3",
        ),
    }
)
