"""SE-2472, SE-2473: hand over grids that the game or a mod changes on every load.

The fixture mod has a Remote Control subtype, whose autopilot component the game resets on load
because no container definition creates it, and it adds a block to an armor grid on the first update
after a server loads it, as VCZ Elevator adds its button panel. Neither is a transfer loss, so the
gate must not refuse them. PASS when every handover is verified with no residuals, no node logs the
refusal, the gate logs that it compared one autopilot and one added block as loaded, and node-2
holds the Remote Control and the grown armor grid. No Workshop item is needed.
"""

import re

# mod_staging first: its bench import puts Cli/ on sys.path for cluster
from mod_staging import command, main, run_staged
from cluster import ClusterError, wait_until
from handover_mod_state_differential import node_lines
from scenarios import force_handover
from scenarios_ext import gate_residuals

PROBE = "9992472180"
SPAWNED = r"handover_load_state spawned grids=(\S+)"
REFUSAL = "Frozen source and imported target object builders differ"


def spawn(bench, role):
    command(bench, role, PROBE, "spawn", "0")
    ids = re.search(SPAWNED, bench.cluster.wait_node_log(role, SPAWNED, 120))[1]
    if not all(part.isdigit() for part in ids.split(",")):
        raise ValueError(f"{role} could not spawn every probe block: {ids}")
    return ids


def report(bench, role, name, ids):
    """Sorted (subtype, block count) per grid, or "missing"."""
    command(bench, role, PROBE, f"report-{name}", ids)
    pattern = rf"handover_load_state report={name} (.+)"
    line = re.search(pattern, bench.cluster.wait_node_log(role, pattern, 60))[1]
    return sorted(entry.split(":", 1)[1] for entry in line.split())


def measure(bench, roles, issuer, reference):
    if reference is None:
        blocks = report(bench, issuer, "a", spawn(bench, issuer))
        expected = ["HandoverLoadRemote:blocks=1", "LargeBlockArmorBlock:blocks=1"]
        return {
            "blocks": blocks,
            "result": "PASS" if blocks == expected else "INCONCLUSIVE",
        }
    ids = spawn(bench, "node-1")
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
    as_loaded = node_lines(bench, "node-2", "handover gate compares as loaded")
    compared = {
        name: sum(
            int(n) for line in as_loaded for n in re.findall(rf"{name}=(\d+)", line)
        )
        for name in ("autopilots", "blocksAddedSince")
    }
    blocks = report(bench, "node-2", "b", ids)
    ok = (
        all(residuals == 0 for residuals in gate.values())
        and not node_lines(bench, "node-2", REFUSAL)
        and compared == {"autopilots": 1, "blocksAddedSince": 1}
        and blocks == ["HandoverLoadRemote:blocks=1", "LargeBlockArmorBlock:blocks=2"]
    )
    return {
        "partitions": partitions,
        "gate": gate,
        "compared": compared,
        "blocks": blocks,
        "result": "PASS" if ok else "DIFF",
    }


def run(corpus, results):
    return run_staged(
        corpus,
        results,
        scenario="HANDOVER-LOAD-STATE",
        title="Handover of state the game or a mod changes on every load (SE-2472, SE-2473)",
        mods=[],
        probe=PROBE,
        fixture="HandoverLoadStateFixture",
        measure=measure,
    )


if __name__ == "__main__":
    main(run, __doc__)
