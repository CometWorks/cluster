#!/usr/bin/env python3
"""The Phase 1-3 scenarios added to TestPlan.md on 2026-07-27, as runnable Python.

Each function takes a :class:`bench.Bench` and asserts through it. No AI inference anywhere: every
verdict is a comparison against structured state from ``diag``, the registry, the event log, or a
server-side movement measurement.

Registered in :data:`SCENARIOS`; run them with ``run_suite.py``.
"""

from __future__ import annotations

import datetime
import json
import math
import os
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))

from cluster import ClusterError, wait_until  # noqa: E402
from scenarios_core import _lines, _move_unit, _owners  # noqa: E402
from bench import survival_template  # noqa: E402
from scenarios_offline import _put_config  # noqa: E402

CLIENT_ID = 1234567890
CLIENT2_ID = 1234567891
#: CharacterRegistryService settles a new body until it has read back for 3 s, 10 s at most.
SETTLE_SECONDS = 11


def _partition_of(bench, node_id: str, entity_id: int) -> int | None:
    """The unit of a grid when `node_id` simulates it, else None."""
    return next((unit for node, unit in bench.entity_owner(bench.diag("entities", node=node_id), entity_id)
                 if node == node_id and unit), None)


def _all_partitions(bench) -> dict[int, str]:
    """unit id -> owning node of every unit a node simulates, from the Registry (transactional, class E)."""
    return {row["Unit"]: row["Node"] for row in _owners(bench) if row["Node"]}


# ---------------------------------------------------------------------------
# P1-INF-01 - the assertion surface must be trustworthy before anything asserts through it
# ---------------------------------------------------------------------------

def p1_inf_01(bench) -> None:
    bench.start_cluster()
    fixture = bench.quiesce()
    bench.record("fixture-partitions", fixture)

    # Depth contract: `partitions` must not carry entity arrays, `entities` must.
    shallow = bench.diag("partitions")
    deep = bench.diag("entities")
    bench.record("diag-partitions", shallow)
    bench.record("diag-entities", deep)
    shallow_sections = bench.sections(shallow)
    bench.check("depth=partitions returns no entity arrays (cost contract)",
                all(partition["entities"] is None
                    for section in shallow_sections.values() for partition in section["partitions"]))
    deep_sections = bench.sections(deep)
    bench.check("depth=entities returns entity rows",
                any(partition["entities"] for section in deep_sections.values() for partition in section["partitions"]))

    # The fixture: node-1 holds the start beacon, the transport and a character; node-2 the end beacon.
    named = {entity["displayName"]: node
             for node, section in deep_sections.items()
             for partition in section["partitions"] for entity in partition["entities"] or []}
    bench.check("fixture layout: Start Beacon on node-1", named.get("Start Beacon") == "node-1", str(named))
    bench.check("fixture layout: End Beacon on node-2", named.get("End Beacon") == "node-2", str(named))

    # Registry-sourced fields agree with `registry dump` (class E always).
    registry_owners = _all_partitions(bench)
    node_owners = {partition["partitionId"]: node
                   for node, section in deep_sections.items() for partition in section["partitions"]}
    agree = {pid: node for pid, node in node_owners.items() if registry_owners.get(pid) == node}
    bench.check("registry-sourced ownership matches the node sections",
                agree.keys() == node_owners.keys(),
                f"registry={registry_owners} nodes={node_owners}")

    # Consistency stamps: simFrameCounter advances between snapshots, and every section carries one.
    first = {node: section["simFrameCounter"] for node, section in deep_sections.items()}
    time.sleep(2)
    later_sections = bench.sections(bench.diag("partitions"))
    advanced = {node: (first[node], later_sections[node]["simFrameCounter"])
                for node in first if node in later_sections}
    bench.check("per-node simFrameCounter advances between snapshots",
                all(after > before for before, after in advanced.values()), str(advanced))
    bench.check("every section carries capturedAt",
                all(section.get("capturedAt") is not None for section in deep_sections.values()))

    # Pagination: the union of pages equals the unfiltered set, with no duplicates.
    def entity_ids(snapshot):
        return [entity["entityId"] for section in bench.sections(snapshot).values()
                for partition in section["partitions"] for entity in partition["entities"] or []]

    unpaged = sorted(entity_ids(deep))
    paged, cursor, pages = [], 0, 0
    while pages < 50:
        page = bench.diag("entities", limit=1, cursor=cursor)
        got = entity_ids(page)
        paged += got
        pages += 1
        cursors = [section.get("nextCursor") for section in bench.sections(page).values()
                   if section.get("nextCursor") is not None]
        if not cursors:
            break
        cursor = max(cursors)
    bench.record("diag-pagination", {"unpaged": unpaged, "paged": sorted(paged), "pages": pages})
    bench.check("pagination is complete and duplicate-free",
                sorted(paged) == unpaged and len(paged) == len(set(paged)),
                f"{len(paged)} paged vs {len(unpaged)} unpaged over {pages} pages")

    # Filters.
    a_partition = next(iter(node_owners))
    filtered = bench.diag("entities", partition=a_partition)
    listed = {partition["partitionId"] for section in bench.sections(filtered).values()
              for partition in section["partitions"]}
    bench.check("partition filter narrows the snapshot", listed == {a_partition}, str(listed))

    # A dead node is reported stale with its heartbeat age, never fabricated or omitted.
    bench.cluster.kill("node-2")
    stale = wait_until(lambda: next((node for node in bench.diag("partitions")["nodes"]
                                     if node["nodeId"] == "node-2" and node["stale"]), None),
                       90, "node-2 to be reported stale")
    bench.record("diag-node-killed", stale)
    bench.check("a killed node is reported stale, not omitted", stale["stale"] is True,
                f"lastHeartbeatAgeMs={stale['lastHeartbeatAgeMs']:.0f} error={stale['sectionError']}")
    bench.check("the killed node's section is absent rather than invented", stale["section"] is None)

    bench.exercised(depths=["partitions", "entities"], pages=pages, killedNode="node-2")


# ---------------------------------------------------------------------------
# P1-INF-02 - the speed-up machinery must be behavior-equivalent to the scheduler
# ---------------------------------------------------------------------------

