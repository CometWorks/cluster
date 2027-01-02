"""SE-3497: another player's client sees a pilot sit down and get up, every time.

    python Test/seat_seen_scenario.py [--rounds 20] [--arms one,arrived,loading,split,soak]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, two stock clients. A boards and leaves a ship over and over, B watches from its station.

one       ship and B on node-1 from the start: what the game does without a node change
arrived   the ship comes from node-1 to node-2 with A aboard, node-2 takes over the ghost B already has, and A gets up
          and sits down again there
loading   node-2 takes the ghost over while B still waits for it, then A gets up and sits down. With --hitch B's game
          stands still over and over, so that the ship and its pilot reach B in the same frame. It starts with A and the ship on
          node-1, so not after arrived
split     A's seat splits off the ship on node-2, so B has that piece without ever having been sent it. The piece goes to
          node-1 and back with A aboard, and A gets up and sits down after each
soak      --minutes of boarding, leaving, node changes and ghosts sent again, in random order

After each step B's own copy of the seat must have A's body in it, and no body of A may stand beside the ship. B's client
runs KeepViewProbe, which writes each message about a seat and each body that comes and goes (Source/Seats.cs).
"""

from __future__ import annotations

import argparse
import contextlib
import json
import os
import random
import signal
import sys
import threading
import time
from datetime import datetime, timezone
from pathlib import Path

import bench as bench_module
import ghost_pilot_scenario as pilots
from ghost_pilot_scenario import A, B, N1, N2, node, on_client
from keep_view_scenario import PROBE, Probe
from scenarios_core import _character_rows, _move_unit, _unit_of
from scenarios_planet import _poll, _try

ARGS = argparse.Namespace()
CONFIG_HOME = "home/.config/SpaceEngineers"


def start_b(bench, client, port, **_):
    """ghost_pilot_scenario's second client, with the probe in it."""
    plugins = (PROBE,)
    if ARGS.delay:
        folder = bench.run_root / f"client-{client}" / CONFIG_HOME
        folder.mkdir(parents=True, exist_ok=True)
        (folder / "DevTools.cfg").write_text(
            '<?xml version="1.0"?><PluginConfig><EmulateNetwork>true</EmulateNetwork>'
            f"<SendLatencyMs>{ARGS.delay}</SendLatencyMs><SendJitterMs>{ARGS.jitter}</SendJitterMs>"
            f"<ReceiveLatencyMs>{ARGS.delay}</ReceiveLatencyMs><ReceiveJitterMs>{ARGS.jitter}</ReceiveJitterMs>"
            "</PluginConfig>"
        )
        plugins += (Path(os.environ["SE_DEV_TOOLS"]) / "DevTools.xml",)
    return bench.start_client(
        client, port, render=False, dev_plugins=(*plugins, *ARGS.plugin)
    )


def board(rig, name: str, block: int, wait: float) -> dict:
    """A sits down, then gets up; what B's client has after each."""
    begin = time.time() * 1000
    node(rig.bench, name, f"/pilot-test-seat?client={A}&block={block}", "POST")
    body = rig.row(name, block)["pilot"]
    seated = _poll(
        lambda: (_try(lambda: on_client(rig.api_b, block)) or {}).get("entity") == body,
        wait,
        interval=0.1,
    )
    outside = [f["entityId"] for f in rig.on_foot()]
    sat = time.time() * 1000
    time.sleep(0.5)
    node(rig.bench, name, f"/pilot-test-leave?block={block}", "POST")
    empty = _poll(
        lambda: _try(lambda: not on_client(rig.api_b, block)), wait, interval=0.1
    )
    _poll(lambda: [f["entityId"] for f in rig.on_foot()] == [body], wait, interval=0.1)
    standing = [f["entityId"] for f in rig.on_foot()]
    return {
        "t": round(begin),
        "seatedMs": round(sat - begin) if seated else None,
        "outsideWhileSeated": outside,
        "left": bool(empty),
        "standing": standing,
        "ok": bool(seated and not outside and empty and standing == [body]),
    }


def rounds(rig, name: str, label: str) -> None:
    block = rig.seat("LargeBlockCockpitSeat")["block"]
    rows = []
    for number in range(ARGS.rounds):
        rows.append(board(rig, name, block, 4))
        print(f"  {label} {number}: {json.dumps(rows[-1])}", flush=True)
        time.sleep(0.5)
    faults = [r for r in rows if not r["ok"]]
    rig.bench.record(f"{label}-rounds", rows)
    print(f"SEATS {label}: {len(faults)} of {len(rows)} wrong", flush=True)
    rig.check(
        f"{label}: B sees A sit down and get up in all {len(rows)} rounds",
        not faults,
        faults[:3],
    )


