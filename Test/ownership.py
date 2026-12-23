"""Unit simulation intervals and completed flips from the nodes' /units role histories."""

from itertools import combinations


def sim_overlap(histories: dict, since_ms: int):
    """The first moment two nodes were both in role sim, from each node's role changes; None when there is none."""
    intervals = {}
    for name, history in histories.items():
        spans, start = [], None
        for entry in history:
            if entry["role"] == "sim" and start is None:
                start = entry["wallMs"]
            elif entry["role"] != "sim" and start is not None:
                spans.append((start, entry["wallMs"]))
                start = None
        if start is not None:
            spans.append((start, 1 << 62))
        intervals[name] = [(a, b) for a, b in spans if b > since_ms]
    for left, right in combinations(intervals, 2):
        for a0, a1 in intervals[left]:
            for b0, b1 in intervals[right]:
                if max(a0, b0) < min(a1, b1):
                    return {left: [a0, a1], right: [b0, b1]}
    return None


def flips(histories, since_ms):
    """Match the receiver's shadow to its first simulation at the grant epoch and the preceding owner."""
    sources = {}
    pending = {}
    for name, changes in histories.items():
        for change in changes:
            if change["role"] == "sim":
                sources[change["epoch"]] = name
    for name, changes in histories.items():
        for change in changes:
            epoch = change["epoch"]
            if change["role"] == "shadow":
                pending.setdefault((name, epoch), change["wallMs"])
                continue
            start = pending.pop((name, epoch), None)
            if start is None or start < since_ms or change["role"] != "sim":
                continue
            previous = max((value for value in sources if value < epoch), default=None)
            if previous is not None and sources[previous] != name:
                yield {
                    "epoch": epoch,
                    "source": sources[previous],
                    "target": name,
                    "ms": change["wallMs"] - start,
                }