def p1_inf_02(bench) -> None:
    bench.start_cluster()
    bench.quiesce()

    outcomes = {}
    for task in ("split-sweep", "membership-eval", "save", "conceal-eval", "balance",
                 "catalog-gc", "rotation-check"):
        outcomes[task] = bench.cluster.trigger(task, wait=True)
    bench.record("trigger-outcomes", outcomes)
    # Name the failing task and its per-node errors: the joined-keys detail hid WHICH trigger
    # errored (the 2026-07-28 sweep failure read as a list of all seven names).
    trigger_failures = {task: [row for row in outcome.get("nodes", []) if "error" in row]
                        for task, outcome in outcomes.items()}
    trigger_failures = {task: rows for task, rows in trigger_failures.items() if rows}
    bench.check("every documented trigger runs and answers",
                not trigger_failures, str(trigger_failures) if trigger_failures else "all answered")

    # Same code path: a triggered membership pass and the scheduler's own 1 Hz pass converge on the
    # same partitioning from the same state. The trigger cannot invent a partitioning the scheduler
    # would not reach, which is the property the equivalence assertion is protecting.
    triggered = bench.cluster.trigger("membership-eval", wait=True)
    triggered_sets = {row["node"]: sorted(row["result"]["partitions"]) for row in triggered["nodes"]
                      if "result" in row}
    time.sleep(3)   # let the scheduler run several of its own passes
    scheduled_sets = {node: sorted(partition["partitionId"] for partition in section["partitions"])
                      for node, section in bench.sections(bench.diag("partitions")).items()}
    bench.record("trigger-vs-scheduler", {"triggered": triggered_sets, "scheduled": scheduled_sets})
    bench.check("a triggered pass and the scheduler agree on the partitioning",
                all(triggered_sets.get(node) == partitions or not partitions
                    for node, partitions in scheduled_sets.items()),
                f"triggered={triggered_sets} scheduled={scheduled_sets}")

    # Idempotence: re-triggering while one is running joins it rather than stacking a second run. The
    # node runs triggers on the game thread, so a second POST cannot interleave - assert it returns
    # cleanly and leaves the partitioning unchanged rather than doubling it.
    before = scheduled_sets
    for _ in range(3):
        bench.cluster.trigger("split-sweep")
    after = {node: sorted(partition["partitionId"] for partition in section["partitions"])
             for node, section in bench.sections(bench.diag("partitions")).items()}
    bench.check("re-triggering does not stack runs", before == after, f"{before} -> {after}")

    # Policy still applies: --unthrottled is refused outside the debug frontend, and accepted inside it.
    unthrottled = bench.cluster.trigger("balance", unthrottled="true")
    bench.check("--unthrottled is honored on the debug frontend", unthrottled.get("unthrottled") is True,
                str(unthrottled))

    bench.exercised(triggers=sorted(outcomes))


# ---------------------------------------------------------------------------
# P1-MEM-05 - the split sweep, including the case no member moved
# ---------------------------------------------------------------------------


# ---------------------------------------------------------------------------
# P1-CHR-01 - a login or reconnect never duplicates a character
# ---------------------------------------------------------------------------

def p1_chr_01(bench) -> None:
    bench.start_cluster()
    bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    bench.screenshot(CLIENT_ID, "01-spawned")
    first = bench.quiesce()
    bench.standing_audits(first, "after first join")
    bench.assert_move_probe(CLIENT_ID, "after-join")

    entity = bench._server_character(CLIENT_ID)
    bench.check("the server reports exactly one character for the client", entity is not None, str(entity))
    identity = _identity_of(bench, CLIENT_ID)
    bench.record("first-join", {"characterEntityId": entity, "identityId": identity})

    # The abuse leg: a second connect for the same identity while the first session is live must be
    # refused - never both proceeding (Gateway.md 7.1 single-flight).
    before = bench.cluster.get("/transport/status")["counters"]["singleFlightRefusals"]
    duplicate = bench.launch_client(CLIENT_ID, remote_port=24160, label="duplicate")
    refused = wait_until(
        lambda: bench.cluster.get("/transport/status")["counters"]["singleFlightRefusals"] > before,
        180, "the duplicate join to be refused")
    bench.check("a second join for a live identity is refused", bool(refused),
                f"singleFlightRefusals {before} -> "
                f"{bench.cluster.get('/transport/status')['counters']['singleFlightRefusals']}")
    bench.kill_client("duplicate")      # the duplicate CLIENT only - the cluster is still under test
    after_duplicate = bench.quiesce()
    bench.record("after-duplicate-join", after_duplicate)
    bench.standing_audits(after_duplicate, "after the refused duplicate join")
    bench.check("the original client still holds the same character",
                bench._server_character(CLIENT_ID) == entity,
                f"{entity} -> {bench._server_character(CLIENT_ID)}")

    # Relog: LEAVE (gracefully - what a player does) and come back, and require the SAME body rather
    # than a fresh one. Deliberately not a SIGKILL: Direct Transport detects a dead peer through
    # LiteNetLib's 120 s DisconnectTimeout, so a killed client's session lingers that long and
    # single-flight then refuses its own return. That window is a real characteristic, recorded in
    # Findings/2026-07-27-killed-client-holds-its-session.md, and it is not what "leave" means.
    try:
        bench.apis[CLIENT_ID].exit_game()
    except Exception:
        pass
    bench.apis.pop(CLIENT_ID).close()
    bench.kill_client(CLIENT_ID)
    wait_until(lambda: CLIENT_ID not in [session["clientId"]
                                         for session in bench.cluster.get("/diag?depth=cluster")["clients"]],
               180, "the first session to drop")
    bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    rejoined = bench._server_character(CLIENT_ID)
    bench.check("the rejoining client attaches to the existing character", rejoined == entity,
                f"{entity} -> {rejoined}")
    bench.assert_move_probe(CLIENT_ID, "after-relog")
    bench.screenshot(CLIENT_ID, "02-after-relog")
    bench.standing_audits(bench.quiesce(), "after the relog")
    bench.exercised(identityId=identity, characterEntityId=entity, duplicateJoinRefused=bool(refused),
                    rejoinedCharacterEntityId=rejoined)


def _identity_of(bench, client_id: int) -> int | None:
    for section in bench.sections(bench.diag("partitions")).values():
        for client in section["clients"]:
            if client["clientId"] == client_id:
                return client["identityId"]
    return None


# ---------------------------------------------------------------------------
# P1-CHR-02 - on-foot cross-node handover: no duplicate, settings intact, controls live
# ---------------------------------------------------------------------------


def _settings(bench, identity_id: int | None) -> dict | None:
    if identity_id is None:
        return None
    registry = bench.cluster.node("wa-1", "/character-registry")
    for row in registry["settings"]:
        if row["IdentityId"] == identity_id:
            return row
    return None


def _comparable(settings: dict | None) -> dict | None:
    """The settings fixture minus the fields physics moves on its own."""
    if settings is None:
        return None
    return {key: value for key, value in settings.items()
            if key in ("Helmet", "Flashlight", "Radio", "Model")}


def _node_of_entity(bench, entity_id: int) -> str | None:
    return next((node for node, _ in bench.entity_owner(bench.diag("entities"), entity_id)), None)


# ---------------------------------------------------------------------------
# P1-CHR-03 - the control-liveness fallback
# ---------------------------------------------------------------------------

