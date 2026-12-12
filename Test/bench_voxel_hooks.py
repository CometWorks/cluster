"""Probe the engine's drill paths on a client-free node, in solid terrain."""

from cluster import ClusterError, wait_until
from scenarios_planet import _node, _query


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
        return state["events"] if not state["busy"] else None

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
        if tool == "ship":

            def inventory(events):
                return next(e["amount"] for e in events if e["phase"] == "result")

            require(
                inventory(veto) == inventory(released)
                and all(
                    any(e["phase"] == "shipYield" and e["amount"] > 0 for e in events)
                    for events in [veto, released]
                ),
                "Veto and positive control must collect equal amounts from the same rock",
            )
        return data
    finally:
        post("?on=0")
