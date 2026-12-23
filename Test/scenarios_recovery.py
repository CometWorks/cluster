"""Unit drains, node fencing, and recovery after Gateway and World Authority failures."""

from __future__ import annotations

import json
import os
import re
import subprocess
import sys
import signal
import time
import urllib.error
import urllib.request
from datetime import datetime

from bench import HOST
from cluster import ClusterError, wait_until
from scenarios_core import (
    CLIENT_ID,
    _lines,
    _log_files,
    _owners,
    _move_unit,
)
from scenarios_saves import START_BEACON, capture_units, unit_stamp

RECOVERY_TIMEOUT = 90


def _registry_nodes(bench) -> list[dict]:
    return bench.cluster.get("/registry/nodes")


def _epoch(bench, node_id: str) -> int:
    return next(row["Epoch"] for row in _registry_nodes(bench) if row["Node"] == node_id)


def _wait_exit(bench, node_id: str, timeout: float = RECOVERY_TIMEOUT) -> float:
    """The node process exits by itself; returns when (time.time())."""
    process = bench.cluster.processes.get(node_id)
    if process is None:
        raise ClusterError(f"{node_id} was not started by this bench")
    try:
        process.wait(timeout=timeout)
    except subprocess.TimeoutExpired:
        raise ClusterError(f"{node_id} did not terminate itself within {timeout}s") from None
    return time.time()


def _status(method: str, url: str) -> tuple[int, str]:
    request = urllib.request.Request(url, method=method, data=b"" if method == "POST" else None)
    try:
        with urllib.request.urlopen(request, timeout=40) as response:
            return response.status, response.read().decode(errors="replace")
    except urllib.error.HTTPError as error:
        return error.code, error.read().decode(errors="replace")


def _wait_new_save(bench, unit: int) -> None:
    capture_units(bench, "node-1", [unit], RECOVERY_TIMEOUT)


#: P1-REC-05b's drain deadline: long enough that a drain which ignored it would show well before.
FORCE_AFTER = 30


def _force_closed(bench, source: str, unit: int, epoch: int) -> float:
    """A drain that cannot finish is forced at its deadline, and only then. The source drops every flip announcement,
    so its ship never leaves; until the deadline it must go on simulating the ship. Returns the deadline.
    """
    forced = rf"Node control: {source} .*forced \(drain deadline passed\)"
    taken = rf"final state of unit {unit} taken at epoch"
    bench.cluster.node(source, "/unit-fault?announce=1000000", "POST")
    asked = time.time()
    bench.record(
        "drain-remove",
        bench.cluster.nodes_stop(
            "remove", source, timeout=FORCE_AFTER, reason="P1-REC-05b"
        ),
    )
    deadline = time.time() + FORCE_AFTER
    seen, early = {}, []

    def watch():
        # The Gateway's line is read last: whatever the node did because of it was then seen after it.
        final = bool(_lines(bench, source, taken))
        left = bench.node_units(source).get(unit, {}).get("role") != "sim"
        now = round(time.time() - asked, 1)
        if _lines(bench, "gateway", forced):
            seen.setdefault("forced", now)
        elif final or left:
            early.append(now)
        if final:
            seen.setdefault("final", now)
        return early or len(seen) == 2

    try:
        wait_until(watch, FORCE_AFTER + 60, "the forced drain", interval=0.5)
    finally:
        flips = _lines(bench, source, rf"announcement \d+ of unit {unit} dropped")
        bench.record(
            "drain-forced", {"seen": seen, "early": early, "dropped": len(flips)}
        )
    bench.check(
        "the drain was under way: the ship was granted away and could not flip",
        bool(flips),
    )
    bench.check(
        "the source simulated the ship until the drain was forced",
        not early,
        str(early),
    )
    bench.check(
        "the drain was forced at its deadline, not before",
        FORCE_AFTER <= seen.get("forced", 0) <= FORCE_AFTER + 15,
        str(seen),
    )
    return deadline


def _registry_closed(bench, source: str, unit: int, epoch: int) -> float:
    """The Registry closes the node with no patience at all. Returns the deadline it set."""
    asked = time.time()
    closed = bench.cluster.post(
        f"/registry/nodes/close?node={source}&epoch={epoch}&forceAfterSeconds=0",
        timeout=120,
    )
    bench.record("drain-close", closed)
    deadline = datetime.fromisoformat(
        closed["ForceDrainAt"].replace("Z", "+00:00")
    ).timestamp()
    bench.check(
        "the Registry set the requested deadline",
        asked - 0.1 <= deadline <= time.time() + 0.1,
        str({"asked": asked, "deadline": deadline}),
    )
    return deadline


