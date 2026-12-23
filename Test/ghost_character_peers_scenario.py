"""SE-3032: ghost characters between nodes, without a client: what plugins are told about them, and what a slow or
hung node costs the others.

    python Test/ghost_character_peers_scenario.py   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 + node-3 on the Earth fixture. Node-2 shows bodies of node-1 and node-3, which it watches by
the watch route (nobody plays them, so the Registry does not list them).

plugins   LocateEntity of the PluginSdk answers Local for a body on the node that simulates it and Unowned for its
          ghost on node-2: a plugin that parks or deletes offline players must leave the ghost alone.
snapshot  CROWD bodies come into view at once, so node-2 asks node-1 for as many snapshots. Node-1's control
          listener has to answer other requests meanwhile.
hung      node-3 is stopped (SIGSTOP) for longer than a subscription's lease. Its ghosts close; node-1's all stay.
"""

from __future__ import annotations

import json
import os
import signal
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from ghost_characters_scenario import CONFIG, Site, node
from scenarios_planet import _poll, planet_template

HEALTHY, VIEWER, HUNG = "node-1", "node-2", "node-3"
CROWD = 60
# ghost.leaseSeconds is 10 and a peer call times out after 10 s.
HUNG_S = 30


def ghosts(bench) -> dict[int, dict]:
    """Node-2's ghosts by the id of the body they show."""
    rows = node(bench, VIEWER, "/ghost-characters")["ghosts"]
    return {row["character"]: row for row in rows}


def bodies(bench, name: str, at, count: int) -> list[int]:
    return node(
        bench,
        name,
        f"/ghost-character-test-crowd?x={at[0]}&y={at[1]}&z={at[2]}&count={count}",
        "POST",
    )["characters"]


def watch(bench, source: str, ids: list[int]) -> None:
    for character in ids:
        node(
            bench,
            VIEWER,
            f"/ghost-character-watch?source={source}&character={character}",
            "POST",
        )


def shown(bench, ids: list[int]) -> int:
    here = ghosts(bench)
    return sum(character in here for character in ids)


def residence(bench, name: str, entity: int) -> str | None:
    view = node(bench, name, f"/plugin-views?entity={entity}")
    return (view.get("placement") or {}).get("residence")


def run(bench) -> None:
    planet_template(bench)
    bench.start_cluster(nodes=["node-1", "node-2", "node-3", "wa-1"])
    bench.record("config", bench.cluster.handover_config(CONFIG))
    site = Site(bench)

    # ---- plugins
    few = bodies(bench, HEALTHY, site.at(0, 0, 1.0), 5)
    other = bodies(bench, HUNG, site.at(0, 20, 1.0), 5)
    watch(bench, HEALTHY, few)
    watch(bench, HUNG, other)
    up = _poll(lambda: shown(bench, few + other) == 10, 40, interval=0.3)
    bench.check("node-2 shows the bodies of node-1 and node-3", bool(up))
    entity = (ghosts(bench).get(few[0]) or {}).get("entity") or 0
    told = {
        "body on node-1": residence(bench, HEALTHY, few[0]),
        "ghost on node-2": residence(bench, VIEWER, entity),
    }
    bench.check(
        "a plugin is told Local for the body and Unowned for its ghost",
        told == {"body on node-1": "Local", "ghost on node-2": "Unowned"},
        json.dumps(told),
    )

    # ---- snapshot
    many = bodies(bench, HEALTHY, site.at(-60, 40, 1.0), CROWD)
    time.sleep(2)
    idle = []
    for _ in range(20):
        started = time.monotonic()
        node(bench, HEALTHY, "/ghost-character-hits")
        idle.append(time.monotonic() - started)
    watch(bench, HEALTHY, many)
    started, waits, all_shown = time.monotonic(), [], None
    while time.monotonic() - started < 40:
        asked = time.monotonic()
        node(bench, HEALTHY, "/ghost-character-hits")
        waits.append(time.monotonic() - asked)
        if len(waits) % 5 == 0 and shown(bench, many) == CROWD:
            all_shown = time.monotonic() - started
            break
        time.sleep(0.02)
    numbers = {
        "shownAfterS": all_shown and round(all_shown, 1),
        "idleWorstMs": round(max(idle) * 1000),
        "worstMs": round(max(waits) * 1000),
    }
    bench.record("snapshot", numbers | {"waits": waits})
    bench.check(
        f"{CROWD} bodies come into view at once: node-1's control listener still answers within 0.5 s",
        all_shown is not None and max(waits) < 0.5,
        json.dumps(numbers),
    )

    # ---- hung
    healthy = few + many
    pid = bench.cluster._node_pid(HUNG)
    node(bench, VIEWER, "/ghost-characters?reset=true")
    entities = {character: ghosts(bench)[character]["entity"] for character in healthy}
    rows = []
    os.kill(pid, signal.SIGSTOP)
    try:
        started = time.monotonic()
        while time.monotonic() - started < HUNG_S:
            here = ghosts(bench)
            rows.append(
                {
                    "s": round(time.monotonic() - started, 1),
                    "healthy": sum(
                        character in here
                        and here[character]["entity"] == entities[character]
                        for character in healthy
                    ),
                    "hung": sum(character in here for character in other),
                    "oldestMs": max(
                        (here[c]["ageMs"] for c in healthy if c in here), default=None
                    ),
                }
            )
            time.sleep(0.5)
    finally:
        os.kill(pid, signal.SIGCONT)
    bench.record("hung", rows)
    bench.check(
        f"node-3 hangs for {HUNG_S} s: its ghosts close, node-1's {len(healthy)} all stay",
        rows[-1]["hung"] == 0 and all(row["healthy"] == len(healthy) for row in rows),
        json.dumps(
            {
                "fewestHealthy": min(row["healthy"] for row in rows),
                "hungAtTheEnd": rows[-1]["hung"],
                "oldestSampleMs": max(row["oldestMs"] or 0 for row in rows),
            }
        ),
    )


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-ghost-character-peers")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    run.regular_nodes = 3
    outcome = bench_module.run_scenario(
        run,
        "P2-GHOST-CHARACTER-PEERS",
        "SE-3032: ghost characters towards plugins, and beside a hung node",
        "2",
        results,
    )
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    if outcome.error:
        print(f"  !! {outcome.error}")
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
