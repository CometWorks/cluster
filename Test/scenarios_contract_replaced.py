"""SE-2499: a node that dies with a contract settlement in its store payment journal and is replaced, not restarted.

``P3-CON-SETTLE-REPLACED`` (clientless): a contract is accepted on the node that holds its block. The node finishes it
and is killed as the World Authority's admission arrives, like ``P3-CON-SETTLE-CRASH``. Then it comes back on an empty
data root, as node control brings a failed node back: a new id on a new data root. Here it is the same id on a fresh
root (``restart_node(fresh=True)``), which is the same for the journal: the one that held the settlement is gone with
the old data root, so the restart can't replay it. The acceptor must still get the reward and the collateral, once.
The World Authority hands the settlement to a live node (``contract_settle_orphaned``), which replays it
(``contract_settle_adopted``).

``P3-CON-SETTLE-REPLACED-EVICTED``: the same, but while the node is down the other node sends 4300 contract commands,
more than the World Authority's command ledger keeps. The admission and its legs are pinned while the settlement waits
for its end; without that the replay was refused ("not an active contract") and nothing was paid.

Each row runs with the cluster's ``wa.asyncCommands`` (the default, SE-2193 and SE-2209), and as ``-BLOCKING`` with it
off right after the cluster starts.
"""

from __future__ import annotations

import json
import random
import time

from cluster import wait_until

from scenarios_blocks import _identity
from scenarios_contract_origin import _capture
from scenarios_contracts import COLLATERAL, REWARD, _block_grid, _Ledger
from scenarios_core import _lines
from scenarios_ext import node_self_test
from scenarios_recovery import RECOVERY_TIMEOUT
from scenarios_wa_ops import _poll, _require, _try

#: How long the acceptor's payment may take after the replacement serves the partition again.
PAY_SECONDS = 180


#: More commands than the World Authority's command ledger keeps (4096 results).
FLOOD = 4300


def blocking(scenario):
    """The scenario with ``wa.asyncCommands=false`` from the start of its cluster on."""

    def run(bench) -> None:
        start = bench.start_cluster

        def started(*args, **kwargs):
            result = start(*args, **kwargs)
            bench.record(
                "config-blocking",
                bench.cluster.handover_config({"wa.asyncCommands": "false"}),
            )
            _require(
                bench,
                "node-1 sends blocking WA commands (wa.asyncCommands=false)",
                _poll(
                    lambda: bench.cluster.node("node-1", "/config")["values"].get(
                        "wa.asyncCommands"
                    )
                    == "false"
                    or None,
                    30,
                )
                is not None,
            )
            return result

        bench.start_cluster = started
        scenario(bench)

    return run


def with_blocking(scenarios: dict) -> dict:
    """Each row as is and as ``<row>-BLOCKING``."""
    variants = dict(scenarios)
    for name, (scenario, title, tier) in scenarios.items():
        variants[name + "-BLOCKING"] = (
            blocking(scenario),
            title + " (wa.asyncCommands=false)",
            tier,
        )
    return variants