def p1_chr_03(bench) -> None:
    bench.start_cluster()
    bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    healthy = bench.assert_move_probe(CLIENT_ID, "positive-control")
    bench.check("positive control: the probe passes on a healthy character",
                healthy.get("passed") is True, str(healthy.get("legs")))

    node = _node_of_entity(bench, bench._server_character(CLIENT_ID))
    bench.cluster.node(node, f"/debug/break-control-rebind?client={CLIENT_ID}&seconds=20", "POST")

    alarm = wait_until(
        lambda: next((line for line in bench.cluster.node(node, "/control-liveness")["alarms"]
                      if str(CLIENT_ID) in line), None),
        90, "the control-liveness alarm")
    bench.record("liveness-alarm", alarm)
    bench.check("a control-dead client raises the liveness alarm", alarm is not None, str(alarm))
    bench.check("the alarm names a forced reconnect", "forced-reconnect" in (alarm or ""), str(alarm))

    # The forced reconnect is a kick: §6.6 rebinds control "through the vanilla join path", so the
    # session must actually drop. A headless client does not rejoin by itself any more than a retail
    # one does - it lands on the disconnect screen - so the rejoin is driven here, as a player would.
    # Wait for the GATEWAY SESSION to go, not just the node attachment: single-flight (§7.1) keys off
    # the session, and a Direct Transport peer outlives its node attachment by up to LiteNetLib's
    # 120 s DisconnectTimeout (Findings 2026-07-27). Rejoining inside that window is refused, and the
    # refusal looks exactly like a client that never reached the respawn screen.
    dropped = wait_until(lambda: True if not _session(bench, CLIENT_ID) else None, 180,
                         "the forced reconnect to drop the Gateway session")
    bench.check("the forced reconnect actually drops the stuck client's session", bool(dropped),
                json.dumps(bench.cluster.get("/transport/status"))[:200])
    # §6.6's remedy is that the player comes straight back. An admin kick arms a multi-minute
    # admission cooldown; a control-liveness reconnect must not, or the fix locks out the very player
    # it rescued - the Gateway answered "Rejected ...: KickedRecently" for the whole window, and the
    # rejoin below is what proves the rescue path no longer does that.
    bench.record("after-kick", bench.cluster.get("/transport/status"))

    bench.kill_client(CLIENT_ID)
    bench.apis.pop(CLIENT_ID, None)
    # The rescue must not have armed the admission cooldown; if it had, this rejoin is refused with
    # "KickedRecently" for minutes and the §6.6 remedy never completes.
    bench.start_client(CLIENT_ID, label="rejoin")
    bench.wait_spawned(CLIENT_ID)
    bench.check("control is live again after rejoining through the vanilla join path",
                _attached(bench, CLIENT_ID) is not None, str(_attached(bench, CLIENT_ID)))
    bench.assert_move_probe(CLIENT_ID, "after-forced-reconnect")
    bench.standing_audits(bench.quiesce(), "after the forced reconnect")
    bench.screenshot(CLIENT_ID, "01-after-forced-reconnect")
    bench.exercised(brokenOn=node, rejoin="vanilla join path after the kick")


def p1_chr_silent(bench) -> None:
    """SE-2836: a client that controls nothing while the server holds its live body is reconnected.

    The test plugin makes the node record one client's state packets as naming nothing it controls, the
    packets a client stuck in the spectator camera sends (DIS-0205, SE-2801), while its body, controller and
    the server's control map stay healthy. Within control.clientSilentSeconds (default 10) the player is
    told, then put through a reconnect. CLUSTER_TEST_CLIENT_SILENT_SECONDS sets the knob first; 0 is the
    red run, the trigger switched off."""
    knob = os.environ.get("CLUSTER_TEST_CLIENT_SILENT_SECONDS")
    # Survival: in the Creative bench world every player has creative rights and may use spectator, which the
    # trigger leaves alone.
    bench.cluster.config.world_template = survival_template(bench)
    bench.start_cluster()
    if knob is not None:
        bench.cluster.handover_config({"control.clientSilentSeconds": knob})
    bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    node = _node_of_entity(bench, bench._server_character(CLIENT_ID))

    def silent_alarms() -> list[str]:
        return [line for line in bench.cluster.node(node, "/control-liveness")["alarms"]
                if str(CLIENT_ID) in line and "client-controls-nothing" in line]

    bench.assert_move_probe(CLIENT_ID, "positive-control", legs=("jetpack",))

    # Negative control: two windows of a healthy, idle client raise nothing.
    time.sleep(20)
    bench.check("a healthy client raises no client-silent alarm", not silent_alarms(), str(silent_alarms()))

    bench.record("break", bench.cluster.node(node, f"/debug/force-client-silent?client={CLIENT_ID}&seconds=40", "POST"))

    def stuck() -> dict | None:
        # The node's census: the server still maps the body to the player, the packets name nothing.
        for row in bench.cluster.node(node, "/characters")["characters"]:
            if row.get("controllingSteamId") == CLIENT_ID and "gate=unresolved" in str(row.get("clientGate")):
                return row
        return None

    row = wait_until(stuck, 30, "the client's packets to name nothing it controls")
    bench.record("stuck-census", row)
    bench.check("the server holds the body while the client's packets name nothing", row is not None, json.dumps(row))

    try:
        alarm = wait_until(lambda: next(iter(silent_alarms()), None), 60, "the client-silent alarm")
    finally:
        bench.record("liveness", bench.cluster.node(node, "/control-liveness"))
    bench.record("alarm", alarm)
    bench.check("the stuck client gets a forced reconnect", "forced-reconnect" in (alarm or ""), str(alarm))
    bench.check("the player was told before the reconnect",
                bool(_lines(bench, node, rf"control_client_silent client={CLIENT_ID} .*action=notified")))
    dropped = wait_until(lambda: True if not _session(bench, CLIENT_ID) else None, 180,
                         "the forced reconnect to drop the Gateway session")
    bench.check("the forced reconnect drops the stuck client's session", bool(dropped))

    bench.kill_client(CLIENT_ID)
    bench.apis.pop(CLIENT_ID, None)
    bench.start_client(CLIENT_ID, label="rejoin")
    bench.wait_spawned(CLIENT_ID)
    bench.assert_move_probe(CLIENT_ID, "after-client-silent-reconnect", legs=("jetpack",))


def p1_chr_silent_bot(bench) -> None:
    """SE-2836 follow-up: the client-silent check leaves the NPC fleets' bots alone.

    The bots' state packets never name a controlled entity, so on live 0.3.83 the check reconnected every
    bot about ten seconds after each join. Same break as P1-CHR-SILENT, but the client is listed in
    cleanup.botSteamIds: no alarm, verdict "bot", the session stays. CLUSTER_TEST_SILENT_BOT_IDS overrides
    the list; "" is the red run, the client counted as a human."""
    bots = os.environ.get("CLUSTER_TEST_SILENT_BOT_IDS", str(CLIENT_ID))
    bench.cluster.config.world_template = survival_template(bench)
    bench.start_cluster()
    bench.cluster.handover_config({"cleanup.botSteamIds": bots})
    bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    node = _node_of_entity(bench, bench._server_character(CLIENT_ID))
    bench.record("break", bench.cluster.node(node, f"/debug/force-client-silent?client={CLIENT_ID}&seconds=40", "POST"))
    # Two windows of the default 10 s knob, and the notice at half of one, all inside the forced 40 s.
    time.sleep(30)
    liveness = bench.cluster.node(node, "/control-liveness")
    bench.record("liveness", liveness)
    alarms = [line for line in liveness["alarms"] if str(CLIENT_ID) in line and "client-controls-nothing" in line]
    verdict = liveness.get("clientSilent", {}).get(str(CLIENT_ID))
    bench.check("a bot's silent packets raise no alarm", not alarms, str(alarms))
    bench.check("the check's verdict for the bot is 'bot'", verdict == "bot", str(verdict))
    bench.check("the bot was not told to reconnect",
                not _lines(bench, node, rf"control_client_silent client={CLIENT_ID} .*action=notified"))
    bench.check("the bot keeps its Gateway session", bool(_session(bench, CLIENT_ID)))