def seen(rig, name: str, block: int, seated: bool, wait: float) -> dict | None:
    """None when B has A where A is: in the seat with nobody beside the ship, or on foot once. B is on node-2, so a seat
    on node-1 has a puppet in it there."""
    body = rig.character()

    def look():
        pilot = _try(lambda: on_client(rig.api_b, block))
        outside = [f["entityId"] for f in rig.on_foot()]
        here = rig.row(N2, block).get("pilot") or 0
        right = (
            pilot and pilot["entity"] == here != 0 and not outside
            if seated
            else pilot == {} and len(outside) == 1
        )
        return right, {"pilot": pilot, "outside": outside, "node-2": here, "body": body}

    last: dict = {}

    def fine():
        right, now = look()
        last.update(now)
        return right

    return None if _poll(fine, wait, interval=0.15) else last


def soak(rig, block: int) -> None:
    """B stays on node-2. The ship goes back and forth with A aboard, A gets up and sits down on either node, and the
    ghost is built again at times; in a random order."""
    bench, dice = rig.bench, random.Random(ARGS.seed)
    if rig.station_node() != N2:
        rig.move_station(N2)
    owner = next(n for n in (N1, N2) if not rig.seats(n).get("ghost"))
    grid, seated = rig.ship["grid"], False
    counts: dict[str, list[int]] = {}
    faults = []
    began = time.monotonic()
    while time.monotonic() - began < ARGS.minutes * 60:
        step = dice.choice(("seat", "seat", "seat", "seat", "move", "rebuild", "fresh"))
        if step in ("move", "fresh") and not seated:
            step = "seat"
        if step == "seat":
            path = (
                f"/pilot-test-leave?block={block}"
                if seated
                else f"/pilot-test-seat?client={A}&block={block}"
            )
            step = ("leave" if seated else "board") + f" on {owner}"
            node(bench, owner, path, "POST")
            seated = not seated
        elif step == "move":
            target = N1 if owner == N2 else N2
            _move_unit(bench, _unit_of(bench, owner, grid), target)
            owner, step = target, f"move to {target}"
        elif step == "fresh" and owner == N1:
            # Live: node-2 takes the ship over seconds after its ghost came, maybe before B has loaded it.
            node(bench, N2, f"/ghost-watch?source={N1}&grid={grid}&detail=full", "POST")
            time.sleep(dice.choice((0, 0.3, 1)))
            _move_unit(bench, _unit_of(bench, N1, grid), N2)
            owner = N2
        elif step == "rebuild" and owner == N1:
            node(bench, N2, f"/ghost-watch?source={N1}&grid={grid}&detail=full", "POST")
        else:
            continue
        fault = seen(rig, owner, block, seated, 6)
        row = counts.setdefault(step, [0, 0])
        row[0] += 1
        if fault:
            row[1] += 1
            faults.append({"t": round(time.time() * 1000), "step": step, **fault})
            print(f"  soak fault: {json.dumps(faults[-1])}", flush=True)
        time.sleep(dice.choice((0, 0.1, 0.5, 2)))
    bench.record("soak", {"counts": counts, "faults": faults})
    print(f"SEATS soak: {json.dumps(counts)}", flush=True)
    rig.check("soak: B sees A where A is after every step", not faults, faults[:3])


@contextlib.contextmanager
def hitches(bench):
    """B's game stands still --hitch ms at a time, over and over, as at a garbage collection or a large ship coming in:
    what arrives meanwhile is read in one frame."""
    done, process = threading.Event(), bench.clients[B].process

    def work():
        while not done.wait(ARGS.hitch / 1000):
            os.killpg(process.pid, signal.SIGSTOP)
            time.sleep(ARGS.hitch / 1000)
            os.killpg(process.pid, signal.SIGCONT)

    thread = threading.Thread(target=work, daemon=True)
    if ARGS.hitch:
        thread.start()
    try:
        yield
    finally:
        done.set()
        if ARGS.hitch:
            thread.join()


def loading(rig, block: int) -> None:
    """B still waits for the ship when node-2 takes it over with A aboard. Then A gets up and sits down again."""
    bench, grid = rig.bench, rig.ship["grid"]
    if rig.station_node() != N2:
        rig.move_station(N2)
    rows, seated = [], False
    for number in range(ARGS.rounds):
        if not seated:
            node(bench, N1, f"/pilot-test-seat?client={A}&block={block}", "POST")
        ready = seen(rig, N1, block, True, 15)
        sent = node(bench, N2, f"/pilot-test-reload?client={B}&grid={grid}", "POST")
        with hitches(bench):
            _move_unit(bench, _unit_of(bench, N1, grid), N2)
            time.sleep(1)
        row = {"t": round(time.time() * 1000), "before": ready, "sent": sent}
        row["taken over"] = seen(rig, N2, block, True, 10)
        node(bench, N2, f"/pilot-test-leave?block={block}", "POST")
        row["leave"] = seen(rig, N2, block, False, 5)
        node(bench, N2, f"/pilot-test-seat?client={A}&block={block}", "POST")
        row["board"] = seen(rig, N2, block, True, 5)
        seated = True
        rows.append(row)
        print(f"  loading {number}: {json.dumps(row)}", flush=True)
        _move_unit(bench, _unit_of(bench, N2, grid), N1)
    faults = [r for r in rows if r["taken over"] or r["leave"] or r["board"]]
    bench.record("loading-rounds", rows)
    print(f"SEATS loading: {len(faults)} of {len(rows)} wrong", flush=True)
    rig.check(
        f"loading: B has the ship with A in the seat after all {len(rows)} takeovers",
        not faults,
        faults[:3],
    )