def _settle_replaced(bench, flood: int) -> None:
    bench.start_cluster()
    bench.quiesce()
    bench.cluster.post("/automatic/pause")
    selftest = _try(
        lambda: node_self_test(bench, "contract-orphans")
    )  # an older build lacks it: a failed check, no abort
    bench.check(
        "node self-test contract-orphans (who replays an orphaned settlement)",
        selftest.get("ok") is True and selftest.get("ran") == ["contract-orphans"],
        json.dumps(selftest)[:400],
    )
    ledger = _Ledger(bench)
    suffix = random.randrange(10**6)
    poster = _identity(bench, f"se2499-poster-{suffix}")
    acceptor = _identity(bench, f"se2499-acceptor-{suffix}")
    balance = ledger.balance(acceptor)
    try:
        _, block, partition = _block_grid(bench, ledger, poster, 894000)
        contract = ledger.post("node-1", block)
        ledger.accept("node-1", contract, acceptor, block)
        balance -= COLLATERAL
        ledger.wait_balance(
            "accepted: the acceptor paid the collateral", acceptor, balance
        )
        ledger.wait_listed(
            "accept: every node lists the contract", contract, acceptor, True
        )

        def holder() -> str:
            return next(
                row["Node"]
                for row in bench.cluster.get("/registry/partitions")
                if int(row["Partition"]) == partition
            )

        node = holder()
        _capture(
            bench, node, partition
        )  # the partition's save, which the replacement loads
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
        generation = next(
            (
                int(row.get("Generation") or 0)
                for row in bench.cluster.get("/registry/partitions")
                if int(row["Partition"]) == partition
            ),
            0,
        )
        if flood:
            # The WA hands the settlement on 30 s after node's epoch is gone: hold that until the flood is through.
            bench.record(
                "config-hold",
                bench.cluster.handover_config({"contracts.orphanGraceSeconds": "3600"}),
            )
            other = next(n for n in ("node-1", "node-2") if n != node)
            flooded = _try(
                lambda: bench.cluster.node(
                    other, f"/test-command-flood?count={flood}", "POST", timeout=900
                )
            )
            bench.record("flood", flooded)
            bench.record(
                "config-release",
                bench.cluster.handover_config({"contracts.orphanGraceSeconds": "0"}),
            )
            _require(
                bench,
                f"{other} sent {flood} contract commands while {node} was down",
                isinstance(flooded, dict) and flooded.get("sent") == flood,
                str(flooded),
            )
        bench.cluster.restart_node(node, fresh=True)
        bench.cluster.wait_node_log(node, "Game ready", RECOVERY_TIMEOUT)

        def served():
            _try(lambda: bench.cluster.post("/registry/leases/expire"))
            rows = {
                int(row["Partition"]): row
                for row in bench.cluster.get("/registry/partitions")
            }
            row = rows.get(partition) or {}
            return (
                row.get("Node")
                if row.get("Node") and int(row.get("Generation") or 0) > generation
                else None
            )

        wait_until(
            served,
            RECOVERY_TIMEOUT,
            f"partition {partition} served again after {node} was replaced",
        )
        replaced = time.time()
        balance += REWARD + COLLATERAL
        paid = _poll(lambda: ledger.balance(acceptor) == balance or None, PAY_SECONDS)
        bench.record(
            "after-replacement",
            {
                "expected": balance,
                "balance": ledger.balance(acceptor),
                "waitedS": round(time.time() - replaced, 1),
            },
        )
        bench.check(
            f"SE-2499: after {node} was replaced the acceptor got the reward and the collateral ({balance})",
            paid is not None,
            f"balance {ledger.balance(acceptor)}, expected {balance}, waited {PAY_SECONDS} s",
        )
        if paid is not None:
            time.sleep(20)
            bench.check(
                "the acceptor was paid once",
                ledger.balance(acceptor) == balance,
                f"balance {ledger.balance(acceptor)}, expected {balance}",
            )
    finally:
        _try(lambda: bench.cluster.post("/automatic/resume"))
    orphaned = _lines(bench, "wa-1", r"contract_settle_orphaned id=" + str(contract))
    bench.record("orphaned", orphaned)
    bench.check(
        "[INFO] the World Authority handed the settlement on: "
        + " | ".join(orphaned[-2:]),
        True,
    )
    bench.exercised(block=block, contract=contract, flood=flood)


def p3_con_settle_replaced(bench) -> None:
    """SE-2499, see the module docstring."""
    _settle_replaced(bench, flood=0)


def p3_con_settle_replaced_evicted(bench) -> None:
    """SE-2499, see the module docstring: the command ledger evicts older results while the node is down."""
    _settle_replaced(bench, flood=FLOOD)


SCENARIOS_CONTRACT_REPLACED = with_blocking(
    {
        "P3-CON-SETTLE-REPLACED": (
            p3_con_settle_replaced,
            "SE-2499: a node replaced after the WA admitted its Finish leaves the reward paid once",
            "3",
        ),
        "P3-CON-SETTLE-REPLACED-EVICTED": (
            p3_con_settle_replaced_evicted,
            "SE-2499: the admission of a replaced node's Finish outlives 4300 newer commands and is paid once",
            "3",
        ),
    }
)