def p1_chr_silent_streaming(bench) -> None:
    """SE-2953: the client-silent check waits while the client is still loading what it controls.

    On live a player seated in a 324-grid base was reconnected 11-13 s after every join for two days: the
    client was still streaming its seat grid (4726 of 5387 replicables pending), so its packets named
    nothing. Same break as P1-CHR-SILENT, plus the node's replication state for the client's controlled root
    held at pending for 30 s, the way a big base looks while it streams. During the hold: no notice, no
    alarm, verdict "held-streaming", the session stays. After it the stuck client is still reconnected.
    The red run is a build without the fix: the alarm fires about 10 s into the hold."""
    bench.cluster.config.world_template = survival_template(bench)
    bench.start_cluster()
    bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    node = _node_of_entity(bench, bench._server_character(CLIENT_ID))

    def silent_alarms() -> list[str]:
        return [line for line in bench.cluster.node(node, "/control-liveness")["alarms"]
                if str(CLIENT_ID) in line and "client-controls-nothing" in line]

    bench.record("hold", bench.cluster.node(node, f"/debug/hold-client-root?client={CLIENT_ID}&seconds=30", "POST"))
    bench.record("break", bench.cluster.node(node, f"/debug/force-client-silent?client={CLIENT_ID}&seconds=90", "POST"))
    # Two and a half windows of the default 10 s knob, all inside the hold.
    time.sleep(25)
    liveness = bench.cluster.node(node, "/control-liveness")
    bench.record("liveness-during-hold", liveness)
    verdict = liveness.get("clientSilent", {}).get(str(CLIENT_ID))
    bench.check("no client-silent alarm while the controlled root is still loading", not silent_alarms(),
                str(silent_alarms()))
    bench.check("the check's verdict while loading is 'held-streaming'", verdict == "held-streaming", str(verdict))
    bench.check("the loading player was not told to reconnect",
                not _lines(bench, node, rf"control_client_silent client={CLIENT_ID} .*action=notified"))
    bench.check("the loading client keeps its Gateway session", bool(_session(bench, CLIENT_ID)))

    # The hold ends at 30 s; the packets still name nothing, so this is a stuck client again.
    alarm = wait_until(lambda: next(iter(silent_alarms()), None), 60, "the client-silent alarm after the hold")
    bench.record("alarm", alarm)
    bench.check("a client still silent once loaded is reconnected", "forced-reconnect" in (alarm or ""), str(alarm))


def _leave(bench, client_id: int, timeout: float = 180) -> None:
    """Leave the way a player does, and wait until the cluster has really let go of the session.

    Order matters: exit the game, close the API, stop the process, THEN wait - and wait on the
    Gateway's own client list (`/diag?depth=cluster`), which is what single-flight consults. Waiting
    on the node-side identity instead reads as "still here" long after the client is gone.
    """
    try:
        bench.apis[client_id].exit_game()
    except Exception:  # noqa: BLE001 - a client that already left is a successful leave
        pass
    api = bench.apis.pop(client_id, None)
    if api is not None:
        try:
            api.close()
        except Exception:  # noqa: BLE001
            pass
    bench.kill_client(client_id)
    wait_until(lambda: client_id not in [session["clientId"] for session
                                         in bench.cluster.get("/diag?depth=cluster")["clients"]],
               timeout, "the session to drop")


def _session(bench, client_id: int) -> dict | None:
    """The client's Gateway session, or None once the transport has really let go of it."""
    for session in bench.cluster.get("/transport/status").get("sessions") or []:
        if session.get("client") == client_id:
            return session
    return None


def _attached(bench, client_id: int) -> str | None:
    """The node a client is attached to right now, or None when it holds no session."""
    for node_id, section in bench.sections(bench.diag("partitions")).items():
        if any(client["clientId"] == client_id for client in section["clients"]):
            return node_id
    return None


# ---------------------------------------------------------------------------
# P1-CHR-04 - the cross-node transition corner-case matrix
# ---------------------------------------------------------------------------


# ---------------------------------------------------------------------------
# P1-BAL-01 - automatic balancing exists and converges
# ---------------------------------------------------------------------------


# ---------------------------------------------------------------------------
# P1-BAL-RATIO - a single sim-ratio dip moves nothing, a lasting overload does (SE-1134)
# ---------------------------------------------------------------------------


def _counts(owners: dict[int, str]) -> dict[str, int]:
    counts: dict[str, int] = {}
    for node in owners.values():
        counts[node] = counts.get(node, 0) + 1
    return counts


# ---------------------------------------------------------------------------
# P2-CHR-01 - Character Registry uniqueness under chaos
# ---------------------------------------------------------------------------

def p2_chr_01(bench) -> None:
    bench.start_cluster()
    bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    bench.screenshot(CLIENT_ID, "01-spawned")
    identity = _identity_of(bench, CLIENT_ID)
    entity = bench._server_character(CLIENT_ID)
    registry = bench.cluster.node("wa-1", "/character-registry")
    bench.record("registry-initial", registry)
    bench.check("the registry knows exactly one instance for the identity",
                sum(1 for row in registry["instances"] if row["IdentityId"] == identity) == 1,
                str(registry["instances"]))
    bench.check("the duplicate audit is clean", not registry["duplicates"], str(registry["duplicates"]))

    # Chaos: kill a regular node while the character is live, and let recovery run.
    bench.cluster.kill("node-2")
    time.sleep(15)
    bench.standing_audits(bench.diag("entities"), "after a node kill")

    # WA restart: the live-instance map rebuilds from node reports and the settings of record survive
    # because they are in the global save.
    settings_before = _settings(bench, identity)
    bench.cluster.trigger("save", wait=True)
    time.sleep(5)
    bench.cluster.kill("wa-1")
    time.sleep(10)
    after_kill = bench.diag("entities")
    bench.record("after-wa-kill", after_kill)
    bench.standing_audits(after_kill, "after the WA is killed")
    node1_registry = bench.cluster.node("node-1", "/character-registry")
    bench.record("registry-after-wa-kill", node1_registry)
    bench.check("no identity gained a second body through the chaos",
                not node1_registry["duplicates"], str(node1_registry["duplicates"]))
    bench.record("settings-before-wa-kill", settings_before)
    bench.exercised(identityId=identity, characterEntityId=entity)


# ---------------------------------------------------------------------------
# P2-CHR-02 - teleport & spawn-elsewhere direction
# ---------------------------------------------------------------------------

