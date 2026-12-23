"""SE-2943: the second rotation of a node whose first one ran out of patience (P2-ROTATION-AGAIN).

    python Test/rotation_again_scenario.py   (Test/'s venv, host.env)

The Gateway counts how long a retiring node waits for its units and bodies (UnitDrainPatience, 5 min) per node name. Up
to 0.4.38 the start of that wait stayed after a node had closed because its patience ran out. The node came back under
the same name, and its next rotation closed it at once: 2026-12-23, 61 units and two players, both sent to the menu.

WA + node-1 + node-2 and a hot spare, node control on.

1. Player A logs off seated in a ship on node X, far from everything, and the ship unloads. A's row still names X, and
   nothing drains such a body. X is recycled and closes when its patience is over.
2. The other nodes are recycled until X is back, first as the hot spare, then serving. Player B sits in a ship; the ship and
   ten more units are pinned to X, then the pins are lifted.
3. X is recycled again. It has to hand over the units and B's session before it closes.

``ROTATION_AGAIN_PATIENCE`` names the patience of a test-only build in seconds (default 300, the production value; it is
no setting of the cluster). Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import json
import os
import time
from datetime import datetime, timezone

import bench as bench_module
from character_units_scenario import make_unit
from cluster import _field
from rotation_aboard_scenario import CONFIG, node_at, nodes, owner, row, session, state_of
from scenarios_core import CLIENT_ID, _character, _lines
from scenarios_wa_ops import _poll, _require, _try

PATIENCE_SECONDS = int(os.environ.get("ROTATION_AGAIN_PATIENCE", "300"))
UNITS = 10
B = CLIENT_ID
A = CLIENT_ID + 1
FORCED = rf"Force reconnect client {B}:"


def step(bench) -> None:
    _try(bench.cluster.actualize_step)


def unit_rows(bench) -> list[dict]:
    rows = _try(bench.cluster.get, "/registry/units")
    return [r for r in rows if isinstance(r, dict)] if isinstance(rows, list) else []


def owned(bench, node: str) -> list[int]:
    return [
        r["Unit"] for r in unit_rows(bench) if not r.get("Offline") and (r.get("Owner") or {}).get("Node") == node
    ]


def serves(r: dict, spare: bool) -> bool:
    return (
        str(_field(r, "node")).startswith("node-")
        and str(_field(r, "state")) in ("Active", "0")
        and bool(_field(r, "spare")) == spare
        and bool(_field(r, "serving"))
    )


def serving(bench, node: str, spare: bool) -> bool:
    step(bench)
    return any(_field(r, "node") == node and serves(r, spare) for r in nodes(bench))


def spare_ready(bench) -> str | None:
    step(bench)
    return next((str(_field(r, "node")) for r in nodes(bench) if serves(r, True)), None)


def recycle(bench, node: str, why: str) -> float:
    """Recycles the node and returns when the Gateway began to drain it (time.monotonic)."""
    pattern = rf"Node control: {node} @.* drains \(recycle"
    before = len(_lines(bench, "gateway", pattern))
    bench.record(f"recycle {why}", bench.cluster.nodes_stop("recycle", node, reason=f"SE-2943: {why}"))
    drains = _poll(lambda: len(_lines(bench, "gateway", pattern)) > before, 60, 0.1)
    _require(bench, f"SETUP: {node} retires ({why})", drains is not None)
    return time.monotonic()


def until_closed(bench, node: str, began: float, seconds: float, interval: float) -> dict:
    """Follows the retiring node until it is no longer active. The last sample before that tells what it still had."""
    last: dict = {}
    while time.monotonic() - began < seconds:
        state = state_of(bench, node)
        if state not in ("Active", "0"):
            return {"closedAfterS": round(time.monotonic() - began, 1), "state": state, **last}
        last = {"units": owned(bench, node), "session": node_at(bench, session(bench).get("backend"))}
        step(bench)
        time.sleep(interval)
    return {"closedAfterS": None, **last}


def seated_ship(bench, client: int, at) -> tuple[str, int]:
    """A ship with cockpits at the place, a unit of the client's node, the client seated in it."""
    here = _poll(lambda: row(bench, client).get("Node"), 60, 1)
    _require(bench, f"SETUP: client {client} has a body on a node", bool(here))
    ship = bench.cluster.node(
        here,
        f"/seat-request-test-ship?x={at[0]}&y={at[1]}&z={at[2]}&owner={row(bench, client).get('Identity') or 0}&static=false",
        "POST",
    )
    make_unit(bench, ship["grid"], here)
    body = row(bench, client)["Character"]
    bench.cluster.node(here, f"/test-position?entity={body}&relativeTo={ship['grid']}&x=0&y=8&z=0", "POST")
    time.sleep(3)
    seat = next(s for s in ship["seats"] if "Cockpit" in s["subtype"])
    bench.cluster.node(here, f"/pilot-test-seat?client={client}&block={seat['block']}", "POST")
    aboard = _poll(lambda: row(bench, client).get("Carrier") == ship["grid"] and not row(bench, client).get("Transit"), 60, 1)
    _require(
        bench,
        f"SETUP: client {client} sits in a ship on {here}, its row names the ship",
        bool(aboard) and (_try(_character, bench.apis[client]) or {}).get("state") == "sitting",
        json.dumps(row(bench, client))[:300],
    )
    return here, ship["grid"]