def _drain(bench, close) -> None:
    """A Closed node with a seated player aboard its ship: the node saves the ship with its final state and ends, the
    receiver loads exactly that save, and the player reconnects once. ``close`` closes the node.
    """
    from rotation_aboard_scenario import setup, owner, row, session, node_at

    _, unit = setup(bench)
    if not unit:
        raise ClusterError("the player has no ship")
    source = owner(bench, unit)
    epoch = _epoch(bench, source)
    capture_units(bench, source, [unit])
    unit_epoch = next(r["Epoch"] for r in _owners(bench) if r["Unit"] == unit)
    connected = session(bench)["connectedAt"]
    before = row(bench)
    stamp = unit_stamp(bench, unit)
    deadline = close(bench, source, unit, epoch)

    def arrived():
        now = owner(bench, unit)
        body = row(bench)
        if (
            now
            and now != source
            and body.get("Node") == now
            and not body.get("Transit")
            and node_at(bench, session(bench).get("backend")) == now
        ):
            return now

    target = wait_until(arrived, 180, "the session and player to follow the ship")
    exited = _wait_exit(bench, source)
    bench.check(
        "the source exited within the recovery budget",
        exited <= deadline + RECOVERY_TIMEOUT,
        str(exited - deadline),
    )
    bench.check(
        "the drained node reached Empty",
        bool(_lines(bench, source, "drain finals registered; node Empty")),
    )
    after = row(bench)
    bench.check(
        "the same player is alive aboard the same ship",
        after.get("Carrier") == unit
        and after.get("Character") == before.get("Character")
        and not after.get("Dead"),
        str(after)[:400],
    )
    # A forced drain closes the ship with its pilot aboard, so the Gateway reconnects the client.
    # A graceful rotation must keep the original session (P1-REC-05a).
    saves = _lines(bench, source, rf"final state of unit {unit} saved ")
    # Every flip a stuck drain gave back raised the ship's epoch, so the final state names the last one.
    taken = _lines(
        bench,
        source,
        rf"final state of unit {unit} taken at epoch \d+, its grids closed",
    )
    last_epoch = (
        int(re.search(r"at epoch (\d+),", taken[-1])[1]) if taken else unit_epoch
    )
    saved_stamp = re.search(r"stamp (\d+)", saves[-1]) if saves else None
    loaded = saved_stamp and _lines(
        bench,
        target,
        rf"unit {unit} simulated here from the auto-save \(stamp {saved_stamp[1]},",
    )
    bench.check(
        "the receiver loaded the drained ship's final save",
        bool(taken and loaded) and last_epoch >= unit_epoch,
        str([taken, saves]),
    )
    disconnects = _lines(bench, "gateway", rf"Client {CLIENT_ID} disconnected")
    reconnects = _lines(bench, "gateway", rf"Force reconnect client {CLIENT_ID}:")
    bench.check(
        "the pilot reconnected exactly once",
        len(disconnects) == len(reconnects) == 1
        and session(bench)["connectedAt"] != connected,
        str(disconnects),
    )
    bench.check(
        "only the receiver simulates the ship",
        bench.entity_owner(bench.quiesce(), unit) == [(target, unit)],
    )
    gateway = bench.cluster.config.gateway_control
    status, body = _status(
        "POST",
        f"http://{gateway}/registry/units/save?unit={unit}&node={source}&epoch={last_epoch}&stamp={stamp}&wall=0&grids=1",
    )
    bench.record("drain-stale-save.txt", f"{status}\n{body}")
    bench.check(
        "a save from the drained epoch is refused with 409 (P1-SEC-05)",
        status == 409,
        f"HTTP {status}",
    )
    capture_units(bench, target, [unit])
    bench.check(
        "the receiver saved the ship under its new epoch",
        unit_stamp(bench, unit) > stamp,
    )
    bench.check(
        "the client is alive after recovery",
        bench.living_character(CLIENT_ID) is not None,
    )
    bench.exercised(source=source, target=target, unit=unit)


def p1_drain_01(bench) -> None:
    _drain(bench, _registry_closed)


def p1_rec_05a(bench) -> None:
    from rotation_aboard_scenario import scenario

    scenario(bench)


p1_rec_05a.node_control = True
p1_rec_05a.spare_nodes = 1


def p1_rec_05b(bench) -> None:
    """An operator removes a node whose drain cannot finish; node control forces it at the drain deadline."""
    _drain(bench, _force_closed)


p1_rec_05b.node_control = True


# P2-WAR-01 - a World Authority recovery that rewinds past a newer save on disk says so
# ---------------------------------------------------------------------------


