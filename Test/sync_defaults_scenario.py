"""SE-3168: which values the game saves of a block, but doesn't sync again after it is built from the save.

    python Test/sync_defaults_scenario.py   (Test/'s virtualenv, host.env done)

No client. One node takes one block of every class, sets every synced value, saves the block and builds it again. A client
that kept its copy over a node change would take the new value, mostly 0, for a change. Fails on every such value that isn't
known to be harmless.
"""

from __future__ import annotations

import json
import sys
from datetime import datetime, timezone

import bench as bench_module
from changes_scenario import node
from keep_view_scenario import CONFIG, N1

# Value -> why it does no harm.
HARMLESS = {
    "m_slave": "only for assemblers that can cooperate",
    "m_viewRotation": "only quarter turns",
    "m_isTargetLockingEnabled": "only for seats that can lock targets",
    "m_exhaustEffect": "only effects that exist",
    "m_shareInertiaTensor": "off in this world's settings",
    "m_fieldSize": "in the generator's range",
    "m_fieldMin": "in the sensor's range",
    "m_breakForceSync": "the game's gears don't break",
    "m_focusedTarget": "the target has to exist",
    "m_isShooting": "stops with a build",
    "m_capacity": "follows from the fuel",
    "m_bindedCamera": "an id, which a copy gets anew",
    "m_boundAzimuth": "an id, which a copy gets anew",
    "m_boundCamera": "an id, which a copy gets anew",
    "m_boundElevation": "an id, which a copy gets anew",
    "m_isCorrectTurret": "follows from the parts",
    "m_approaching": "follows from the other connector",
    "m_connecting": "follows from the other connector",
    "m_useConveyorSystem": "never with small launchers",
    "m_showOnHUD": "the game turns it off for everyone",
    "m_timerSync": "in the timer's range",
    "m_countdownMs": "in the warhead's range",
}


def scenario(bench) -> None:
    bench.start_cluster(nodes=[N1, "wa-1"])
    bench.record("config", bench.cluster.handover_config(CONFIG))
    found = node(bench, N1, "/sync-defaults?all=1")
    bench.record("sync-defaults", found)
    for name in ("untried", "failed", "unsaved", "lost"):
        print(f"  {name}: {json.dumps(found[name], indent=1)}", flush=True)
    lost = [
        one for one in found["lost"] if one.split(" ")[0].split(".")[1] not in HARMLESS
    ]
    bench.check(
        f"{found['values']} synced values of {found['blocks']} blocks are what was saved",
        not lost,
        json.dumps(lost)[:3000],
    )


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-sync-defaults")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        scenario,
        "P2-SYNC-DEFAULTS",
        "SE-3168: what the game syncs of a block built from a save is what was saved",
        "2",
        results,
    )
    for item in outcome.checks:
        print(
            ("PASS " if item.passed else "FAILED ") + item.label + f" - {item.detail}"
        )
    print("PASS" if outcome.passed else f"FAIL {outcome.error or ''}")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
