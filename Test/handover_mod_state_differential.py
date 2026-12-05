"""SE-2180: hand over one block of each cause that made the cluster refuse mod grids, standalone vs cluster.

A WeaponCore weapon and a Defense Shields emitter rewrite their mod storage while the gate serializes
them, a DNSK dispenser gets its items from its definition at load, a Parachutes door's leaves are
created without entity ids on the importing node, and the fixture rewrites a cargo container's storage
from its update loop after the block arrives, as the Defense Shields controllers do. PASS when every
handover is verified with no residuals, no node logs the old refusal or the duplicate key, the door
leaves are thawed, node-2 rewrote the cargo storage before the gate, and node-2 reports the same
blocks as the standalone server.
"""

import re

# mod_staging first: its bench import puts Cli/ on sys.path for cluster
from mod_staging import command, main, run_staged
from cluster import ClusterError, wait_until
from scenarios import force_handover
from scenarios_ext import gate_residuals

# Dependencies first: WeaponCore, Defense Shields, DNSK's base and DNSK, Parachutes
MODS = ["3154371364", "3154379105", "758597413", "1608841667", "644104483"]
PROBE = "9991845180"
SPAWNED = r"handover_mod_state spawned grids=(\S+)"
REFUSALS = (
    "Frozen source and imported target object builders differ",
    "An item with the same key has already been added",
)


def spawn(bench, role, offset):
    command(bench, role, PROBE, "spawn", str(offset))
    ids = re.search(SPAWNED, bench.cluster.wait_node_log(role, SPAWNED, 120))[1]
    if not all(part.isdigit() for part in ids.split(",")):
        raise ValueError(f"{role} could not spawn every probe block: {ids}")
    return ids


def report(bench, role, name, ids):
    """grid id -> (subtype, leaves, frozen leaves); mod storage key counts go to the record only."""
    command(bench, role, PROBE, f"report-{name}", ids)
    pattern = rf"handover_mod_state report={name} (.+)"
    line = re.search(pattern, bench.cluster.wait_node_log(role, pattern, 60))[1]
    blocks, storage = {}, {}
    for entry in line.split():
        grid, *fields = entry.split(":")
        if fields == ["missing"]:
            blocks[grid] = "missing"
            continue
        subtype, *values = fields
        values = dict(value.split("=") for value in values)
        blocks[grid] = (subtype, int(values["leaves"]), int(values["frozenLeaves"]))
        storage[subtype] = int(values["storage"])
    return blocks, storage


def node_lines(bench, role, text):
    root = bench.cluster.config.root
    logs = [root / f"{role}.log", *(root / f"{role}-data").glob("*.log")]
    return [
        line
        for log in logs
        if log.is_file()
        for line in log.read_text(errors="replace").splitlines()
        if text in line
    ]


def measure(bench, roles, issuer, reference):
    if reference is None:
        ids = spawn(bench, issuer, 0)
        blocks, storage = report(bench, issuer, "a", ids)
        ok = all(
            value != "missing" and value[2] == 0 for value in blocks.values()
        ) and any(value[1] >= 2 for value in blocks.values())
        return {
            "blocks": sorted(blocks.values()),
            "storage": storage,
            "result": "PASS" if ok else "INCONCLUSIVE",
        }
    ids = spawn(bench, "node-1", 0)
    grids = [int(grid) for grid in ids.split(",")]

    def placed():
        snapshot = bench.diag("entities")
        places = [bench.entity_owner(snapshot, grid) for grid in grids]
        return places if all(len(p) == 1 for p in places) else None

    def on_node_2():
        places = placed()
        return places if places and all(p[0][0] == "node-2" for p in places) else None

    partitions = sorted(
        {p[0] for p in wait_until(placed, 60, "probe grids in partitions")}
    )
    try:
        for source, partition in partitions:
            if source != "node-2":
                force_handover(bench, source, "node-2", partition)
        wait_until(on_node_2, 90, "probe grids owned by node-2")
    except ClusterError as exc:
        # Before the fix the gate refused the handover (HTTP 500): a regression, not a broken rig.
        return {"partitions": partitions, "handover_error": str(exc), "result": "DIFF"}
    gate = {
        partition: gate_residuals(bench, "node-2", partition)
        for _, partition in partitions
    }
    refused = {text: len(node_lines(bench, "node-2", text)) for text in REFUSALS}
    thawed = node_lines(bench, "node-2", "frozen_without_id thawed=")
    rewritten = node_lines(bench, "node-2", "handover_mod_state rewrote storage")
    blocks, storage = report(bench, "node-2", "b", ids)
    same = sorted(blocks.values()) == reference["blocks"]
    ok = (
        all(residuals == 0 for residuals in gate.values())
        and not any(refused.values())
        and thawed
        and rewritten
        and all(re.search(r"thawed=(\d+) of=\1 ", line) for line in thawed)
    )
    return {
        "partitions": partitions,
        "gate": gate,
        "refused": refused,
        "thawed": thawed,
        "rewritten": rewritten,
        "blocks": sorted(blocks.values()),
        "storage": storage,
        "result": "PASS" if ok and same else "DIFF",
    }


def run(corpus, results):
    return run_staged(
        corpus,
        results,
        scenario="HANDOVER-MOD-STATE",
        title="Mod block handover: storage, dispenser items and door leaves (SE-2180)",
        mods=MODS,
        probe=PROBE,
        fixture="HandoverModStateFixture",
        measure=measure,
    )


if __name__ == "__main__":
    main(run, __doc__)
