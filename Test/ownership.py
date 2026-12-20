"""SE-2199: who owns a grid in a /diag entities snapshot, and the order of an aborted import's discard and the
source's thaw. Pure functions, so test_ownership.py can feed them made-up snapshots and log lines.
"""

from __future__ import annotations

import re
from datetime import datetime

LOG_TIME = re.compile(r"^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d+)")


def copies(snapshot: dict, entity_id: int) -> list[tuple[str, int, bool]]:
    """Every (node, partition, frozen) that lists the entity; nodes reported stale have no section."""
    return [
        (node["nodeId"], partition["partitionId"], bool(entity.get("frozen")))
        for node in snapshot["nodes"]
        if node.get("section")
        for partition in node["section"]["partitions"]
        for entity in partition["entities"] or []
        if entity["entityId"] == entity_id
    ]


def live_owners(found: list[tuple[str, int, bool]]) -> list[tuple[str, int]]:
    """The copies that are alive. Two or more is a double owner; a frozen copy (an import the target has not
    committed, or a source held during its handover) owns nothing yet."""
    return [(node, partition) for node, partition, frozen in found if not frozen]


def _at(line: str) -> datetime | None:
    match = LOG_TIME.match(line)
    return (
        datetime.strptime(match.group(1)[:23], "%Y-%m-%d %H:%M:%S.%f")
        if match
        else None
    )


def discard_vs_thaw(target_lines: list[str], source_lines: list[str]) -> list[dict]:
    """Per transfer that has both a ``phase=discard`` on the target and a ``phase=thaw`` on the source: the times and
    how many ms the discard came before the thaw (negative: after). Both hosts log local wall time in one time zone,
    so the difference also carries their clock offset (NTP: a few ms on the LAN). ``noop`` marks a discard of a
    transfer the target never created (``error=KeyNotFoundException``: the prepare-import never arrived), which has
    nothing to discard and so no order to keep."""

    def phases(lines, phase):
        out = {}
        for line in lines:
            match = re.search(
                rf"handover_phase transferId=(\S+) .*phase={phase}\b", line
            )
            if match and (at := _at(line)) and match.group(1) not in out:
                out[match.group(1)] = (at, "error=KeyNotFoundException" in line)
        return out

    discards, thaws = phases(target_lines, "discard"), phases(source_lines, "thaw")
    return [
        {
            "transfer": transfer,
            "discardAt": discards[transfer][0].isoformat(timespec="milliseconds"),
            "thawAt": thaws[transfer][0].isoformat(timespec="milliseconds"),
            "discardBeforeThawMs": round(
                (thaws[transfer][0] - discards[transfer][0]).total_seconds() * 1000
            ),
            "noop": discards[transfer][1],
        }
        for transfer in sorted(set(discards) & set(thaws))
    ]
