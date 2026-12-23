"""SE-2969: a player who comes back keeps a unit loaded whose idle unload is still pending.

    python Test/unit_keep_scenario.py [--cases preparing,parked]   (Test/'s venv, host.env)

WA + node-1 + node-2 and one client, on the survival copy of the world (a creative world's offline profile is complete
at once, so its owner parks a unit as soon as it is asked). A station with a running programmable block
(ShadowTestHarness) is a unit of the client's node, 200 m from the player. Placement is on with timers of seconds: a
unit is idle after 5 s (unit.idleSeconds, 120 in production) and its owner profiles it for 30 s before it parks
(offline.observeSeconds, 180 in production; offline.unknownBlocks = Mean has the profile observe the programmable
block that long). The cases move the player 6 km away, wait for the Registry to ask for the unload, and bring the
player back to 100 m from the station:

  preparing  the player is back while the owner still profiles the station. The Registry withdraws the unload, the
             owner stops preparing and never parks: the station stays simulated on its node at the same epoch, its
             programmable block keeps counting and the client sees it in every sample once it has streamed in. Before
             SE-2969 the unload completed and the station vanished in front of the player until it had loaded again.
             The player then leaves for good and the station unloads on a new unload.
  parked     the player is back once the owner has parked the station and saved it, its offer held back by a fault.
             The Registry withdraws the unload, refuses the offer when it arrives, and the owner thaws the station
             from the parked state: no node loads it from the Registry, and the block count never goes back.

Prints a line per check and PASS or FAIL; the samples of each watch go to the evidence folder.
"""

from __future__ import annotations

import argparse
import json
import time
from datetime import datetime, timezone

import bench as bench_module
from character_units_scenario import body_row, node_of, unit_owner, unit_row
from cluster import wait_until
from scenarios_core import CLIENT_ID, _character, _join, _lines
from scenarios_wa_ops import _poll, _try

CASES = ["preparing", "parked"]
OBSERVE_SECONDS = 30
CONFIG = {
    "shadow.intervalMs": "500",
    "unit.saveSeconds": "2",
    "unit.saveMaxSeconds": "2",
    "unit.placement": "true",
    "unit.idleSeconds": "5",
    "offline.observeSeconds": str(OBSERVE_SECONDS),
    "offline.unknownBlocks": "Mean",
}
# unit.wakeMeters is 3,000 m: the unload is asked beyond 4,500 m, the load and the withdrawal within 3,000 m.
AWAY_METERS = 6000
BACK_METERS = 100


class Run:
    def __init__(self, bench, api):
        self.bench = bench
        self.api = api
        self.node = node_of(bench)
        self.base = 0

    def check(self, label: str, ok, detail: str = "") -> bool:
        return self.bench.check(label, bool(ok), detail)

    def character(self) -> int:
        player = _try(
            self.bench.cluster.node,
            self.node,
            f"/respawn-test-player?userId={CLIENT_ID}",
        )
        return (player or {}).get("character") or 0

    def move(self, meters: float) -> None:
        """Moves the player along x by METERS; the station is on that line."""
        character = self.character()
        self.bench.cluster.node(
            self.node,
            f"/test-position?entity={character}&relativeTo={character}&x={meters}",
            "POST",
        )

    def spawn(self) -> None:
        at = (_character(self.api) or {}).get("position")
        spawned = self.bench.cluster.node(
            self.node,
            f"/shadow-test-spawn?x={at[0] + 200}&y={at[1]}&z={at[2]}&owner=0",
            "POST",
        )
        self.base = spawned["grid"]
        self.bench.cluster.post(
            f"/registry/units/create?unit={self.base}&node={self.node}"
        )
        wait_until(
            lambda: unit_owner(self.bench, self.base) == self.node,
            30,
            f"the station is a unit of {self.node}",
        )
        wait_until(self.seen, 30, "the client sees the station")

    def seen(self) -> bool:
        grids = _try(self.api.list_grids)
        return isinstance(grids, list) and any(
            g.get("entityId") == self.base for g in grids
        )

    def station(self, node: str | None = None) -> dict:
        state = _try(
            self.bench.cluster.node,
            node or self.node,
            f"/shadow-test-state?grid={self.base}",
        )
        return state if isinstance(state, dict) else {}

    def offline(self) -> dict:
        return self.bench.cluster.node(self.node, "/unit-flips")["offline"]

    def role(self) -> str:
        return next(
            (
                unit["role"]
                for unit in self.bench.cluster.node(self.node, "/units")
                if unit["unit"] == self.base
            ),
            "ghost",
        )

    def sample(self) -> dict:
        row = unit_row(self.bench, self.base)
        state = self.station()
        return {
            "at": round(time.time(), 2),
            "offline": row.get("Offline"),
            "owner": (row.get("Owner") or {}).get("Node"),
            "epoch": row.get("Epoch"),
            "unload": row.get("Unload"),
            "unloads": row.get("Unloads"),
            "simulated": bool(state.get("present")) and not state.get("ghost"),
            "runs": int(state.get("storage") or 0),
            "seen": self.seen(),
        }

    def watch(self, seconds: float, name: str) -> list[dict]:
        samples = []
        until = time.monotonic() + seconds
        while time.monotonic() < until:
            samples.append(self.sample())
            time.sleep(0.5)
        self.bench.record(name, samples)
        return samples

    def leave(self, label: str) -> int:
        """The player leaves; returns the unload the Registry asks for once the station is idle."""
        self.move(AWAY_METERS)
        row = wait_until(
            lambda: (r := unit_row(self.bench, self.base)).get("Unload") and r,
            60,
            f"{label}: the Registry asks the idle station to unload",
            interval=0.2,
        )
        return row["Unload"]


