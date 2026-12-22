#!/usr/bin/env python3
"""SE-2941: MagnetarWorld to-vanilla exports the grids of units, whose state is their auto-save in the Registry.

Builds a split world from Test/Saves/Cluster-Simple with `to-bulk` (two grids, one per partition, each partition
saved once more as a stale copy) and writes grid 0 also as a unit save, the way the Gateway's world export writes
the Registry's unit saves: renamed "Unit 0" and moved 1 km. That is the state after the grid became a unit and
moved, while its old partition's save still holds the grid as it was. Then runs to-vanilla:

1. without --units: the export works and has grid 0 from the partition save ("Bulk 0");
2. with --units: the export has grid 0 once, as the unit's copy, and reports both partition copies as stale;
3. with a torn unit save: the partition copy stands in, the run reports the skipped file and exits 5;
4. SE-2993, with data roots: a node's root that has no save files (the node copied no global save, its units are in
   the Registry) is skipped with a note beside a root that has saves; given alone, or as a path that is no folder, the
   run fails and names the root. catalog-scan skips such a root the same way.

Needs SPACE_ENGINEERS_BIN64 (DedicatedServer64) and SPACE_ENGINEERS_ROOT (a folder with Content/Data), as the tool
does; both default to the Steam install. Prints one PASS/FAIL line per check and exits 1 on any failure.
"""

import argparse
import os
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ElementTree
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
STEAM = Path.home() / ".steam/steam/steamapps/common"
SEED_ENTITIES = 4  # the entities of Test/Saves/Cluster-Simple
GRIDS = 2
UNIT_GRID = 0x0100_0000_0000_0000  # to-bulk's grid 0
XSI_TYPE = "{http://www.w3.org/2001/XMLSchema-instance}type"


def run(tool: Path, args: list[str]) -> tuple[int, str]:
    result = subprocess.run(
        ["dotnet", str(tool), *args], capture_output=True, text=True
    )
    return result.returncode, result.stdout + result.stderr


def grids(world: Path) -> list[tuple[int, str, float]]:
    """(entity id, display name, position Y) of every grid in the exported sector."""
    found = []
    for entity in (
        ElementTree.parse(world / "SANDBOX_0_0_0_.sbs")
        .getroot()
        .iter("MyObjectBuilder_EntityBase")
    ):
        if entity.get(XSI_TYPE) != "MyObjectBuilder_CubeGrid":
            continue
        position = entity.find("PositionAndOrientation/Position")
        found.append(
            (
                int(entity.findtext("EntityId")),
                entity.findtext("DisplayName"),
                float(position.get("y")),
            )
        )
    return found


