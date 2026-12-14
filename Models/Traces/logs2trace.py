#!/usr/bin/env python3
"""Turn the logs of recorded cluster runs into handover traces for HandoverTrace.tla.

    logs2trace.py OUT_DIR RUN_DIR_OR_LOG...

A run is a folder with a gateway.log (rig results) or a single gateway.log / host.log (live
cluster). Every folder below an argument that holds a gateway.log is one run. Node logs
(node-*.log next to the gateway.log) add the node side when they are there.

Output: OUT_DIR/episodes.jsonl (one line per episode: run, partition, transfer ids, shape) and
OUT_DIR/shapes/<shape>.json (the distinct event sequences, which is what gets model checked).
README.md in this folder describes the events and the episode rule.
"""

import hashlib
import json
import re
import sys
from collections import defaultdict
from pathlib import Path

GW_LINE = re.compile(r"handover transferId=(\S+) partition=(\d+) state=(\S+)")
LEASE_LINE = re.compile(r"lease expired partition=(\d+) node=(\S+) epoch=(\d+) generation=(\d+)")
NODE_LINE = re.compile(r"handover_phase transferId=(\S+) partition=(\d+) phase=(\w+)(.*)")
RECOVER_LINE = re.compile(r"recovery claimed partition (\d+) ")
NODE_FILE = re.compile(r"^(node-\d+)\.log")
CLOCK = re.compile(r"(?:^|[ \]])(\d\d):(\d\d):(\d\d)(\.\d+)?")

# Two logs are ordered against each other only where their timestamps differ by more than this
# (seconds): the Gateway's lines have whole seconds, and a region host's clock may be off.
CLOCK_MARGIN = 5.0


def clock(line):
    """Seconds since midnight of the line's first time of day, None without one."""
    m = CLOCK.search(line[:60])
    return m and int(m[1]) * 3600 + int(m[2]) * 60 + int(m[3]) + float(m[4] or 0)


def zone_offset(node_time, gateway_time):
    """The whole quarter hours a node's clock is ahead of the Gateway's: a region host in another
    time zone, or one log in UTC and the other in local time."""
    if node_time is None or gateway_time is None:
        return 0
    return round(((node_time - gateway_time + 43200) % 86400 - 43200) / 900) * 900


def earlier(a, b):
    """Whether time of day a is clearly before b (a run is far shorter than half a day)."""
    return a is not None and b is not None and CLOCK_MARGIN < (b - a) % 86400 < 43200


# Gateway states the model has a step or a visible condition for. Everything else (client
# switching, the durable tee, presync, pauses) is outside the model and dropped.
GW_STATES = {
    "begun",
    "captured",
    "prepared",
    "imported",
    "active",
    "committed",
    "target-committed",
    "released",
    "discarded",
    "discard-not-found",
    "source-thawed",
    "source-thaw-not-found",
    "source-released-stale",
    "aborted",
    "source-held",
    "restart-abort",
    "restart-complete",
    "restart-recover",
}
SETTLED = {"released", "aborted", "restart-abort", "restart-complete", "restart-recover"}

# Node phases that are one handler of the model each. The staged import logs several phases;
# import_finish is the one that leaves the copy imported (older builds: import).
NODE_PHASES = {
    "capture": "capture",
    "prepare_import": "prepare",
    "import_finish": "import",
    "import": "import",
    "commit": "commit",
    "release": "release",
    "discard": "discard",
    "thaw": "thaw",
}


def runs_of(arg):
    path = Path(arg)
    if path.is_file():
        return [(path, [])]
    found = []
    for gateway in sorted(path.rglob("gateway.log")):
        nodes = sorted(p for p in gateway.parent.iterdir() if NODE_FILE.match(p.name))
        found.append((gateway, nodes))
    return found