def _global_saves(bench) -> list[tuple[int, int]]:
    """(generation, sequence) of every global save in wa-1's own directory, oldest first. The
    filenames are UPPERCASE hex, g{generation:X8}-s{sequence:X8}.mps (ClusterControlServer:724)."""
    root = bench.run_root / "wa-1-data" / "cluster" / "saves" / "GLOBAL"
    found = []
    for path in sorted(root.glob("g*-s*.mps")) if root.is_dir() else []:
        match = re.fullmatch(r"g([0-9A-Fa-f]{8})-s([0-9A-Fa-f]{8})", path.stem)
        if match:
            found.append((int(match.group(1), 16), int(match.group(2), 16)))
    return sorted(found)


def _restored_save(bench) -> tuple[int, int] | None:
    """The save the WA actually loaded, from the LAST such line - a warm restart leaves the
    previous start's line in the same log, and reading the first one would answer about the wrong
    boot."""
    lines = _lines(bench, "wa-1", r"global save restored generation=\d+ sequence=\d+")
    if not lines:
        return None
    match = re.search(r"generation=(\d+) sequence=(\d+)", lines[-1])
    return (int(match.group(1)), int(match.group(2)))


def p2_war_01(bench) -> None:
    """T-0194: the recovery point is the CATALOGUE's newest global save, not the disk's, and the
    gateway registry flushes at most once per CLUSTER_PERSIST_INTERVAL_SECONDS. An unclean stop
    inside that window therefore loses the newest registrations while the FILES they name sit
    complete in the World Authority's own directory, and the world comes back rewound.

    The fix does not move the recovery point - a save the registry never acknowledged may belong to
    a fenced generation - it makes the rewind loud. This scenario manufactures the window instead of
    racing it: the interval is set to an hour, so the second global save is registered in the
    gateway's MEMORY and can never reach disk before the kill."""
    record = {}
    previous = os.environ.get("CLUSTER_PERSIST_INTERVAL_SECONDS")
    os.environ["CLUSTER_PERSIST_INTERVAL_SECONDS"] = "3600"
    try:
        bench.start_cluster(nodes=["node-1", "wa-1"])
        wa_log = bench.run_root / "wa-1.log"

        def capture_global():
            before = wa_log.read_text(errors="replace").count("global save registered")
            bench.cluster.node("wa-1", "/global-save-capture", "POST")
            wait_until(lambda: wa_log.read_text(errors="replace").count("global save registered") > before or None,
                       90, "the WA to register a global save")

        # Save 1, then the documented operator commit point: this one the catalogue keeps.
        capture_global()
        bench.cluster.post("/registry/checkpoint")
        catalogued = _global_saves(bench)
        bench.check("the committed global save is on disk", len(catalogued) >= 1, json.dumps(catalogued))

        # Save 2, with NO checkpoint behind it. At a 3600 s interval nothing will flush it, which is
        # what an unclean gateway stop inside the default 60 s window produces - manufactured rather
        # than raced, so the scenario cannot decide a coin toss.
        capture_global()
        on_disk = _global_saves(bench)
        record["onDisk"] = [f"{g}/{s}" for g, s in on_disk]
        bench.check("a newer global save reached disk before the kill", len(on_disk) > len(catalogued),
                    json.dumps(record["onDisk"]))

        bench.cluster.kill()
        bench.cluster.start()
        bench.cluster.wait_ready(nodes=["node-1", "wa-1"])

        restored = _restored_save(bench)
        newest = on_disk[-1]
        record["restored"] = restored and f"{restored[0]}/{restored[1]}"
        # PRECONDITION, NOT THE RESULT. If the catalogue kept the newer save there is no rewind to
        # announce, and a silent pass here would be the scenario deciding it had tested something.
        bench.check("the recovery rewound past the newest save on disk (precondition)",
                    restored is not None and restored < newest,
                    f"restored {record['restored']}, newest on disk {newest[0]}/{newest[1]}")

        warnings = _lines(bench, "wa-1", r"WARNING: global save rewind")
        record["warnings"] = warnings
        bench.check("the rewind is announced exactly once", len(warnings) == 1, json.dumps(warnings))
        line = warnings[-1] if warnings else ""
        bench.check("the warning names the save it restored",
                    f"restored generation={restored[0]} sequence={restored[1]}" in line, line)
        bench.check("the warning names the newer save it did not restore",
                    f"generation={newest[0]} sequence={newest[1]}" in line.split("but this host")[-1], line)
        # The point of reading the file is to separate "the catalogue lost a finished save" from
        # "that write never finished"; this one finished, so it must not be reported as garbage.
        bench.check("the newer save is reported as well-formed", "well-formed, body checksum" in line, line)
        bench.exercised(route="wa-1 global save x2 -> unflushed catalogue -> kill -> warm restart")
    finally:
        if previous is None:
            os.environ.pop("CLUSTER_PERSIST_INTERVAL_SECONDS", None)
        else:
            os.environ["CLUSTER_PERSIST_INTERVAL_SECONDS"] = previous
        bench.record("wa-global-save-rewind", record)


