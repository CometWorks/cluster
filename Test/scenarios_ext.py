#!/usr/bin/env python3
"""Scenarios whose evidence is an in-process check rather than a live cluster cycle.

TestPlan.md's Tier 1/2 rows - codec golden tests, WAL crash fuzz, the route-flip model check,
membership flood fill, container property tests - are assertions about pure functions. Booting four
processes and inferring the function from where entities ended up would be slower *and* weaker, so
each of those runs the section of the product's own self-test that owns it and cites its output.

Two self-tests, addressed the same way:

* the Gateway's, over ``dotnet run --project ClusterRegistry -- --self-test <section>``;
* the node's, over ``GET /cluster/self-test?section=<section>`` on a one-node cluster.

The rest of this module holds the live scenarios that had no lane.
"""

from __future__ import annotations

import json
import os
import re
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))

from bench import HOST, cli, survival_template  # noqa: E402
from cluster import CRASH_ENV, ClusterError, wait_until  # noqa: E402

#: The packaged Gateway: its self-test runs from the package, like the release build's own check.
GATEWAY_DLL = HOST.package / "registry/ClusterRegistry.dll"


# -- the two self-test front doors -----------------------------------------------------------


def gateway_self_test(bench, section: str, env: dict | None = None) -> subprocess.CompletedProcess:
    completed = subprocess.run(
        ["dotnet", str(GATEWAY_DLL), "--self-test", section], cwd=HOST.package,
        capture_output=True, text=True, timeout=600, env={**os.environ, **CRASH_ENV, **(env or {})})
    bench.record(f"gateway-self-test-{section}.txt",
                 f"$ dotnet registry/ClusterRegistry.dll --self-test {section}\n"
                 f"exit {completed.returncode}\n\n{completed.stdout}\n{completed.stderr}")
    return completed


def assert_gateway_sections(bench, scenario_note: str, *sections: str) -> None:
    """Run each Gateway self-test section and assert it passes, naming what it stands for."""
    for section in sections:
        completed = gateway_self_test(bench, section)
        passed = completed.returncode == 0 and f"self-test section {section} ok" in completed.stdout
        bench.check(f"Gateway self-test section `{section}` passes", passed,
                    scenario_note if passed else (completed.stderr or completed.stdout)[-400:])
    bench.exercised(gatewaySelfTestSections=list(sections))


def node_self_test(bench, section: str, node: str = "node-1") -> dict:
    result = bench.cluster.node(node, f"/self-test?section={section}")
    bench.record(f"node-self-test-{section}", result)
    return result


def assert_node_sections(bench, scenario_note: str, *sections: str) -> None:
    bench.start_cluster(nodes=["node-1"])
    for section in sections:
        try:
            result = node_self_test(bench, section)
            passed = bool(result.get("ok")) and section in (result.get("ran") or [])
            detail = scenario_note if passed else json.dumps(result)[:400]
        except ClusterError as error:
            passed, detail = False, str(error)[:400]
        bench.check(f"node self-test section `{section}` passes", passed, detail)
    bench.exercised(nodeSelfTestSections=list(sections), nodes=["node-1"])


# -- Gateway-side Tier 1 scenarios -----------------------------------------------------------


def p1_gwy_01(bench) -> None:
    """Codec golden tests: captured vanilla traffic fixtures, and a drift alarm after a DS update."""
    assert_gateway_sections(
        bench,
        "golden fixtures produced by the real VRage.Network serializer; a layout drift fails loudly",
        "vanilla-join-codec", "codec")


def p1_gwy_02(bench) -> None:
    """WAL/snapshot crash fuzz: registry recovery equals the shadow model (§9.10 layers 1-2)."""
    assert_gateway_sections(
        bench,
        "the registry is reopened after truncations/tears and compared to a shadow model of the "
        "same operations",
        # `wal-recovery` became `store-recovery` with the SQLite registry (T-0227, c1e2458 #21): the
        # same shadow model, over crash copies of the database + its WAL after every commit, a torn
        # final commit, a corrupt database and the legacy CGR2 WAL migration.
        "store-recovery", "registry")


def p1_gwy_03(bench) -> None:
    """Route-flip model check: randomized interleavings against single-route / at-most-once-attach."""
    assert_gateway_sections(
        bench,
        "route flips are driven over real LiteNetLib peers and every packet is checked against the "
        "route model: one route at a time, attach at most once",
        "multiplexing")


def p1_sec_01(bench) -> None:
    """Security §9 item 6: a node joining with the wrong token or a hash mismatch is refused."""
    assert_gateway_sections(
        bench,
        "RegisterNode is refused for a wrong token and for each of the config/binary/type-table/"
        "world-settings/sync-distance mismatches",
        "node-admission")


def p1_sec_02(bench) -> None:
    """Security §9 item 7: a node from another cluster or another world is refused."""
    assert_gateway_sections(
        bench, "RegisterNode is refused for a foreign clusterId and for a foreign worldId",
        "node-admission")


def p1_sec_03(bench) -> None:
    """Security §9 item 8: an unsolicited node-to-node stream is refused.

    The node link is authenticated in its handshake, before a single relayed packet is accepted: a
    peer with the wrong link version, with no token, or with trailing bytes after the token is
    rejected outright, and a relay frame from an unauthenticated peer is never decoded.
    """
    assert_gateway_sections(
        bench,
        "node-link handshakes with a wrong version, with no token and with trailing bytes are all "
        "rejected, and a node-link frame with an unknown kind throws rather than being relayed",
        "codec", "node-admission")


def p1_sec_04(bench) -> None:
    """Security §9 item 9: token rotation - the previous token is accepted only while it is configured."""
    assert_gateway_sections(
        bench,
        "a node joins with the previous token while both are configured, and the same join is "
        "refused once only the current token is; neither token reaches registry.json or the WAL",
        "node-admission")


def p1_sec_08(bench) -> None:
    """Security §9 item 13: the admin API is gated, and a public frontend cannot be started unsafely."""
    assert_gateway_sections(
        bench,
        "a control endpoint on an internal network refuses to start without CLUSTER_ADMIN_TOKEN, "
        "and a frontend must not share a port with a non-terminating one",
        "network-security")


def p1_sec_09(bench) -> None:
    """Security §9 item 14: the secret redaction sweep."""
    assert_gateway_sections(
        bench, "every configured secret is replaced in stdout/stderr, including partial and "
               "concatenated occurrences",
        "secret-redaction")