def gaps(samples: list[dict], key: str) -> float:
    """Seconds the samples were without KEY after they first had it."""
    since = next((i for i, s in enumerate(samples) if s[key]), None)
    if since is None:
        return float("inf")
    missing = [s for s in samples[since:] if not s[key]]
    return 0.5 * len(missing)


def case_preparing(run: Run) -> None:
    before = run.sample()
    parks = run.offline()["parks"]
    unload = run.leave("preparing")
    run.move(-(AWAY_METERS - BACK_METERS))
    back = time.time()
    # The owner would park OBSERVE_SECONDS after the request; watch well past that.
    samples = run.watch(OBSERVE_SECONDS + 25, "preparing-watch")
    last = samples[-1]
    withdrawn = next((s["at"] for s in samples if s["unload"] == 0), None)
    kept = _lines(
        run.bench,
        "gateway",
        rf"unit {run.base} kept loaded \(unload {unload} withdrawn\)",
    )
    run.check(
        f"preparing: the Registry withdrew unload {unload} with the player back",
        kept and last["unload"] == 0 and last["unloads"] == unload,
        f"{'never' if withdrawn is None else f'{withdrawn - back:.1f} s after the return'}, "
        + json.dumps(kept[-1:] or last),
    )
    run.check(
        "preparing: the station never went offline and kept its owner and epoch",
        all(
            s["offline"] is False
            and s["owner"] == before["owner"]
            and s["epoch"] == before["epoch"]
            for s in samples
        ),
        json.dumps(
            next(
                (
                    s
                    for s in samples
                    if s["offline"] is not False or s["epoch"] != before["epoch"]
                ),
                last,
            )
        ),
    )
    run.check(
        "preparing: its owner never parked it",
        run.offline()["parks"] == parks and run.role() == "sim",
        json.dumps({"before": parks, "now": run.offline(), "role": run.role()})[:300],
    )
    run.check(
        "preparing: its owner stopped preparing the park",
        _lines(
            run.bench,
            run.node,
            rf"unit {run.base} stays loaded: the Registry no longer asks for unload {unload}",
        ),
    )
    run.check(
        "preparing: the station was simulated in every sample and its block kept counting",
        all(s["simulated"] for s in samples)
        and all(b["runs"] >= a["runs"] for a, b in zip(samples, samples[1:]))
        and last["runs"] > samples[0]["runs"],
        f"runs {samples[0]['runs']} to {last['runs']}, "
        f"{sum(not s['simulated'] for s in samples)} of {len(samples)} samples not simulated",
    )
    run.check(
        "preparing: the client saw the station in every sample once it had streamed in",
        gaps(samples, "seen") == 0,
        f"{gaps(samples, 'seen'):.1f} s without it, {len(samples)} samples",
    )
    # The player leaves for good: the withdrawn unload must not keep the station loaded.
    again = run.leave("preparing, leaving for good")
    gone = _poll(
        lambda: unit_row(run.bench, run.base).get("Offline") is True,
        OBSERVE_SECONDS + 90,
    )
    run.check(
        "preparing: the station unloads on a new unload once the player has left for good",
        bool(gone) and again == unload + 1,
        json.dumps(unit_row(run.bench, run.base))[:300],
    )
    run.move(-(AWAY_METERS - BACK_METERS))