p2_war_01.regular_nodes = 1

def _try(function, default=None):
    try:
        return function()
    except (ClusterError, OSError, ValueError):
        return default


def _save_writers(bench):
    """Pin one unit and track its save stamp alongside the World Authority's global sequence."""
    cluster = bench.cluster
    partition = START_BEACON
    _move_unit(bench, partition, "node-1")

    def newest_global() -> int:
        return max([row["SaveId"]["Sequence"] for row in cluster.get("/registry/global-saves")], default=0)

    def newest_save() -> int:
        return unit_stamp(bench, partition)

    def capture_both(global_only=False) -> None:
        sequences = newest_global(), newest_save()
        # A periodic save in flight answers 409 busy, which is not what this checks.
        wait_until(
            lambda: _try(lambda: cluster.node("wa-1", "/global-save-capture", "POST") or True),
            90,
            "the WA to take a capture",
        )
        if not global_only:
            _wait_new_save(bench, partition)
        wait_until(
            lambda: newest_global() > sequences[0] or None,
            90,
            "the WA to register a global save",
        )
        if global_only:
            return
        wait_until(
            lambda: newest_save() > sequences[1] or None,
            90,
            "node-1 to register a unit save",
        )

    return partition, newest_global, newest_save, capture_both


def _kill_gateway(bench) -> None:
    """SIGKILL the Gateway alone and start it again."""
    cluster = bench.cluster
    pids = cluster._pgrep(f"ClusterRegistry.*{re.escape(str(cluster.config.root))}/gateway-registry")
    bench.check("the Gateway process is found", bool(pids), str(pids))
    for pid in pids:
        os.kill(pid, signal.SIGKILL)
    wait_until(lambda: not cluster._pgrep(f"ClusterRegistry.*{re.escape(str(cluster.config.root))}/gateway-registry")
               or None, 30, "the killed Gateway to exit")
    cluster.start(nodes=[])
    cluster.wait_node_log("gateway", "Gateway listening", timeout=120)
    wait_until(lambda: _try(lambda: cluster.get("/registry/nodes")) or None, 60, "the restarted Registry to answer")


