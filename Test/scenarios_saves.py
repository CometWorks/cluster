"""Shared helpers of the save rigs. The save pipeline scenarios that lived here (adaptive save clock, replica
fetch, retention) tested partition saves and went with the partitions (SE-2946).
"""

from __future__ import annotations

from cluster import ClusterError, wait_until

START_BEACON = 114315348218176327



def _poll(predicate, timeout: float):
    """wait_until that answers None instead of raising: the caller turns the outcome into a check."""
    try:
        return wait_until(predicate, timeout, "condition")
    except ClusterError:
        return None


def _newest(bench, partition: int) -> dict | None:
    try:
        return bench.cluster.get(f"/registry/saves/newest?partition={partition}")
    except ClusterError:
        return None
