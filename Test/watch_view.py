"""SE-3498: what a watching client shows against what its node sent it.

    differences(bench, node_id, client, probe)  -> list of texts, empty when both agree

The client runs KeepViewProbe (Source/WatchView.cs), the node ClusterTestPlugin (GET /watch-view). Compared are grids
and characters: on which side they exist, whether the client has confirmed them, whether the client draws them, where
they are, the block count of a grid and who sits in which seat. The two sides are read one after the other, and a
message can be under way: only what stays different over several reads counts.
"""

from __future__ import annotations

import math
import time
from pathlib import Path

METERS = 5.0


def client_view(probe, timeout: float = 20) -> dict:
    """The client's side, read in one of its frames."""
    number = time.time_ns()
    Path(f"{probe.path}.watch").write_text(str(number))

    end = time.monotonic() + timeout
    while time.monotonic() < end:
        for row in reversed(probe.events()):
            if row["e"] == "watch" and row["number"] == number:
                if "error" in row:
                    raise RuntimeError(row["error"])
                return row
        time.sleep(0.1)
    raise RuntimeError("the client's KeepViewProbe didn't answer")


def compare(node: dict, client: dict, meters: float = METERS) -> set[tuple]:
    """(kind, entity id, what differs). Two objects of one id on the client are a difference as well."""
    found = set()
    for kind in ("grids", "characters"):
        ours: dict[str, dict] = {}
        for row in client[kind]:
            key = str(row["id"])
            if key in ours:
                found.add((kind, key, "twice on the client"))
            ours[key] = row
        for key, want in node[kind].items():
            have = ours.get(key)
            if want.get("waits"):
                found.add((kind, key, "not confirmed by the client"))
            if have is None:
                found.add((kind, key, "missing on the client"))
                continue
            if not have["inScene"]:
                found.add((kind, key, "not in the client's scene"))
            elif not have["drawn"]:
                found.add((kind, key, "not drawn"))
            if math.dist(have["at"], want["at"]) > meters:
                found.add((kind, key, "elsewhere on the client"))
            for field in ("blocks", "seats", "seat"):
                if field in want and have[field] != want[field]:
                    found.add(
                        (kind, key, f"{field}: {have[field]}, node: {want[field]}")
                    )
        for key in ours.keys() - node[kind].keys():
            found.add((kind, key, "only on the client"))
    return found


def differences(
    bench, node_id: str, client: int, probe, reads: int = 4, pause: float = 0.7
) -> list[str]:
    lasting = None
    for number in range(reads):
        if number:
            time.sleep(pause)
        node = bench.cluster.node(node_id, f"/watch-view?client={client}")
        now = compare(node, client_view(probe))
        lasting = now if lasting is None else lasting & now
        if not lasting:
            return []
    return [f"{kind[:-1]} {key} {what}" for kind, key, what in sorted(lasting)]


def _self_check() -> None:
    grid = {"at": [0, 0, 0], "blocks": 2, "seats": {"7": 9}}
    body = {"at": [0, 0, 0], "seat": 7}
    seen = {"inScene": True, "drawn": True}
    node = {"grids": {"1": grid}, "characters": {"9": body}}

    def client(grids: list, bodies: list) -> dict:
        return {"grids": grids, "characters": bodies}

    good_grid, good_body = {"id": 1, **grid, **seen}, {"id": 9, **body, **seen}
    assert not compare(node, client([good_grid], [good_body]))
    hidden = {**good_grid, "inScene": False, "drawn": False}
    assert compare(node, client([hidden], [good_body])) == {
        ("grids", "1", "not in the client's scene")
    }
    left = {"id": 8, "at": [1, 0, 0], "seat": 0, **seen}
    assert compare(node, client([good_grid], [good_body, left])) == {
        ("characters", "8", "only on the client")
    }
    assert compare(node, client([], [good_body])) == {
        ("grids", "1", "missing on the client")
    }
    waits = {"grids": {"1": grid}, "characters": {"9": {**body, "waits": True}}}
    assert compare(waits, client([good_grid], [good_body])) == {
        ("characters", "9", "not confirmed by the client")
    }
    outside = {**good_body, "seat": 0}
    assert len(compare(node, client([{**good_grid, "seats": {}}], [outside]))) == 2


if __name__ == "__main__":
    _self_check()
    print("ok")