def p1_rec_02b(bench) -> None:
    """Sim stall with live heartbeats: the node is alive on the wire and dead in the simulation."""
    assert_gateway_sections(
        bench, "a node whose heartbeats keep arriving while its sim frame counter stops is declared "
               "stalled rather than healthy",
        "simulation-stall")


def p1_rec_04(bench) -> None:
    """Orchestration §13.4: Gateway restart reconciles exactly, with no duplicate SERVER_DATA."""
    assert_gateway_sections(
        bench, "the restart decision is derived from the catalog and the node reports, and the "
               "reconciliation is exact",
        "restart-reconciliation", "node-plan")


def p1_rec_06(bench) -> None:
    """Orchestration §13.6: graceful and emergency shutdown, then a warm start."""
    assert_gateway_sections(
        bench, "the shutdown state machine drives every node to Final and refuses to declare a "
               "clean marker while any partition is unsaved",
        "cluster-shutdown", "world-authority-shutdown")


def p1_rec_07(bench) -> None:
    """Orchestration §13.7 (= Security §9 item 11): a zombie node with a valid token is fenced out."""
    assert_gateway_sections(
        bench, "a lease that has expired cannot be renewed by its old holder, and writes behind an "
               "expired lease are refused",
        "leases", "handover-finalization-lease")


def p3_aut_03(bench) -> None:
    """Security §9 item 3: ban / member cap / reserved slots / group gates are decided at the Gateway.

    The gate itself is transport-independent - it runs on the admission book before any frontend
    hands the session on - so it is asserted here rather than behind a Steam session this host
    cannot produce.
    """
    assert_gateway_sections(
        bench,
        "the admission book decides bans, the member cap, reserved slots and group membership, and "
        "publishes the matching game tags",
        "admission")


def p3_aut_05(bench) -> None:
    """Security §9 item 5: the accept-all guardrail refuses unsafe configurations at startup."""
    completed = subprocess.run(
        ["dotnet", str(GATEWAY_DLL), "--direct", "--listen", f"127.0.0.1:{27019 + HOST.port_base}",
         "--backend", f"127.0.0.1:{28419 + HOST.port_base}"], cwd=HOST.package,
        capture_output=True, text=True, timeout=300,
        env={key: value for key, value in os.environ.items() if key != "CLUSTER_ALLOW_TEST_ACCEPT_ALL"})
    bench.record("guardrail-refusal.txt", f"exit {completed.returncode}\n{completed.stdout}\n{completed.stderr}")
    refused = completed.returncode == 2 and "CLUSTER_ALLOW_TEST_ACCEPT_ALL" in (completed.stderr + completed.stdout)
    bench.check("accept-all admission refuses to start without the explicit opt-in", refused,
                (completed.stderr or completed.stdout).strip()[:200])

    allowed = subprocess.run(
        ["dotnet", str(GATEWAY_DLL), "--self-test", "endpoints"], cwd=HOST.package,
        capture_output=True, text=True, timeout=300,
        env={**os.environ, "CLUSTER_ALLOW_TEST_ACCEPT_ALL": "true"})
    bench.check("the same build starts once the opt-in is set (positive control)",
                allowed.returncode == 0, allowed.stdout.strip()[-120:])
    bench.exercised(guardrail="--direct without CLUSTER_ALLOW_TEST_ACCEPT_ALL")


# -- node-side Tier 1/2 scenarios ------------------------------------------------------------


def p1_sav_02(bench) -> None:
    """Container property tests: header parse, round trip, corruption rejection. Also T-0155: the
    startup claim conflict classifier (stale local copy vs a real generation conflict)."""
    assert_node_sections(bench, "the envelope round-trips exactly, and a flipped body byte, a "
                                "damaged header, a truncated file and an empty file are all rejected; "
                                "a registry ahead of the local save is a stale copy, behind it a real conflict",
                         "save-container", "startup-conflict")


# -- live scenarios that had no lane ---------------------------------------------------------


def _client_partition_node(bench, client_id: int) -> str | None:
    for node_id, section in bench.sections(bench.diag("partitions")).items():
        if any(client["clientId"] == client_id for client in section["clients"]):
            return node_id
    return None


def p1_gwy_08(bench) -> None:
    """P1-GWY-08 liveness: losing a node link disconnects the clients attached to that node, and only
    those. A node with no clients going down must be invisible to everyone else."""
    bench.start_cluster()
    client_id = 1234567890
    api = bench.start_client(client_id)
    bench.wait_spawned(client_id)
    home = _client_partition_node(bench, client_id)
    idle = next(node.node_id for node in bench.cluster.config.nodes
                if node.node_id not in (home, "wa-1"))
    bench.exercised(clientNode=home, killedIdleNode=idle)

    def sessions() -> int:
        # `sessions`, not `clients`: TransportStatus has no `clients` key, and reading a missing one
        # makes the count 0 both times, so the comparison passes without measuring anything.
        return len(bench.cluster.get("/transport/status").get("sessions") or [])

    before = sessions()
    bench.cluster.kill(idle)
    # The lease has to expire before the Gateway may act on the loss at all.
    time.sleep(bench.cluster.config.lease_ttl_seconds + 5)
    still_here = bench.living_character(client_id)
    bench.check(f"losing the client-less node {idle} does not disconnect the client on {home}",
                still_here is not None and sessions() == before,
                f"sessions {before} -> {sessions()}, character {'live' if still_here else 'gone'}")
    bench.record("after-idle-node-loss", bench.cluster.get("/transport/status"))
    bench.screenshot(client_id, "01-after-idle-node-loss")

    # Now take the node the client is actually attached to: that client must be detached.
    bench.cluster.kill(home)
    dropped = False
    deadline = time.time() + 90
    while time.time() < deadline:
        try:
            attached = _client_partition_node(bench, client_id)
        except ClusterError:
            attached = None
        if attached is None:
            dropped = True
            break
        time.sleep(2)
    bench.check(f"losing the client's own node {home} detaches it", dropped,
                "the registry still reports the client attached" if not dropped else "detached")
    bench.record("after-home-node-loss", bench.cluster.get("/transport/status"))


