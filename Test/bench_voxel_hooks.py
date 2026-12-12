"""Run python bench_voxel_hooks.py OUTPUT_DIR on a client-free Earth bench.

A pass reproduces the unsafe storage veto and verifies the pre-dispatch hold.
Both real cuts cross the corner shared by eight 64-cube terrain cells.
"""

import os
import base64
import sys
from pathlib import Path

from bench import run_scenario
from cluster import ClusterError, wait_until
from scenarios_planet import _earthlike, _node, _query, planet_template


def check(bench, storage, center, node="node-1"):
    """Return hashes and thread traces. A successful control leaves a 2 m radius cut."""
    return _check(bench, storage, center, node, "hand")


def check_ship(bench, storage, center, node="node-1"):
    """Read the actual inventory of each one-block test drill before closing its grid."""
    return _check(bench, storage, center, node, "ship")


def _check(bench, storage, center, node, tool):
    path = "/test-voxel-hooks"
    cut = f"-cut?tool={tool}&" + _query(storage, *center, 1)
    box = _query(storage, *(v - 5 for v in center), 11)

    def post(suffix):
        return _node(bench, node, path + suffix, "POST")

    def terrain():
        return _node(bench, node, "/voxel-range-hash?" + box)["hash"]

    def completed():
        state = _node(bench, node, path)
        events = state["events"]
        if not state["busy"] and any(e["phase"] == "notify" for e in events):
            return events

    def trace():
        return wait_until(completed, 5, "drill callback", interval=0.1)

    data = {"tool": tool, "node": node, "box": box, "before": terrain()}

    def require(ok, message):
        if not ok:
            raise ClusterError(f"{message}: {data}")

    post("?on=1")
    try:
        silent = data["silent"] = post("-silent")
        data["silentEvents"] = _node(bench, node, path)["events"]
        require(
            silent["before"] != silent["after"]
            and silent["notifications"] == 0
            and not any(
                e["storage"] == silent["storage"] for e in data["silentEvents"]
            ),
            "Custom operator did not bypass the ordinary write hook and notification",
        )
        post("?on=1")
        post(cut + "&mode=veto")
        veto = data["veto"] = trace()
        data["afterVeto"] = terrain()
        require(
            data["before"] == data["afterVeto"]
            and any(e["phase"] == "veto" for e in veto)
            and any(e["phase"] == "result" and e["amount"] > 0 for e in veto),
            "Expected a positive drill yield despite the storage veto",
        )
        post("?on=1")
        held = data["held"] = post(cut + "&mode=hold")
        data["whileHeld"] = terrain()
        require(
            held["held"]
            and any(e["phase"] == "held" for e in held["events"])
            and data["before"] == data["whileHeld"],
            "Dispatch hold failed",
        )
        post("-release")
        released = data["released"] = trace()
        data["afterRelease"] = terrain()
        require(
            data["before"] != data["afterRelease"]
            and {"dispatch", "worker", "write", "written"}
            <= {e["phase"] for e in released}
            and any(e["phase"] == "result" and e["amount"] > 0 for e in released),
            "Released drill failed to cut",
        )

        def amount(events):
            return next(e["amount"] for e in events if e["phase"] == "result")

        require(
            amount(veto) == amount(released),
            "Veto and positive control must report equal amounts from the same rock",
        )
        if tool == "ship":
            require(
                all(
                    any(e["phase"] == "shipYield" and e["amount"] > 0 for e in events)
                    for events in [veto, released]
                ),
                "Missing material counts before ship inventory collection",
            )
        else:
            write = next(e for e in released if e["phase"] == "write")
            require(
                any(
                    e["phase"] == "notify"
                    and e["storage"] == write["storage"]
                    and e["min"] == [v + 1 for v in write["min"]]
                    and e["max"] == [v - 1 for v in write["max"]]
                    for e in released
                ),
                "Expected a one-sample shell outside the notification",
            )
        return data
    finally:
        post("?on=0")


def check_live(bench, storage, center):
    """Compare a single changed sample with a disjoint, normally notified write."""
    path = "/test-voxel-hooks"
    box = _query(storage, *center, 1)
    control = _query(storage, center[0] + 128, *center[1:], 2)

    def read(node, query):
        return _node(bench, node, "/voxel-range-hash?" + query)["hash"]

    first, second = "node-1", "node-2"
    before = read(first, box)
    _node(bench, first, path + "?on=1", "POST")
    try:
        sample = _node(bench, first, path + "-sample?" + box, "POST")
        events = _node(bench, first, path)["events"]
    finally:
        _node(bench, first, path + "?on=0", "POST")
    after = read(first, box)
    old = read(second, control)
    changed = _node(
        bench, first, "/voxel-test-write?" + control + "&content=0&material=255", "POST"
    )["hash"]
    wait_until(
        lambda: read(second, control) == changed,
        20,
        "notified control on reader",
        interval=0.1,
    )
    reader = read(second, box)
    bench.record(
        "operator",
        dict(
            before=before,
            after=after,
            reader=reader,
            events=events,
            controlBefore=old,
            controlAfter=changed,
        ),
    )
    bench.check(
        "the custom operator changed only the writer's sample while a notified write reached both nodes",
        before != after
        and before == reader
        and old != changed
        and not any(e["storage"] == sample["storage"] for e in events),
    )


def run(bench):
    planet_template(bench)
    bench.start_cluster()
    bench.cluster.post("/automatic/pause")
    storage, _, _ = _earthlike(bench)
    site = _node(
        bench, "node-1", f"/voxel-fence-test-site?storage={storage}&depth=160&size=16"
    )
    x, y, z = (round(v / 64) * 64 for v in site["min"])
    if not os.environ.get("CLUSTER_TEST_TERRAIN_FORMAT"):
        check_live(bench, storage, (x + 256, y, z))
    for tool, probe, center in (
        ("hand", check, (x, y, z)),
        ("ship", check_ship, (x + 64, y, z)),
    ):
        box = _query(storage, *(v - 1 for v in center), 2)
        box += "&" + "&".join(f"m{k}={v}" for k, v in zip("xyz", center))

        def samples():
            raw = _node(bench, "node-1", "/voxel-test-dump?" + box)
            return list(base64.b64decode(raw["content"], validate=True))

        before = samples()
        result = probe(bench, storage, center)
        after = samples()
        bench.record(tool, dict(result, pristineCorner=before, cutCorner=after))
        bench.check(
            f"{tool} yields material despite a veto and cuts only after release", True
        )
        bench.check(
            f"{tool} cut crosses all eight cells",
            len(before) == len(after) == 8
            and all(a > b for a, b in zip(before, after)),
            f"{before} to {after}",
        )
    bench.exercised(storage=storage, handCenter=[x, y, z], shipCenter=[x + 64, y, z])


if __name__ == "__main__":
    result = run_scenario(
        run, "P2-VOX-HOOKS", "Drill dispatch and storage veto", "2", Path(sys.argv[1])
    )
    raise SystemExit(0 if result.passed else 1)
