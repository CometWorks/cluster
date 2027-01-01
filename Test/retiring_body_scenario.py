"""SE-3095: a node retires while a logged-off player's body is on it, and that player logs in again.

    python Test/retiring_body_scenario.py --body seat|aboard|beside [--idle] [--removed] [--login SECONDS]

Node control on, WA + node-1 + node-2 and a hot spare, one client. The client is put into a ship of its own node A: seated
(seat), on its deck (aboard) or 15 m beside it (beside), and logs off. --idle: the ship is unloaded for idleness before
A retires. Then A is recycled. --login: the client is launched that long after the recycle;
without it nobody logs in. --removed: the body is removed after the log-off, as a plugin does for a player away for
long: its row ends, and nothing brings the body back (SE-3100). The away check's grace is 3 s here, so that a client
which still loads counts as one that takes longer than the grace. Checks: A closes before the login (within 90 s of the
recycle when nobody logs in), its last unit gone, and the client gets its body back (or the respawn screen, --removed)
without a forced reconnect.
"""

from __future__ import annotations

import argparse
import json
import os
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import _field, wait_until
from ghost_seat_request_scenario import REACH
from rotation_aboard_scenario import (
    CLIENT_ID,
    CONFIG,
    FORCED,
    node_at,
    nodes,
    row,
    session,
    setup,
    stand_up,
    state_of,
)
from scenarios_core import _character, _lines, _unit_of
from scenarios_wa_ops import _poll, _try

# Where on the seat the player aims, one after the other.
HEIGHTS = (-0.3, -0.7, 0.0, -1.0, -0.5, 0.3)


def bodies(bench, character: int) -> dict:
    """The body on the serving nodes, pictures of it left out."""
    found = {}
    for name in (str(_field(n, "node")) for n in nodes(bench)):
        here = (_try(bench.cluster.node, name, "/character-units") or {}).get("bodies")
        mine = [
            b
            for b in here or []
            if b["entity"] == character
            and not (b["ghost"] or b["puppet"] or b["dead"] or b["closing"])
        ]
        if mine:
            found[name] = mine
    return found


def unit_row(bench, unit: int) -> dict:
    return next(
        (
            r
            for r in _try(bench.cluster.get, "/registry/units") or []
            if isinstance(r, dict) and r.get("Unit") == unit
        ),
        {},
    )


def saves(bench) -> list:
    """The Registry's saves of the client's body alone."""
    return [
        s
        for s in bench.cluster.get("/registry/character-units").get("saves") or []
        if str(s.get("Client")) == str(CLIENT_ID)
    ]


def held(bench, node: str) -> dict:
    """What the Registry has on the node, and what the node itself holds."""
    units = [
        r.get("Unit")
        for r in _try(bench.cluster.get, "/registry/units") or []
        if not r.get("Offline")
        and node
        in (
            (r.get("Owner") or {}).get("Node"),
            ((r.get("Grant") or {}).get("Target") or {}).get("Node"),
        )
    ]
    rows = (_try(bench.cluster.get, "/registry/character-units") or {}).get(
        "rows"
    ) or {}
    bodies = (_try(bench.cluster.node, node, "/character-units") or {}).get("bodies")
    return {
        "registryUnits": units,
        "registryRows": {c: r for c, r in rows.items() if r.get("Node") == node},
        "nodeBodies": bodies,
    }


