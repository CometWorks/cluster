"""SE-3168: which second copies of a value a change that is applied in place doesn't reach.

    python Test/apply_twins_scenario.py   (Test/'s virtualenv, host.env done)

No client. One node takes one block of every class and changes every value that the appliers take (DeltaAppliers), each
alone: once in place, once by building the block from the changed state. Fails on every field that differs then and isn't
known to be harmless: a text panel, for one, has its text in the screen and in the block.
"""

from __future__ import annotations

import json
import re
import sys
from collections import defaultdict
from datetime import datetime, timezone

import bench as bench_module
from changes_scenario import node
from keep_view_scenario import CONFIG, N1

STEP = 5

# Class and field -> why it does no harm.
HARMLESS: dict[str, str] = {
    r"m_deserializeBuilder|RemoveExistingComponentOnNewInsert|InventoryId|CanPutItems": "read at the build only",
    r"m_defaultCustomName": "shown only while the block has no name",
    r"m_lateStartRandom|m_barrel.m_lateStart": "drawn at the build",
    r"Flags>|m_updateBeforeFlags|m_isInitOnceBeforeFrame": "which updates run; the start registers them",
    r"m_lastTestedGridWM|m_isPotentialTarget|m_parallelFlag": "the next search for targets",
    r"(m_sourceComp|m_sinkComp|m_sourceComponent)\.": "the next update computes it",
    r"IsEmissiveMaterialDirty|m_bulbColor|m_detailedInfoDirty|DetailedInfo|m_detailedInfo|CustomInfo": "what a client draws",
    r"MyBeacon .*(m_showOnHUD|m_properties|ShowOnHUD)|MyRadioAntenna .*(m_showOnHUD|m_properties|ShowOnHUD)": "the game turns it off",
    r"\.m_customName$|saved CustomName$": "empty or none; a named block never has none again",
    r"m_backgroundChanged|m_randomOffset|m_transformDirty|m_drilledVoxelMaterial": "what a client draws",
    r"MyHydrogenEngine .*m_previousCapacity": "for the event of the next change, which sets it",
    r"m_randomStandbyChange|SyncType>k__BackingField|SyncType.m_properties": "drawn at the build",
    r"m_sourceDirty|m_timer\.<TimerEnabled>|saved .*/TimerEnabled|m_isOwnedByNPC|m_position.m_physics.m_enabled": "the next update computes it",
    r"m_customNamePrefix|m_fullCustomName|MyChatBroadcastEntityComponent.m_ownerId": "follows the owner, a build waits for the scene",
    r"m_jumpDrive|MyLaserAntenna .*(CustomNameWithFaction|m_hudParams)|m_clipboard.m_visible": "what a client draws",
    r"MyMaintenancePanelComponent|m_replacedEmmisiveState": "a panel that opens and closes on its own",
    r"^MySpaceBall MyRadio": "a ball that is off has no radio",
}


def scenario(bench) -> None:
    bench.start_cluster(nodes=[N1, "wa-1"])
    bench.record("config", bench.cluster.handover_config(CONFIG))
    all_of: dict[str, list] = defaultdict(list)
    start, classes = 0, 1
    while start < classes:
        found = node(bench, N1, f"/apply-twins?from={start}&count={STEP}")
        classes = found.pop("classes")
        for name, lines in found.items():
            all_of[name] += lines
        start += STEP
    bench.record("apply-twins", all_of)
    causes: dict[str, int] = defaultdict(int)
    for line in all_of["rebuilt"]:
        block, rest = line.replace("back from ", "").split(" ", 1)
        causes[
            f"{block} {re.split(r' [0-9]+=|: ', rest)[0]}: {rest.split(': ')[-1]}"
        ] += 1
    print(f"  rebuilt: {json.dumps(causes, indent=1)}", flush=True)
    print(f"  alone: {json.dumps(all_of['alone'][:10], indent=1)}", flush=True)
    print(f"  failed: {json.dumps(all_of['failed'], indent=1)}", flush=True)
    fields: dict[str, list] = defaultdict(list)
    for line in all_of["left"]:
        what, field = line.split(": ", 1)
        fields[f"{what.split(' ')[0]} {field.split(' is ')[0]}"].append(line)
    for name, lines in sorted(fields.items()):
        print(f"  left {name} ({len(lines)}): {lines[0]}", flush=True)
    bad = {
        name: lines[:3]
        for name, lines in fields.items()
        if not any(re.search(known, name) for known in HARMLESS)
    }
    bench.check(
        f"{len(all_of['applied'])} changes of {classes} blocks, applied in place, are all there",
        not bad and classes > 50,
        json.dumps(bad)[:4000],
    )


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-apply-twins")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        scenario,
        "P2-APPLY-TWINS",
        "SE-3168: a change that is applied to a block in place reaches all of its fields",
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
