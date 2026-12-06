#!/usr/bin/env python3
"""Check the traces that logs2trace.py wrote against the Handover model with TLC.

    validate.py OUT_DIR [--per-run] [--shard I/N | --merge]

Each distinct shape is checked once. A shape is tried against the variants of the model and with a
growing budget of failures (node crashes, Gateway crashes, timeouts); the first combination that
accepts it is recorded. A shape no combination accepts is rejected, with the event it stopped at.
Writes OUT_DIR/results.json and prints a summary; --per-run adds one PASS/FAIL line per run.
Exit code 1 when a trace was rejected. --shard I/N checks every Nth shape and writes
results.I-N.json, for runs spread over several machines; --merge prints the summary over them.

Environment: MODELS_HEAP (default 1g), MODELS_STATE_DIR (default OUT_DIR/tlc), MODELS_JOBS (shapes
checked at a time, default 1), MODELS_MAX_FAILURES (largest failure budget tried, default 2),
MODELS_TLC_LOCK (a lock file: TLC runs under flock on it, for machines where several sessions share
the cores).
"""

import json
import os
import re
import shutil
import subprocess
import sys
from collections import Counter, defaultdict
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

MODELS = Path(__file__).resolve().parent.parent
HANDOVER = MODELS / "Handover"

# Tried in this order. main first: most recorded builds are from before the fixes.
VARIANTS = [
    ("main", dict(LateImportFence="FALSE", RecoverReleases="FALSE", CaptureFence="FALSE")),
    ("PR 263", dict(LateImportFence="TRUE", RecoverReleases="FALSE", CaptureFence="FALSE")),
    (
        "PR 263 and PR 308",
        dict(LateImportFence="TRUE", RecoverReleases="TRUE", CaptureFence="FALSE"),
    ),
]
# MODELS_MAX_FAILURES caps the budget: a rejected trace without node logs takes hours at 2.
FAILURE_BUDGETS = range(int(os.environ.get("MODELS_MAX_FAILURES", "2")) + 1)
# Every combination, the cheapest explanation first: inside the model before a running node that
# loses its lease (ZombieLapse), few failures before many.
LADDER = [
    (zombie, failures, variant, switches)
    for zombie in ("FALSE", "TRUE")
    for failures in FAILURE_BUDGETS
    for variant, switches in VARIANTS
]


def tla_string(value):
    return '"' + value + '"'


def data_module(shape):
    gateway = ", ".join(f'[e |-> "{e}", t |-> {t}, n |-> "{n}"]' for e, t, n in shape["gw"])

    def events(node):
        return ", ".join(
            f'[e |-> "{e}", t |-> {t}, lo |-> {lo}, hi |-> {hi}]'
            for e, t, lo, hi in shape["node"].get(node, [])
        )

    node = " @@ ".join(f'"{n}" :> <<{events(n)}>>' for n in shape["nodes"])
    return "\n".join(
        [
            "---- MODULE HandoverTraceData ----",
            "EXTENDS TLC",
            f"GwTrace == <<{gateway}>>",
            f"NodeTrace == {node}",
            "Logged == {" + ", ".join(tla_string(n) for n in sorted(shape["node"])) + "}",
            "====",
            "",
        ]
    )


def config(shape, switches, failures, zombie, safe):
    constants = dict(
        ZombieLapse=zombie,
        Nodes="{" + ", ".join(tla_string(n) for n in shape["nodes"]) + "}",
        MaxTransfers=max(shape["transfers"], 1),
        MaxNodeCrashes=failures,
        MaxGatewayCrashes=failures,
        MaxSpuriousFails=failures,
        MergedCalls="TRUE" if shape.get("merged") else "FALSE",
        **switches,
    )
    return "\n".join(
        ["SPECIFICATION TraceSpec", "CONSTANTS"]
        + [f"    {k} = {v}" for k, v in constants.items()]
        + ["CHECK_DEADLOCK FALSE"]
        + (
            ["INVARIANT NotAcceptedSafely", "CONSTRAINT Safe"]
            if safe
            else ["INVARIANT NotAccepted"]
        )
        + [""]
    )


def run_tlc(work, jar):
    command = [
        "java",
        "-Xmx" + os.environ.get("MODELS_HEAP", "1g"),
        "-XX:+UseParallelGC",
        # TLC unpacks its standard modules into the temporary folder: one per process.
        f"-Djava.io.tmpdir={work / 'tmp'}",
        "-cp",
        str(jar),
        "tlc2.TLC",
        "-workers",
        "1",
        "-metadir",
        str(work / "states"),
        "-config",
        "Trace.cfg",
        "HandoverTrace",
    ]
    if lock := os.environ.get("MODELS_TLC_LOCK"):
        command = ["flock", lock] + command
    (work / "tmp").mkdir(exist_ok=True)
    done = subprocess.run(command, cwd=work, capture_output=True, text=True)
    (work / "tlc.log").write_text(done.stdout + done.stderr)
    shutil.rmtree(work / "states", ignore_errors=True)
    return done.stdout