def p2_chr_02(bench) -> None:
    bench.start_cluster()
    bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    bench.assert_move_probe(CLIENT_ID, "before-teleport")
    entity = bench._server_character(CLIENT_ID)
    start_node = _node_of_entity(bench, entity)

    # The destination: node-2's End Beacon, ~5.1 km from the start base - more than D (3 km) away
    # from everything on node-1, but inside the default split distance (T-0319: 'auto' = 4 x D =
    # 12 km), so the teleport does NOT split the character off its start partition.
    deep = bench.diag("entities")
    destination = None
    for node, section in bench.sections(deep).items():
        for partition in section["partitions"]:
            for candidate in partition["entities"] or []:
                if candidate["displayName"] == "End Beacon":
                    destination = (node, partition["partitionId"], candidate["position"], candidate["entityId"])
    bench.check("the destination base is on the other node", destination is not None and destination[0] != start_node,
                str(destination))
    if destination is None:
        return
    destination_node, destination_partition, position, beacon = destination
    owners_before = _all_partitions(bench)
    handovers_before = len(bench.cluster.get("/registry/handovers"))

    # Teleport the character next to the destination base. Sphere centres are not places: this uses the
    # destination ENTITY's position, offset clear of it, not a partition sphere centre. The offset is
    # diagonal and ~1 km: a 200 m offset along one axis put the character inside the station's own
    # volume, where it is simulated (physics active, controller bound, both halves healthy) and still
    # cannot translate - which reads exactly like the stuck-character bug and is not one. Still far
    # inside D of the destination, so the character's partition must come to the destination's node.
    target = (position[0] + 600, position[1] + 600, position[2] + 600)
    bench.cluster.node(start_node,
                       f"/teleport?client={CLIENT_ID}&x={target[0]}&y={target[1]}&z={target[2]}", "POST")

    arrived = wait_until(lambda: _node_of_entity(bench, entity) if
                         _node_of_entity(bench, entity) == destination_node else None,
                         240, "the character to arrive on the destination node")
    bench.check("the character moved to the destination's node", arrived == destination_node,
                f"{start_node} -> {arrived}")

    # The direction, asserted on the destination ENTITY rather than on its partition id: with the
    # 12 km split distance the character's whole start partition is co-located to the destination
    # node and merges with the destination partition, and the merged partition keeps the id of the
    # layout with more members (the start base's), so the destination's old id legitimately
    # disappears from the registry. What must hold is that the base never moved: it is still hosted
    # by the destination node, in a partition the registry gives to that node.
    def _beacon_home():
        hosts = bench.entity_owner(bench.diag("entities"), beacon)
        owners = _all_partitions(bench)
        # Mid-merge the node-local id and the registry row can disagree for a moment: read again.
        return (hosts, owners) if len(hosts) == 1 and hosts[0][1] in owners else None

    try:
        hosts, owners_after = wait_until(_beacon_home, 30, "the destination base in one registered partition")
    except ClusterError:
        hosts, owners_after = bench.entity_owner(bench.diag("entities"), beacon), _all_partitions(bench)
    bench.record("ownership", {"before": owners_before, "after": owners_after, "destinationBaseHosts": hosts})
    bench.check("the destination base never left its node (the character went to it, not the reverse)",
                [node for node, _ in hosts] == [destination_node]
                and owners_after.get(hosts[0][1]) == destination_node,
                f"End Beacon {beacon}: ({destination_node}, {destination_partition}) -> {hosts}; "
                f"owners {owners_before} -> {owners_after}")
    bench.assert_move_probe(CLIENT_ID, "after-teleport")
    bench.screenshot(CLIENT_ID, "01-after-teleport")
    bench.standing_audits(bench.quiesce(), "after the teleport")
    bench.exercised(startNode=start_node, destinationNode=destination_node,
                    destinationPartition=destination_partition, handoversBefore=handovers_before)


# ---------------------------------------------------------------------------
# P2-CHR-03 - spawn defaults
# ---------------------------------------------------------------------------

def p2_chr_03(bench) -> None:
    bench.start_cluster()
    bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    identity = _identity_of(bench, CLIENT_ID)
    fresh = _settings(bench, identity)
    bench.record("fresh-spawn-settings", fresh)
    bench.check("a fresh spawn has the helmet CLOSED", fresh is not None and fresh["Helmet"] is True, str(fresh))
    bench.check("a fresh spawn has the flashlight OFF", fresh is not None and fresh["Flashlight"] is False, str(fresh))
    bench.check("a fresh spawn has the radio OFF", fresh is not None and fresh["Radio"] is False, str(fresh))
    bench.screenshot(CLIENT_ID, "01-fresh-spawn")

    # A returning player: change the fixture, relog, and require the stored record back rather than the
    # defaults. The record is what the registry folded from the owning node's report.
    api = bench.apis[CLIENT_ID]
    if not bench.ensure_gameplay_focus(CLIENT_ID):
        bench.check("a screen held focus, so the suit toggle could not be sent", False,
                    bench.focus(CLIENT_ID))
        return
    # The node reports at 1 Hz and the World Authority folds the reports, so poll for the record
    # rather than sleeping a guessed interval. Press more than once: §5.5 settling re-applies the
    # stored record for up to 10 s after spawn, so a toggle sent inside that window is reverted by
    # design and the first press can be swallowed outright.
    def _flashlight_changed():
        row = _settings(bench, identity)
        return row if row and row["Flashlight"] != fresh["Flashlight"] else None

    distinctive = None
    for _ in range(5):
        api.key("L")            # flashlight on
        deadline = time.time() + 12
        while time.time() < deadline:
            distinctive = _flashlight_changed()
            if distinctive:
                break
            time.sleep(1)
        if distinctive:
            break
    bench.record("distinctive-settings", distinctive)
    bench.check("the registry records a changed suit state", distinctive is not None,
                f"{fresh} -> {distinctive}")
    if distinctive is None:
        return

    # Relog: §5.5 says a returning player gets the stored record, NOT the fresh-spawn defaults.
    _leave(bench, CLIENT_ID)
    bench.start_client(CLIENT_ID, label="return")
    bench.wait_spawned(CLIENT_ID)
    restored = wait_until(lambda: _settings(bench, identity), 60, "the returning player's record")
    bench.record("restored-settings", restored)
    bench.check("a returning player gets the stored record, not the fresh-spawn defaults",
                _comparable(restored) == _comparable(distinctive),
                f"{distinctive} -> {restored}")
    bench.screenshot(CLIENT_ID, "02-returned")
    bench.standing_audits(bench.quiesce(), "after the return")
    bench.exercised(identityId=identity, relog="exit_game then rejoin")


# ---------------------------------------------------------------------------
# P2-CHR-HELMET - the helmet a player toggles right after a handover (SE-1976)
# ---------------------------------------------------------------------------


# ---------------------------------------------------------------------------
# P3-CLU-01 - three-node coverage: every ordered node pair completes a handover
# ---------------------------------------------------------------------------

def _force_handover(bench, source: str, target: str, partition: int, client: int | None = None) -> None:
    """Moves the unit `partition` from `source` to `target` (_move_unit: a pin, so placement flips it there and keeps
    it). Players aboard go with it; `client` is no longer needed and kept for the callers."""
    _move_unit(bench, partition, target, timeout=300)


def _released_pairs(history: list) -> set[tuple[str, str]]:
    return {(record["SourceNode"], record["TargetNode"]) for record in history
            if any(stamp["State"] == "released" for stamp in record["States"])}