def p2_lim_02(bench) -> None:
    """P2-LIM-02: one node running slow is invisible to a client attached to another node.

    Sim speed is per node by design (Clustering §9). What must hold is that the *client* cannot tell:
    its control stays live and its character still answers input while the other node is loaded down.
    """
    bench.start_cluster()
    client_id = 1234567890
    bench.start_client(client_id)
    bench.wait_spawned(client_id)
    home = _client_partition_node(bench, client_id)
    other = next(node.node_id for node in bench.cluster.config.nodes
                 if node.node_id not in (home, "wa-1"))
    bench.exercised(clientNode=home, loadedNode=other)

    before = bench.assert_move_probe(client_id, "before-load")
    baseline = bench.diag("nodes")
    bench.record("health-before", baseline)

    # Load the other node with a wall of blocks far from the client, then measure both halves.
    for index in range(4):
        bench.cluster.node(other, f"/trash-test-spawn?x={200000 + index * 5000}&y=0&z=0"
                                  f"&builtBy=0&isStatic=true&blocks=900", method="POST")
    loaded = wait_until(lambda: bench.diag("nodes"), 30, "a health snapshot under load")
    bench.record("health-after", loaded)

    def health(snapshot, node_id):
        for node in snapshot["nodes"]:
            if node["nodeId"] == node_id and node.get("section"):
                return node["section"]["health"]
        return {}

    bench.check(f"the loaded node {other} reports its own load",
                (health(loaded, other).get("threadLoad") or 0) >= (health(baseline, other).get("threadLoad") or 0),
                f"threadLoad {health(baseline, other).get('threadLoad')} -> {health(loaded, other).get('threadLoad')}")
    bench.check(f"the client's node {home} keeps a healthy sim speed",
                (health(loaded, home).get("simSpeed") or 0) >= 0.8,
                f"simSpeed {health(loaded, home).get('simSpeed')}")
    bench.standing_audits(bench.quiesce(), "under asymmetric node load")
    after = bench.assert_move_probe(client_id, "under-load")
    bench.check("the client's character answers input just as well under the other node's load",
                bool(before.get("passed")) and bool(after.get("passed")),
                f"before {before.get('passed')}, under load {after.get('passed')}")
    bench.screenshot(client_id, "02-under-load")


# -- P3-CST-01: handover cost calibration & direction-policy audit (Tier 5) ------------------


# =============================================================================================
# Checkpoint-4: §6.10 round-trip fidelity, abort containment, run-root hygiene, fenced
# fail-fast. TestPlan §2.3 P3-HND-01/02/03, P3-INF-01, P3-REC-01.
# =============================================================================================

# The committed normalizer: a hash change means a NEW normalizer entry, and a new entry is a
# finding that lands as a reviewed change with its own CodecTest fixture - never as a live
# hotfix. Update this constant only as part of that review.
#
# Re-pinned 2026-09-17 on the move off the retired server: the old pin (749b00ca) matched neither
# the retired copy nor this repository's. The entries added since are T-0051 (displaced pilots),
# T-0153 (HitAndRunState.RunAwayStartedFrame) and the ResidualsOfXml self-test hook, each landed as
# a reviewed change with its evidence in the comment.
NORMALIZER_PATH = "Shared/Cluster/ImportRoundTrip.cs"
# Updated 2026-09-19 for main 1cd3a42. The previous value was set in f539897 and two reviewed
# PRs have changed the normalizer since, which is why this check fired - a stale golden, not a
# live hotfix:
#   ff73fb9 (#8)  release the node and WA plugins pre-compiled
#   6536964 (#10) test cleanup: the corrupt-import hook moved from a `corruptField` string to
#                 the ClusterSeams.CorruptImportedDocument seam (null in every release
#                 deployment), AND one NEW normalizer entry for T-0153 - RunAwayStartedFrame,
#                 a combat block's retreat stamp taken against the node's OWN frame counter,
#                 which two nodes never share, so source and target differ by the nodes'
#                 uptime difference (w31 2026-09-15, partitions 23174 and 23492).
# Both arrived through review, so the entry is accounted for rather than accepted blindly.
#
# Updated 2026-10-02 for df 7916ef9 (the file is unchanged up to 9d30df6). Two commits changed the
# file since 6536964, 13 added lines, nothing removed:
#   2463d7b (Cluster 1.1.9) one NEW normalizer entry for T-0290 - a ComponentData TypeId of
#                 MyModStorageComponentBase is spelled MyModStorageComponent on both sides: a
#                 mod's `Entity.Storage = new MyModStorageComponent()` is serialised under the
#                 base type's key on the source and under its own type after the import (w33
#                 2026-09-29 11:05, P215809 and P215846).
#   7916ef9 (T-0363) NO normalizer entry: the ClampCapacity helper the CAPTURE uses to clamp a
#                 fueled power producer's capacity the way MyFueledPowerProducer.Init restores it.
NORMALIZER_SHA256 = "14259fcea6457738d99551b96c9fa1f5e12b74db8522bdbae9a22f304099ff34"


def _regulars(bench) -> list[str]:
    return [node.node_id for node in bench.cluster.config.nodes if node.role != "WA"]


def _other_regular(bench, node: str) -> str:
    return next(other for other in _regulars(bench) if other != node)


def _dump_node_stacks(bench, node: str, tag: str) -> None:
    """Best-effort managed-stack capture of a wedged node before teardown (finding #13:
    the game thread stalls on a fresh Survival cluster while every other thread stays
    healthy - post-hoc logs carry nothing, only a live stack names the wedge)."""
    process = bench.cluster.processes.get(node)
    if process is None:
        return
    pids = [process.pid]
    try:
        group = subprocess.run(["pgrep", "-g", str(os.getpgid(process.pid))],
                               capture_output=True, text=True, timeout=10)
        pids += [int(pid) for pid in group.stdout.split()]
    except Exception:
        pass
    for pid in dict.fromkeys(pids):
        try:
            cmdline = Path(f"/proc/{pid}/cmdline").read_bytes()
        except OSError:
            continue
        # The Magnetar launcher hosts the runtime (the spawned pid is the bash wrapper around it).
        if not cmdline.split(b"\0", 1)[0].endswith(b"MagnetarInterim.bin"):
            continue
        try:
            import shutil
            tool = shutil.which("dotnet-stack") or str(Path.home() / ".dotnet/tools/dotnet-stack")
            report = subprocess.run([tool, "report", "-p", str(pid)],
                                    capture_output=True, text=True, timeout=120)
            bench.record(f"stacks-{tag}-{node}",
                         {"pid": pid, "stdout": report.stdout[-400000:], "stderr": report.stderr[-4000:]})
        except Exception as exception:
            bench.record(f"stacks-{tag}-{node}-error", {"pid": pid, "error": str(exception)})
        # dotnet-stack cannot walk a thread stuck in native code (the wedged game thread was
        # absent from the report entirely). Two /proc samples 2 s apart tell spin from block:
        # an R-state thread with growing utime is a native loop; S-state plus wchan/syscall
        # names what a blocked thread waits on.
        def proc_sample() -> dict:
            threads = {}
            for tid_dir in Path(f"/proc/{pid}/task").iterdir():
                tid = tid_dir.name
                try:
                    stat = (tid_dir / "stat").read_text().rsplit(")", 1)[1].split()
                    threads[tid] = {
                        "comm": (tid_dir / "comm").read_text().strip(),
                        "state": stat[0], "utime": int(stat[11]), "stime": int(stat[12]),
                        "wchan": (tid_dir / "wchan").read_text().strip(),
                        "syscall": (tid_dir / "syscall").read_text().strip()[:120],
                    }
                except OSError:
                    continue
            return threads
        try:
            first = proc_sample()
            time.sleep(2)
            second = proc_sample()
            for tid, info in second.items():
                if tid in first:
                    info["utime_delta"] = info["utime"] - first[tid]["utime"]
                    info["stime_delta"] = info["stime"] - first[tid]["stime"]
            bench.record(f"native-threads-{tag}-{node}", {"pid": pid, "threads": second})
        except Exception as exception:
            bench.record(f"native-threads-{tag}-{node}-error", {"pid": pid, "error": str(exception)})