def check(shape, work, jar):
    work.mkdir(parents=True, exist_ok=True)
    for name in ("Handover.tla", "HandoverTrace.tla"):
        shutil.copy(HANDOVER / name, work / name)
    (work / "HandoverTraceData.tla").write_text(data_module(shape))
    stuck, accepted = None, None
    for zombie, failures, variant, switches in LADDER:
        # Once accepted, the rest of the ladder looks for an explanation that also stays safe.
        (work / "Trace.cfg").write_text(
            config(shape, switches, failures, zombie, accepted is not None)
        )
        out = run_tlc(work, jar)
        if "Invariant NotAccepted" in out:
            if accepted is not None:
                return dict(accepted, safe=True)
            accepted = dict(
                accepted=True, variant=variant, failures=failures, zombie=zombie == "TRUE"
            )
            shutil.copy(work / "tlc.log", work / "accepted.log")
            (work / "Trace.cfg").write_text(config(shape, switches, failures, zombie, True))
            if "Invariant NotAccepted" in run_tlc(work, jar):
                return dict(accepted, safe=True)
        elif "Model checking completed. No error has been found." not in out:
            return dict(accepted=False, error=f"TLC failed, see {work / 'tlc.log'}")
        elif accepted is None:
            stuck = stuck_at(shape, out)
    if accepted is not None:
        return dict(accepted, safe=False, log=str(work / "accepted.log"))
    return dict(accepted=False, stuck=stuck, log=str(work / "tlc.log"))


def stuck_at(shape, out):
    """The events each log would have had next at the longest prefix TLC reached."""
    reached = re.findall(r'<<"progress", (\d+), (.*?)>>', out.replace("\n", " "))
    gw_done, node_done = (int(reached[-1][0]), reached[-1][1]) if reached else (0, "")
    counts = {n: int(c) for n, c in re.findall(r'"?(\w+)"? (?::>|\|->) (\d+)', node_done)}
    waiting = []
    if gw_done < len(shape["gw"]):
        waiting.append(
            f"Gateway event {gw_done + 1} of {len(shape['gw'])}: " + shape["gw"][gw_done][0]
        )
    for node, events in shape["node"].items():
        done = counts.get(node, 0)
        if done < len(events):
            waiting.append(f"{node} event {done + 1} of {len(events)}: {events[done][0]}")
    return "; ".join(waiting)


def main():
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    out = Path(sys.argv[1])
    if subprocess.run([str(MODELS / "get-tlc.sh")]).returncode:
        sys.exit(2)
    jar = MODELS / ".tools" / "tla2tools.jar"
    state = Path(os.environ.get("MODELS_STATE_DIR", out / "tlc"))
    episodes = [json.loads(line) for line in open(out / "episodes.jsonl")]
    keys = sorted({e["shape"] for e in episodes})
    if "--shard" in sys.argv:  # --shard I/N: check every Nth shape only, write results.I-N.json
        part, parts = map(int, sys.argv[sys.argv.index("--shard") + 1].split("/"))
        keys = keys[part - 1 :: parts]
    if "--merge" in sys.argv:  # no checking: the summary over the results.*.json of all shards
        keys = []

    def check_key(key):
        shape = json.loads((out / "shapes" / f"{key}.json").read_text())
        return check(shape, state / key, jar)

    with ThreadPoolExecutor(int(os.environ.get("MODELS_JOBS", "1"))) as pool:
        results = dict(zip(keys, pool.map(check_key, keys)))
    if "--shard" in sys.argv:
        (out / f"results.{part}-{parts}.json").write_text(json.dumps(results, indent=1) + "\n")
        return 0
    if "--merge" in sys.argv:
        for shard in sorted(out.glob("results.*-*.json")):
            results.update(json.loads(shard.read_text()))
        if missing := {e["shape"] for e in episodes} - set(results):
            sys.exit(f"no verdict for {len(missing)} shapes: a shard is missing")
    (out / "results.json").write_text(json.dumps(results, indent=1) + "\n")

    handovers, unsafe = Counter(), 0
    by_run = defaultdict(lambda: [0, 0])
    how = Counter()
    for episode in episodes:
        result = results[episode["shape"]]
        count = len(episode["transfers"])
        good = result["accepted"] and result["safe"]
        handovers[result["accepted"]] += count
        by_run[episode["run"]][0 if good else 1] += count
        if result["accepted"]:
            unsafe += 0 if result["safe"] else count
            how[(result["zombie"], result["failures"], result["variant"])] += count
    if "--per-run" in sys.argv:
        for run, (ok, bad) in sorted(by_run.items()):
            print(
                f"{'PASS' if bad == 0 else 'FAIL'}  {run}  {ok} handovers follow the model, "
                f"{bad} do not"
            )
    print(
        f"{sum(handovers.values())} handovers in {len(by_run)} runs with handovers, "
        f"{len(results)} shapes: {handovers[True]} accepted ({unsafe} of them only through an "
        f"unsafe state), {handovers[False]} rejected"
    )
    for (zombie, failures, variant), count in sorted(how.items()):
        print(
            f"  accepted by {variant} with failure budget {failures}"
            + (", a running node losing its lease" if zombie else "")
            + f": {count}"
        )
    for key, result in results.items():
        if result["accepted"] and result["safe"]:
            continue
        hit = [e for e in episodes if e["shape"] == key]
        print(
            f"  {'UNSAFE' if result['accepted'] else 'REJECTED'} shape {key} "
            f"({len(hit)} episodes): "
            + (
                f"every behavior that explains it breaks a safety property; one is in "
                f"{result['log']}"
                if result["accepted"]
                else result.get("stuck", result.get("error", ""))
            )
        )
        for episode in hit[:5]:
            print(
                f"      {episode['run']} partition {episode['partition']} "
                f"transfer {' '.join(episode['transfers'])}"
            )
        if len(hit) > 5:
            print(f"      ... and {len(hit) - 5} more, see episodes.jsonl")
    return 1 if handovers[False] or unsafe else 0


if __name__ == "__main__":
    sys.exit(main())
