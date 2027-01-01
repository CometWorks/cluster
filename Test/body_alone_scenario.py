"""SE-3398: a player floats near a large ship when their node is recycled, and goes to an empty spare without a ship.

    python Test/body_alone_scenario.py [--blocks 10000] [--controllers 12] [--antennas 20] [--stations 6]
        [--late]   (Test/'s venv, host.env)

Node control on, WA + node-1 + node-2 and a hot spare, one client. The client leaves the fixture's ship and floats 150 m
from it. A large ship with broadcast controllers and antennas and some stations stand around it on the same node A. Then A
is recycled. On live (0.4.53) the spare had nothing of what was around such a player: 20 of 21 grids stood still on the
player's screen for up to 25 s, and the spare froze for 8 s when it built the largest from scratch in one frame.

Checks: the body goes alone, every grid of the view is taken over (none lost), none stands still for over 3 s, the spare
builds no shadow at once, and each controller knows all antennas. Prints how long the spare took for the large ship.

--late: the spare builds 1 ms a frame and a shadow waits 2 s (flip.readyWaitSeconds), less than the large ship takes. The
builds then have to be hurried, not started again. The time the grids stand still isn't checked, since the body waits no
longer than that either.
"""

from __future__ import annotations

import argparse
import json
import re
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from rotation_aboard_scenario import (
    CLIENT_ID,
    CONFIG,
    FORCED,
    owner,
    row,
    setup,
    stand_up,
    state_of,
)
from scenarios_core import _lines
from scenarios_wa_ops import _poll, _try


def numbers(line: str) -> dict[str, float]:
    return {k: float(v) for k, v in re.findall(r"(\w+)=([\d.]+)", line)}


def _once(lines: list[str]) -> list[str]:
    """A node writes each line to its own log and to the game's, with another prefix."""
    return list(
        {line.split("[ClusterPlugin]")[-1].strip(): line for line in lines}.values()
    )


