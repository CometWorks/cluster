"""SE-2294: a co-location blocked on both sides next to a client alarms, is retried promptly, and hides the stuck grid's
antenna proxy on the client's node.

    python Test/colocation_blocked_scenario.py [--red]     (with Test/'s virtualenv python, its host.env done)

WA + 2 regular nodes + one client. An antenna ship is spawned on the node the client is NOT on, 300 m from the client,
and every import on both nodes is corrupted (the P3-HND-03 seam), so the co-location of the two partitions fails both
ways until both are HandoverBlocked. The Gateway's timers are seconds here (log 2 s, alarm 10 s, retry 5 s) and the
nodes hide a stuck proxy after 4 s. Then the corruption is cleared and the time until the ship is on the client's node
is measured.

--red runs the same against a package without SE-2294 and expects the old behavior: the INCIDENT line every pass, no
ALARM, no retry, and the ship still apart well after the corruption is gone (the HandoverBlocked backoff of 60 s or
more decides). Prints PASS/FAIL and the numbers.
"""

from __future__ import annotations

import json
import re
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

TEST_DIR = Path(__file__).resolve().parent
sys.path[:0] = [str(TEST_DIR), str(TEST_DIR.parent / "Cli")]

import bench as bench_module  # noqa: E402  (loads host.env, sets MAGNETAR_HOME)
from cluster import ClusterError, wait_until  # noqa: E402
from scenarios_core import CLIENT_ID, _client_partition, _partitions  # noqa: E402
from scenarios_ext import _wait_partition, node_self_test  # noqa: E402
from scenarios_offline import _put_config  # noqa: E402

RED = "--red" in sys.argv
NODES = ["node-1", "node-2"]
GATEWAY_ENV = {
    "CLUSTER_COLOCATION_BLOCKED_LOG_SECONDS": "2",
    "CLUSTER_COLOCATION_BLOCKED_ALARM_SECONDS": "10",
    "CLUSTER_COLOCATION_BLOCKED_RETRY_SECONDS": "5",
}
HIDE_SECONDS = 4
# How long the cleared block may take to co-locate: one retry interval plus a transfer, with slack.
RECOVER_SECONDS = 30


def gateway_lines(bench, pattern: str) -> list[str]:
    text = (bench.cluster.config.root / "gateway.log").read_text(
        encoding="utf-8", errors="replace"
    )
    return [line for line in text.splitlines() if re.search(pattern, line)]


def owner_of(bench, grid: int) -> str | None:
    """The node holding the grid. By the entity: a handover that co-locates merges its partition into the neighbor's."""
    for node in NODES:
        try:
            if bench.cluster.node(node, f"/partition-of?entity={grid}").get(
                "partition"
            ):
                return node
        except (ClusterError, OSError):
            pass
    return None


def antenna_entry(bench, node: str, grid: int) -> dict | None:
    graph = bench.cluster.node(node, "/cluster/antenna-graph")
    return next(
        (e for e in graph.get("entries", []) if e.get("GridEntityId") == grid), None
    )