def _wait_partition(bench, node: str, entity: int, timeout: float = 120) -> int:
    from scenarios import _partition_of

    def placed():
        section = bench.sections(bench.diag("entities")).get(node)
        return _partition_of(section, entity) if section else None

    try:
        return wait_until(placed, timeout, f"entity {entity} to get a partition on {node}")
    except ClusterError:
        # DUMP THE REGISTRY, NOT ONLY THE STACKS. "last=None" says the entity had no partition and
        # nothing else; the question it leaves - does the NODE have a usable partition at all - is
        # answered by the registry table, which this scenario family records only on the passing
        # path. 2026-09-20 (T-0207) that gap cost a whole diagnosis: two scenarios timed out here
        # and the state that explained it (a partition nobody owned, the node re-offering a fenced
        # save every 6 s) had to be reconstructed from three logs in a run directory afterwards.
        # A timeout is exactly when the table is worth its two HTTP calls.
        try:
            bench.record(f"wait-partition-{entity}-registry", {
                "partitions": bench.cluster.get("/registry/partitions"),
                "nodes": bench.cluster.get("/registry/nodes"),
            })
        except Exception as exception:      # the gateway may be the thing that is down
            bench.record(f"wait-partition-{entity}-registry-error", {"error": str(exception)})
        try:
            bench.record(f"wait-partition-{entity}-entities", bench.sections(bench.diag("entities")))
        except Exception as exception:
            bench.record(f"wait-partition-{entity}-entities-error", {"error": str(exception)})
        # AND THE EVENT LOG, WHICH IS THE ONLY THING THAT SAYS HOW A ROW GOT ITS STATE. Everything
        # above is a SNAPSHOT: it answers "what is the registry now", and for T-0207's race the
        # question is "what advanced partition N to generation 1 before the only node that could
        # own it had ever claimed it". Three occurrences (2026-09-21, runs 14 and 26 of the green
        # arm and run 4 of the denominator) were diagnosed down to exactly that question and none
        # of them could answer it, because events.jsonl lives in the bench RUN ROOT and prepare()
        # truncates it at the start of the next run. It is ~1.2 KB in a bench run.
        try:
            events = bench.cluster.config.root / "gateway-registry" / "events.jsonl"
            bench.record(f"wait-partition-{entity}-registry-events.jsonl",
                         events.read_text(errors="replace") if events.exists()
                         else f"(no such file: {events})")
        except Exception as exception:
            bench.record(f"wait-partition-{entity}-registry-events-error", {"error": str(exception)})
        _dump_node_stacks(bench, node, f"wait-partition-{entity}")
        raise


def _wait_arrival(bench, partition: int, target: str, timeout: float = 180) -> None:
    from scenarios import _all_partitions
    wait_until(lambda: target if _all_partitions(bench).get(partition) == target else None,
               timeout, f"partition {partition} to arrive on {target}")


def _gate_residuals(bench, node: str, partition: int) -> int | None:
    """The §6.10 gate's own output: the LAST 'handover state verified' line the target node wrote
    for this partition. None means the gate never ran - which is itself a failure, asserted by the
    caller: 'no abort' must never pass for 'verified'."""
    log = bench.cluster.config.root / f"{node}.log"
    if not log.exists():
        return None
    hits = [line for line in log.read_text(errors="replace").splitlines()
            if "handover state verified" in line and f"partition={partition} " in line]
    if not hits:
        return None
    import re
    match = re.search(r"residuals=(\d+)", hits[-1])
    return int(match.group(1)) if match else None


def _handover_diff_census(bench) -> dict[str, int]:
    """Retained diff dumps per node. Empty at the end of a clean run (P3-HND-01)."""
    census = {}
    for node in bench.cluster.config.nodes:
        directory = bench.cluster.config.root / f"{node.node_id}-data/cluster/handover-diff"
        census[node.node_id] = len(list(directory.iterdir())) if directory.exists() else 0
    return census


def _rich_state(bench, node: str, grid: int) -> dict:
    return bench.cluster.node(node, f"/rich-test-state?grid={grid}")


def _settled_state(bench, node: str, grid: int, timeout: float = 60) -> dict:
    """_rich_state, but wait out the gap between partition-map arrival and entity
    materialization on the target: the map flips at commit, the entities land a few
    frames later, and a one-shot read in between sees exists=False (seen as
    'blocks 46 -> None' and 'KeyError: connectors' in the 10x loops)."""
    return wait_until(lambda: (lambda s: s if s.get("exists") else None)(_rich_state(bench, node, grid)),
                      timeout, f"grid {grid} to materialize on {node}")


def _verified_round_trip(bench, grid: int, partition: int, home: str, client: int | None = None) -> None:
    """Drive the partition across the boundary and back, asserting a §6.10-verified commit with
    zero residuals in BOTH directions - from the gate's own log line, not from the absence of an
    abort - and the fixture intact on arrival."""
    from scenarios import _force_handover
    away = _other_regular(bench, home)
    before = _rich_state(bench, home, grid)
    for source, target in ((home, away), (away, home)):
        bench.quiesce(timeout=120)
        if client is not None:
            bench._wait_at_rest(grid)
        _force_handover(bench, source, target, partition, client=client)
        _wait_arrival(bench, partition, target)
        residuals = _gate_residuals(bench, target, partition)
        bench.check(f"the §6.10 gate verified the {source}->{target} transfer with zero residuals",
                    residuals == 0, f"residuals={residuals}")
        state = _settled_state(bench, target, grid)
        bench.check(f"the fixture arrives intact on {target}",
                    state.get("exists") and state.get("blocks") == before.get("blocks"),
                    f"blocks {before.get('blocks')} -> {state.get('blocks')}")


