"""SE-3421: the calculation of a base's offline production is cut off by OfflineCompensationMaxSeconds halfway.

    python Test/offline_cutoff_scenario.py [--hours 70] [--whole] [--stock 1] [--limit SECONDS]

WA + node-1 + node-2, no client. A made-up base with 72 refineries and assemblers with stock, 240 reactors, 180 batteries and
300 containers is unloaded. The accounting clock of the nodes then jumps ahead (/accounting-clock-shift), and node-2 loads it.
The limit is the default unless --limit sets it. It is back with all blocks, its stock and batteries changed by what was credited, and the next unload
and load credits only its own time. With --whole the calculation must get to the end within the limit instead (SE-3428).
With --stock 1 the ore lasts about 2 h, with 150 more than 70 h.
"""

import argparse
import json
import re
import shutil
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from flip_scenario import CONFIG, N1, N2, node, row

FRAMES_AN_HOUR = 225000


def scenario(bench, hours: float, whole_time: bool, stock: int, limit: float | None) -> None:
    c = bench.cluster
    # In Creative there is nothing to calculate.
    world = bench.run_root.parent / f"{bench.run_root.name}-templates" / "survival"
    shutil.rmtree(world, ignore_errors=True)
    shutil.copytree(bench_module.HOST.package / "examples/Cluster-Simple", world)
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        text = (world / name).read_text()
        (world / name).write_text(text.replace("<GameMode>Creative<", "<GameMode>Survival<"))
        if stock > 1:  # room for it
            text, found = re.subn(
                r"<BlocksInventorySizeMultiplier>[^<]*<",
                f"<BlocksInventorySizeMultiplier>{2 * stock}<",
                (world / name).read_text(),
            )
            assert found == 1, "no BlocksInventorySizeMultiplier"
            (world / name).write_text(text)
    c.config.world_template = world
    c.kill()
    c.prepare(wipe=True)
    for name in (N1, N2) if limit else ():
        folder = bench.run_root / f"{name}-data"
        folder.mkdir(exist_ok=True)
        (folder / "Concealment.cfg").write_text(
            f"<Settings><OfflineCompensationMaxSeconds>{limit}</OfflineCompensationMaxSeconds></Settings>"
        )
    c.start([N1, N2, "wa-1"])
    c.wait_ready(nodes=[N1, N2, "wa-1"])
    c.handover_config(CONFIG)
    time.sleep(45)  # a node that has just started credits nothing (SE-3156)
    made = node(bench, N1, f"/factory-spawn?x=0&y=300000&z=0&stock={stock}", "POST")
    unit = made["grid"]
    time.sleep(3)
    try:
        c.post(f"/registry/units/create?unit={unit}&node={N1}")
    except Exception as exception:  # noqa: BLE001 - the unit pass was faster
        if "already has an owner row" not in str(exception):
            raise
    wait_until(lambda: row(bench, unit)["Owner"]["Node"] == N1, 60, "node-1 owns the base")
    time.sleep(20)

    def state(name: str) -> dict:
        return node(bench, name, f"/factory-state?grid={unit}")

    def away(label: str, source: str, target: str, shift: float) -> tuple[dict, str, dict, dict]:
        first, at = state(source), time.time()
        bench.check(
            f"{label}: the base works",
            first["producing"] > 0 and first["energy"] > 0,
            [first["producing"], first["energy"]],
        )
        time.sleep(5)
        before, online = state(source), time.time()
        pace = {
            k: abs(v - first["items"].get(k, 0)) / (online - at) for k, v in before["items"].items()
        }
        c.post(f"/registry/units/unload?unit={unit}")
        wait_until(lambda: row(bench, unit)["Offline"], 180, f"{label}: offline", 0.2)
        online = time.time() - online
        for name in (N1, N2):
            node(bench, name, f"/accounting-clock-shift?frames={int(shift)}", "POST")
        log = bench.run_root / f"{target}.log"
        size, at = log.stat().st_size, time.time()
        c.post(f"/registry/units/load?unit={unit}&node={target}")
        wait_until(lambda: state(target).get("physics"), 300, f"{label}: loaded", 0.2)
        took = round(time.time() - at, 1)
        after = state(target)
        lines = log.read_bytes()[size:].decode(errors="replace").splitlines()
        found = [x for x in lines if "offline compensation {" in x]
        wake = [
            x[x.index("offline compensation wake") :]
            for x in lines
            if "offline compensation wake" in x
        ]
        skipped = [x[-200:] for x in lines if "compensation skipped" in x]
        bench.check(f"{label}: one group was credited", len(found) == 1, str(skipped or len(found)))
        result = json.loads(found[0][found[0].index("{") :])
        print(f"  {label}: loaded in {took} s, {wake}", flush=True)
        print(
            "  "
            + json.dumps(
                {
                    k: result[k]
                    for k in (
                        "FromFrame",
                        "CompensatedTo",
                        "Frames",
                        "Events",
                        "Capped",
                        "EnergyDelta",
                        "ItemDelta",
                    )
                }
            ),
            flush=True,
        )
        bench.check(
            f"{label}: all blocks are back",
            [after[k] for k in ("blocks", "fat", "physics")]
            == [before[k] for k in ("blocks", "fat", "physics")],
            [after["blocks"], after["fat"]],
        )
        # It also worked while it was still or already in the world.
        seconds = online + 10
        off = {}
        for item in before["items"].keys() | after["items"].keys():
            got = after["items"].get(item, 0) - before["items"].get(item, 0)
            due = float(
                result["ItemDelta"].get(
                    item.replace("MyObjectBuilder_", ""), result["ItemDelta"].get(item, 0)
                )
            )
            room = 1.5 * pace.get(item, 0) * seconds + 0.01 * abs(due) + 1
            if item.endswith("/Uranium"):
                room += 0.1 * 240  # each reactor takes its fuel for a while at once
            off[item] = [round(got, 1), round(due, 1), round(room, 1), abs(got - due) <= room]
        bench.check(
            f"{label}: the stock changed by what was credited",
            all(x[3] for x in off.values()),
            json.dumps(off),
        )
        energy = after["energy"] - before["energy"]
        bench.check(
            f"{label}: the batteries changed by what was credited",
            abs(energy - result["EnergyDelta"]) < 0.05 * before["energy"] + 1,
            [round(energy, 2), round(result["EnergyDelta"], 2)],
        )
        return result, " ".join(wake), before, after

    shift = hours * FRAMES_AN_HOUR
    result, wake, _, after = away("hours offline", N1, N2, shift)
    cut = re.search(
        r"cut off by OfflineCompensationMaxSeconds=(\S+) after (\d+) events: (\d+) of (\d+) frames",
        wake,
    )
    if whole_time:
        bench.check("the calculation got to the end", cut is None and not result["Capped"], wake)
        bench.check(
            "the whole time was credited", result["Frames"] >= shift, [result["Frames"], int(shift)]
        )
    else:
        bench.check("the calculation was cut off", cut is not None, wake)
        done, whole = int(cut[3]), int(cut[4])
        bench.check(
            "a part of the time was credited", 0 < done < whole and whole >= shift, [done, whole]
        )
    time.sleep(20)
    bench.check("the base works on", state(N2)["producing"] > 0, state(N2)["producing"])
    again, _, _, _ = away("a second time", N2, N1, shift)
    bench.check(
        "nothing is credited again",
        again["FromFrame"] >= result["CompensatedTo"] and again["Frames"] < 60 * 62.5,
        [result["CompensatedTo"], again["FromFrame"], again["Frames"]],
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--hours", type=float, default=70)
    parser.add_argument("--whole", action="store_true")
    parser.add_argument("--stock", type=int, default=1)
    parser.add_argument("--limit", type=float)
    args = parser.parse_args()

    def run(bench):
        scenario(bench, args.hours, args.whole, args.stock, args.limit)

    run.regular_nodes = 2
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime(
        "%Y%m%d-%H%M%SZ-cutoff"
    )
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run, "P2-OFFLINE-CUTOFF", "SE-3421: a long calculation is cut off", "2", results
    )
    for item in outcome.checks:
        print(("PASS " if item.passed else "FAILED ") + f"{item.label} - {str(item.detail)[:900]}")
    print("PASS" if outcome.passed else f"FAIL {outcome.error or ''}")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
