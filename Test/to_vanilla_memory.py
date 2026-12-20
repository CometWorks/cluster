#!/usr/bin/env python3
"""SE-2277 / SE-2278: MagnetarWorld to-vanilla stays within a fixed memory budget and fails loudly.

Grows Test/Saves/Cluster-Simple with `to-bulk` into a split world of many partitions holding big
grids (each partition also saved once more as a stale copy under another id), then runs to-vanilla:

1. under a GC heap limit (DOTNET_GCHeapHardLimit) well below the world's size: it must succeed with
   every entity and stay under the peak RSS limit;
2. with a torn newest save in one partition: it must fall back to the older copy, report the
   skipped file and exit 5;
3. on a split world whose one partition holds every grid, under the same heap limit: it must fail
   with a non-zero exit other than 5 and leave no world behind (before SE-2278 an
   OutOfMemoryException while reading a save was reported as an unreadable save and skipped).

Needs SPACE_ENGINEERS_BIN64 (DedicatedServer64) and SPACE_ENGINEERS_ROOT (a folder with
Content/Data), as the tool does. Prints one PASS/FAIL line per check and exits 1 on any failure.
"""

import argparse
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SEED_ENTITIES = 4  # the entities of Test/Saves/Cluster-Simple
MIB = 1024 * 1024


def run(
    tool: Path, args: list[str], heap_mib: int | None, log: Path
) -> tuple[int, int, str, float]:
    """Runs the tool, returns (exit code, peak RSS in MiB, output, seconds)."""
    env = dict(os.environ)
    env.pop("DOTNET_GCHeapHardLimitPercent", None)
    if heap_mib:
        env["DOTNET_GCHeapHardLimit"] = hex(heap_mib * MIB)
    else:
        env.pop("DOTNET_GCHeapHardLimit", None)
    started = time.monotonic()
    with open(log, "w") as out:
        process = subprocess.Popen(
            ["dotnet", str(tool), *args], stdout=out, stderr=subprocess.STDOUT, env=env
        )
        _, status, usage = os.wait4(process.pid, 0)
    process.returncode = os.waitstatus_to_exitcode(status)
    return (
        process.returncode,
        usage.ru_maxrss // 1024,
        log.read_text(),
        time.monotonic() - started,
    )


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
        help="tool that builds the fixture (default: --tool; to test a build without to-bulk)",
    )
    parser.add_argument("--grids", type=int, default=400)
    parser.add_argument("--per-partition", type=int, default=4)
    parser.add_argument("--blocks", type=int, default=5000)
    parser.add_argument(
        "--heap-mib", type=int, default=384, help="GC heap limit of the main run"
    )
    parser.add_argument(
        "--rss-limit-mib",
        type=int,
        default=768,
        help="peak RSS the main run must stay under",
    )
    parser.add_argument(
        "--work",
        type=Path,
        help="work folder (default: a new temporary one, removed at the end)",
    )
    options = parser.parse_args()

    work = options.work or Path(tempfile.mkdtemp(prefix="to-vanilla-memory-"))
    work.mkdir(parents=True, exist_ok=True)
    tool = options.tool.resolve()
    fixture_tool = (options.fixture_tool or options.tool).resolve()
    failures = 0

    def check(name: str, ok: bool, detail: str) -> None:
        nonlocal failures
        failures += not ok
        print(f"{'PASS' if ok else 'FAIL'} {name}: {detail}", flush=True)

    try:
        split, giant, world = work / "split", work / "giant", work / "vanilla"
        for path in (split, giant, world):
            shutil.rmtree(path, ignore_errors=True)
        seed = str(ROOT / "Test/Saves/Cluster-Simple")
        for args in (
            ["to-split", seed, str(split)],
            [
                "to-bulk",
                str(split),
                str(options.grids),
                str(options.per_partition),
                str(options.blocks),
            ],
            ["to-split", seed, str(giant)],
            [
                "to-bulk",
                str(giant),
                str(options.grids),
                str(options.grids),
                str(options.blocks),
            ],
        ):
            code, _, output, _ = run(fixture_tool, args, None, work / "fixture.log")
            if code != 0:
                print(
                    f"FAIL fixture: {' '.join(args[:1])} exited {code}\n{output[-2000:]}"
                )
                return 1
        expected = SEED_ENTITIES + options.grids
        stale = options.grids
        saves = sum(1 for _ in (split / "saves").glob("P-*/*.mps"))
        size = sum(p.stat().st_size for p in (split / "saves").glob("P-*/*.mps"))
        print(
            f"fixture: {saves} partition saves, {size / MIB:.0f} MiB, {expected} entities, {stale} stale copies"
        )

        code, peak, output, seconds = run(
            tool,
            ["to-vanilla", str(split), str(world)],
            options.heap_mib,
            work / "streamed.log",
        )
        written = re.search(r"wrote vanilla XML/PB world with (\d+) entities", output)
        left_out = re.search(r"(\d+) stale entity", output)
        check(
            "streamed",
            code == 0
            and written is not None
            and int(written.group(1)) == expected
            and left_out is not None
            and int(left_out.group(1)) == stale
            and "skipping" not in output
            and peak <= options.rss_limit_mib,
            f"exit {code}, {written.group(1) if written else '?'}/{expected} entities, "
            f"{left_out.group(1) if left_out else 0}/{stale} stale copies left out, peak RSS {peak} MiB "
            f"(limit {options.rss_limit_mib} MiB, heap limit {options.heap_mib} MiB), {seconds:.0f} s",
        )
        if code != 0:
            print(output[-3000:])

        # A torn newest save: the older generation of the same partition stands in for it.
        partition = sorted((split / "saves").glob("P-000000001*"))[0]
        good = partition / "g00000001-s00000001.mps"
        torn = partition / "g00000002-s00000001.mps"
        torn.write_bytes(good.read_bytes()[: good.stat().st_size // 2])
        code, _, output, _ = run(
            tool,
            ["to-vanilla", str(split), str(world)],
            options.heap_mib,
            work / "torn.log",
        )
        torn.unlink()
        written = re.search(r"wrote vanilla XML/PB world with (\d+) entities", output)
        check(
            "torn save",
            code == 5
            and written is not None
            and int(written.group(1)) == expected
            and "skipped 1 unreadable save file(s); 0 partition(s) had no readable save"
            in output,
            f"exit {code} (want 5), {written.group(1) if written else '?'}/{expected} entities",
        )

        shutil.rmtree(world, ignore_errors=True)
        code, _, output, _ = run(
            tool,
            ["to-vanilla", str(giant), str(world)],
            options.heap_mib,
            work / "giant.log",
        )
        check(
            "out of memory",
            code not in (0, 5)
            and not world.exists()
            and "OutOfMemoryException" in output
            and "at Tool.<Run>g__InitializeSerializers" not in output
            and "skipping" not in output,
            f"exit {code} (want a failure), world {'left behind' if world.exists() else 'removed'}, "
            f"{output.count('skipping')} save(s) skipped",
        )
    finally:
        if not options.work:
            shutil.rmtree(work, ignore_errors=True)
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