def _assert_normalizer_committed(bench) -> None:
    """The normalizer the PACKAGE was built from: its source at the manifest's commit, read from
    the checkout the suite runs in (the package ships binaries only)."""
    import hashlib
    commit = json.loads((HOST.package / "manifest.json").read_text())["commit"]
    shown = subprocess.run(["git", "-C", str(Path(__file__).resolve().parent), "show", f"{commit}:{NORMALIZER_PATH}"],
                           capture_output=True, timeout=60)
    if shown.returncode != 0:
        bench.check("the package's normalizer source is readable from this checkout", False,
                    f"git show {commit[:12]}:{NORMALIZER_PATH}: {shown.stderr.decode(errors='replace')[:200]}")
        return
    actual = hashlib.sha256(shown.stdout).hexdigest()
    bench.check("the normalizer entry list is byte-identical to the committed one "
                "(a new entry is a finding, never a live hotfix)",
                actual == NORMALIZER_SHA256, actual)


def p3_hnd_01(bench) -> None:
    """P3-HND-01 - round-trip fidelity on rich content, both directions, Creative AND declared
    Survival, clientless and client-attached. The three live findings (turret magazines,
    ReadyToLock gear, component-container order) each aborted handovers while the suites stayed
    green on armor probes; this is the fixture-coverage answer."""
    from scenarios import CLIENT_ID, _node_of_entity
    bench.start_cluster()
    bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    bench.screenshot(CLIENT_ID, "01-spawned")
    bench.quiesce()
    bench.cluster.post("/automatic/pause")
    try:
        # Clientless leg: the rich fixture alone, far from everything.
        spawned = bench.cluster.node("node-1", "/rich-test-spawn?kind=rich&x=900000&y=0&z=0", "POST")
        bench.record("rich-fixture", spawned)
        grid = spawned["grids"][0]["grid"]
        bench.check("the rich fixture builds its full block set",
                    spawned["grids"][0]["blocks"] >= 45, str(spawned["grids"][0]))
        partition = _wait_partition(bench, "node-1", grid)
        state = _rich_state(bench, "node-1", grid)
        bench.record("rich-state-initial", state)
        bench.check("the fixture carries inventory items into the transfer set",
                    state["serialized"]["inventoryItems"] >= 4, str(state["serialized"]))
        _verified_round_trip(bench, grid, partition, "node-1")

        # Client-attached leg: a second rich fixture merged into the character's partition, so the
        # content-rich side crosses WITH a client - the expensive direction the §7.5 cost model
        # would otherwise never pick (exactly what hid the landing-gear gap).
        entity = bench._server_character(CLIENT_ID)
        position = bench.apis[CLIENT_ID].get_character()["position"]
        near = bench.cluster.node(
            _node_of_entity(bench, entity),
            f"/rich-test-spawn?kind=rich&x={position[0] + 60:.0f}&y={position[1]:.0f}&z={position[2]:.0f}", "POST")
        bench.record("rich-fixture-client", near)
        near_grid = near["grids"][0]["grid"]

        def together():
            places_grid = dict(bench.entity_owner(bench.diag("entities"), near_grid))
            places_character = dict(bench.entity_owner(bench.diag("entities"), entity))
            shared = set(places_grid.values()) & set(places_character.values())
            return shared.pop() if shared else None

        client_partition = wait_until(together, 180, "the fixture to merge into the character's partition")
        home = _node_of_entity(bench, entity)
        _verified_round_trip(bench, near_grid, client_partition, home, client=CLIENT_ID)
        bench.assert_move_probe(CLIENT_ID, "after-rich-round-trip")
        bench.screenshot(CLIENT_ID, "02-after-round-trip")

        census = _handover_diff_census(bench)
        bench.check("no handover-diff dumps were retained (Creative leg)",
                    all(count == 0 for count in census.values()), str(census))
        _assert_normalizer_committed(bench)
    finally:
        try:
            bench.cluster.post("/automatic/resume")
        except ClusterError:
            pass

    # Survival leg: the same fixture in a DECLARED Survival world (§1.7 - no Creative rewrite).
    # Clientless: the mode-dependent serializer families (GunBase magazines) are node-side.
    bench.cluster.config.world_template = survival_template(bench)
    bench.start_cluster()
    bench.cluster.post("/automatic/pause")
    try:
        spawned = bench.cluster.node("node-1", "/rich-test-spawn?kind=rich&x=900000&y=0&z=0", "POST")
        bench.record("rich-fixture-survival", spawned)
        grid = spawned["grids"][0]["grid"]
        partition = _wait_partition(bench, "node-1", grid)
        state = _rich_state(bench, "node-1", grid)
        bench.record("rich-state-survival", state)
        bench.check("Survival: RemainingMagazines-bearing blocks are actually in the transfer set "
                    "(the fixture has not degraded to the Creative case)",
                    state["serialized"]["magazineBearing"] >= 2, str(state["serialized"]))
        _verified_round_trip(bench, grid, partition, "node-1")
        census = _handover_diff_census(bench)
        bench.check("no handover-diff dumps were retained (Survival leg)",
                    all(count == 0 for count in census.values()), str(census))
    finally:
        try:
            bench.cluster.post("/automatic/resume")
        except ClusterError:
            pass
    bench.exercised(legs="creative-clientless, creative-client, survival-clientless",
                    directions="both per leg", gate="residuals=0 asserted from node logs")


