#!/usr/bin/env python3
"""Check the traces that logs2trace.py wrote against the Handover model with TLC.

    validate.py OUT_DIR [--per-run]

Each distinct shape is checked once. A shape is tried against the variants of the model and with a
growing budget of failures (node crashes, Gateway crashes, timeouts); the first combination that
accepts it is recorded. A shape no combination accepts is rejected, with the event it stopped at.
Writes OUT_DIR/results.json and prints a summary; --per-run adds one PASS/FAIL line per run.
Exit code 1 when a trace was rejected.

Environment: MODELS_HEAP (default 1g), MODELS_STATE_DIR (default OUT_DIR/tlc), MODELS_TLC_LOCK
(a lock file: TLC runs under flock on it, for machines where several sessions share the cores).
"""
import json
import os
import re
import shutil
import subprocess
import sys
from collections import Counter, defaultdict
from pathlib import Path

MODELS = Path(__file__).resolve().parent.parent
HANDOVER = MODELS / "Handover"

# Tried in this order. main first: most recorded builds are from before the fixes.
VARIANTS = [
    ("main", dict(LateImportFence="FALSE", RecoverReleases="FALSE", CaptureFence="FALSE")),
    ("PR 263", dict(LateImportFence="TRUE", RecoverReleases="FALSE", CaptureFence="FALSE")),
]
FAILURE_BUDGETS = [0, 1, 2]


def tla_string(value):
    return '"' + value + '"'


def data_module(shape):
    def seq(events, with_node):
        return "<<" + ", ".join(
            f'[e |-> "{e[0]}", t |-> {e[1]}, n |-> "{e[2] if with_node else ""}"]' for e in events
        ) + ">>"

    node = " @@ ".join(
        f'"{n}" :> {seq(shape["node"].get(n, []), False)}' for n in shape["nodes"]
    )
    return "\n".join([
        "---- MODULE HandoverTraceData ----",
        "EXTENDS TLC",
        f"GwTrace == {seq(shape['gw'], True)}",
        f"NodeTrace == {node}",
        "Logged == {" + ", ".join(tla_string(n) for n in sorted(shape["node"])) + "}",
        "====",
        "",
    ])


def config(shape, switches, failures):
    constants = dict(
        Nodes="{" + ", ".join(tla_string(n) for n in shape["nodes"]) + "}",
        MaxTransfers=max(shape["transfers"], 1),
        MaxNodeCrashes=failures,
        MaxGatewayCrashes=failures,
        MaxSpuriousFails=failures,
        **switches,
    )
    return "\n".join(
        ["SPECIFICATION TraceSpec", "CONSTANTS"]
        + [f"    {k} = {v}" for k, v in constants.items()]
        + ["CHECK_DEADLOCK FALSE", "INVARIANT NotAccepted", ""]
    )


def run_tlc(work, jar):
    command = ["java", "-Xmx" + os.environ.get("MODELS_HEAP", "1g"), "-XX:+UseParallelGC",
               "-cp", str(jar), "tlc2.TLC", "-workers", "1", "-metadir", str(work / "states"),
               "-config", "Trace.cfg", "HandoverTrace"]
    if lock := os.environ.get("MODELS_TLC_LOCK"):
        command = ["flock", lock] + command
    done = subprocess.run(command, cwd=work, capture_output=True, text=True)
    (work / "tlc.log").write_text(done.stdout + done.stderr)
    shutil.rmtree(work / "states", ignore_errors=True)
    return done.stdout


def check(shape, work, jar):
    work.mkdir(parents=True, exist_ok=True)
    for name in ("Handover.tla", "HandoverTrace.tla"):
        shutil.copy(HANDOVER / name, work / name)
    (work / "HandoverTraceData.tla").write_text(data_module(shape))
    stuck = None
    for failures in FAILURE_BUDGETS:
        for variant, switches in VARIANTS:
            (work / "Trace.cfg").write_text(config(shape, switches, failures))
            out = run_tlc(work, jar)
            if "Invariant NotAccepted is violated" in out:
                return dict(accepted=True, variant=variant, failures=failures)
            if "Model checking completed. No error has been found." not in out:
                return dict(accepted=False, error=f"TLC failed, see {work / 'tlc.log'}")
            stuck = stuck_at(shape, out)
    return dict(accepted=False, stuck=stuck, log=str(work / "tlc.log"))


def stuck_at(shape, out):
    """The events each log would have had next at the longest prefix TLC reached."""
    reached = re.findall(r'<<"progress", (\d+), (.*?)>>', out.replace("\n", " "))
    gw_done, node_done = (int(reached[-1][0]), reached[-1][1]) if reached else (0, "")
    counts = {n: int(c) for n, c in re.findall(r'"(\w+)" :> (\d+)', node_done)}
    waiting = []
    if gw_done < len(shape["gw"]):
        waiting.append(f"Gateway event {gw_done + 1} of {len(shape['gw'])}: "
                       + shape["gw"][gw_done][0])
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
    results = {}
    for key in sorted({e["shape"] for e in episodes}):
        shape = json.loads((out / "shapes" / f"{key}.json").read_text())
        results[key] = check(shape, state / key, jar)
    (out / "results.json").write_text(json.dumps(results, indent=1) + "\n")

    handovers = Counter()
    by_run = defaultdict(lambda: [0, 0])
    how = Counter()
    for episode in episodes:
        result = results[episode["shape"]]
        count = len(episode["transfers"])
        handovers[result["accepted"]] += count
        by_run[episode["run"]][0 if result["accepted"] else 1] += count
        if result["accepted"]:
            how[(result["variant"], result["failures"])] += count
    if "--per-run" in sys.argv:
        for run, (ok, bad) in sorted(by_run.items()):
            print(f"{'PASS' if bad == 0 else 'FAIL'}  {run}  {ok} accepted, {bad} rejected")
    print(f"{sum(handovers.values())} handovers in {len(by_run)} runs with handovers, "
          f"{len(results)} shapes: {handovers[True]} accepted, {handovers[False]} rejected")
    for (variant, failures), count in sorted(how.items(), key=lambda x: (x[0][1], x[0][0])):
        print(f"  accepted by {variant} with failure budget {failures}: {count}")
    for key, result in results.items():
        if result["accepted"]:
            continue
        hit = [e for e in episodes if e["shape"] == key]
        print(f"  REJECTED shape {key} ({len(hit)} episodes): "
              + result.get("stuck", result.get("error", "")))
        for episode in hit[:5]:
            print(f"      {episode['run']} partition {episode['partition']} "
                  f"transfer {' '.join(episode['transfers'])}")
        if len(hit) > 5:
            print(f"      ... and {len(hit) - 5} more, see episodes.jsonl")
    return 1 if handovers[False] else 0


if __name__ == "__main__":
    sys.exit(main())