def scenario(bench, body: str, idle: bool, removed: bool, login: float | None) -> None:
    api, own = setup(bench)
    if not api or not own or not stand_up(bench, api, own):
        return
    start = row(bench)
    node, character = start["Node"], start["Character"]
    x, y, z = (bench.living_character(CLIENT_ID) or {})["position"]
    ship = bench.cluster.node(
        node,
        f"/seat-request-test-ship?x={x + 6000}&y={y}&z={z}&owner={start.get('Identity') or 0}",
        "POST",
    )
    unit = wait_until(
        lambda: _unit_of(bench, node, ship["grid"]), 60, "the ship's unit"
    )
    seats = {s["subtype"]: s for s in ship["seats"]}

    def move(dx: float, dy: float, dz: float) -> None:
        px, py, pz = ship["position"]
        bench.cluster.node(
            node,
            f"/teleport?client={CLIENT_ID}&x={px + dx}&y={py + dy}&z={pz + dz}",
            "POST",
        )
        bench.cluster.node(
            node, f"/test-position?entity={character}&relativeTo={character}", "POST"
        )

    # The deck runs along world -X; a free armor block lies between two seats.
    move(-2.5, 1.35, 0)
    block = seats["PassengerSeatLarge"]["block"]
    probe = {
        "target": "fat_block",
        "entityId": block,
        "method": "GetObjectBuilder",
    }
    wait_until(
        lambda: _try(lambda: api.call([probe]).call(0)["xml"]),
        60,
        "the client has the ship",
    )
    if body == "seat":
        # Looks at the seat and presses use, as a player does: a client that a test route seated crashed.
        seat = seats["PassengerSeatLarge"]["position"]
        for height in HEIGHTS * 3:
            # Again each time: a body on its jetpack drifts off.
            move(*(a - b + r for a, b, r in zip(seat, ship["position"], REACH)))
            _try(
                lambda: api.character_look_at(
                    seat[0], seat[1] + height, seat[2], tolerance=1
                )
            )
            _try(api.character_use)
            if _poll(lambda: (_character(api) or {}).get("state") == "sitting", 4):
                break
    elif body == "beside":
        move(-2.5, 1.35, 15)
    carrier = 0 if body == "beside" else unit
    at = _poll(
        lambda: (r := row(bench)).get("Carrier") == carrier
        and r.get("Node") == node
        and r,
        30,
    )
    bench.check(
        f"setup: the body is {body}, its row says so",
        bool(at)
        and unit_row(bench, unit).get("Owner", {}).get("Node") == node
        and ((_character(api) or {}).get("state") == "sitting") == (body == "seat"),
        json.dumps({"row": row(bench), "ship": unit, "state": _character(api)})[:500],
    )
    time.sleep(12)  # the saves with the body
    bench.kill_client(CLIENT_ID)
    _poll(lambda: not session(bench), 60)
    # Placement treats a player who left a moment ago as one who comes back: the body here is an older one.
    bench.cluster.handover_config({"unit.joinHoldSeconds": "15"})
    time.sleep(35)
    stays = row(bench)
    bench.check(
        "setup: the logged-off body stays",
        stays.get("Character") == character
        and stays.get("Carrier") == carrier
        and stays.get("Node") == node,
        json.dumps(stays),
    )
    if removed:
        saved = saves(bench)
        answer = bench.cluster.node(
            node,
            f"/body-test?entity={character}&client={CLIENT_ID}&remove=true",
            "POST",
        )
        time.sleep(15)  # the ship's save without the body
        bench.check(
            "the body is removed while its player is away: its row says so, and the Registry has no save of it",
            bool(row(bench).get("Dead"))
            and not saves(bench)
            and bool(saved) == (body == "beside"),
            json.dumps({"saved": saved, "saves": saves(bench), "row": row(bench)}),
        )
    if idle:
        bench.cluster.handover_config({"unit.idleSeconds": "5"})
        gone = _poll(lambda: unit_row(bench, unit).get("Offline"), 120)
        bench.check("setup: the idle ship is unloaded", bool(gone))
        time.sleep(5)
    bench.record("before", {"held": held(bench, node), "nodes": nodes(bench)})
    asked = time.time()
    since = lambda: round(time.time() - asked, 1)  # noqa: E731
    bench.record("recycle", bench.cluster.nodes_stop("recycle", node, reason="SE-3095"))
    print(
        f"  recycle of {node} at {datetime.now(timezone.utc):%H:%M:%S}, ship {unit}, body {character}",
        flush=True,
    )
    timeline, last = [], None
    closed_at = units_gone = launched = settled = None
    samples = []
    while since() < 480:
        _try(bench.cluster.actualize_step)
        ship_row, now_row, link = unit_row(bench, unit), row(bench), session(bench)
        state = state_of(bench, node)
        seen = {
            "nodeState": state,
            "ship": (
                "offline"
                if ship_row.get("Offline")
                else (ship_row.get("Owner") or {}).get("Node")
            ),
            "row": {
                k: now_row.get(k)
                for k in (
                    "Node",
                    "NodeEpoch",
                    "Carrier",
                    "Character",
                    "Dead",
                    "Transit",
                )
            },
            "session": node_at(bench, link.get("backend")),
            "ready": link.get("worldReady"),
            "forced": len(_lines(bench, "gateway", FORCED)),
        }
        if seen != last:
            timeline.append({"at": since(), **seen})
            print("  " + json.dumps(timeline[-1]), flush=True)
            last = seen
        open_ = state in ("Active", "0")
        if open_:
            here = held(bench, node)
            if units_gone is None and not here["registryUnits"]:
                units_gone = since()
            if len(samples) < 60:
                samples.append({"at": since(), **here})
        elif closed_at is None:
            closed_at = since()
        if login is not None and launched is None and since() >= login:
            bench.launch_client(CLIENT_ID)
            launched = since()
        if launched is not None and settled is None:
            if (
                link.get("worldReady")
                and now_row.get("Node") == seen["session"]
                and bool(now_row.get("Dead")) == removed
            ):
                settled = since()
        # A session away from its body is force-reconnected after 30 s.
        if closed_at is not None and (
            login is None or settled and since() > settled + 45
        ):
            break
        time.sleep(1)
    forced = _lines(bench, "gateway", FORCED)
    lines = _lines(
        bench,
        "gateway",
        rf"Scale: |nit {unit}\b|lient {CLIENT_ID}\b",
    )
    bench.record(
        "retire",
        {
            "body": body,
            "node": node,
            "unitsGoneS": units_gone,
            "closedS": closed_at,
            "launchedS": launched,
            "settledS": settled,
            "forced": forced,
            "timeline": timeline,
            "held": samples,
            "lines": lines[-120:],
        },
    )
    summary = f"units gone {units_gone} s, closed {closed_at} s, launched {launched} s, settled {settled} s, forced {len(forced)}"
    print(
        "  RESULT "
        + body
        + (" idle" if idle else "")
        + (" removed" if removed else "")
        + ": "
        + summary,
        flush=True,
    )
    late = [s for s in samples if units_gone and s["at"] > units_gone + 5]
    if late:
        print("  HELD " + json.dumps(late[0]), flush=True)
    # A login brings the body to another node, which used to end the wait: the node has to close before it.
    limit = login or 90
    bench.check(
        f"{node} closes within {limit:.0f} s",
        closed_at is not None and closed_at < limit,
        summary,
    )
    if login is not None:
        bench.check("no forced reconnect", not forced, json.dumps(forced)[:500])
        end = row(bench)
        bench.check(
            (
                "the client has its body back"
                if not removed
                else "the client is on the respawn screen"
            ),
            (
                bool(end.get("Dead")) and not bodies(bench, character)
                if removed
                else settled is not None
                and end.get("Character") == character
                and not end.get("Dead")
            ),
            json.dumps(end),
        )
    bench.exercised(route=f"{body} logged off on {node} -> recycle", summary=summary)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--body", choices=("seat", "aboard", "beside"), required=True)
    parser.add_argument("--idle", action="store_true")
    # The body is removed after the logoff, as Octahedron does for a player away for long.
    parser.add_argument("--removed", action="store_true")
    parser.add_argument("--login", type=float)
    args = parser.parse_args()
    if args.removed:
        os.environ.setdefault("CLUSTER_SESSION_AWAY_GRACE_SECONDS", "3")
    label = datetime.now(timezone.utc).strftime(
        f"%Y%m%d-%H%M%SZ-retiring-body-{args.body}"
    )
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def run(bench):
        scenario(bench, args.body, args.idle, args.removed, args.login)

    run.node_control = True
    run.spare_nodes = 1
    outcome = bench_module.run_scenario(
        run,
        "P2-RETIRING-BODY",
        f"SE-3095: a node retires with a logged-off body ({args.body})",
        "2",
        results,
    )
    print(json.dumps({"passed": outcome.passed, "error": outcome.error}))
    for c in outcome.checks:
        print(
            ("PASS " if c.passed else "FAIL ")
            + c.label
            + (f"  [{c.detail[:300]}]" if c.detail else "")
        )
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