def p2_war_02(bench) -> None:
    """SE-819: a Gateway that dies alone comes back from a store older than the World Authority and the nodes, which
    keep their sequences in memory. The saves they register next jump past the rows the store lost, and those saves
    must land: refused, the World Authority retried its Final once a second for as long as it lived and the stop never
    finished.

    SE-2231: an hour's persist interval no longer opens that window by itself. Since the paid offline wake (#2) every
    World Authority heartbeat whose frame moved commits the accounting clock, and with it every pending row, about once
    a second. So a plain SIGKILL keeps the saves registered before the last heartbeat; the first leg checks that, and
    that the writers' warm registry connections reconnect to the restarted Registry. The second leg makes the loss
    the Registry still allows, a World Authority that proposes no clock sample (stalled), with the test plugin's
    accounting clock hold. A unit save commits registry.db, so only later global saves can be lost.
    """
    record = {}
    previous = os.environ.get("CLUSTER_PERSIST_INTERVAL_SECONDS")
    os.environ["CLUSTER_PERSIST_INTERVAL_SECONDS"] = "3600"
    try:
        bench.start_cluster(nodes=["node-1", "wa-1"])
        cluster = bench.cluster

        def unregistered() -> list[str]:
            return _lines(bench, "node-1", r"auto-save of unit \d+ failed") + _lines(
                bench, "wa-1", r"global save failed; retry=true"
            )

        # SE-2236: a stop with the World Authority out of reach ends in its budget and journals the outbox's commands,
        # which the next start sends again under their operation ids.
        selftest = _try(lambda: cluster.node("node-1", "/self-test?section=wa-outbox-stop")) or {}
        bench.check("node self-test wa-outbox-stop (SE-2236: bounded stop, journal, replay applied once)",
                    selftest.get("ok") is True and selftest.get("ran") == ["wa-outbox-stop"], json.dumps(selftest)[:300])
        # SE-2366: a fenced node's outbox sends and journals nothing more, and drops what this epoch journaled.
        fenced = _try(lambda: cluster.node("node-1", "/self-test?section=wa-outbox-fence")) or {}
        bench.check("node self-test wa-outbox-fence (SE-2366: a fenced node's commands are dropped, not journaled)",
                    fenced.get("ok") is True and fenced.get("ran") == ["wa-outbox-fence"], json.dumps(fenced)[:300])

        # Leg 1: a plain SIGKILL after the next World Authority heartbeat.
        def crash_leg(partition, newest_global, newest_save, capture_both) -> dict:
            capture_both()
            time.sleep(3)
            reached = newest_global(), newest_save()
            _kill_gateway(bench)
            survived = newest_global(), newest_save()
            missed = len(unregistered())
            capture_both()
            return {"reached": reached, "survived": survived, "after": (newest_global(), newest_save()),
                    "unregistered": len(unregistered()) - missed}

        crash = crash_leg(*_save_writers(bench))
        record["crash"] = crash
        bench.check(
            "a SIGKILL keeps the saves registered before the World Authority's last heartbeat",
            crash["survived"] == crash["reached"],
            json.dumps(record),
        )
        bench.check(
            "the writers register their next saves on their reconnected registry connections",
            crash["after"][0] > crash["reached"][0] and crash["after"][1] > crash["reached"][1]
            and crash["unregistered"] == 0,
            json.dumps(record),
        )

        # Leg 2: the restart released the topology the outage held; the leg settles and looks again.
        def held_leg(partition, newest_global, newest_save, capture_both) -> dict:
            cluster.node("wa-1", "/accounting-clock-hold?ms=300000", "POST")
            time.sleep(2)  # a heartbeat already on its way may still carry a sample
            cluster.post("/registry/checkpoint")
            capture_both()
            kept = newest_global(), newest_save()
            capture_both(global_only=True)
            capture_both(global_only=True)
            reached = newest_global(), newest_save()
            _kill_gateway(bench)
            cluster.node("wa-1", "/accounting-clock-hold?ms=0", "POST")
            rewound = newest_global(), newest_save()
            capture_both()
            return {"kept": kept, "reached": reached, "rewound": rewound, "after": (newest_global(), newest_save())}

        held = held_leg(*_save_writers(bench))
        record.update(held)
        reached, rewound, after = held["reached"], held["rewound"], held["after"]
        # PRECONDITION, NOT THE RESULT: without the rewind this would prove nothing.
        bench.check(
            "the restarted Registry lost the uncommitted global saves (precondition)",
            rewound[0] < reached[0],
            json.dumps(record),
        )
        bench.check(
            "the unit save survived even with the accounting clock held",
            rewound[1] == reached[1],
            json.dumps(record),
        )
        bench.check(
            "the World Authority's next save registers past the lost rows", after[0] > reached[0], json.dumps(record)
        )
        bench.check(
            "the node's next save advances the stored stamp",
            after[1] > reached[1],
            json.dumps(record),
        )

        shutdown = cluster.post("/registry/shutdown/graceful?timeoutSeconds=180&forceAfterSeconds=0", timeout=210)
        record["shutdown"] = shutdown
        last = (shutdown or {}).get("LastShutdown") or {}
        bench.check(
            "the stop after the crash ends clean",
            shutdown.get("Phase") == 4 and last.get("Dirty") == [],
            json.dumps(shutdown)[:400],
        )
        bench.check(
            "the stop's global save is a Final past the crash",
            (last.get("GlobalRef") or {}).get("Sequence", 0) > after[0],
            json.dumps(last)[:300],
        )
        refused = _lines(bench, "wa-1", r"Global save registration was fenced") + _lines(
            bench, "node-1", r"save registration fenced"
        )
        bench.check("no save was refused", not refused, "; ".join(refused)[:300])
        bench.exercised(
            route="SIGKILL of the Gateway alone -> restart -> saves; clock samples held -> saves -> SIGKILL -> restart"
            " -> saves past the lost rows and a clean stop"
        )
    finally:
        if previous is None:
            os.environ.pop("CLUSTER_PERSIST_INTERVAL_SECONDS", None)
        else:
            os.environ["CLUSTER_PERSIST_INTERVAL_SECONDS"] = previous
        bench.record("gateway-crash-save-sequence", record)


p2_war_02.regular_nodes = 1