def p3_inf_01(bench) -> None:
    """P3-INF-01 - run-root hygiene: a stopped run root with its node data restarts warm by default,
    a registry left WITHOUT node data is refused BEFORE any node starts, teardown from inside a
    script never kills the invoking shell (§1.7), and fresh erases an existing cluster only with
    --wipe."""
    bench.start_cluster()
    bench.quiesce()
    bench.cluster.stop()

    # Leg 1: the same run root, registry and node data intact - a plain start is a warm restart.
    bench.cluster.start()
    bench.cluster.wait_ready()
    bench.check("a plain start over an intact run root warm-restarts to Serving", True, "")
    bench.cluster.stop()

    # Leg 2: the wedge case - the registry survives but every node data dir is gone. Refused at
    # launch, no process spawned; the node data is moved aside and put back, never deleted.
    config = bench.cluster.config
    aside = [(config.node_data(node), config.root / f"{config.node_data(node).name}.aside")
             for node in config.nodes if config.node_data(node).exists()]
    for data, parked in aside:
        data.rename(parked)
    refused = False
    try:
        bench.cluster.start()
    except ClusterError as error:
        refused = True
        bench.record("dirty-root-refusal.txt", str(error))
        bench.check("the refusal names the stale state and `fresh --wipe`",
                    "registry" in str(error) and "fresh --wipe" in str(error), str(error)[:160])
    finally:
        for data, parked in aside:
            parked.rename(data)
    bench.check("a registry without node data is refused before any node starts", refused,
                "" if refused else "start() did not raise")
    bench.check("the refused launch spawned nothing", bench.cluster.running_pids() == [], "")

    # Leg 3: the field case - a DIFFERENT world identity over the stale registry. The Gateway's
    # §5.1 provenance stamp refuses the mismatch cold, before any node would wedge.
    provenance = bench.cluster.config.root / "gateway-registry/provenance.json"
    stamped = json.loads(provenance.read_text())
    bench.record("provenance-original", stamped)
    tampered = {**stamped, "WorldId": "DIFFERENT-WORLD"}
    provenance.write_text(json.dumps(tampered))
    bench.cluster.start(nodes=[])
    gateway_log = bench.cluster.config.root / "gateway.log"

    def refused_by_gateway():
        process = bench.cluster.processes.get("gateway")
        text = gateway_log.read_text(errors="replace") if gateway_log.exists() else ""
        if "DIFFERENT-WORLD" in text and process is not None and process.poll() is not None:
            return text
        return None

    text = wait_until(refused_by_gateway, 90, "the Gateway to refuse the mismatched provenance and exit")
    bench.check("the world-swap relaunch is refused naming both identities",
                "DIFFERENT-WORLD" in text, text.splitlines()[-1][:160] if text else "")
    bench.record("provenance-refusal.txt", "\n".join(text.splitlines()[-12:]))
    provenance.write_text(json.dumps(stamped))
    bench.cluster.kill()

    # Leg 4: the wiped relaunch serves - and the teardown that precedes it runs from inside a
    # script that must SURVIVE the kill to do the relaunch (§1.7: kill by PID, never pkill -f).
    script = bench.cluster.config.root / "teardown-then-echo.sh"
    script.write_text("#!/bin/bash\n"
                      f"{cli(bench, 'kill', shell=True)}\n"
                      "echo TEARDOWN-SURVIVED-$?\n")
    script.chmod(0o755)
    completed = subprocess.run(["bash", str(script)], capture_output=True, text=True, timeout=120)
    bench.record("teardown-survival.txt", completed.stdout + completed.stderr)
    bench.check("teardown from inside a script does not kill the invoking shell",
                "TEARDOWN-SURVIVED-0" in completed.stdout, completed.stdout.strip()[-80:])
    # Leg 5: fresh over the existing (stopped) cluster is refused without --wipe and erases
    # nothing; with --wipe it builds a new world that reaches Serving.
    existing = bench.cluster.existing_cluster()
    refused = False
    try:
        bench.cluster.prepare()
    except ClusterError as error:
        refused = True
        bench.record("fresh-without-wipe-refusal.txt", str(error))
    bench.check("fresh over an existing cluster is refused without --wipe", refused,
                "" if refused else "prepare() did not raise")
    bench.check("the refused fresh erased nothing", all(path.exists() for path in existing),
                ", ".join(path.name for path in existing))
    bench.cluster.prepare(wipe=True)
    bench.cluster.start()
    bench.cluster.wait_ready()
    bench.check("fresh --wipe builds a new world that reaches Serving", True, "")
    bench.exercised(legs="default-warm-start, no-data-refusal, provenance-swap, scripted-teardown, fresh-wipe-interlock")


def p3_rec_01(bench) -> None:
    """P3-REC-01 - a node whose registration is definitively rejected fails FAST and VISIBLY:
    terminal on the first rejection, control server answering throughout, clean exit, and the
    cluster reports the shortfall from one status call. Leg (b): fenced mid-run, the node discards
    without saving and exits on its own."""
    # Leg (a): the hook is armed before the victim slot ever spawns.
    bench.cluster.kill()
    bench.cluster.prepare(wipe=True)
    bench.cluster.start(nodes=["node-1", "wa-1"])
    bench.cluster.wait_ready(nodes=["node-1", "wa-1"])
    bench.cluster.post("/debug/reject-node?slot=node-2&mode=on")
    process = bench.cluster.start_node("node-2")

    saw_control_answer = False
    deadline = time.time() + 240
    state_seen = None
    while time.time() < deadline and process.poll() is None:
        try:
            state = bench.cluster.node("node-2", "/node-state")
            saw_control_answer = True
            state_seen = state
            if str(state.get("state")) in ("Failed", "4"):
                break
        except Exception:
            pass
        time.sleep(2)
    bench.record("rejected-node-state", state_seen or {})
    bench.check("the control server answers probes DURING the failure window (no wedged game thread)",
                saw_control_answer, str(state_seen))
    exit_code = wait_until(lambda: True if process.poll() is not None else None, 120,
                           "the rejected node to exit on its own") and process.poll()
    bench.check("the rejected node reports Failed and exits cleanly",
                exit_code is not None, f"exit={exit_code}")

    # Read the log NOW: leg (b)'s restart truncates node-2.log. Terminal means the node marked
    # itself Failed and the 409 count stays a handful - a blind retry loop would write hundreds.
    node_log = (bench.cluster.config.root / "node-2.log").read_text(errors="replace")
    bench.record("rejected-node-log.txt", node_log)
    conflicts = sum("409" in line for line in node_log.splitlines())
    bench.check("the first definitive rejection is terminal - no 409 retry loop",
                "node_state=Failed" in node_log and 1 <= conflicts <= 6,
                f"{conflicts} 409 lines, failed-state={'node_state=Failed' in node_log}")

    status = subprocess.run(
        cli(bench, "status"),
        capture_output=True, text=True, timeout=120)
    bench.record("status-during-failure.txt", status.stdout + status.stderr)
    bench.check("cluster status exits unhealthy while the slot is failing (visible from ONE call)",
                status.returncode != 0, f"rc={status.returncode}")

    # Leg (b): disarm, let node-2 serve, then fence it mid-run.
    bench.cluster.post("/debug/reject-node?slot=node-2&mode=off")
    process = bench.cluster.start_node("node-2")
    bench.cluster.wait_ready(nodes=["node-2"], timeout=300, serving=True)
    bench.quiesce()
    spawned = bench.cluster.node("node-2", "/trash-test-spawn?x=700000&y=0&z=0&blocks=4", "POST")
    grid = spawned["grid"]
    _wait_partition(bench, "node-2", grid)
    # The fenced node discards WITHOUT saving (Orchestration §4.5 step 3) - recovery replays the
    # last durable state, so the probe must be saved first or there is nothing to recover
    # (bounded rollback would correctly erase it).
    bench.cluster.trigger("save", wait=True)

    bench.cluster.post("/debug/reject-node?slot=node-2&mode=on")
    wait_until(lambda: True if process.poll() is not None else None, 180,
               "the fenced node to discard ownership and exit on its own")
    bench.check("the fenced node leaves on its own - the executor's kill escalation is not needed",
                process.poll() is not None, f"exit={process.poll()}")
    bench.cluster.post("/debug/reject-node?slot=node-2&mode=off")

    # §9.1 step 4: a partition with no player anywhere near it is concealment-eligible, so
    # recovery returns it to Unowned for on-demand reload rather than loading it on a peer.
    # The observable contract is REGISTRY ownership: nothing stays owned by the dead node.
    def released():
        rows = [row for row in bench.cluster.get("/registry/partitions")
                if row.get("Node") == "node-2"]
        return True if not rows else None

    wait_until(released, 240, "the registry to release the fenced node's partitions")
    report = bench.cluster.get("/registry/partitions")
    bench.record("partitions-after-fence", report)
    bench.check("no partition stays owned by the fenced node",
                all(row.get("Node") != "node-2" for row in report), str(report)[:200])
    bench.standing_audits(bench.quiesce(), "after the fence recovery")
    bench.exercised(legs="rejected-at-boot, fenced-mid-run", conflictLines=conflicts)