def scenario(bench) -> None:
    bench.start_cluster()
    # Placement loads the ship of a player who logged off less than unit.joinHoldSeconds (300 s) ago on another node, and
    # A's body goes with it. On live such a player is long gone.
    bench.record("config", bench.cluster.handover_config({**CONFIG, "unit.joinHoldSeconds": "5"}))

    # 1. The first rotation of X runs out of patience: A's body is aboard an unloaded ship and its row names X.
    bench.start_client(A, remote_port=24159)
    bench.wait_spawned(A)
    x_node, away = seated_ship(bench, A, (0, 0, 60000))
    time.sleep(8)  # a save of the ship with A aboard
    bench.kill_client(A)
    _poll(lambda: not session(bench, A), 60, 1)
    time.sleep(12)
    bench.cluster.post(f"/registry/units/unload?unit={away}")
    offline = _poll(
        lambda: next((r for r in unit_rows(bench) if r["Unit"] == away), {}).get("Offline"), 60, 1
    )
    _require(
        bench,
        f"SETUP: A's ship is unloaded, and the row of A's living body names {x_node}",
        bool(offline) and row(bench, A).get("Node") == x_node and not row(bench, A).get("Dead"),
        json.dumps(row(bench, A))[:300],
    )
    began = recycle(bench, x_node, "first rotation")
    first = until_closed(bench, x_node, began, PATIENCE_SECONDS + 60, 0.5)
    bench.record("first", {**first, "row": row(bench, A)})
    _require(
        bench,
        f"SETUP: the first rotation of {x_node} closed it only when its patience of {PATIENCE_SECONDS} s ran out",
        (first["closedAfterS"] or 0) >= PATIENCE_SECONDS - 3,
        json.dumps(first)[:300],
    )

    bench.cluster.handover_config({"unit.joinHoldSeconds": "300"})

    # 2. X comes back, serves again, and gets B with its ship and ten more units.
    # A new hot spare takes the first free name. X's is free again now, so X comes back as the spare of a later rotation
    # and serves after one more.
    for turn in range(4):
        spare = _poll(lambda: spare_ready(bench), 300, 1)
        _require(bench, f"SETUP: a hot spare is ready ({turn})", bool(spare))
        old = next(str(_field(r, "node")) for r in nodes(bench) if serves(r, False) and _field(r, "node") != x_node)
        if spare == x_node:
            bench.launch_client(B)
        recycle(bench, old, f"{old}, so that {x_node} comes back")
        gone = _poll(lambda: step(bench) or state_of(bench, old) not in ("Active", "0"), 120, 1)
        _require(bench, f"SETUP: {old} closed", bool(gone))
        if spare == x_node:
            break
    _require(bench, f"SETUP: {x_node} serves again", serving(bench, x_node, False))
    bench.attach_api(B)
    bench.wait_spawned(B)
    place = (bench.living_character(B) or {})["position"]
    here, ship = seated_ship(bench, B, (place[0] + 200, place[1] + 100, place[2]))
    everything = {ship}
    for i in range(UNITS):
        at = (place[0] + 400 + 150 * (i % 5), place[1] + 200 * (i // 5), place[2])
        grid = bench.cluster.node(here, f"/shadow-test-spawn?x={at[0]}&y={at[1]}&z={at[2]}&owner=0", "POST")["grid"]
        make_unit(bench, grid, here)
        everything.add(grid)
    for unit in everything:
        bench.cluster.post(f"/registry/units/pin?unit={unit}&node={x_node}")

    def arrived() -> bool:
        step(bench)
        body = row(bench)
        return (
            everything <= set(owned(bench, x_node))
            and body.get("Node") == x_node
            and not body.get("Transit")
            and node_at(bench, session(bench).get("backend")) == x_node
        )

    there = _poll(arrived, 180, 1)
    for unit in everything:
        bench.cluster.post(f"/registry/units/pin?unit={unit}&node=")
    _require(
        bench,
        f"SETUP: B, seated in its ship, and {UNITS} more units are on {x_node}",
        bool(there),
        json.dumps({"units": len(everything & set(owned(bench, x_node))), "row": row(bench)})[:400],
    )
    time.sleep(12)  # past the settle time of a new session, in which the Gateway moves none
    _require(
        bench, "SETUP: they are still there and a hot spare waits", arrived() and _poll(
            lambda: spare_ready(bench), 300, 1) is not None
    )
    before, forced = session(bench), len(_lines(bench, "gateway", FORCED))

    # 3. The second rotation of X.
    began = recycle(bench, x_node, "second rotation")
    second = until_closed(bench, x_node, began, PATIENCE_SECONDS + 60, 0.2)
    bench.record("second", second)
    print(f"  second rotation: {json.dumps({**second, 'units': len(second.get('units') or [])})}")
    # A session cut off or left away from its body shows within a minute.
    end = time.monotonic() + 60
    while time.monotonic() < end:
        step(bench)
        time.sleep(1)
    after, character = session(bench), _try(_character, bench.apis[B]) or {}
    cut = _lines(bench, "gateway", FORCED)[forced:]
    bench.record(
        "gateway-lines",
        _lines(bench, "gateway", rf"retiring node {x_node}\b|client {B}\b|Node control: {x_node}")[-60:],
    )
    bench.check(
        f"the second rotation closed {x_node} only once its units and B had left",
        second["closedAfterS"] is not None and not second.get("units") and second.get("session") != x_node,
        json.dumps({**second, "units": len(second.get("units") or [])}),
    )
    bench.check("no Force reconnect of B", not cut, json.dumps(cut)[:400])
    bench.check(
        "B kept its session",
        bool(after.get("connectedAt")) and after.get("connectedAt") == before.get("connectedAt"),
        json.dumps([before.get("connectedAt"), after.get("connectedAt")]),
    )
    bench.check(
        "B still sits in its ship",
        character.get("state") == "sitting" and row(bench).get("Carrier") == ship,
        json.dumps({"state": character.get("state"), "row": row(bench)})[:400],
    )
    lost = [u for u in everything if owner(bench, u) in (None, x_node)]
    bench.check(
        f"all {len(everything)} units are loaded on another node", not lost, f"{len(lost)} are not"
    )
    bench.exercised(route=f"{x_node} out of patience -> hot spare -> serves B and {len(everything)} units -> recycled again")


def main() -> int:
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-rotation-again")
    results.mkdir(parents=True, exist_ok=True)
    scenario.node_control = True
    scenario.spare_nodes = 1
    outcome = bench_module.run_scenario(
        scenario, "P2-ROTATION-AGAIN", "SE-2943: the second rotation after one that ran out of patience", "2", results
    )
    print(json.dumps({"passed": outcome.passed, "error": outcome.error, "results": str(results)}))
    print(f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed")
    for c in outcome.checks:
        print(("PASS " if c.passed else "FAIL ") + c.label + (f"  [{c.detail[:200]}]" if c.detail else ""))
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