def case_parked(run: Run) -> None:
    # After the first case the station is offline and the player is back next to it: placement loads it.
    wait_until(
        lambda: unit_row(run.bench, run.base).get("Offline") is False
        and run.station(unit_owner(run.bench, run.base)).get("present"),
        120,
        "parked: the station is loaded near the player",
    )
    run.node = unit_owner(run.bench, run.base)
    wait_until(run.seen, 30, "parked: the client sees the station")
    before = run.sample()
    counts = run.offline()
    run.bench.cluster.node(run.node, "/unit-fault?holdOffer=1", "POST")
    try:
        unload = run.leave("parked")

        def parked() -> dict | None:
            return next(
                (
                    p
                    for p in run.offline()["parked"]
                    if p["unit"] == run.base and p["saved"]
                ),
                None,
            )

        held = wait_until(
            parked,
            OBSERVE_SECONDS + 90,
            "parked: the owner parks the station and saves it",
            interval=0.2,
        )
        run.move(-(AWAY_METERS - BACK_METERS))
        back = time.time()
        # The owner reports no place of a parked unit; the Registry keeps its last one for 10 s.
        withdrawn = _poll(
            lambda: unit_row(run.bench, run.base).get("Unload") == 0, 9, interval=0.2
        )
        run.check(
            f"parked: the Registry withdrew unload {unload} while its owner held the station parked",
            withdrawn,
            f"{time.time() - back:.1f} s after the return, parked {json.dumps(held)}, "
            + json.dumps(unit_row(run.bench, run.base))[:200],
        )
    finally:
        run.bench.cluster.node(run.node, "/unit-fault?holdOffer=0", "POST")
    samples = run.watch(20, "parked-watch")
    last = samples[-1]
    after = run.offline()
    run.check(
        "parked: the offer was refused and the owner thawed the station",
        # The counters are of the whole node, where other units may park and go offline meanwhile.
        after["thaws"] == counts["thaws"] + 1
        and after["parks"] - after["offline"] == counts["parks"] - counts["offline"] + 1,
        json.dumps({"before": counts, "after": after})[:300],
    )
    run.check(
        "parked: the station never went offline and kept its owner and epoch",
        all(
            s["offline"] is False
            and s["owner"] == before["owner"]
            and s["epoch"] == before["epoch"]
            for s in samples
        ),
        json.dumps(last),
    )
    run.check(
        "parked: the thawed station runs on from its parked state",
        last["simulated"] and last["seen"] and last["runs"] > before["runs"],
        f"runs {before['runs']} before the park, {last['runs']} now, "
        f"{sum(not s['simulated'] for s in samples) * 0.5:.1f} s of the watch not simulated",
    )


def run(bench, selected: list[str]) -> None:
    bench.cluster.config.world_template = bench_module.survival_template(bench)
    api = _join(bench)
    bench.record("config", bench.cluster.handover_config(CONFIG))
    _poll(lambda: body_row(bench).get("Node") is not None, 30)
    state = Run(bench, api)
    if (_character(api) or {}).get("state") == "sitting":
        api.character_use()
        time.sleep(2)
    state.spawn()
    for name in selected:
        print(f"--- case {name}", flush=True)
        try:
            globals()["case_" + name](state)
        # One failing case must not hide the others.
        except Exception as exception:  # noqa: BLE001
            bench.check(
                f"{name}: ran to the end",
                False,
                f"{type(exception).__name__}: {exception}"[:400],
            )
    bench.record(
        "gateway-placement",
        _lines(bench, "gateway", rf"Unit placement: unit {state.base} ")[-40:],
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--cases", default=",".join(CASES))
    args = parser.parse_args()
    selected = [name for name in args.cases.split(",") if name]
    unknown = [name for name in selected if name not in CASES]
    if unknown:
        parser.error(f"unknown cases {unknown}")
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-unit-keep")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, selected)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-KEEP",
        "SE-2969: a player who comes back keeps a unit with a pending idle unload loaded",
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