def main() -> int:
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    parser.add_argument(
        "--tool",
        type=Path,
        default=os.environ.get("MAGNETAR_WORLD_TOOL")
        or ROOT / "Tools/MagnetarWorld/bin/Release/net10.0/MagnetarWorld.dll",
    )
    parser.add_argument(
        "--fixture-tool",
        type=Path,
        help="tool that builds the fixture (default: --tool; to test a build without the unit save option of to-bulk)",
    )
    parser.add_argument(
        "--work",
        type=Path,
        help="work folder (default: a new temporary one, removed at the end)",
    )
    options = parser.parse_args()
    os.environ.setdefault(
        "SPACE_ENGINEERS_BIN64",
        str(STEAM / "SpaceEngineersDedicatedServer/DedicatedServer64"),
    )
    os.environ.setdefault("SPACE_ENGINEERS_ROOT", str(STEAM / "SpaceEngineers"))

    work = options.work or Path(tempfile.mkdtemp(prefix="to-vanilla-units-"))
    work.mkdir(parents=True, exist_ok=True)
    tool = options.tool.resolve()
    fixture_tool = (options.fixture_tool or options.tool).resolve()
    failures = 0

    def check(name: str, ok: bool, detail: str, output: str) -> None:
        nonlocal failures
        failures += not ok
        print(f"{'PASS' if ok else 'FAIL'} {name}: {detail}", flush=True)
        if not ok:
            print("  " + "\n  ".join(output.strip().splitlines()[-8:]))

    def export(name: str, *extra: str) -> tuple[int, str, list[tuple[int, str, float]]]:
        world = work / ("export-" + name)
        shutil.rmtree(world, ignore_errors=True)
        code, output = run(tool, ["to-vanilla", str(split), str(world), *extra])
        return code, output, grids(world) if code in (0, 5) and world.exists() else []

    try:
        split, units = work / "split", work / "units"
        for path in (split, units):
            shutil.rmtree(path, ignore_errors=True)
        seed = str(ROOT / "Test/Saves/Cluster-Simple")
        for args in (
            ["to-split", seed, str(split)],
            ["to-bulk", str(split), str(GRIDS), "1", "8", str(units)],
        ):
            code, output = run(fixture_tool, args)
            if code != 0:
                print(f"FAIL fixture: {args[0]} exited {code}\n{output[-2000:]}")
                return 1

        code, output, found = export("plain")
        copies = [x for x in found if x[0] == UNIT_GRID]
        check(
            "without units",
            code == 0
            and f"with {SEED_ENTITIES + GRIDS} entities" in output
            and [x[1] for x in copies] == ["Bulk 0"],
            f"exit {code}, {len(found)} grid(s), grid 0 as {[x[1] for x in copies]}",
            output,
        )

        code, output, found = export("units", "--units", str(units))
        copies = [x for x in found if x[0] == UNIT_GRID]
        check(
            "unit grid exported",
            code == 0
            and [(x[1], x[2]) for x in copies] == [("Unit 0", 1000.0)]
            and f"with {SEED_ENTITIES + GRIDS} entities" in output
            and "1 entities from 1 of 1 unit save(s) written first; 2 stale cop(ies) of unit grids"
            in output,
            f"exit {code}, {len(found)} grid(s), grid 0 as {[(x[1], x[2]) for x in copies]} (want [('Unit 0', 1000.0)])",
            output,
        )

        save = next(units.glob("U-*.gz"))
        save.write_bytes(save.read_bytes()[: save.stat().st_size // 2])
        code, output, found = export("torn", "--units", str(units))
        copies = [x for x in found if x[0] == UNIT_GRID]
        check(
            "torn unit save",
            code == 5
            and [x[1] for x in copies] == ["Bulk 0"]
            and f"with {SEED_ENTITIES + GRIDS} entities" in output
            and "skipping unreadable unit save" in output,
            f"exit {code} (want 5), grid 0 as {[x[1] for x in copies]} (want the partition copy)",
            output,
        )

        # SE-2993: the split's own saves stand in for what the World Authority's root holds.
        bare, holder = work / "node-1-data", work / "wa-1-data"
        for path in (bare, holder):
            shutil.rmtree(path, ignore_errors=True)
        (bare / "cluster" / "saves").mkdir(parents=True)
        shutil.copytree(split / "saves", holder / "cluster" / "saves")
        code, output, found = export("roots", str(bare), str(holder))
        check(
            "data root without saves skipped",
            code == 0
            and f"with {SEED_ENTITIES + GRIDS} entities" in output
            and f"no cluster saves under {bare}; nothing read from it" in output,
            f"exit {code}, {len(found)} grid(s)",
            output,
        )
        code, output, _ = export("bare", str(bare))
        check(
            "data roots without any save refused",
            code not in (0, 5)
            and f"under any of the data roots: {bare}" in output
            and not (work / "export-bare").exists(),
            f"exit {code}",
            output,
        )
        code, output, _ = export("missing", str(work / "node-9-data"), str(holder))
        check(
            "missing data root refused",
            code not in (0, 5)
            and f"No data root folder {work / 'node-9-data'}" in output,
            f"exit {code}",
            output,
        )
        # The Registry rebuild's scan takes the same roots.
        code, output = run(
            tool,
            [
                "catalog-scan",
                str(work / "scan.json"),
                f"node-1={bare}",
                f"wa-1={holder}",
            ],
        )
        check(
            "catalog-scan skips the data root without saves",
            code == 0 and "and 1 global save(s)" in output,
            f"exit {code}",
            output,
        )
    finally:
        if not options.work:
            shutil.rmtree(work, ignore_errors=True)
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
