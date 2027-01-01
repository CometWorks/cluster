"""Which grids of older rounds of the split leg a client stopped showing, and for how long.

As a script, on the files of a finished row: lost_grids.py SPLIT.json PROBE.jsonl[.gz] [KILL_UNIX_SECONDS]
"""

import gzip
import json
import sys
from pathlib import Path


def lost_grids(events: list[dict], rounds: list[dict], kills: list[dict]) -> dict:
    """The gaps in what a client shows. events: its probe's rows. rounds: {"at": Unix time, "grids": ids}, in order. A grid
    counts once the next round has begun: in its own round it falls apart and moves. kills: {"at": Unix time, "grids": the
    ids the killed node simulated}, whose gaps from then on are the test's."""
    older = {
        grid: rounds[number + 1]["at"] if number + 1 < len(rounds) else float("inf")
        for number, each in enumerate(rounds)
        for grid in each["grids"]
    }
    end = max((row["t"] for row in events), default=0) / 1000
    left: dict[int, float] = {}
    gaps: list[dict] = []
    swapped = 0

    def gap(grid: int, start: float, stop: float, back: bool) -> None:
        nonlocal swapped
        if start < older[grid]:
            return
        if (
            back and stop - start < 0.1
        ):  # another entity in the same frames: nobody sees it
            swapped += 1
        else:
            gaps.append(
                {
                    "grid": grid,
                    "at": round(start, 1),
                    "seconds": round(stop - start, 1),
                    "back": back,
                    "killed": any(
                        start >= each["at"] and grid in each["grids"] for each in kills
                    ),
                }
            )

    for row in events:
        grid = row.get("id")
        if grid not in older:
            continue
        if row["e"] == "grid-":
            left[grid] = row["t"] / 1000
        elif row["e"] == "grid+" and grid in left:
            gap(grid, left.pop(grid), row["t"] / 1000, True)
    for grid, start in left.items():
        gap(grid, start, end, False)
    wrong = [each for each in gaps if not each["killed"]]
    now = most = 0
    when = None
    # At the same moment one comes back before the next one leaves.
    for at, step in sorted(
        [(each["at"], 1) for each in wrong]
        + [(each["at"] + each["seconds"], -1) for each in wrong]
    ):
        now += step
        if now > most:
            most, when = now, at
    return {
        "gaps": len(wrong),
        "at once": most,
        "when": when,
        "longest": max((each["seconds"] for each in wrong), default=0),
        "never back": sum(not each["back"] for each in wrong),
        "of the killed node": len(gaps) - len(wrong),
        "swapped at once": swapped,
        "list": wrong,
    }


def main() -> None:
    rows = json.loads(Path(sys.argv[1]).read_text())
    probe = Path(sys.argv[2])
    with gzip.open(probe, "rt") if probe.suffix == ".gz" else probe.open() as file:
        events = [json.loads(line) for line in file if line.endswith("}\n")]
    first: dict[int, float] = {}
    for row in events:
        if row["e"] == "grid+":
            first.setdefault(row["id"], row["t"] / 1000)
    # The folder keeps the file of the row before, whose entity ids can be the same.
    rounds = [
        {
            "at": row.get("at") or first.get(row["whole"], 0),
            "grids": {row["whole"], *map(int, row["owner"])},
        }
        for row in rows
    ]
    if any(not each["at"] for each in rounds):
        print("WARNING: the client never showed the station of a round")
    # The last round kills node-1, which has the parts of the rounds that moved.
    kills = [
        {
            "at": float(at),
            "grids": {int(g) for r in rows for g in r["node-1 simulates"]},
        }
        for at in sys.argv[3:]
    ]
    found = lost_grids(events, rounds, kills)
    found["list"] = found["list"][:12]
    print(json.dumps(found))


if __name__ == "__main__":
    main()