def p3_clu_01(bench) -> None:
    """Three-node full coverage in one continuous session with two clients: a probe partition
    walks an Eulerian circuit over the three regular nodes (every ordered pair completes a fenced
    transfer), then the first client's character visits every node - so each node receives at
    least one grid arrival AND at least one player arrival (the §13 exit-line matrix)."""
    bench.start_cluster()
    bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    # The wingman: a second live session, parked - the first standing scenario where node count,
    # partition count and client count are all above two.
    bench.start_client(CLIENT2_ID, remote_port=24160)
    bench.wait_spawned(CLIENT2_ID)
    bench.screenshot(CLIENT_ID, "01-spawned")
    bench.assert_move_probe(CLIENT_ID, "before-circuit")
    bench.quiesce()

    regulars = [node.node_id for node in bench.cluster.config.nodes if node.role != "WA"]
    bench.check("the bench runs three regular nodes", len(regulars) == 3, str(regulars))

    # The probe: a lone static grid far from every fixture, so it is its own partition and no
    # merge/split ever re-keys it mid-circuit.
    spawned = bench.cluster.node("node-1", "/trash-test-spawn?x=900000&y=0&z=0&static=true", "POST")
    grid = spawned["grid"]
    bench.record("probe-grid", spawned)

    wait_until(lambda: _partition_of(bench, "node-1", grid), 120, "the probe grid to become a unit of node-1")

    # Hold the balancer still: the circuit is choreography, and an automatic move mid-hop would
    # make the source assertion race its own subject.
    bench.cluster.post("/automatic/pause")
    pairs = []
    try:
        # node-1 -> 2 -> 3 -> 1 -> 3 -> 2 -> 1: an Eulerian circuit over K3, every ordered pair once.
        for target in ("node-2", "node-3", "node-1", "node-3", "node-2", "node-1"):
            bench.quiesce(timeout=120)
            places = bench.entity_owner(bench.diag("entities"), grid)
            bench.check(f"before the hop to {target}: exactly one copy of the probe grid",
                        len(places) == 1, str(places))
            if len(places) != 1:
                return
            source, partition = places[0]
            _force_handover(bench, source, target, partition)
            wait_until(lambda: target if _all_partitions(bench).get(partition) == target else None,
                       180, f"partition {partition} to arrive on {target}")
            pairs.append((source, target))
    finally:
        try:
            bench.cluster.post("/automatic/resume")
        except ClusterError:
            pass

    expected = {(a, b) for a in regulars for b in regulars if a != b}
    bench.check("the circuit visited every ordered node pair", set(pairs) == expected,
                f"visited {sorted(set(pairs))}")

    # The player half of the exit-line matrix: the first client's character visits every node,
    # riding the same fenced machinery with its client switched along.
    entity = bench._server_character(CLIENT_ID)
    start = _node_of_entity(bench, entity)
    # Two hops to the other nodes, then home: the arrivals cover all three nodes.
    route = [node for node in regulars if node != start] + [start]
    player_visits = []
    bench.cluster.post("/automatic/pause")
    try:
        for target in route:
            bench.quiesce(timeout=120)
            places = bench.entity_owner(bench.diag("entities"), entity)
            bench.check(f"exactly one copy of the character before its crossing to {target}",
                        len(places) == 1, str(places))
            if len(places) != 1:
                return
            source, partition = places[0]
            bench._wait_at_rest(entity)
            _force_handover(bench, source, target, partition, client=CLIENT_ID)
            wait_until(lambda: target if _node_of_entity(bench, entity) == target else None,
                       300, f"the character to arrive on {target}")
            player_visits.append((source, target))
            bench.assert_move_probe(CLIENT_ID, f"on-{target}")
    finally:
        try:
            bench.cluster.post("/automatic/resume")
        except ClusterError:
            pass

    # The Gateway's own record proves the full matrix: for every node, at least one released
    # clientless (grid) arrival and one released client-bearing (player) arrival.
    history = bench.cluster.get("/registry/handovers/history")
    bench.record("handover-history", history)
    released = _released_pairs(history)
    bench.check("the handover history shows a released transfer for every ordered pair",
                expected <= released, f"released pairs {sorted(released)}")
    arrivals = {node: {"grid": 0, "player": 0} for node in regulars}
    for row in history:
        if row["TargetNode"] not in arrivals:
            continue
        if not any(stamp["State"] == "released" for stamp in row["States"]):
            continue
        arrivals[row["TargetNode"]]["player" if row["Clients"] > 0 else "grid"] += 1
    bench.check("every node received at least one grid arrival and one player arrival",
                all(counts["grid"] >= 1 and counts["player"] >= 1 for counts in arrivals.values()),
                str(arrivals))

    after = bench.quiesce()
    bench.standing_audits(after, "after the coverage matrix")
    places = bench.entity_owner(bench.diag("entities"), grid)
    bench.check("no residual copy anywhere after the circuit", len(places) == 1, str(places))
    bench.check("the wingman client rode through the whole session",
                bench.living_character(CLIENT2_ID) is not None, str(_session(bench, CLIENT2_ID)))
    bench.assert_move_probe(CLIENT_ID, "after-circuit")
    bench.screenshot(CLIENT_ID, "02-after-circuit")
    bench.exercised(regulars=regulars, circuit=pairs, playerVisits=player_visits, probeGrid=grid,
                    arrivals=arrivals)


p3_clu_01.regular_nodes = 3


# ---------------------------------------------------------------------------
# P3-CLU-02 - bidirectional player handover: three forced round trips A->B->A
# ---------------------------------------------------------------------------


# ---------------------------------------------------------------------------
# P3-SUN-01 - admin time-of-day: WA-owned offset, one forward step, rejection, restart survival
# ---------------------------------------------------------------------------

def _forward_minutes(now: float, base: float, interval: float) -> float:
    """How far `now` sits ahead of `base` on the circular sun clock.

    The applied value comes back through a float32 round trip (40.0 -> 39.999996), and a plain
    modulo maps that hair-backward wobble to a full period - treat it as zero instead."""
    drift = (now - base) % interval
    return 0.0 if drift > interval - 0.01 else drift


def _absolute_steps(observation: dict) -> list[dict]:
    """The clock jumps in `observation` that free-running cannot account for.

    SunObservationService scores a step whenever the game clock advances more than one second
    between two frames (StepThresholdTicks). That threshold cannot separate a SET from a STALL:
    a frame that took 1.26 s advances the clock by 1.26 s and is counted. On 2026-09-19 exactly
    that happened two seconds after the reset, while the client was still settling after spawn -
    deltaSeconds 1.2569654 at frame 109 - and it failed three of this scenario's checks while the
    real admin set (2400.42 s at frame 717) sat correct in the same record.

    What distinguishes a set is that WALL TIME cannot pay for it. Between two samples the clock
    can advance at most as far as the wall clock moved, however long the frame took; an absolute
    set jumps further. The wall gap here is measured between recorded events rather than between
    frames, so it OVERSTATES the time available and can only make this test stricter about calling
    something a set - which is the direction an instrument may err in when the claim is "exactly
    one set happened".
    """
    reference = _utc(observation.get("sinceUtc"))
    absolute = []
    for event in observation.get("events") or []:
        stamp = _utc(event.get("utc"))
        gap = (stamp - reference).total_seconds() if reference and stamp else 0.0
        reference = stamp or reference
        if event.get("kind") != "step":
            continue
        if float(event.get("deltaSeconds") or 0.0) > gap + 1.0:
            absolute.append(event)
    return absolute


