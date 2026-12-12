"""Summarize paired bench_partition_terrain outputs. Pass one directory per pair.

Each directory contains main/P2-TERRAIN and candidate/P2-TERRAIN. Keep drills
and scripted box cuts in separate comparisons. Use per-run medians so that
a slower arm's longer frame windows never count as additional trials.
"""

import json
from pathlib import Path
from statistics import median
import sys


def read(folder, key):
    return json.loads((folder / (key + ".json")).read_text())


def trial(folder):
    result = read(folder, "result")
    if not result["passed"]:
        raise ValueError(f"{folder} failed: {result['error']}")
    area = read(folder, "area")
    cuts = read(folder, "cuts")
    stats = result["exercised"]
    signature = (
        area["world"],
        area["storage"],
        area["low"],
        area["side"],
        area["source"],
        [row["sha256"] for row in cuts],
    )
    if cuts[-1]["sha256"] != stats["hash"]:
        raise ValueError(f"{folder} lost the last cut")
    a = read(folder, "before-cuts")
    b = read(folder, "after-cuts")
    save = read(folder, "save")
    reset = read(folder, "reset")
    values = {
        "captureMs": median(c["capturedMs"] for c in cuts),
        "readerMs": median(c["readerMs"] for c in cuts),
        "worstReaderMs": max(c["readerMs"] for c in cuts),
        "saveMs": save["elapsedMs"],
        "resetMs": reset["elapsedMs"],
        "coldMs": stats["coldMs"],
        "coldWithRestoreMs": stats["coldMs"] + (stats["restoreMs"] or 0),
        **read(folder, "before-restart"),
    }
    if stats["restoreMs"] is not None:
        values.update(
            durableMs=median(c["bothHoldersMs"] for c in cuts),
            restoreMs=stats["restoreMs"],
            peerTx=stats["peerTx"],
            peerRx=stats["peerRx"],
            holderBytes=stats["holderBytes"],
        )
    else:
        values["readerFetchBytes"] = (
            read(folder, "journal-end")["fetchWireBytes"]
            - read(folder, "journal-start")["fetchWireBytes"]
        )

    for label, nodes in (("wa", ["wa-1"]), ("servers", list(b))):
        for metric in ("heap", "rss"):
            values[label + metric.upper() + "MiB"] = (
                sum(b[n][metric] for n in nodes) / 2**20
            )
        values[label + "CoreEquivalents"] = sum(
            (b[n]["cpuMs"] - a[n]["cpuMs"])
            / (b[n]["timestampMs"] - a[n]["timestampMs"])
            for n in nodes
        )
    for phase, frames in (
        ("drill", read(folder, "cut-frames")),
        ("save", save["frames"]),
        ("transfer", read(folder, "handover-frames")),
        ("reset", reset["frames"]),
    ):
        for k in ("p99Ms", "maxMs"):
            values[phase + "_" + k] = max(f[k] for f in frames.values())
        for k in ("over50", "over100"):
            values[phase + "_" + k] = sum(f[k] for f in frames.values())
    return signature, values


def compare(folders):
    expected = None
    samples = {}
    for folder in folders:
        for arm in ("main", "candidate"):
            signature, values = trial(folder / arm / "P2-TERRAIN")
            if expected is not None and signature != expected:
                raise ValueError(f"Different source or cut sequence in {folder}/{arm}")
            expected = signature
            for key, value in values.items():
                samples.setdefault(key, {}).setdefault(arm, []).append(value)
    return {
        "pairs": [f.name for f in folders],
        "signature": expected,
        "medians": {
            key: {arm: round(median(seq), 3) for arm, seq in arms.items()}
            for key, arms in samples.items()
        },
        "samples": samples,
    }


if __name__ == "__main__":
    if len(sys.argv) < 2:
        sys.exit("Pass directories containing paired main and candidate results.")
    print(json.dumps(compare([Path(arg) for arg in sys.argv[1:]]), indent=2))