def read_run(gateway, node_logs):
    """Returns partition -> episodes, each a dict with the Gateway and node event lists."""
    gw = defaultdict(list)  # partition -> [(kind, transfer or node)]
    merged = set()  # transfers whose prepare rode in the import call (SE-2221)
    dropped = defaultdict(int)
    with open(gateway, errors="replace") as lines:
        for line in lines:
            if m := GW_LINE.search(line):
                transfer, partition, state = m.groups()
                if state == "prepared" and " with=import" in line:
                    # Builds that send the prepare with the import log this before the call.
                    dropped["prepared with=import"] += 1
                    merged.add(transfer)
                elif state in GW_STATES:
                    gw[partition].append((state, transfer, clock(line)))
                else:
                    dropped[state] += 1
            elif m := LEASE_LINE.search(line):
                gw[m.group(1)].append(("lease-expired", m.group(2), clock(line)))
    begun = {t: at for events in gw.values() for kind, t, at in events if kind == "begun"}
    node = defaultdict(lambda: defaultdict(list))  # transfer -> node -> [(kind, time, line)]
    recovered = defaultdict(list)  # partition -> [(node, time, line)]
    for log in node_logs:
        name = NODE_FILE.match(log.name).group(1)
        offset, claims = None, []
        with open(log, errors="replace") as lines:
            for number, line in enumerate(lines):
                if m := RECOVER_LINE.search(line):
                    claims.append((m.group(1), clock(line), number))
                    continue
                m = NODE_LINE.search(line)
                if not m or m.group(3) not in NODE_PHASES or " error=" in m.group(4):
                    continue
                at = clock(line)
                if offset is None and m.group(1) in begun:
                    offset = zone_offset(at, begun[m.group(1)])
                at = at if at is None else at - (offset or 0)
                node[m.group(1)][name].append((NODE_PHASES[m.group(3)], at, number))
        for partition, at, number in claims:
            recovered[partition].append((name, at if at is None else at - (offset or 0), number))

    episodes = []
    for partition, events in gw.items():
        current, open_transfers = None, set()
        for kind, subject, at in events:
            if kind == "lease-expired":
                # Between handovers a lease expiry is the node lifecycle model's business.
                if current and open_transfers:
                    current["gw"].append((kind, subject, at))
                continue
            if kind == "begun" and not open_transfers:
                current = {
                    "partition": partition,
                    "transfers": [],
                    "gw": [],
                    "node": {},
                    "merged": False,
                }
                episodes.append(current)
            if current is None:  # the log starts in the middle of a handover
                continue
            if subject not in current["transfers"]:
                if kind != "begun":
                    continue  # a transfer from before the log began
                current["transfers"].append(subject)
                open_transfers.add(subject)
            current["gw"].append((kind, subject, at))
            if kind in SETTLED:
                open_transfers.discard(subject)
    for episode in episodes:
        cut = set()
        episode["merged"] = any(t in merged for t in episode["transfers"])
        for transfer in episode["transfers"]:
            for name, kinds in node.get(transfer, {}).items():
                # A handover starts with capture on its source and prepare on its target. A log
                # that shows a later phase first was cut (the rigs keep the tail of long logs),
                # and a node with a cut log cannot be held to "every change is logged".
                if kinds[0][0] not in ("capture", "prepare"):
                    dropped["(node log cut: " + name + ")"] += 1
                    cut.add(name)
                    continue
                # With the merged call the target's prepare is a part of its import.
                episode["node"].setdefault(name, []).extend(
                    (number, k, transfer, at)
                    for k, at, number in kinds
                    if not (k == "prepare" and transfer in merged)
                )
        # A recovery of the partition while the handover is open: the node's "recovery claimed".
        first, last = episode["gw"][0][2], episode["gw"][-1][2]
        for name, at, number in recovered.get(episode["partition"], []):
            if name not in cut and None not in (at, first, last):
                if 0 < (at - first) % 86400 < 43200 and 0 < (last - at) % 86400 < 43200:
                    episode["node"].setdefault(name, []).append((number, "recover", None, at))
        episode["node"] = {
            name: [event[1:] for event in sorted(events, key=lambda e: e[0])]
            for name, events in episode["node"].items()
        }
    return episodes, dropped


def shape_of(episode):
    """The episode with transfers numbered and nodes renamed in order of appearance."""
    transfer_no = {t: i + 1 for i, t in enumerate(episode["transfers"])}
    names = {}

    def node_name(real):
        return names.setdefault(real, f"n{len(names) + 1}")

    # A node event sits between the Gateway events clearly before it and clearly after it:
    # [kind, transfer, Gateway events it needs first, Gateway events it may come after].
    times = [at for _, _, at in episode["gw"]]
    logged = {
        node_name(n): [
            [
                k,
                transfer_no.get(t, 0),
                sum(earlier(g, at) for g in times),
                len(times) - sum(earlier(at, g) for g in times),
            ]
            for k, t, at in evs
        ]
        for n, evs in sorted(episode["node"].items())
    }
    gw = [
        [k, 0, node_name(s)] if k == "lease-expired" else [k, transfer_no[s], ""]
        for k, s, _ in episode["gw"]
    ]
    while len(names) < 2:
        node_name(f"unnamed-{len(names)}")
    return {
        "transfers": len(transfer_no),
        "merged": episode["merged"],
        "nodes": sorted(names.values()),
        "gw": gw,
        "node": logged,
    }


def main():
    if len(sys.argv) < 3:
        sys.exit(__doc__)
    out = Path(sys.argv[1])
    (out / "shapes").mkdir(parents=True, exist_ok=True)
    shapes, dropped_total, runs, transfers = {}, defaultdict(int), 0, 0
    with open(out / "episodes.jsonl", "w") as index:
        for arg in sys.argv[2:]:
            for gateway, node_logs in runs_of(arg):
                episodes, dropped = read_run(gateway, node_logs)
                runs += 1
                for state, count in dropped.items():
                    dropped_total[state] += count
                for episode in episodes:
                    shape = shape_of(episode)
                    text = json.dumps(shape, sort_keys=True)
                    key = hashlib.sha1(text.encode()).hexdigest()[:12]
                    shapes[key] = text
                    transfers += len(episode["transfers"])
                    index.write(
                        json.dumps(
                            {
                                "run": str(
                                    gateway.parent
                                    if node_logs or gateway.name == "gateway.log"
                                    else gateway
                                ),
                                "log": gateway.name,
                                "partition": episode["partition"],
                                "transfers": episode["transfers"],
                                "nodeLogs": sorted(episode["node"]),
                                "shape": key,
                            }
                        )
                        + "\n"
                    )
    for key, text in shapes.items():
        (out / "shapes" / f"{key}.json").write_text(text + "\n")
    print(f"{runs} runs, {transfers} handovers, {len(shapes)} distinct shapes -> {out}")
    if dropped_total:
        print(
            "outside the model or unusable, dropped: "
            + ", ".join(f"{s} {n}" for s, n in sorted(dropped_total.items()))
        )


if __name__ == "__main__":
    main()