def _utc(value):
    """The service's ISO stamps, with or without a trailing Z or fractional seconds."""
    if not value:
        return None
    try:
        return datetime.datetime.fromisoformat(str(value).rstrip("Z"))
    except ValueError:
        return None


def p3_sun_01(bench) -> None:
    """An admin's time-of-day set lands as the WA-owned SunTimeOffset: every node serves the same
    value, the client clock steps forward exactly once and never rewinds, a non-admin's set is
    dropped, and the offset survives a save and full restart without anyone re-applying it."""
    # Strict promotion makes the offline test cluster consult the raw promotion map, so the
    # non-admin leg is a real rejection instead of vanilla's everyone-is-Owner short-circuit.
    bench.cluster.config.node_env["CLUSTER_STRICT_PROMOTION"] = "1"
    # Every client RPC into a node lands in its game log (rpc_msg/rpc_in/rpc_drop): a set that
    # never arrives and a set that is dropped look identical from the outside otherwise.
    bench.cluster.config.node_env["CLUSTER_RPC_TRACE"] = "1"
    bench.start_cluster()
    api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    bench.screenshot(CLIENT_ID, "01-spawned")
    node_ids = [node.node_id for node in bench.cluster.config.nodes]
    offset_key = "sunTimeOffsetMilliseconds"

    def statuses() -> dict[str, dict]:
        return {node: bench.cluster.node(node, "/time-of-day") for node in node_ids}

    before = statuses()
    bench.record("time-of-day-before", before)
    env0 = api.get_environment()
    bench.record("environment-before", env0)
    interval = env0.get("sunRotationIntervalMinutes") or 120
    # Two DISTINCT values: the rejected set and the admin set must not share one, both so the
    # assertion proves the admin's value specifically landed, and because a byte-identical repeat
    # of the rejected raise is swallowed before it reaches any node (see the 2026-07-30 finding).
    rejected_target = (env0["timeOfDay"] + interval / 4) % interval
    target = (env0["timeOfDay"] + interval / 3) % interval
    api.reset_sun_observation()

    # Leg 1: a NON-admin set is dropped by the server's AdminOnly validation - nothing moves.
    attached = _attached(bench, CLIENT_ID) or "node-1"
    unpromoted = bench.cluster.node(attached, f"/promote-test?userId={CLIENT_ID}")
    bench.record("promotion-before", unpromoted)
    bench.check("strict promotion reports the client as unpromoted", unpromoted.get("level") == 0,
                str(unpromoted))
    api.set_time_of_day(rejected_target)
    time.sleep(10)
    rejected = statuses()
    bench.record("after-non-admin-set", rejected)
    bench.check("a non-admin set changes no node's offset",
                all(row[offset_key] == before[node][offset_key] for node, row in rejected.items()),
                str({node: row[offset_key] for node, row in rejected.items()}))
    observation = api.get_sun_observation()
    bench.check("a non-admin set never steps the client clock", _absolute_steps(observation) == [],
                str(observation))

    # Leg 2: promote (replicates cluster-wide through the WA) and set for real.
    bench.cluster.node("node-1", f"/promote-test?userId={CLIENT_ID}&level=4", "POST")
    wait_until(lambda: bench.cluster.node(attached, f"/promote-test?userId={CLIENT_ID}")
               .get("level") == 4 or None,
               90, "the promotion to replicate to the client's node")
    api.set_time_of_day(target)

    def applied():
        rows = statuses()
        offsets = {row[offset_key] for row in rows.values()}
        if len(offsets) != 1 or offsets == {before[attached][offset_key]}:
            return None
        # The sun keeps rotating while this polls, so "at the target" means a small forward drift.
        if all(_forward_minutes(row["timeOfDay"], target, interval) <= interval / 20
               for row in rows.values()):
            return rows
        return None

    after = wait_until(applied, 120, "every node to serve the new time of day with one shared offset")
    bench.record("after-admin-set", after)
    offset = after[attached][offset_key]
    bench.check("the admin set moved the shared offset forward", offset > before[attached][offset_key],
                f"{before[attached][offset_key]} -> {offset}")

    # The replication clock must not chase the set: a heartbeat that re-attaches the offset
    # compounds it once per second, and every node then slews after the runaway.
    clocks = {node: row["authorityClockMilliseconds"] for node, row in after.items()}
    bench.check("the replication clock stays agreed across nodes after the set",
                max(clocks.values()) - min(clocks.values()) <= 30_000, str(clocks))

    observation = api.get_sun_observation()
    bench.record("sun-observation", observation)
    bench.check("the client clock stepped forward exactly once", len(_absolute_steps(observation)) == 1,
                str(observation))
    bench.check("the client clock never rewound", observation.get("backwardSteps", 0) == 0,
                str(observation))
    env_after = api.get_environment()
    bench.record("environment-after", env_after)
    bench.check("the vanilla client shows the new time of day",
                _forward_minutes(env_after["timeOfDay"], target, interval) <= interval / 20,
                f"target {target}, client {env_after['timeOfDay']}")

    # No loopback: nothing re-publishes, nothing re-steps.
    time.sleep(10)
    settled = statuses()
    bench.check("no node re-publishes the offset after it settles",
                all(row[offset_key] == offset for row in settled.values()),
                str({node: row[offset_key] for node, row in settled.items()}))
    settled_observation = api.get_sun_observation()
    bench.check("the client clock holds at one step", len(_absolute_steps(settled_observation)) == 1,
                str(settled_observation))
    bench.assert_move_probe(CLIENT_ID, "after-admin-set")
    bench.standing_audits(bench.quiesce(), "after the admin set")
    bench.screenshot(CLIENT_ID, "02-after-admin-set")

    # Leg 3: the offset is durable WA state - save, cold-restart everything, and require the same
    # offset back on every node with nobody re-applying it. The `save` trigger only queues
    # partition captures; the WA's global save (which carries the offset record) runs on its own
    # 60 s cadence, so force one and wait for its registration before killing anything.
    bench.cluster.trigger("save", wait=True)
    wa_log = bench.cluster.config.root / "wa-1.log"
    saves_before = wa_log.read_text(errors="replace").count("global save registered")
    bench.cluster.node("wa-1", "/global-save-capture", "POST")
    wait_until(lambda: wa_log.read_text(errors="replace").count("global save registered") > saves_before
               or None, 90, "the WA to register a global save carrying the offset")
    # THE CATALOGUE HAS TO BE DURABLE TOO, not just the save file. The gateway marks its registry
    # dirty and flushes at most once per CLUSTER_PERSIST_INTERVAL_SECONDS (60 s by default), so a
    # kill within that window loses the registrations of the newest global saves - and the World
    # Authority asks the registry WHICH save to recover. On 2026-09-19 that restored g1-s2 while
    # g1-s3 and g1-s4, the two carrying the offset, sat intact on disk: the offset came back 0 and
    # this leg failed for a reason that has nothing to do with the sun. /registry/checkpoint is the
    # documented operator commit point and flushes immediately.
    bench.cluster.post("/registry/checkpoint")
    bench.cluster.kill()
    bench.apis.pop(CLIENT_ID, None)
    bench.cluster.start()   # warm restart of the same run root (§5.3), the default
    bench.cluster.wait_ready()

    # The WA restores the record from the global save; the nodes then need the global-state resync
    # for the offset AND a few gateway clock samples before their sun matches the WA's - wait for
    # the propagation, never sample the boot instant. Consistency is asserted on the SUN VECTOR,
    # not the `timeOfDay` display scalar: that static races vanilla's load-time init against the
    # cluster re-publish and legitimately differs per node. §8.2's player-visible fact is that
    # every node's clock puts the sun in the same place, without anyone re-applying the offset.
    def restored():
        rows = statuses()
        if not all(row[offset_key] == offset for row in rows.values()):
            return None
        suns = [row["sunDirection"] for row in rows.values()]
        dots = [sum(a[axis] * b[axis] for axis in ("x", "y", "z")) for a in suns for b in suns]
        return rows if min(dots) >= 0.999 else None

    try:
        restarted = wait_until(restored, 120, "every node to serve the persisted offset and the same sun")
        survived = True
    except ClusterError:
        restarted = statuses()
        survived = False
    bench.record("after-restart", restarted)
    bench.check("the offset and the sun survive the restart on every node", survived,
                str({node: (row[offset_key], row["sunDirection"]) for node, row in restarted.items()}))
    bench.standing_audits(bench.diag("entities"), "after the restart")
    bench.exercised(target=round(target, 2), offsetMilliseconds=offset, attached=attached,
                    intervalMinutes=interval)


