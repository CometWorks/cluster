"""Shared helpers of the save rigs. The save pipeline scenarios that lived here (adaptive save clock, replica
fetch, retention) tested partition saves and went with the partitions (SE-2946).
"""

from __future__ import annotations

import time

from cluster import ClusterError, wait_until

START_BEACON = 114315348218176327


def _poll(predicate, timeout: float):
    """wait_until that answers None instead of raising: the caller turns the outcome into a check."""
    try:
        return wait_until(predicate, timeout, "condition")
    except ClusterError:
        return None


def unit_stamp(bench, unit: int) -> int:
    return (
        bench.cluster.get(f"/registry/unit-copies/stamp?unit={unit}").get("stamp") or 0
    )


def capture_units(bench, node: str, units, timeout: float = 120) -> None:
    """Get a fresh Registry save of each unit. A write in flight might predate this call, so require two writes."""
    units = set(units)
    if not units:
        raise ValueError("no units to save")

    def queued():
        nodes = bench.trigger("save", node=node)["nodes"]
        if len(nodes) != 1 or nodes[0].get("error"):
            raise ClusterError(f"save trigger on {node}: {nodes}")
        return units <= set(nodes[0]["result"]["queued"])

    for _ in range(2):
        before = {unit: unit_stamp(bench, unit) for unit in units}
        wait_until(queued, timeout, f"{node} to queue saves of {units}")
        missing = set(units)
        progressed = time.monotonic()

        def saved():
            nonlocal progressed
            for unit in list(missing):
                if unit_stamp(bench, unit) > before[unit]:
                    missing.remove(unit)
                    progressed = time.monotonic()
            # A capture already in flight can finish after the trigger and reset the dirty flag.
            if missing and time.monotonic() - progressed > 3:
                queued()
                progressed = time.monotonic()
            return not missing

        wait_until(saved, timeout, f"new saves of {units} on {node}")


def wait_served(bench, unit: int, timeout: float) -> str:
    """Wait for a live simulation, not just a Registry assignment."""
    from scenarios import _all_partitions

    def serving():
        owner = _all_partitions(bench).get(unit)
        if owner and bench.node_units(owner).get(unit, {}).get("role") == "sim":
            return owner

    return wait_until(serving, timeout, f"a live owner for unit {unit}")


def save_region(bench, units: dict[str, int]) -> None:
    """The main Registry must already hold the remote probes before we cut the link."""
    for node, unit in units.items():
        capture_units(bench, node, [unit])
    saved = {unit: unit_stamp(bench, unit) for unit in units.values()}
    index = bench.cluster.get("/registry/unit-copies/index")
    stamps = {row["Unit"]: row["Stamp"] for row in index["Units"]}
    bench.record("region-save-stamps", saved)
    if not saved or any(
        stamps.get(unit, 0) < stamp or stamp <= 0 for unit, stamp in saved.items()
    ):
        raise ClusterError(f"missing remote saves from the Registry index: {saved}")


def recovered_on(bench, units: dict[str, int], node: str):
    """Check the main node directly. The control endpoints across the broken link may not answer."""
    from scenarios import _all_partitions

    owners = _all_partitions(bench)
    if not all(owners.get(unit) == node for unit in units.values()):
        return None
    live = bench.node_units(node)
    if all(live.get(unit, {}).get("role") == "sim" for unit in units.values()):
        return {name: (node, unit) for name, unit in units.items()}