def t0266_hvk_01(bench) -> None:
    """T-0266: closing an entity whose native rigid body is already destroyed must not crash the node.

    The known positive is the state both node-3 crash dumps show: the body out of the world, native
    reference count 0, its managed wrapper alive and undisposed. /test-havok-release builds that state on
    the fixture's Start Beacon and closes the entity. Without HavokReleasedBodyGuard the node dies with
    SIGSEGV in HkEntity.Dispose; with it the node logs havok_body_released_early and keeps serving."""
    from scenarios_core import _lines, _wait_line
    from scenarios_saves import START_BEACON
    bench.start_cluster(nodes=["node-1", "wa-1"])
    def hosted() -> bool:
        report = bench.cluster.node("node-1", "/partitions")
        return any(START_BEACON == int(m["id"] if isinstance(m, dict) else m)
                   for p in (report if isinstance(report, list) else report.get("partitions", []))
                   for m in (p.get("members") or p.get("entities") or []))
    wait_until(hosted, 120, "node-1 hosts the Start Beacon")
    answer = bench.cluster.node("node-1", f"/test-havok-release?entity={START_BEACON}", method="POST")
    bench.record("havok-release", answer)
    bench.check("the route dropped the body's native references", (answer or {}).get("refsDropped", 0) >= 1,
                json.dumps(answer)[:200])
    try:
        line = _wait_line(bench, "node-1", r"havok_body_released_early .*:%d " % START_BEACON, timeout=60)
        bench.check("the guard skipped the native close of the released body", "field=RigidBody" in line, line[-300:])
    except ClusterError as error:
        bench.check("the guard skipped the native close of the released body", False, str(error))
    time.sleep(15)
    process = bench.cluster.processes.get("node-1")
    alive = process is not None and process.poll() is None
    bench.check("node-1 survived the close", alive, f"exit={None if process is None else process.poll()}")
    if alive:
        after = bench.cluster.node("node-1", "/partitions")
        bench.check("node-1 still serves control routes", isinstance(after, (list, dict)), json.dumps(after)[:200])
    crash = _lines(bench, "node-1", r"SIGSEGV|HkEntity\.Dispose|Segmentation fault")
    bench.check("no native crash signature in node-1's logs", not crash, "; ".join(crash)[-300:])
    bench.exercised(entity=START_BEACON, refsDropped=(answer or {}).get("refsDropped"))


