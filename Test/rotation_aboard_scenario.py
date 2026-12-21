"""SE-2943: a node recycled under an online player standing on a unit (P2-ROTATION-ABOARD).

    python Test/rotation_aboard_scenario.py --partitions on|off   (Test/'s venv, host.env)

Node control on, WA + node-1 + node-2 and a hot spare, one client. The client stands (not seated) on the fixture's ship,
a unit of its node A. Then A is recycled, as a rotation does. The 0.3.106 smoke deploy (2026-12-20) switched such a
player to the hot spare without the unit or the body: the row stayed on A's Closed epoch, the spare never connected the
player, and the Gateway force-reconnected the client to the main menu. Expected now: the unit flips to the drain's
receiver with the body aboard, the session follows the flip, and A closes.

- ``--partitions on``: the fixture world in partitions, the ship made a unit by ``/registry/units/create``.
- ``--partitions off``: the client sits in the ship, logs off, the cluster stops cleanly and the offline converter
  turns the world into units (as P2-UNITS-ONLY-REGION's setup does); the cluster starts on it with
  ``partitions.enabled`` false, the client joins in its ship and stands up.

Checks: no ``Force reconnect`` of the client and the same session throughout, the session ends on the node that
simulates the ship, the client still stands on the ship and its row names that node, and A closed. Prints a line per
check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import subprocess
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


def tool(bench, arguments: list[str], label: str) -> subprocess.CompletedProcess:
    package = bench_module.HOST.package
    executable = {
        "registry": ["dotnet", str(package / "registry/ClusterRegistry.dll")],
        "world": ["dotnet", str(package / "tools/MagnetarWorld/MagnetarWorld.dll")],
    }[label]
    done = subprocess.run(
        executable + arguments,
        capture_output=True,
        text=True,
        env=bench.cluster._tool_env(),
        timeout=1800,
    )
    step = arguments[1] if arguments[0] == "--convert-units" else arguments[0]
    bench.record(
        f"convert-{label}-{step}.log",
        f"$ {' '.join(executable + arguments)}\nexit {done.returncode}\n{done.stdout}{done.stderr}",
    )
    return done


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


def setup_on(bench):
    bench.start_cluster()
    api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    bench.ensure_gameplay_focus(CLIENT_ID)
    bench.record("config", bench.cluster.handover_config(CONFIG))
    node = wait_until(
        lambda: node_at(bench, session(bench).get("backend")), 60, "the client's node"
    )
    cockpit = _enter_nearest_cockpit(bench, api)
    unit = cockpit["gridId"]
    bench.cluster.post(f"/registry/units/create?unit={unit}&node={node}")
    wait_until(lambda: owner(bench, unit) == node, 60, f"the ship is a unit of {node}")
    _poll(lambda: row(bench).get("Carrier") == unit, 30)
    return api, unit


def setup_off(bench):
    bench.start_cluster()
    api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    bench.ensure_gameplay_focus(CLIENT_ID)
    _enter_nearest_cockpit(bench, api)
    time.sleep(15)  # the body's report reaches the Registry
    bench.kill_client(CLIENT_ID)
    time.sleep(10)
    if not bench.check(
        "setup: the partition cluster stops cleanly", bench.cluster.stop(grace=240)
    ):
        return None, 0
    registry = bench.cluster.config.root / "gateway-registry"
    work = bench.run_root.parent / f"{bench.run_root.name}-convert"
    subprocess.run(["rm", "-rf", str(work)], check=False)
    work.mkdir(parents=True)
    plan = work / "plan.json"
    for arguments, label in (
        (["--convert-units", "plan", str(registry), str(plan)], "registry"),
        (["to-units", str(plan), str(work / "out")], "world"),
        (["--convert-units", "apply", str(registry), str(work / "out")], "registry"),
    ):
        done = tool(bench, arguments, label)
        if not bench.check(
            f"setup: {label} {arguments[0]} {arguments[1]}",
            done.returncode == 0,
            (done.stdout + done.stderr).strip()[-400:],
        ):
            return None, 0
    counts = json.loads((work / "out/result.json").read_text())["counts"]
    bench.record("convert-counts", counts)
    bench.check(
        "setup: the converter seated the client in its ship",
        counts.get("charactersSeated", 0) >= 1,
        json.dumps(counts),
    )
    subprocess.run(["rm", "-rf", str(work)], check=False)
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    bench.record(
        "config",
        bench.cluster.handover_config({**CONFIG, "partitions.enabled": "false"}),
    )
    api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    bench.ensure_gameplay_focus(CLIENT_ID)
    found = _poll(
        lambda: (r := row(bench)).get("Carrier") and owner(bench, r["Carrier"]) and r,
        120,
    )
    bench.check(
        "setup: the client joined in its ship, a unit",
        bool(found),
        json.dumps(row(bench)),
    )
    return api, (found or {}).get("Carrier") or 0


def scenario(bench, partitions: str) -> None:
    api, unit = (setup_on if partitions == "on" else setup_off)(bench)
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
    place = (_character(api) or {}).get("position")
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
    after = (character or {}).get("position")
    moved = (
        sum((a - b) ** 2 for a, b in zip(place, after)) ** 0.5
        if place and after
        else None
    )
    # SE-2947: the body is handed over as it was at T. Live, it fell through the ghost's floor until the release (ai1,
    # North Station on the Moon: 15 m, 45 m on 0.3.108). This ship floats in space, so it measures the handover only.
    bench.check(
        "the client stands where it stood before the rotation (within 3 m)",
        moved is not None and moved < 3,
        f"{moved} m",
    )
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
    bench.exercised(
        route=f"standing on unit {unit} on {node} -> recycle -> {receiver}",
        partitions=partitions,
    )


def scenario_offline(bench) -> None:
    """SE-2947 (0.3.108 managed rotation on ai1): the Gateway tried 166 times in 3.5 min to send the bodies of offline
    players off the retiring node, each answered "409 no living body of this client here": the rows named the node, the
    bodies lived only in the Registry's saves. An offline player's body alone moves as its saved data now. Here the
    client logs off alone in space, its node's live copy is closed (the stale row of ai1), and the node is recycled.
    """
    api, unit = setup_off(bench)
    if not api or not unit or not stand_up(bench, api, unit):
        return
    node = owner(bench, unit)
    character = row(bench).get("Character")
    bench.cluster.node(
        node,
        f"/test-position?entity={character}&relativeTo={character}&x=2000",
        "POST",
    )
    alone = _poll(lambda: row(bench).get("Carrier") == 0, 30)
    bench.check(
        "offline: the client floats alone 2 km off the ship",
        bool(alone),
        json.dumps(row(bench)),
    )
    time.sleep(8)  # a save of the body alone (unit.saveSeconds)
    place = (_character(api) or {}).get("position")
    bench.kill_client(CLIENT_ID)
    _poll(lambda: not session(bench), 60)
    time.sleep(8)  # the save at the logoff
    saved = any(
        str(s.get("Client")) == str(CLIENT_ID)
        for s in (_try(bench.cluster.get, "/registry/character-units") or {}).get(
            "saves"
        )
        or []
    )
    bench.check("offline: the Registry holds a save of the body alone", saved)
    closed_copy = _try(
        bench.cluster.node,
        node,
        f"/character-close?client={CLIENT_ID}&character={character}&reason=retire",
        "POST",
    )
    bench.check(
        f"offline: {node}'s live copy closed, its row stays (the stale row of ai1)",
        (closed_copy or {}).get("closed") is True and row(bench).get("Node") == node,
        json.dumps({"close": closed_copy, "row": row(bench)})[:300],
    )
    sends = rf"Character of client {CLIENT_ID}: sending its body alone"
    refused = rf"send of client {CLIENT_ID} .*no living body"
    sends_before = len(_lines(bench, "gateway", sends))
    asked = time.time()
    bench.record(
        "recycle",
        bench.cluster.nodes_stop(
            "recycle", node, reason="SE-2947: a rotation under an offline player"
        ),
    )

    def moved():
        _try(bench.cluster.actualize_step)
        now = row(bench)
        return (
            now.get("Node") not in (None, node)
            and now.get("Character") == character
            and not now.get("Dead")
            and now
        )

    landed = _poll(moved, 180, 1)
    moved_s = round(time.time() - asked, 1)
    closed = _poll(
        lambda: _try(bench.cluster.actualize_step) is not None
        and state_of(bench, node) not in ("Active", None)
        and state_of(bench, node),
        420,
        1,
    )
    lines = _lines(bench, "gateway", rf"client {CLIENT_ID}\b.*(body|saved)")[-20:]
    bench.record("rotation", {"node": node, "movedS": moved_s, "lines": lines})
    bench.check(
        f"offline: the body left {node} as its saved data",
        bool(landed) and bool(_lines(bench, "gateway", r"moving its saved body alone")),
        json.dumps({"row": row(bench), "seconds": moved_s, "lines": lines})[:600],
    )
    tries = len(_lines(bench, "gateway", sends)) - sends_before
    bench.check(
        "offline: no retry storm of live sends (at most one, no repeated 409)",
        tries <= 1 and len(_lines(bench, "gateway", refused)) <= 1,
        f"{tries} sends, {len(_lines(bench, 'gateway', refused))} refused",
    )
    bench.check(
        f"offline: {node} closed", bool(closed), f"state {state_of(bench, node)}"
    )
    api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    back = _character(api) or {}
    after = back.get("position")
    gap = (
        sum((a - b) ** 2 for a, b in zip(place, after)) ** 0.5
        if place and after
        else None
    )
    bench.check(
        "offline: the client came back with the same body where it logged off",
        row(bench).get("Character") == character and gap is not None and gap < 10,
        json.dumps({"row": row(bench), "gapM": gap})[:400],
    )
    bench.exercised(
        route=f"offline alone on {node} -> recycle -> {(landed or {}).get('Node')}",
        partitions="off",
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--partitions", choices=("on", "off"), default="on")
    # offline (SE-2947): an offline player's body alone on the recycled node; implies --partitions off.
    parser.add_argument("--player", choices=("standing", "offline"), default="standing")
    args = parser.parse_args()
    if args.player == "offline":
        args.partitions = "off"
    label = datetime.now(timezone.utc).strftime(
        f"%Y%m%d-%H%M%SZ-rotation-aboard-{args.partitions}-{args.player}"
    )
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def run(bench):
        if args.player == "offline":
            scenario_offline(bench)
        else:
            scenario(bench, args.partitions)

    run.node_control = True
    run.spare_nodes = 1
    outcome = bench_module.run_scenario(
        run,
        "P2-ROTATION-ABOARD",
        f"SE-2943: rotation under a standing player, partitions {args.partitions}",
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