def p2_war_03(bench) -> None:
    """SE-843: a World Authority that cannot get a global save registered keeps retrying that save and captures no
    other. Nothing showed until a stop failed (SE-819). A held registration and a real refusal must both turn into the
    degraded reason and the age, and the refusal must log the Registry's answer. The refusal is manufactured with a
    catalogue row ahead of the writer, the same fence as any sequence the Registry will not take. That row names no
    file, so this scenario ends with the bench's kill rather than a stop."""
    record = {}
    try:
        bench.start_cluster(nodes=["node-1", "wa-1"])
        cluster = bench.cluster
        rows = wait_until(lambda: cluster.get("/registry/global-saves") or None, 180, "the first global save")

        def lifecycle() -> dict:
            return cluster.get("/registry/status")["lifecycle"]

        def stale() -> bool:
            return "globalSaveStale" in (lifecycle().get("DegradedReasons") or [])

        def check_stalled(label: str) -> None:
            state = lifecycle()
            status = cluster.get("/admin/v1/status")["data"]
            record[label] = {
                "age": state.get("GlobalSaveAgeSeconds"),
                "phase": state.get("Phase"),
                "health": status.get("health"),
                "reasonCodes": status.get("reasonCodes"),
            }
            bench.check(f"{label}: the age passed the 5 minutes", state.get("GlobalSaveAgeSeconds", 0) >= 300, str(state))
            bench.check(f"{label}: the phase is Degraded", state.get("Phase") == 2, str(state))
            bench.check(
                f"{label}: the admin status is Unhealthy with the reason code",
                status.get("health") == "Unhealthy" and "globalSaveStale" in status.get("reasonCodes", []),
                json.dumps(record[label]),
            )

        bench.check("a cluster that saves is not stale", not stale(), str(lifecycle()))

        # Saves that do not land for a reason that ends: the reason comes, and goes with the next registration.
        cluster.node("wa-1", "/global-save-register-hold?ms=420000", "POST")
        wait_until(lambda: stale() or None, 400, "globalSaveStale during the hold")
        check_stalled("held")
        cluster.node("wa-1", "/global-save-register-hold?ms=1", "POST")
        wait_until(lambda: not stale() or None, 90, "the next global save to clear globalSaveStale")
        state = lifecycle()
        record["released"] = {"age": state.get("GlobalSaveAgeSeconds"), "phase": state.get("Phase")}
        bench.check(
            "the next save clears it", state.get("Phase") == 1 and state.get("GlobalSaveAgeSeconds", 999) < 90, str(state)
        )

        # A refusal that does not end.
        authority = next(row for row in cluster.get("/registry/nodes") if row["Node"] == "wa-1")
        generation = max(row["SaveId"]["Generation"] for row in rows)
        ahead = 1000000
        cluster.post(
            f"/registry/global-saves?node=wa-1&epoch={authority['Epoch']}&generation={generation}&sequence={ahead}"
            "&kind=Periodic&size=1&checksum=forced&clusterTime=0&location=forced-ahead"
        )
        refused = rf"Global save registration was fenced: .*sequence is fenced; expected {ahead + 1} or later"
        answer = wait_until(lambda: _lines(bench, "wa-1", refused) or None, 90, "the refusal in the World Authority's log")
        record["answer"] = answer[0]
        wait_until(lambda: stale() or None, 330, "globalSaveStale during the refusals")
        check_stalled("refused")
        report = subprocess.run(
            [sys.executable, str(HOST.package / "cli/cluster-status"), "--root", str(bench.run_root)],
            capture_output=True,
            text=True,
            timeout=120,
        ).stdout
        record["clusterStatus"] = [line for line in report.splitlines() if "global save" in line or "degraded" in line]
        bench.check(
            "cluster-status prints the age and the reason",
            "Newest global save:" in report and "!! degraded: globalSaveStale" in report,
            json.dumps(record["clusterStatus"]),
        )
        retries = len(_lines(bench, "wa-1", refused))
        record["retries"] = retries
        bench.check("the World Authority kept retrying", retries >= 60, str(retries))
        bench.exercised(route="held registration -> stale -> released -> clear -> refused registration -> stale")
    finally:
        bench.record("global-save-stale", record)


p2_war_03.regular_nodes = 1