def split(rig, block: int) -> None:
    bench = rig.bench
    if rig.station_node() != N2:
        rig.move_station(N2)
    owner = next(n for n in (N1, N2) if not rig.seats(n).get("ghost"))
    if not rig.row(owner, block).get("pilot"):
        node(bench, owner, f"/pilot-test-seat?client={A}&block={block}", "POST")
    if owner == N1:
        _move_unit(bench, _unit_of(bench, N1, rig.ship["grid"]), N2)
    whole, last = rig.ship["grid"], {}

    def apart():
        path = f"/pilot-test-split?client={B}&block={block}"
        last.update(node(bench, N2, path, "POST"))
        return last["grid"] != whole and last["has"]

    done = _poll(apart, 20, interval=0.5)
    rig.check(
        "split: B has the piece, without a stream", done and not last["streamed"], last
    )
    grid = rig.ship["grid"] = last["grid"]
    _poll(lambda: _try(lambda: _unit_of(bench, N2, grid)), 30)
    steps = [("split off", seen(rig, N2, block, True, 10))]
    for number in range(ARGS.rounds):
        for name, other in ((N1, N2), (N2, N1)):
            _move_unit(bench, _unit_of(bench, other, grid), name)
            steps.append((f"{number}: to {name}", seen(rig, name, block, True, 10)))
            node(bench, name, f"/pilot-test-leave?block={block}", "POST")
            steps.append((f"{number}: up on {name}", seen(rig, name, block, False, 5)))
            path = f"/pilot-test-seat?client={A}&block={block}"
            node(bench, name, path, "POST")
            steps.append((f"{number}: down on {name}", seen(rig, name, block, True, 5)))
    for step in steps:
        print(f"  split {json.dumps(step)}", flush=True)
    faults = [step for step in steps if step[1]]
    bench.record("split-steps", steps)
    print(f"SEATS split: {len(faults)} of {len(steps)} wrong", flush=True)
    rig.check("split: B sees A where A is after every step", not faults, faults[:3])


def run(bench) -> None:
    pilots._start_client, pilots.CARGO = start_b, ARGS.cargo
    rig = pilots.setup(bench)
    rig.arm = "seats"
    block = rig.seat("LargeBlockCockpitSeat")["block"]
    probe = Probe(bench.clients[B].data / "keep-view-probe.jsonl")
    try:
        if "one" in ARGS.arms:
            rounds(rig, N1, "one")
        if "arrived" in ARGS.arms:
            rig.move_station(N2)
            rig.sit(block)
            rig.seen_seated(block, time.monotonic())
            _move_unit(bench, _unit_of(bench, N1, rig.ship["grid"]), N2)
            body = rig.character()
            rig.check(
                "node-2 took the ship: B's client has A in the seat",
                _poll(lambda: rig.viewed(block).get("entity") == body, 20),
                rig.viewed(block),
            )
            time.sleep(5)
            node(bench, N2, f"/pilot-test-leave?block={block}", "POST")
            time.sleep(2)
            rounds(rig, N2, "arrived")
        if "loading" in ARGS.arms:
            loading(rig, block)
        if "split" in ARGS.arms:
            split(rig, block)
        if "soak" in ARGS.arms:
            soak(rig, block)
    finally:
        kinds = ("pilot", "out", "person+", "person-", "queued", "ready")
        bench.record("probe", [e for e in probe.events() if e["e"] in kinds])
    bench.exercised(ship=rig.ship["grid"], arms=ARGS.arms)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--rounds", type=int, default=20)
    parser.add_argument(
        "--delay",
        type=int,
        default=0,
        help="ms each way for B, by SE Dev Tools (SE_DEV_TOOLS)",
    )
    parser.add_argument("--jitter", type=int, default=0)
    parser.add_argument(
        "--plugin", type=Path, action="append", default=[], help="manifest for B"
    )
    parser.add_argument(
        "--cargo", type=int, default=0, help="containers under the ship's seats"
    )
    parser.add_argument(
        "--hitch", type=int, default=0, help="ms B's game stands still at a time"
    )
    parser.add_argument("--minutes", type=float, default=5)
    parser.add_argument("--seed", type=int, default=1)
    parser.add_argument(
        "--arms", type=lambda text: text.split(","), default=["one", "arrived"]
    )
    parser.parse_args(namespace=ARGS)
    if {"arrived", "loading"} <= set(ARGS.arms):
        parser.error("arrived leaves A on node-2, run loading on its own")
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-seat-seen")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    run.regular_nodes = 2
    outcome = bench_module.run_scenario(
        run, "P2-SEAT-SEEN", "SE-3497: a pilot on another player's client", "2", results
    )
    print(json.dumps({"passed": outcome.passed, "error": outcome.error}))
    passed = sum(c.passed for c in outcome.checks)
    print(f"{passed}/{len(outcome.checks)} checks passed")
    for item in outcome.checks:
        if not item.passed:
            print(f"FAILED {item.label} - {item.detail}")
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