def scenario(bench, args) -> None:
    api, ship = setup(bench)
    if not api or not ship or not stand_up(bench, api, ship):
        return
    # The grids stay where the player is, so nothing is unloaded or moved for another reason.
    node = owner(bench, ship)
    body = row(bench)
    x, y, z = (bench.living_character(CLIENT_ID) or {})["position"]
    here = (x + 150.0, y + 150.0, z)
    bench.cluster.node(
        node,
        f"/test-position?entity={body['Character']}&relativeTo={body['Character']}&x=150&y=150&z=0",
        "POST",
    )
    large = bench.cluster.node(
        node,
        f"/antenna-ship-spawn?x={here[0] + 100}&y={here[1] + 60}&z={here[2]}&blocks={args.blocks}"
        f"&controllers={args.controllers}&antennas={args.antennas}",
        "POST",
    )
    bench.record("large", large)
    print("LARGE", json.dumps(large))
    grids = [large["grid"]]
    for i in range(args.stations):
        grids.append(
            bench.cluster.node(
                node,
                f"/shadow-test-spawn?x={here[0] - 150 - 60 * i}&y={here[1]}&z={here[2] + 80}"
                f"&owner=0&pb=0&name=se3398-{i}",
                "POST",
            )["grid"]
        )
    for grid in grids:
        if not _poll(lambda: owner(bench, grid) == node, 30):
            bench.cluster.post(f"/registry/units/create?unit={grid}&node={node}")
        wait_until(
            lambda: owner(bench, grid) == node, 60, f"{grid} is a unit of {node}"
        )
    alone = _poll(
        lambda: row(bench).get("Carrier") == 0 and row(bench).get("Node") == node, 30
    )
    bench.check(
        "setup: the client's body floats alone", bool(alone), json.dumps(row(bench))
    )
    time.sleep(20)  # the client has loaded what is around it, and the units are saved
    settings = {"flip.auto": "true"}
    if args.late:
        settings |= {"ghost.buildMs": "1", "flip.readyWaitSeconds": "2"}
    bench.record("settings", bench.cluster.handover_config(settings))
    time.sleep(3)
    asked = time.monotonic()
    bench.record(
        "recycle",
        bench.cluster.nodes_stop(
            "recycle", node, reason="SE-3398: a player floats near"
        ),
    )

    def moved():
        _try(bench.cluster.actualize_step)
        now = row(bench)
        return now.get("Node") not in (None, node) and not now.get("Transit") and now

    landed = _poll(moved, 180, 0.5) or {}
    moved_s = time.monotonic() - asked
    receiver = landed.get("Node")
    if not bench.check(
        "the body reached another node", bool(receiver), json.dumps(row(bench))
    ):
        return
    done = _poll(
        lambda: _lines(bench, receiver, rf"kept_view_done client={CLIENT_ID} "), 90, 1
    )
    _poll(
        lambda: _try(bench.cluster.actualize_step) is not None
        and state_of(bench, node) not in ("Active", "0", None),
        240,
        1,
    )
    sent = _lines(bench, "gateway", rf"client {CLIENT_ID}: sending its body alone")
    view = numbers(done[-1]) if done else {}
    built = _once(_lines(bench, receiver, rf"built grid={large['grid']} "))
    at_once = _once(_lines(bench, receiver, "they are built at once"))
    hurried = _once(_lines(bench, receiver, "their builds are hurried"))
    hitches = [
        numbers(line).get("ms", 0) for line in _lines(bench, receiver, r"\] hitch ms=")
    ]
    result = {
        "movedS": round(moved_s, 1),
        "view": view,
        "large": [numbers(line) for line in built],
        "atOnce": len(at_once),
        "hurried": len(hurried),
        "longestHitchMs": max(hitches, default=0),
        "waited": _lines(bench, "gateway", rf"client {CLIENT_ID}: waited"),
    }
    bench.record("result", result)
    print("BODY-ALONE", json.dumps(result))
    bench.check("the body was sent alone", bool(sent), "; ".join(sent)[:300])
    bench.check(
        "no grid of the view is lost",
        bool(done) and view.get("lost") == 0 and view.get("grids", 0) > args.stations,
        done[-1][-300:] if done else "no kept_view_done",
    )
    if not args.late:
        bench.check(
            "no grid stands still for over 3 s",
            bool(done) and view.get("longestWaitMs", 1e9) <= 3000,
            f"{view.get('longestWaitMs')} ms",
        )
    bench.check("no shadow is built at once", not at_once, "; ".join(at_once)[:300])
    if args.late:
        bench.check("the builds were hurried", bool(hurried), "; ".join(hurried)[:300])
    where = _poll(lambda: owner(bench, large["grid"]) not in (None, node), 60)
    now = owner(bench, large["grid"])
    found = (
        _try(bench.cluster.node, now, f"/antenna-ship-state?grid={large['grid']}") or {}
    ).get("found")
    bench.check(
        "each controller of the large ship knows all antennas on its new node",
        bool(where) and found == [args.antennas] * args.controllers,
        f"{now}: {found}",
    )
    forced = _lines(bench, "gateway", FORCED)
    bench.check("no forced reconnect", not forced, "; ".join(forced)[:300])
    # Last: after them the node no longer hands over the units it has.
    for section in ("sliced-build", "keep-view"):
        tested = _try(bench.cluster.node, "node-2", f"/self-test?section={section}")
        bench.check(
            f"self-test {section}",
            (tested or {}).get("ok") is True,
            json.dumps(tested)[:400],
        )
    bench.exercised(route=f"body alone {node} -> {receiver}", moved=round(moved_s, 1))


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--blocks", type=int, default=10000)
    parser.add_argument("--controllers", type=int, default=12)
    parser.add_argument("--antennas", type=int, default=20)
    parser.add_argument("--stations", type=int, default=6)
    parser.add_argument("--late", action="store_true")
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime(
        f"%Y%m%d-%H%M%SZ-body-alone{'-late' if args.late else ''}"
    )
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def run(bench):
        scenario(bench, args)

    run.node_control = True
    run.spare_nodes = 1
    outcome = bench_module.run_scenario(
        run,
        "P2-BODY-ALONE",
        "SE-3398: a body alone goes to an empty spare",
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
            + (f"  [{c.detail[:300]}]" if c.detail else "")
        )
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