def p2_war_04(bench) -> None:
    """SE-842: a SIGTERM stops the Gateway process, not the cluster. It commits the rows registered since the last
    flush and exits, and the nodes stay up for the respawn, so a recovery rewinds nothing it acknowledged. At an
    hour's interval nothing else flushes those rows, as in P2-WAR-02, where a SIGKILL loses them."""
    record = {}
    previous = os.environ.get("CLUSTER_PERSIST_INTERVAL_SECONDS")
    os.environ["CLUSTER_PERSIST_INTERVAL_SECONDS"] = "3600"
    try:
        bench.start_cluster(nodes=["node-1", "wa-1"])
        cluster = bench.cluster
        partition, newest_global, newest_save, capture_both = _save_writers(bench)

        capture_both()
        cluster.post("/registry/checkpoint")
        capture_both()
        reached = newest_global(), newest_save()
        nodes = {slot: cluster._node_pid(slot) for slot in ("node-1", "wa-1")}
        record.update(reached=reached, nodes=nodes)

        def nodes_stayed() -> bool:
            return {slot: cluster._node_pid(slot) for slot in nodes} == nodes

        # Not the launch wrapper: it reports the Gateway's exit status below.
        gateway = [
            pid
            for pid in cluster._pgrep(f"ClusterRegistry.*{re.escape(str(cluster.config.root))}/gateway-registry")
            if open(f"/proc/{pid}/comm").read().strip() != "bash"
        ]
        bench.check("the Gateway process is found", len(gateway) == 1, str(gateway))
        os.kill(gateway[0], signal.SIGTERM)
        wait_until(lambda: _lines(bench, "gateway", r"exited with 143") or None, 15, "the Gateway to exit on SIGTERM")
        bench.check("the nodes stay up while the Gateway is gone", nodes_stayed(), json.dumps(record))

        cluster.start(nodes=[])
        cluster.wait_node_log("gateway", "Gateway listening", timeout=120)
        status = wait_until(lambda: _try(lambda: cluster.get("/registry/status")) or None, 60, "the Registry to answer")
        record["phase"] = status["lifecycle"]["Phase"]
        # Draining (3) or Down (4) would mean the signal started a cluster shutdown.
        bench.check("the signal started no cluster shutdown", record["phase"] not in (3, 4), json.dumps(record))
        kept = (
            sorted(
                row["SaveId"]["Sequence"]
                for row in cluster.get("/registry/global-saves")
            ),
            newest_save(),
        )
        record["kept"] = kept
        bench.check("the newest global save row survives the SIGTERM", reached[0] in kept[0], json.dumps(record))
        bench.check(
            "the newest unit save stamp survives the SIGTERM",
            reached[1] == kept[1],
            json.dumps(record),
        )

        capture_both()
        record["after"] = newest_global(), newest_save()
        skipped = _lines(bench, "gateway", r"skips the sequence")
        bench.check("the next saves follow the rows without a jump", not skipped, "; ".join(skipped)[:300])
        bench.check("the nodes stayed up through the respawn", nodes_stayed(), json.dumps(record))

        shutdown = cluster.post("/registry/shutdown/graceful?timeoutSeconds=180&forceAfterSeconds=0", timeout=210)
        last = (shutdown or {}).get("LastShutdown") or {}
        bench.check(
            "the stop after the respawn ends clean",
            shutdown.get("Phase") == 4 and last.get("Dirty") == [],
            json.dumps(shutdown)[:400],
        )
        bench.exercised(route="saves past the last flush -> SIGTERM of the Gateway alone -> respawn -> saves and a clean stop")
    finally:
        if previous is None:
            os.environ.pop("CLUSTER_PERSIST_INTERVAL_SECONDS", None)
        else:
            os.environ["CLUSTER_PERSIST_INTERVAL_SECONDS"] = previous
        bench.record("gateway-sigterm-flush", record)


p2_war_04.regular_nodes = 1


def p2_hang_01(bench) -> None:
    """SE-883: a game thread hang on a node that owns nothing ends through the exit watchdog, with no kill from the
    Registry, so the watchdog has to leave the evidence: the stacks name the blocking method, and the exit is as late as
    before. A healthy node that drains to Empty and a planned stop of the rest leave no stacks."""
    bench.start_cluster(nodes=["node-1", "node-2", "node-3", "wa-1"])
    regular = ["node-1", "node-2", "node-3"]
    try:
        section = bench.cluster.node("node-1", "/self-test?section=game-thread-stacks")
    except ClusterError as error:
        section = {"error": str(error)}
    bench.check("node self-test section `game-thread-stacks` passes", section.get("ok") and "game-thread-stacks" in section.get("ran", []), json.dumps(section)[:300])
    # The world's 3 units settled, or a node that looks free can still get one: each has an owner or is offline, as a
    # unit without a player near it is, and none is on its way to a node. For 10 s, since placement decides in passes.
    settled_since = None

    def settled():
        nonlocal settled_since
        rows = _owners(bench)
        if len(rows) < 3 or any(row["Grant"] or not (row["Node"] or row["Offline"]) for row in rows):
            settled_since = None
            return None
        settled_since = settled_since or time.time()
        return rows if time.time() - settled_since >= 10 else None

    units = wait_until(settled, RECOVERY_TIMEOUT, "every unit to be owned or offline")
    owners = {row["Node"] for row in units if row["Node"]}
    free = [node for node in regular if node not in owners]
    if not free:
        raise ClusterError(f"no node without a unit: {sorted(owners)}")
    hung = free[0]
    idle = next(node for node in regular if node != hung)
    bench.record("hang-nodes", {"units": units, "owners": sorted(owners), "hung": hung, "idle": idle})

    started = time.time()
    bench.cluster.node(hung, "/game-thread-stall?ms=600000")
    exited = _wait_exit(bench, hung, timeout=150) - started
    text = next((log for log in (path.read_text(errors="replace") for path in _log_files(bench, hung)) if "(game thread)" in log), "")
    # The watchdog's own stacks: a long frame leaves some too, 3 s into the hang (SE-1228).
    text = text[text.find("exit watchdog: "):]
    game_thread = text[text.find("(game thread)"):].split("\nthread ")[0] if "(game thread)" in text else ""
    bench.record("hang-stacks.txt", game_thread or "\n".join(_lines(bench, hung, "exit watchdog")))
    bench.check("the hung node drained to Empty and its exit watchdog ended it, no Registry kill",
                bool(_lines(bench, hung, "exit watchdog armed .*drain complete")) and bool(_lines(bench, hung, "exit watchdog fired")))
    # 45 s without a frame until the Registry drains it (SE-2013, 0.3.39; 15 s before that, which made it 76 s), 15 s
    # for the last body report, which needs the game thread (SE-2940), and the exit watchdog's 60 s.
    bench.check(f"it exited {exited:.0f} s after the hang, as late as without the stacks (121 s)", 115 <= exited <= 130, f"{exited:.1f} s")
    bench.check("the stacks name the blocking method on the game thread", "PluginBroadcastRoutes" in game_thread, game_thread[:400])

    epoch = _epoch(bench, idle)
    bench.cluster.post(f"/registry/nodes/close?node={idle}&epoch={epoch}&forceAfterSeconds=0")
    _wait_exit(bench, idle)
    bench.check("a healthy node that drains to Empty leaves no stacks", not _lines(bench, idle, "exit watchdog( fired|:)"))

    planned = [node for node in ("node-1", "node-2", "node-3", "wa-1") if node not in (hung, idle)]
    bench.check("the planned stop ended clean", bench.cluster.stop())
    for node in planned:
        bench.check(f"a planned stop of {node} leaves no stacks", not _lines(bench, node, "exit watchdog( fired|:)"))
    bench.exercised(hung=hung, idle=idle, exited_seconds=round(exited, 1))