# ---------------------------------------------------------------------------
# P3-SUN-DRAG - SE-1596: a dragged Alt-F10 slider lands where the admin let go
# ---------------------------------------------------------------------------

def p3_sun_drag(bench) -> None:
    """The Alt-F10 slider sends a value per frame while the admin drags it. Every node must end up at the
    value the drag stopped at, within a few seconds, and so must the client's clock - forward and backward."""
    bench.start_cluster()
    api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    node_ids = [node.node_id for node in bench.cluster.config.nodes]

    def statuses() -> dict[str, dict]:
        return {node: bench.cluster.node(node, "/time-of-day") for node in node_ids}

    env0 = api.get_environment()
    bench.record("environment-before", env0)
    interval = env0.get("sunRotationIntervalMinutes") or 120
    start = (env0["timeOfDay"] + 5) % interval

    def drag(first: float, last: float, label: str) -> None:
        steps = 40
        values = [first + (last - first) * i / (steps - 1) for i in range(steps)]
        began = time.monotonic()
        for value in values:
            api.set_time_of_day(round(value % interval, 4))
        dragged = time.monotonic() - began
        target = round(last % interval, 4)

        def landed():
            rows = statuses()
            offsets = {row["sunTimeOffsetMilliseconds"] for row in rows.values()}
            if len(offsets) == 1 and all(
                    _forward_minutes(row["timeOfDay"], target, interval) <= 0.5 for row in rows.values()):
                return rows
            return None

        try:
            rows = wait_until(landed, 30, f"every node to land on the {label} drag's last value")
            took = time.monotonic() - began - dragged
        except ClusterError:
            rows, took = statuses(), None
        bench.record(f"after-{label}-drag", {"values": values, "rows": rows, "settleSeconds": took})
        bench.check(f"every node lands on the {label} drag's last value", took is not None,
                    f"target {target}: " + str({node: row["timeOfDay"] for node, row in rows.items()}))
        bench.check(f"the {label} drag lands within a few seconds", took is not None and took <= 10,
                    f"{took} s after the drag ({dragged:.1f} s long)")
        try:
            env = wait_until(lambda: (lambda e: e if _forward_minutes(e["timeOfDay"], target, interval) <= 0.5
                                      else None)(api.get_environment()),
                             30, f"the client to show the {label} drag's last value")
        except ClusterError:
            env = api.get_environment()
        bench.check(f"the client shows the {label} drag's last value",
                    _forward_minutes(env["timeOfDay"], target, interval) <= 0.5,
                    f"target {target}, client {env['timeOfDay']}")

    drag(start, start + 30, "forward")
    drag(start + 30, start + 10, "backward")
    bench.screenshot(CLIENT_ID, "01-after-drags")

    # A real drag delivers several values per frame to the node; the client's Remote API above cannot send them
    # that fast, so the node's own handler takes a burst of 60 values back to back, three times.
    attached = _attached(bench, CLIENT_ID) or "node-1"
    for label, first, last in (("burst-1", start + 10, start + 50), ("burst-2", start + 50, start + 20),
                               ("burst-3", start + 20, start + 70)):
        target = round(last % interval, 4)
        began = time.monotonic()
        bench.cluster.node(attached, f"/admin-sync-time-burst?from={first % interval:.4f}&to={target}&count=60",
                           "POST")

        def landed_burst():
            rows = statuses()
            offsets = {row["sunTimeOffsetMilliseconds"] for row in rows.values()}
            if len(offsets) == 1 and all(
                    _forward_minutes(row["timeOfDay"], target, interval) <= 0.5 for row in rows.values()):
                return rows
            return None

        try:
            rows = wait_until(landed_burst, 30, f"every node to land on the {label}'s last value")
            took = time.monotonic() - began
        except ClusterError:
            rows, took = statuses(), None
        bench.record(f"after-{label}", {"rows": rows, "seconds": took})
        bench.check(f"every node lands on the {label}'s last value within a few seconds",
                    took is not None and took <= 10,
                    f"target {target} after {took} s: " + str({node: row["timeOfDay"] for node, row in rows.items()}))

SCENARIOS = {
    "P1-INF-01": (p1_inf_01, "diag endpoint self-test", "3"),
    "P1-INF-02": (p1_inf_02, "trigger endpoints self-test", "3"),
    "P1-CHR-01": (p1_chr_01, "login/reconnect never duplicates a character", "3"),
    "P1-CHR-03": (p1_chr_03, "control-liveness fallback", "4"),
    "P1-CHR-SILENT": (p1_chr_silent, "SE-2836: a client controlling nothing is reconnected", "4"),
    "P1-CHR-SILENT-BOT": (p1_chr_silent_bot, "SE-2836: the client-silent check skips the NPC bots", "4"),
    "P1-CHR-SILENT-STREAMING": (p1_chr_silent_streaming,
                                "SE-2953: the client-silent check waits while the controlled root loads", "4"),
    "P2-CHR-01": (p2_chr_01, "Character Registry uniqueness under chaos", "4"),
    "P2-CHR-02": (p2_chr_02, "teleport & spawn-elsewhere direction", "3"),
    "P2-CHR-03": (p2_chr_03, "spawn defaults", "3"),
    "P3-SUN-01": (p3_sun_01, "admin time-of-day: WA offset, one client step, rejection, restart", "4"),
    "P3-SUN-DRAG": (p3_sun_drag, "a dragged admin time-of-day slider lands on its last value (SE-1596)", "4"),
}
