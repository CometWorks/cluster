"""SE-2036: the World Authority applies a handover-config revision whose push it refused.

The Gateway pushes the whole handover-config document to every node's ``PUT /cluster/config``, which refuses the
document when it names a key the node's build does not know. That happens after a rollback: the registry keeps the
keys of the newer release. A regular node then pulls the document on its persistence heartbeat and skips the unknown
key. The World Authority runs no persistence heartbeat and never pulled, so it kept its old values until its next
start (test host, 2026-11-28: ``voxel.compactEverySeconds`` stayed 0 on the WA, the 7 regular nodes had 120).

P2-WA-CONFIG, WA + one regular node, Cluster-Simple, no client: the document gets a key no build knows together with
``voxel.compactEverySeconds``. Both nodes must refuse the push, both must hold the new value seconds later, and the WA
must log the change and run a compaction without a restart.

It also checks that node-1 takes its own config document back unchanged (SE-2331).
"""

from __future__ import annotations

import json

from cluster import wait_until
from scenarios_ext import node_self_test
from scenarios_voxel_catchup import _node, _require, _try

WA, NODE = "wa-1", "node-1"
KEY = "voxel.compactEverySeconds"
UNKNOWN = "se2036.unknownKey"
EVERY = "3"


def _value(bench, name: str) -> str | None:
    return (
        (_try(lambda: _node(bench, name, "/config"), {}) or {})
        .get("values", {})
        .get(KEY)
    )


def _runs(bench) -> int:
    status = (
        _try(lambda: _node(bench, WA, "/voxel-journal-status", timeout=30), {}) or {}
    )
    return int((status.get("compaction") or {}).get("runs") or 0)


def _wa_log(bench) -> list[str]:
    path = bench.run_root / f"{WA}.log"
    return path.read_text(errors="replace").splitlines() if path.is_file() else []


def p2_wa_config(bench) -> None:
    bench.start_cluster(nodes=[WA, NODE])
    bench.cluster.post("/automatic/pause")
    selftest = (
        _try(lambda: node_self_test(bench, "gateway-config-pull", node=WA), {}) or {}
    )
    bench.check(
        "WA self-test section `gateway-config-pull` passes",
        bool(selftest.get("ok")),
        json.dumps(selftest)[:400],
    )

    # SE-2331: a node takes its own config document back unchanged (Quasar's config editor and the bench's setup
    # helpers GET it and PUT the whole document); a default its Normalize refuses turns that into a 400.
    control = {item.node_id: item for item in bench.cluster.config.nodes}[NODE].control
    document = _try(lambda: _node(bench, NODE, "/config"), {}) or {}
    try:
        bench.cluster._request(
            "PUT", "/cluster/config", control, 30, document.get("values") or {}
        )
        put_back = "ok"
    except (
        Exception
    ) as error:  # noqa: BLE001 - the refusal is the failed check's detail
        put_back = str(error)
    bench.check(
        f"{NODE} accepts its own config document back ({len(document.get('values') or {})} keys)",
        bool(document.get("values")) and put_back == "ok",
        put_back[:400],
    )

    off = bench.cluster.handover_config({"voxel.compactAt": "", KEY: "0"})
    bench.record("config-off", off)
    _require(
        bench,
        "setup: both nodes start with the compaction off",
        _try(
            lambda: wait_until(
                lambda: _value(bench, WA) == "0" and _value(bench, NODE) == "0",
                20,
                "compaction off",
                interval=1,
            )
        ),
        json.dumps(off)[:600],
    )
    runs_before, lines_before = _runs(bench), len(_wa_log(bench))

    try:
        answer = bench.cluster.handover_config({UNKNOWN: "1", KEY: EVERY})
        bench.record("config-refused", answer)
        result = answer.get("result") or {}
        _require(
            bench,
            "setup: both nodes refuse the pushed document for its unknown key",
            all(
                str(result.get(name, "")).startswith("refused 400")
                for name in (WA, NODE)
            ),
            json.dumps(result)[:300],
        )

        seen = {}

        def applied():
            seen.update(
                {NODE: _value(bench, NODE), WA: _value(bench, WA), "runs": _runs(bench)}
            )
            return (
                seen[NODE] == EVERY and seen[WA] == EVERY and seen["runs"] > runs_before
            )

        done = bool(
            _try(
                lambda: wait_until(
                    applied, 30, "the WA applies the revision", interval=1
                ),
                False,
            )
        )
        lines = _wa_log(bench)[lines_before:]
        changed = [
            line
            for line in lines
            if "config revision=" in line and f"{KEY}={EVERY}" in line
        ]
        skipped = [
            line
            for line in lines
            if "unknown keys, skipped" in line and UNKNOWN in line
        ]
        scheduled = [
            line
            for line in lines
            if "voxel_compact next=" in line and f"every_s={EVERY}" in line
        ]
        started = [line for line in lines if "voxel_compact start=true" in line]
        bench.record(
            "wa-log",
            {
                "changed": changed,
                "skipped": skipped,
                "scheduled": scheduled[:2],
                "started": started[:2],
                "seen": seen,
            },
        )
        bench.check(
            "control: the regular node holds the new value",
            seen.get(NODE) == EVERY,
            json.dumps(seen),
        )
        bench.check(
            "the WA holds the new value without a restart",
            seen.get(WA) == EVERY,
            json.dumps(seen),
        )
        bench.check(
            "the WA logged the config change", changed, "\n".join(lines[-5:])[:800]
        )
        bench.check("the WA named the unknown key it skipped", skipped, "")
        bench.check(
            "the WA rescheduled and ran a compaction",
            scheduled and started and seen.get("runs", 0) > runs_before,
            json.dumps(
                {
                    "runsBefore": runs_before,
                    "runs": seen.get("runs"),
                    "scheduled": scheduled[:1],
                }
            ),
        )
        bench.exercised(applied=done, runsBefore=runs_before, runs=seen.get("runs"))
    finally:
        _try(lambda: bench.cluster.handover_config({UNKNOWN: None, KEY: "0"}))


SCENARIOS_WA_CONFIG = {
    "P2-WA-CONFIG": (
        p2_wa_config,
        "SE-2036: the World Authority pulls a handover-config revision whose push it refused, logs the change and compacts without a restart",
        "2",
    ),
}