p2_hang_01.regular_nodes = 3

def p1_strhash_01(bench) -> None:
    """SE-1606: a script parsing a definition id whose subtype has the hash of a known string hung the game thread for
    good (vanilla MyStringHash waits on its own lock to format the duplicate key error), and three nodes were fenced on
    octahedron-test. DotNetCompat's MyStringHashPatch fixes it. The node self-test `string-hash-collision` registers a
    colliding pair on worker threads: each attempt must throw within 5 s (the section fails at once if the patch is not
    loaded). The node then still answers a request served by the game thread."""
    bench.start_cluster(nodes=["node-1", "wa-1"])
    try:
        section = bench.cluster.node("node-1", "/self-test?section=string-hash-collision")
    except ClusterError as error:
        section = {"error": str(error)}
    bench.record("self-test-string-hash-collision", section)
    bench.check("node self-test section `string-hash-collision` passes",
                section.get("ok") is True and "string-hash-collision" in section.get("ran", []), json.dumps(section)[:400])
    answered = []
    for _ in range(3):
        try:
            answered.append(
                isinstance(
                    bench.cluster.node("node-1", "/lifecycle-test-units", timeout=40),
                    list,
                )
            )
        except Exception as error:  # noqa: BLE001
            answered.append(str(error)[:200])
        time.sleep(2)
    bench.check(
        "the game thread still answers /lifecycle-test-units after the collision",
        answered == [True] * 3,
        json.dumps(answered),
    )
    bench.check("the collision is logged", bool(_lines(bench, "node-1", r"\[DotNetCompat\] MyStringHash collision")))
    bench.exercised(selfTestSections=["string-hash-collision"])


SCENARIOS_RECOVERY = {
    "P1-DRAIN-01": (p1_drain_01, "registry-driven drain", "3"),
    "P1-REC-05a": (p1_rec_05a, "graceful drain-and-rotate", "4"),
    "P1-REC-05b": (p1_rec_05b, "a stuck drain forced at its deadline, with a seated player", "4"),
    "P2-WAR-01": (
        p2_war_01,
        "WA recovery announces a rewind past a newer global save",
        "3",
    ),
    "P2-WAR-02": (
        p2_war_02,
        "saves after a lone Gateway crash register, past any rows it lost, and the stop ends clean",
        "3",
    ),
    "P2-WAR-03": (
        p2_war_03,
        "a global save that does not land shows in the status, and a refusal logs the Registry's answer",
        "3",
    ),
    "P2-WAR-04": (
        p2_war_04,
        "a SIGTERM of the Gateway keeps the newest save rows and the nodes stay up",
        "3",
    ),
    "P2-HANG-01": (
        p2_hang_01,
        "a hung node that owns nothing logs its stacks before its exit watchdog ends it (SE-883)",
        "3",
    ),
    "P1-STRHASH-01": (
        p1_strhash_01,
        "a MyStringHash collision throws instead of hanging the game thread (SE-1606)",
        "1",
    ),
}