def t0266_hvk_02(bench) -> None:
    """T-0266 harness: drive the candidate release paths through real SE code, HavokBodyAudit as the oracle.

    Known positive first: a body released with close=0 must be reported by the 1 Hz audit
    (havok_body_release_detected) before anything closes it, and the guard must then catch it at close.
    Then N cycles of fixtures with connectors, rotors and a procedural asteroid, teleported 60 km out and
    back (cluster-tree reorders: DeactivateBatch/ActivateBatch between Havok worlds, and the removal of an
    emptied cluster's world) and half closed each cycle. Any havok_double_remove or unexpected
    havok_body_release_detected line is a reproduction of the T-0266 state by a real path."""
    import os
    from scenarios_core import _lines, _wait_line
    from scenarios_saves import START_BEACON
    cycles = int(os.environ.get("T0266_CYCLES", "20"))
    bench.start_cluster(nodes=["node-1", "wa-1"])
    node = lambda path, method="POST": bench.cluster.node("node-1", path, method=method)
    base = [0.0, 0.0, 0.0]
    # The known positive must hold no constraint: /test-havok-release drops EVERY reference, a constraint's
    # too, and a constraint's own Dispose then touches the freed body (a connector-bearing "rich" grid did,
    # 2026-09-28 14:47). The fixture's Start Beacon is a plain grid.
    probe_grid = START_BEACON
    deadline = time.monotonic() + 60
    while True:  # "Game ready" comes before node-1 has imported its partitions (a probe 0.2 s after it, 14:56)
        try:
            release = node(f"/test-havok-release?entity={probe_grid}&close=0")
            break
        except ClusterError as error:
            if "Unknown entity" not in str(error) or time.monotonic() > deadline:
                raise
            time.sleep(1)
    bench.record("known-positive", {"release": release})
    try:
        line = _wait_line(bench, "node-1", r"havok_body_release_detected .*:%d " % probe_grid, timeout=30)
        bench.check("the audit reports a released live body within its 1 Hz scan (known positive)", True, line[-300:])
    except ClusterError as error:
        bench.check("the audit reports a released live body within its 1 Hz scan (known positive)", False, str(error))
    node(f"/test-close-entity?entity={probe_grid}")
    try:
        _wait_line(bench, "node-1", r"havok_body_released_early .*:%d " % probe_grid, timeout=30)
        bench.check("the guard skips the native close of the known positive", True)
    except ClusterError as error:
        bench.check("the guard skips the native close of the known positive", False, str(error))
    spawned = vanished = 0
    for cycle in range(cycles):
        x = 6000 + 400 * cycle
        grids = []
        for kind, dz in (("connectorpair", 0), ("rotorrig", 150), ("rich", 300), ("pistonrig", 450)):
            answer = node(f"/rich-test-spawn?kind={kind}&x={x}&y=0&z={dz}")
            grids += [g["grid"] for g in answer["grids"]]
        bench.cluster.node("wa-1", f"/voxel-test-spawn-asteroid?x={x}&y=0&z=-400&radius=40&seed={cycle + 1}", method="POST")
        spawned += len(grids)
        time.sleep(2)
        def each(path: str) -> None:  # a fixture grid can be gone (merged, subgrid closed with its base): count it, go on
            nonlocal vanished
            try:
                node(path)
            except ClusterError as error:
                if "Unknown entity" not in str(error):
                    raise
                vanished += 1
        # relative to the grid itself: the known positive above closed START_BEACON
        for grid in grids:  # 60 km out: a new cluster (Havok world); the old one may empty and be removed
            each(f"/test-position?entity={grid}&relativeTo={grid}&x=60000&y=0&z=0")
        time.sleep(2)
        for grid in grids:  # and back: batch deactivate/activate again, the far cluster empties
            each(f"/test-position?entity={grid}&relativeTo={grid}&x=-60000&y=0&z=0")
        time.sleep(2)
        for grid in grids[::2]:
            each(f"/test-close-entity?entity={grid}")
        time.sleep(1)
    time.sleep(5)
    process = bench.cluster.processes.get("node-1")
    bench.check("node-1 survived the harness", process is not None and process.poll() is None)
    doubles = _lines(bench, "node-1", r"havok_double_remove")
    detected = [l for l in _lines(bench, "node-1", r"havok_body_release_detected") if f":{probe_grid} " not in l]
    failed = _lines(bench, "node-1", r"havok_body_audit_failed|havok_body_guard_failed")
    bench.record("harness-lines.txt", "\n".join(doubles + detected + failed))
    bench.check("audit ran without failures", not failed, "; ".join(failed)[-300:])
    bench.check("NO real-path release reproduced (a red here is the finding, see harness-lines.txt)",
                not doubles and not detected, f"double_remove={len(doubles)} release_detected={len(detected)}")
    bench.check("the fixtures were exercised (moved and closed, not vanished)", vanished <= spawned // 10, f"vanished={vanished} of {spawned} grids")
    bench.exercised(cycles=cycles, grids=spawned, vanished=vanished, doubleRemoves=len(doubles), releases=len(detected))


def _procedural_template(bench) -> Path:
    """Cluster-Simple with the live world's procedural asteroids (w33: ProceduralDensity 0.35, seed 0).
    The packaged world has none, so a harness on it never generates or unloads one - and the second
    T-0266 crash was a procedural asteroid deleted in a mass unload."""
    import re
    import shutil
    source = Path(HOST.package / "examples/Cluster-Simple")
    target = bench.run_root.parent / f"{bench.run_root.name}-templates" / f"{source.name}-procedural"
    if target.exists():
        shutil.rmtree(target)
    shutil.copytree(source, target)
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = target / name
        if not path.is_file():
            continue
        text = re.sub(r"<ProceduralDensity>[^<]*</ProceduralDensity>|<ProceduralSeed>[^<]*</ProceduralSeed>", "", path.read_text())
        text, count = re.subn(r"</Settings>", "<ProceduralDensity>0.35</ProceduralDensity><ProceduralSeed>0</ProceduralSeed></Settings>", text, count=1)
        if count != 1:
            raise ClusterError(f"{path}: no </Settings> to extend")
        path.write_text(text)
    return target


SCENARIOS_EXT = {
    "T0266-HVK-02": (t0266_hvk_02, "T-0266 harness: real release paths under the Havok body audit", "1"),
    "T0266-HVK-01": (t0266_hvk_01, "closing an entity with an already-destroyed native body does not crash", "1"),
    "P3-INF-01": (p3_inf_01, "run-root hygiene and stale-registry refusal", "2"),
    "P3-REC-01": (p3_rec_01, "fenced node fails fast, cluster reports it", "3"),
    "P1-GWY-01": (p1_gwy_01, "codec golden tests and DS-update drift alarm", "1"),
    "P1-GWY-02": (p1_gwy_02, "WAL/snapshot crash fuzz against a shadow model", "1"),
    "P1-GWY-03": (p1_gwy_03, "route-flip model check over real peers", "1"),
    "P1-SEC-01": (p1_sec_01, "wrong token and hash mismatch refused", "1"),
    "P1-SEC-02": (p1_sec_02, "cross-cluster and cross-world join refused", "1"),
    "P1-SEC-03": (p1_sec_03, "unsolicited node-to-node stream refused", "1"),
    "P1-GWY-08": (p1_gwy_08, "node-link loss disconnects only the attached clients", "3"),
    "P1-SEC-04": (p1_sec_04, "join-token rotation", "1"),
    "P1-SEC-08": (p1_sec_08, "admin API gating", "1"),
    "P1-SEC-09": (p1_sec_09, "secret redaction sweep", "1"),
    "P1-REC-02b": (p1_rec_02b, "sim stall with live heartbeats", "4"),
    "P1-REC-04": (p1_rec_04, "Gateway restart reconciliation", "4"),
    "P1-REC-06": (p1_rec_06, "graceful and emergency shutdown to warm start", "4"),
    "P1-REC-07": (p1_rec_07, "zombie node with a valid token is fenced", "4"),
    "P3-AUT-03": (p3_aut_03, "ban/cap/reserved/group gates decided at the Gateway", "3"),
    "P3-AUT-05": (p3_aut_05, "accept-all guardrail refuses unsafe configs at startup", "2"),
    "P1-SAV-02": (p1_sav_02, "save container property tests", "1"),
    "P2-LIM-02": (p2_lim_02, "sim-speed divergence invisibility", "3"),
}
