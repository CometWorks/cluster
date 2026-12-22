"""SE-2961: vanilla trash and grids that are not settled yet, one regular node + WA, no client.

* ``P2-TRASH-ARRIVAL`` - a rotor base alone in arrival grace (``ProtectArrivals``, the grace a unit's grids get when
  they start on a node) refuses a sweep and a queued removal. A loose rotor head carrying an armor block, with
  ``cleanup.looseHeadGraceSeconds`` at 2 s: settling when new, eligible once its detach grace ended, then it survives
  the first removal attempt (the reconnect window), a retry inside the window is refused, and the abandoned debris goes
  once the window ends.

The units case (a unit's grids right after a flip or load) is ``flip_scenario.py --cases trash-arrival,trash-debris``.
"""

from __future__ import annotations

import json
import time
from urllib.parse import quote

from scenarios_jump import BLOCK, _blueprint
from scenarios_planet import _node

NODE = "node-1"


def p2_trash_arrival(bench) -> None:
    bench.start_cluster(nodes=["wa-1", NODE])
    bench.cluster.handover_config({"cleanup.looseHeadGraceSeconds": "2"})

    def remove(grid, phase):
        return _node(
            bench,
            NODE,
            f"/trash-test-removal?entityId={grid}&phase={phase}",
            "POST",
        )

    def spawn(name, blocks, x):
        path = bench.run_root / f"{name}.sbc"
        path.write_text(_blueprint(name, blocks))
        return _node(
            bench,
            NODE,
            f"/blueprint-test-spawn?path={quote(str(path))}&x={x}&y=0&z=0&owner=0",
            "POST",
        )["grids"][0]

    base = BLOCK.format(
        kind="MotorAdvancedStator", subtype="LargeAdvancedStator", z=0, extra=""
    )
    grid = spawn("arrival", base, 620000)
    state = remove(grid, "arrival")
    bench.check(
        "arriving base refuses a sweep and cancels queued removal",
        not any(state.values()),
        json.dumps(state),
    )

    head = BLOCK.format(kind="MotorRotor", subtype="LargeRotor", z=0, extra="")
    armor = BLOCK.format(
        kind="CubeBlock", subtype="LargeBlockArmorBlock", z=1, extra=""
    )
    loose = spawn("loose", head + armor, 620200)
    bench.check("new loose head is settling", not remove(loose, "observe")["eligible"])
    time.sleep(2.5)
    bench.check(
        "detach grace expired before removal", remove(loose, "observe")["eligible"]
    )
    first = remove(loose, "disconnect")
    bench.check(
        "a loose assembly survives its first removal attempt",
        not first["closed"] and not first["marked"],
        json.dumps(first),
    )
    if not first["closed"]:
        retry = remove(loose, "retry")
        bench.check(
            "a retry during the reconnect window is refused",
            not any(retry.values()),
            json.dumps(retry),
        )
        time.sleep(2.5)
        expired = remove(loose, "expired")
        bench.check("abandoned debris expires", expired["closed"], json.dumps(expired))
    bench.exercised(loose=loose)


SCENARIOS_TRASH = {
    "P2-TRASH-ARRIVAL": (
        p2_trash_arrival,
        "SE-2961: protect arriving subgrids from vanilla trash, a reconnect window for loose assemblies",
        "2",
    ),
}
