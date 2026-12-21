"""SE-2943: a node recycled under an online player standing on a unit (P2-ROTATION-ABOARD).

    python Test/rotation_aboard_scenario.py   (Test/'s venv, host.env)

Node control on, WA + node-1 + node-2 and a hot spare, one client. The client stands (not seated) on the fixture's ship,
a unit of its node A. Then A is recycled, as a rotation does. The 0.3.106 smoke deploy (2026-12-20) switched such a
player to the hot spare without the unit or the body: the row stayed on A's Closed epoch, the spare never connected the
player, and the Gateway force-reconnected the client to the main menu. Expected now: the unit flips to the drain's
receiver with the body aboard, the session follows the flip, and A closes.

Setup: the fixture world starts on units (SE-2946). The client sits in the fixture's ship, its character row names
the ship's unit as the carrier, and it stands up.

Checks: no ``Force reconnect`` of the client and the same session throughout, the session ends on the node that
simulates the ship, the client still stands on the ship and its row names that node, and A closed. Prints a line per
check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import _field, wait_until
from scenarios_core import CLIENT_ID, _character, _enter_nearest_cockpit, _lines
from scenarios_wa_ops import _poll, _try

CONFIG = {
    "unit.placement": "true",
    "shadow.intervalMs": "500",
    "unit.saveSeconds": "5",
    "unit.saveMaxSeconds": "30",
    "flip.leadMs": "300",
    # Nothing unloads while the run goes on.
    "unit.idleSeconds": "3600",
    "character.lostNodeSeconds": "45",
}
FORCED = rf"Force reconnect client {CLIENT_ID}:"


def session(bench) -> dict:
    sessions = _try(bench.cluster.get, "/transport/status") or {}
    return next(
        (s for s in sessions.get("sessions") or [] if s.get("client") == CLIENT_ID), {}
    )


def nodes(bench) -> list:
    return _field(_try(bench.cluster.get, "/registry/status") or {}, "nodes") or []


def node_at(bench, backend: str | None) -> str | None:
    # A restart reuses the slots' ports: a gone node of the history can share the endpoint, so a serving one wins.
    rows = [r for r in nodes(bench) if backend and _field(r, "endpoint") == backend]
    rows.sort(key=lambda r: str(_field(r, "state")) not in ("Active", "0"))
    return str(_field(rows[0], "node")) if rows else None


def state_of(bench, node: str) -> str | None:
    return next(
        (str(_field(r, "state")) for r in nodes(bench) if _field(r, "node") == node),
        None,
    )


def row(bench) -> dict:
    units = _try(bench.cluster.get, "/registry/character-units") or {}
    return (units.get("rows") or {}).get(str(CLIENT_ID)) or {}


def owner(bench, unit: int) -> str | None:
    found = next(
        (
            r
            for r in _try(bench.cluster.get, "/registry/units") or []
            if isinstance(r, dict) and r.get("Unit") == unit
        ),
        None,
    )
    return (
        None
        if not found or found.get("Offline")
        else (found.get("Owner") or {}).get("Node")
    )


def snapshot(bench, name: str, unit: int) -> None:
    bench.record(
        name,
        {
            "row": row(bench),
            "session": session(bench),
            "owner": owner(bench, unit),
            "nodes": nodes(bench),
            "follows": (_try(bench.cluster.get, "/registry/character-units") or {}).get(
                "recent"
            ),
        },
    )


def stand_up(bench, api, unit: int) -> bool:
    api.character_use()
    wait_until(
        lambda: (_character(api) or {}).get("state") not in (None, "sitting"),
        15,
        "the character stands up",
    )
    standing = _poll(
        lambda: row(bench).get("Carrier") == unit and not row(bench).get("Transit"), 30
    )
    return bench.check(
        "setup: the client stands on the ship, its row names the ship as its carrier",
        bool(standing) and (_character(api) or {}).get("state") != "sitting",
        json.dumps({"row": row(bench), "character": _character(api)})[:400],
    )


def setup(bench):
    bench.start_cluster()
    api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    bench.ensure_gameplay_focus(CLIENT_ID)
    bench.record("config", bench.cluster.handover_config(CONFIG))
    _enter_nearest_cockpit(bench, api)
    found = _poll(
        lambda: (r := row(bench)).get("Carrier") and owner(bench, r["Carrier"]) and r,
        120,
    )
    bench.check(
        "setup: the client sits in its ship, a unit",
        bool(found),
        json.dumps(row(bench)),
    )
    return api, (found or {}).get("Carrier") or 0


def scenario(bench) -> None:
    api, unit = setup(bench)
    if not api or not unit or not stand_up(bench, api, unit):
        return
    time.sleep(10)  # its saves
    node = owner(bench, unit)
    start = session(bench)
    bench.check(
        "setup: the client's session is on the ship's node",
        node_at(bench, start.get("backend")) == node,
        json.dumps({"owner": node, "session": start})[:300],
    )
    snapshot(bench, "before", unit)
    forced_before = len(_lines(bench, "gateway", FORCED))
    asked = time.time()
    bench.record(
        "recycle",
        bench.cluster.nodes_stop(
            "recycle", node, reason="SE-2943: a rotation under a standing player"
        ),
    )

    def drained():
        _try(bench.cluster.actualize_step)
        now, body, here = (
            owner(bench, unit),
            row(bench),
            node_at(bench, session(bench).get("backend")),
        )
        return (
            now
            and now != node
            and body.get("Node") == now
            and not body.get("Transit")
            and here == now
            and now
        )

    receiver = _poll(drained, 600, 1)
    drained_s = round(time.time() - asked, 1)
    closed = _poll(
        lambda: _try(bench.cluster.actualize_step) is not None
        and state_of(bench, node) not in ("Active", None)
        and state_of(bench, node),
        420,
        1,
    )
    # The recycled node leaves; a session left away from its body is force-reconnected after 30 s.
    _poll(
        lambda: _try(bench.cluster.actualize_step) is not None
        and state_of(bench, node) is None,
        300,
        2,
    )
    for _ in range(60):
        _try(bench.cluster.actualize_step)
        time.sleep(1)
    snapshot(bench, "after", unit)
    end, body, character = session(bench), row(bench), _character(api)
    forced = _lines(bench, "gateway", FORCED)[forced_before:]
    lines = _lines(
        bench,
        "gateway",
        rf"client {CLIENT_ID}\b.*(closing node|stays on)|character_follow client={CLIENT_ID}",
    )
    bench.record(
        "rotation",
        {
            "node": node,
            "receiver": receiver,
            "drainedS": drained_s,
            "closed": closed,
            "forced": forced,
            "lines": lines[-20:],
            "unitLines": _lines(bench, "gateway", rf"unit {unit}\b")[-20:],
        },
    )
    bench.check(
        f"the ship and the body left {node} for one node, the session with them",
        bool(receiver),
        json.dumps(
            {
                "owner": owner(bench, unit),
                "row": body,
                "session": end,
                "seconds": drained_s,
            }
        )[:500],
    )
    bench.check(
        "no Force reconnect of the client", not forced, json.dumps(forced)[:500]
    )
    bench.check(
        "the client kept its session",
        end.get("connectedAt") == start.get("connectedAt"),
        json.dumps([start.get("connectedAt"), end.get("connectedAt")]),
    )
    simulating = owner(bench, unit)
    bench.check(
        "the session ends on the node that simulates the ship",
        bool(simulating) and node_at(bench, end.get("backend")) == simulating,
        json.dumps(
            {"owner": simulating, "session": node_at(bench, end.get("backend"))}
        ),
    )
    bench.check(
        "the client still stands on the ship",
        body.get("Carrier") == unit
        and (character or {}).get("state") not in (None, "sitting", "dead"),
        json.dumps({"row": body, "character": character})[:400],
    )
    bench.check(
        "the character row names the ship's node",
        bool(simulating) and body.get("Node") == simulating,
        json.dumps(body),
    )
    bench.check(f"{node} closed", bool(closed), f"state {state_of(bench, node)}")
    bench.exercised(route=f"standing on unit {unit} on {node} -> recycle -> {receiver}")


def main() -> int:
    argparse.ArgumentParser(description=__doc__).parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-rotation-aboard")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def run(bench):
        scenario(bench)

    run.node_control = True
    run.spare_nodes = 1
    outcome = bench_module.run_scenario(
        run,
        "P2-ROTATION-ABOARD",
        "SE-2943: rotation under a standing player",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    for c in outcome.checks:
        print(
            ("PASS " if c.passed else "FAIL ")
            + c.label
            + (f"  [{c.detail[:200]}]" if c.detail else "")
        )
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