def run(bench) -> None:
    cluster = bench.cluster
    cluster.config.gateway_env.update(GATEWAY_ENV)
    bench.start_cluster(nodes=["wa-1", *NODES])
    for node in NODES:
        # A node without SE-2294 refuses the unknown key.
        hide = {} if RED else {"antenna.proxyColocationHideSeconds": str(HIDE_SECONDS)}
        _put_config(bench, node, {"offline.enabled": "false", **hide})
    api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)

    def client_node() -> str | None:
        for node in NODES:
            try:
                if _client_partition(_partitions(bench, node)) is not None:
                    return node
            except (ClusterError, OSError):
                pass
        return None

    home = wait_until(client_node, 120, "the client's partition")
    other = NODES[1 - NODES.index(home)]
    here = api.get_character()["position"]
    cluster.post("/automatic/pause")
    spawned = cluster.node(
        other,
        f"/rich-test-spawn?kind=antennaship&x={here[0] + 300}&y={here[1]}&z={here[2]}",
        "POST",
    )
    bench.record("ship", spawned)
    grid = spawned["grids"][0]["grid"]
    ship = _wait_partition(bench, other, grid)
    client_partition = _client_partition(_partitions(bench, home))
    for node in NODES:
        cluster.node(node, "/cluster/debug/corrupt-import?field=DisplayName", "POST")
    cluster.post("/automatic/resume")
    try:
        # Both sides blocked: the incident.
        incident = r"INCIDENT: co-location involving partition \d+"
        wait_until(
            lambda: gateway_lines(bench, incident),
            240,
            "the blocked-on-both-sides incident",
        )
        first = time.time()
        blocked = cluster.get("/registry/handover-blocked")
        bench.record("handover-blocked", blocked)
        ids = {int(row["Partition"]) for row in blocked}
        bench.check(
            "both partitions are HandoverBlocked",
            {ship, client_partition} <= ids,
            f"blocked={sorted(ids)} ship={ship} client={client_partition}",
        )
        alarm = r"ALARM: co-location involving partition \d+ .*has been blocked on both sides"
        if not RED:
            alarmed = wait_until(
                lambda: gateway_lines(bench, alarm), 60, "the co-location ALARM"
            )
            bench.record("alarm.txt", "\n".join(alarmed))
            bench.check(
                "the ALARM names the client", "clients 1" in alarmed[0], alarmed[0]
            )
            hidden = wait_until(
                lambda: (antenna_entry(bench, home, grid) or {}).get(
                    "colocationHidden"
                ),
                30,
                "the ship's proxy hidden on the client's node",
            )
            entry = antenna_entry(bench, home, grid)
            bench.record("hidden-entry", entry)
            bench.check(
                "the stuck ship's antenna proxy is closed on the client's node",
                hidden and not entry["proxy"],
                json.dumps(entry)[:300],
            )
        else:
            time.sleep(15)  # red: what the old Gateway does in the time the alarm needs
        window = time.time() - first
        incidents = gateway_lines(bench, incident)
        alarms = gateway_lines(bench, alarm)
        releases = gateway_lines(
            bench, r"handover backoff released .*by=co-location-blocked retry"
        )
        bench.record("incidents.txt", "\n".join(incidents))
        bench.record("releases.txt", "\n".join(releases))
        rate = len(incidents) / max(window, 1)
        if RED:
            bench.check(
                f"RED: INCIDENT every pass ({len(incidents)} lines in {window:.0f} s)",
                rate >= 0.75,
                f"{rate:.2f}/s",
            )
            bench.check(
                "RED: no ALARM and no retry",
                not alarms and not releases,
                f"{len(alarms)} {len(releases)}",
            )
        else:
            bench.check(
                f"INCIDENT rate-limited ({len(incidents)} lines in {window:.0f} s)",
                rate < 0.75,
                f"{rate:.2f}/s",
            )
            bench.check(
                "the ship's side is retried",
                releases and all(f"partition={ship}" in x for x in releases),
                "\n".join(releases[-3:]),
            )
        # The residual is gone (a deploy, a changed grid): how long until the client sees the ship?
        for node in NODES:
            cluster.node(node, "/cluster/debug/corrupt-import?field=", "POST")
        cleared = time.time()
        try:
            # Red: wait for the old backoff to run out too, so the run reports how long it took.
            wait_until(
                lambda: owner_of(bench, grid) == home,
                300 if RED else RECOVER_SECONDS,
                "the ship on the client's node",
            )
            recovered = time.time() - cleared
        except Exception:  # noqa: BLE001 - not recovering in time is an answer too
            recovered = None
        bench.record(
            "recovery",
            {"seconds": recovered, "owner": owner_of(bench, grid), "home": home},
        )
        if RED:
            bench.check(
                f"RED: still apart {RECOVER_SECONDS} s after the residual cleared",
                recovered is None or recovered > RECOVER_SECONDS,
                f"recovered in {recovered}",
            )
        else:
            bench.check(
                f"co-located within {RECOVER_SECONDS} s of the residual clearing",
                recovered is not None,
                f"recovered in {recovered}",
            )
            entry = wait_until(
                lambda: (e := antenna_entry(bench, home, grid))
                and not e.get("colocationHidden")
                and e,
                30,
                "the ship's antenna local on the client's node",
            )
            bench.record("final-entry", entry)
            result = node_self_test(bench, "antenna-colocation-hide", node=home)
            bench.check(
                "node self-test section `antenna-colocation-hide` passes",
                bool(result.get("ok"))
                and "antenna-colocation-hide" in (result.get("ran") or []),
                json.dumps(result)[:400],
            )
            bench.check(
                "the antenna is the ship's own now: no proxy, nothing hidden",
                not entry["proxy"],
                json.dumps(entry)[:300],
            )
        bench.exercised(
            ship=ship,
            client=client_partition,
            home=home,
            incidents=len(incidents),
            alarms=len(alarms),
            releases=len(releases),
            recoveredSeconds=recovered,
        )
    finally:
        for node in NODES:
            try:
                cluster.node(node, "/cluster/debug/corrupt-import?field=", "POST")
            except ClusterError:
                pass


run.regular_nodes = 2


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-coloc-blocked") + (
        "-red" if RED else ""
    )
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P3-COLOC-BLOCKED",
        "SE-2294: co-location blocked on both sides next to a client",
        "3",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    for item in outcome.checks:
        print(
            ("ok     " if item.passed else "FAILED ")
            + item.label
            + (f" - {item.detail}" if item.detail else "")
        )
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
