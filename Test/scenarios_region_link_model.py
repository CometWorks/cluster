"""SE-2364, SE-2365, SE-2367: the link-loss cases the TLA+ models found, on the two-region rig.

Every scenario needs ``CLUSTER_MR_REGIONS=1 CLUSTER_MR_REMOTE_SERVING=2`` and the delay on, and sets its own Registry
lease TTL. The cut is the same netem loss as in P2-REGION-LINK-LOSS. The relay's log has no clock, so a watcher reads
the Gateway's log and the region relay's log (over ssh) every 0.25 s and keeps the time each line first appeared.

``P2-REGION-LINK-FLAP`` (SE-2364, ``CLUSTER_MR_HOLD_SECONDS=30``, lease TTL 10 s): client 2 plays on node-2 through
the region relay. Cut 25 s, up 5 s, cut 75 s. The hold keeps one clock across the flap: the relay, the Gateway and
the node say the link flapped and the hold continues with the seconds left, and the relay force-reconnects its
clients no later than 1 s after the Registry declares node-2 Dead. Before the fix the relay held until about t=60.
The second cut also continues the Registry's link-loss window, which ends before the relay's own hold, so since
SE-2417 the relay and the Gateway log the seconds left of that window instead; the checks take either line.

``P2-REGION-LINK-CAP`` (SE-2365, hold 30, lease TTL 60 s): a 3,000-block grid is handed from node-1 to node-2 and
the link is cut 0.3 s after node-2 claimed the transfer (its grant validation). (a) The link returns at cut+80 s,
inside the window (about cut+60 to cut+90): the held-source cap waits for the window, node-2 is never declared dead
for being unreachable, the handover settles and node-2 is not fenced. (b) A 120 s cut: node-2 is declared Dead by the
window, not by the cap; the next pass aborts and the source thaws; the partition is not HandoverBlocked.

``P2-REGION-LINK-RESTART`` (SE-2367, hold 30, lease TTL 10 s): a long cut and a Gateway kill and restart 20 s into
it. Right after the restart /admin/v1/regions says ``held`` with about 10 to 20 s left (before the fix: ``up``), the
region's partitions are recovered on the main host at about cut+40 to 45 s, and no automatic handover goes into a
region node in the first lease TTL after the restart.

``P2-REGION-LINK-WINDOW-FLAP`` (SE-2417, hold 30, lease TTL 20 s): the second route of the model's trace. Both region
nodes are SIGSTOPped until the Registry opens the link-loss window (every node of the host silent for a lease), then
resumed: the window closes ("nothing lost") without the relay ever having held. 3 s later the link is cut for 70 s.
The lease lapses inside the 30 s quiet, so the window continues from its first opening and runs out about 25 s into
the cut. The relay must let its players go before that: it logs the seconds left of the window the cut continues and
force-reconnects client 2 no later than the window's end. Before the fix it started a fresh 30 s hold 10 s into the
cut and kept client 2 playing on a Dead node-2 for about 15 s.
"""

from __future__ import annotations

import json
import os
import re
import shlex
import signal
import subprocess
import threading
import time

from cluster import wait_until
from scenarios_core import _handover_url, _lines, _log
from scenarios_region_link_loss import FENCE, in_game

import netem
import remote as multiregion
from rigconfig import load

REGION_NODES = ("node-2", "node-3")
WINDOW_S = 30
DECLARED_DEAD_2 = r"Declaring node-2 epoch \d+ dead"
SILENT = r"stayed silent for the whole"
UNREACHABLE_2 = r"Declaring node-2 epoch \d+ dead: unreachable for"


def _field(row: dict, name: str):
    """A field of a Registry record, whatever the casing of its JSON."""
    return next(
        (value for key, value in row.items() if key.lower() == name.lower()), None
    )


class LogWatch:
    """The first time each pattern appeared in the Gateway's log (local) or the region relay's log (remote)."""

    def __init__(self, bench, patterns: dict[str, tuple[str, str]]):
        self.bench, self.patterns = bench, {
            k: (src, re.compile(p)) for k, (src, p) in patterns.items()
        }
        self.seen: dict[str, tuple[float, str]] = {}
        self.config = load()
        self.relay_log = shlex.quote(f"{bench.cluster.config.root}/region-relay.log")
        self.offsets = {"gateway": 0, "relay": 0}
        self.errors: list[str] = []
        self._stop = threading.Event()
        self._thread = threading.Thread(
            target=self._loop, daemon=True, name="link-model-watch"
        )

    def _new_lines(self, source: str) -> list[str]:
        if source == "gateway":
            try:
                lines = (
                    _log(self.bench, "gateway").read_text(errors="replace").splitlines()
                )
            except OSError:
                return []
        else:
            text = multiregion.ssh(
                self.config,
                f"tail -n +{self.offsets['relay'] + 1} {self.relay_log} 2>/dev/null",
                timeout=10,
                check=False,
            )
            fresh = text.splitlines()
            self.offsets["relay"] += len(fresh)
            return fresh
        fresh = lines[self.offsets["gateway"] :]
        self.offsets["gateway"] = len(lines)
        return fresh

    def poll(self) -> None:
        now = time.time()
        for source in ("gateway", "relay"):
            try:
                lines = self._new_lines(source)
            except (
                Exception
            ) as error:  # noqa: BLE001 - a missed poll shows as a later time, recorded
                self.errors.append(f"{source}: {str(error)[:200]}")
                continue
            for line in lines:
                for name, (src, expression) in self.patterns.items():
                    if (
                        src == source
                        and name not in self.seen
                        and expression.search(line)
                    ):
                        self.seen[name] = (now, line[:300])

    def _loop(self) -> None:
        while not self._stop.wait(0.25):
            self.poll()

    def start(self) -> "LogWatch":
        self.poll()
        self.seen.clear()  # only what appears from now on
        self._thread.start()
        return self

    def stop(self) -> None:
        self._stop.set()
        self._thread.join(10)
        self.poll()

    def at(self, name: str, since: float) -> float | None:
        return round(self.seen[name][0] - since, 2) if name in self.seen else None

    def report(self, since: float) -> dict:
        return {
            name: {"atS": round(t - since, 2), "line": line}
            for name, (t, line) in self.seen.items()
        } | ({"errors": self.errors[:5]} if self.errors else {})


def _ready(bench, hold: int, lease: int) -> bool:
    actual = int(os.environ.get("CLUSTER_MR_HOLD_SECONDS", "0"))
    ready = (
        multiregion.regions()
        and multiregion.remote_share(3) == 2
        and actual == hold
        and os.environ.get("CLUSTER_MR_DELAYED") == "1"
    )
    bench.check(
        f"runs on the two-region rig with two region nodes, a {hold} s hold and the delay on",
        ready,
        json.dumps({"regions": multiregion.regions(), "hold": actual}),
    )
    if ready:
        bench.cluster.config.lease_ttl_seconds = lease
    return bool(ready)


def _place(bench, entity):
    rows = bench.entity_owner(bench.diag("entities"), entity)
    return rows[0] if len(rows) == 1 else None


def _link(bench, host: str) -> dict:
    answer = bench.cluster.get("/admin/v1/regions")
    rows = answer.get("data", answer).get("linkLoss") or []
    return next((row for row in rows if row.get("host") == host), {})


def _spawn(bench, node: str, x: int, blocks: int = 20) -> int:
    grid = bench.cluster.node(
        node,
        f"/trash-test-spawn?x={x}&y=0&z=0&builtBy=0&static=true&blocks={blocks}",
        "POST",
    )["grid"]
    wait_until(lambda: _place(bench, grid), 120, f"the probe on {node}")
    return grid


def p2_region_link_flap(bench) -> None:
    """SE-2364, see the module docstring."""
    if not _ready(bench, WINDOW_S, 10):
        return
    config = load()
    bench.start_cluster()
    bench.quiesce(timeout=120)
    bench.start_client(2, remote_port=24159, gateway=multiregion.region_listen())
    bench.check("client 2 spawned", bool(bench.wait_spawned(2)))
    bench.cluster.post("/automatic/pause")
    where = wait_until(
        lambda: _place(bench, bench._server_character(2)),
        120,
        "client 2's character owner",
    )
    if where[0] != "node-2":
        bench.cluster.post(
            _handover_url(bench, where[1], source=where[0], target="node-2", client=2),
            timeout=300,
        )
        wait_until(
            lambda: (_place(bench, bench._server_character(2)) or ("",))[0] == "node-2"
            or None,
            300,
            "client 2's character on node-2",
        )
    bench.quiesce(timeout=120)
    bench.assert_move_probe(2, "client 2 before the cuts")

    watch = LogWatch(
        bench,
        {
            "relayFlapHold": (
                "relay",
                r"holding \d+ client\(s\) for the (\d+) s left of the "
                r"(?:hold \(the link flapped|link-loss window the cut continues)",
            ),
            "relayForced": ("relay", r"the hold ended without ClusterGateway"),
            "relayHold": ("relay", r"relay IPC: holding \d+ client\(s\) for"),
            "gatewayFlap": (
                "gateway",
                r"left of (?:its hold \(the link flapped|the link-loss window the cut continues)",
            ),
            "windowFlap": ("gateway", r"the link flapped: the window continues"),
            "silent": ("gateway", SILENT),
            "dead": ("gateway", DECLARED_DEAD_2),
        },
    ).start()
    started = time.time()
    try:
        netem.cut(config, True)
        time.sleep(25)
        netem.cut(config, False)
        time.sleep(5)
        netem.cut(config, True)
        left_at = None
        deadline = time.time() + 75
        while time.time() < deadline:
            if left_at is None and not in_game(bench, 2):
                left_at = round(time.time() - started, 1)
            time.sleep(1)
    finally:
        netem.cut(config, False)
        watch.stop()
    time.sleep(15)
    bench.log_mirror and bench.log_mirror.sync()
    node_flap = _lines(
        bench, "node-2", r"the link flapped: the hold continues \(SE-2364\)"
    )
    report = watch.report(started)
    flap_left = None
    if "relayFlapHold" in watch.seen:
        flap_left = int(
            re.search(r"for the (\d+) s left", watch.seen["relayFlapHold"][1]).group(1)
        )
    forced, dead, silent = (
        watch.at("relayForced", started),
        watch.at("dead", started),
        watch.at("silent", started),
    )
    # The window's end is itself the Dead declaration ("stayed silent ... they are declared Dead"); a separate
    # "Declaring node-2 ... dead" line may follow it or not.
    dead = min((t for t in (dead, silent) if t is not None), default=None)
    bench.record(
        "link-flap",
        {
            "watch": report,
            "nodeFlap": node_flap[:3],
            "flapLeftS": flap_left,
            "client2LeftAtS": left_at,
        },
    )
    detail = json.dumps(report)[:1500]
    bench.check(
        "the relay held for the seconds left of the hold after the flap (0 to 5 s)",
        flap_left is not None and 0 <= flap_left <= 5,
        detail,
    )
    bench.check(
        "the Gateway logged the flapped hold with the seconds left",
        "gatewayFlap" in watch.seen,
        detail,
    )
    # The node's own hold (SE-2197) runs only for a client whose node link crosses the cut; client 2 plays on node-2
    # locally, so node-2 usually holds nobody. Checked only when it held a client.
    if _lines(bench, "node-2", r"\[ClusterPlugin\] holding client \d+ for"):
        bench.check(
            "node-2 logged that the link flapped and the hold continues",
            bool(node_flap),
            json.dumps(node_flap[:3]),
        )
    bench.check(
        "the Registry's window ran out about 40 s after the first cut (35 to 55 s)",
        silent is not None and 35 <= silent <= 55,
        detail,
    )
    bench.check("the relay force-reconnected its clients", forced is not None, detail)
    bench.check("node-2 was declared Dead", dead is not None, detail)
    bench.check(
        f"the relay's force-reconnect ({forced} s) came no later than node-2's Dead declaration ({dead} s) + 1 s",
        forced is not None and dead is not None and forced <= dead + 1,
        detail,
    )
    bench.exercised(
        holdSeconds=WINDOW_S,
        leaseTtlSeconds=10,
        forcedAtS=forced,
        deadAtS=dead,
        silentAtS=silent,
    )


p2_region_link_flap.regular_nodes = 3


def _claimed_cut(bench, config, partition: int, timeout: float = 120) -> dict:
    """Hand the partition from node-1 to node-2 and cut the link 0.3 s after node-2 claims the transfer."""
    answers: dict = {}

    def hand():
        try:
            answers["ok"] = bench.cluster.post(
                _handover_url(
                    bench, partition, clientless=True, source="node-1", target="node-2"
                ),
                timeout=600,
            )
        except Exception as error:  # noqa: BLE001 - the cut may fail it; recorded
            answers["error"] = str(error)[:300]

    worker = threading.Thread(target=hand, daemon=True)
    worker.start()
    begun = time.time()
    claimed = None
    while time.time() - begun < timeout and claimed is None:
        for row in bench.cluster.get("/registry/handovers") or []:
            if _field(row, "Partition") == partition and _field(row, "TargetClaimed"):
                claimed = row
                break
        else:
            time.sleep(0.05)
    answers["claimedAfterS"] = round(time.time() - begun, 2) if claimed else None
    answers["transfer"] = _field(claimed, "Id") if claimed else None
    time.sleep(0.3)
    netem.cut(config, True)
    answers["worker"] = worker
    return answers


def p2_region_link_cap(bench) -> None:
    """SE-2365, see the module docstring."""
    lease = 60
    if not _ready(bench, WINDOW_S, lease):
        return
    config = load()
    host = config.remote.name
    bench.start_cluster()
    bench.quiesce(timeout=120)
    bench.cluster.post("/automatic/pause")
    results: dict = {}

    for case, cut_s in (("a", 88), ("b", 120)):
        label = f"case {case} (cut up to {cut_s} s)"
        time.sleep(35)
        big = _spawn(bench, "node-1", 640000 + 40000 * (case == "b"), 3000)
        _, partition = _place(bench, big)
        bench.quiesce(timeout=120)
        unreachable0 = len(_lines(bench, "gateway", UNREACHABLE_2))
        waiting0 = len(
            _lines(
                bench,
                "gateway",
                r"waiting for the link-loss window of the target's host",
            )
        )
        thawed0 = len(
            _lines(
                bench,
                "gateway",
                rf"partition={partition} state=(source-thawed|restart-abort|\S*abort\S*)",
            )
        )
        watch = LogWatch(
            bench,
            {
                "silent": ("gateway", SILENT),
                "dead": ("gateway", DECLARED_DEAD_2),
                "unreachable": ("gateway", UNREACHABLE_2),
            },
        ).start()
        answers = _claimed_cut(bench, config, partition)
        started = time.time()
        held_seen = []
        try:
            while time.time() - started < cut_s:
                # Case a returns as soon as the held-source cap is reached (the Gateway either waits for the window,
                # the fix, or declares node-2 dead): the held clock starts at source-held, some 20 s after the cut,
                # so the cap lands at about cut+85 s and the window ends at about cut+90 s.
                if case == "a" and (
                    len(
                        _lines(
                            bench,
                            "gateway",
                            r"waiting for the link-loss window of the target's host",
                        )
                    )
                    > waiting0
                    or len(_lines(bench, "gateway", UNREACHABLE_2)) > unreachable0
                ):
                    break
                row = _link(bench, host)
                if row.get("state") == "held":
                    held_seen.append(round(time.time() - started, 1))
                time.sleep(1)
        finally:
            netem.cut(config, False)
        returned = time.time()
        answers["cutS"] = round(returned - started, 1)
        answers.pop("worker").join(300)
        settled = None
        deadline = returned + 180
        while time.time() < deadline:
            pending = [
                row
                for row in bench.cluster.get("/registry/handovers") or []
                if _field(row, "Partition") == partition
            ]
            if not pending:
                settled = round(time.time() - returned, 1)
                break
            time.sleep(2)
        watch.stop()
        time.sleep(10)
        bench.log_mirror and bench.log_mirror.sync()
        places = bench.entity_owner(bench.diag("entities"), big)
        waiting = _lines(
            bench, "gateway", r"waiting for the link-loss window of the target's host"
        )[waiting0:]
        unreachable = _lines(bench, "gateway", UNREACHABLE_2)[unreachable0:]
        thawed = _lines(
            bench,
            "gateway",
            rf"partition={partition} state=(source-thawed|restart-abort|\S*abort\S*)",
        )[thawed0:]
        blocked = [
            row
            for row in bench.cluster.get("/registry/handover-blocked") or []
            if int(_field(row, "Partition") or -1) == partition
        ]
        fenced = _lines(bench, "node-2", FENCE)
        results[label] = {
            "answers": answers,
            "heldAtS": held_seen[:1] + held_seen[-1:],
            "settledAfterReturnS": settled,
            "places": places,
            "waiting": waiting[:3],
            "unreachable": unreachable[:3],
            "thawed": thawed[:3],
            "blocked": blocked,
            "fenced": fenced[:3],
            "watch": watch.report(started),
        }
        detail = json.dumps(results[label])[:2000]
        bench.check(
            f"{label}: node-2 claimed the transfer before the cut",
            answers.get("claimedAfterS") is not None,
            detail,
        )
        bench.check(
            f"{label}: the Gateway waited for the link-loss window instead of the cap",
            bool(waiting),
            detail,
        )
        bench.check(
            f"{label}: node-2 was never declared dead as unreachable",
            not unreachable,
            detail,
        )
        bench.check(
            f"{label}: the grid has exactly one owner afterwards",
            len(places) == 1,
            json.dumps(places),
        )
        bench.check(
            f"{label}: the partition is not HandoverBlocked",
            not blocked,
            json.dumps(blocked),
        )
        if case == "a":
            bench.check(
                f"{label}: /admin/v1/regions showed held during the cut",
                bool(held_seen),
                detail,
            )
            bench.check(
                f"{label}: the handover settled within 180 s of the return",
                settled is not None,
                detail,
            )
            bench.check(
                f"{label}: node-2 was not declared Dead",
                "dead" not in watch.seen,
                detail,
            )
            bench.check(
                f"{label}: node-2 is not fenced", not fenced, json.dumps(fenced[:3])
            )
        else:
            bench.check(
                f"{label}: node-2 was declared Dead by the window (stayed silent for the whole window)",
                "silent" in watch.seen,
                detail,
            )
            bench.check(
                f"{label}: the next pass aborted and the source thawed",
                bool(thawed),
                detail,
            )
            bench.check(
                f"{label}: the grid stayed on node-1",
                bool(places) and places[0][0] == "node-1",
                json.dumps(places),
            )
    bench.record("link-cap", results)
    bench.exercised(holdSeconds=WINDOW_S, leaseTtlSeconds=lease)


p2_region_link_cap.regular_nodes = 3


def _restart_gateway(bench) -> None:
    """SIGKILL the Gateway alone and start it again with the same command line, environment and directory.
    Cluster.start cannot start the Gateway alone on a multi-host rig, and the region relay and gateway-rs reconnect
    to a restarted Gateway by themselves."""
    cluster = bench.cluster
    pattern = f"ClusterRegistry.*{re.escape(str(cluster.config.root))}/gateway-registry"
    pids = [
        pid
        for pid in cluster._pgrep(pattern)
        if open(f"/proc/{pid}/comm").read().strip() not in ("bash", "sh")
    ]
    bench.check("the Gateway process is found", len(pids) == 1, str(pids))
    pid = pids[0]
    argv = [
        a for a in open(f"/proc/{pid}/cmdline", "rb").read().decode().split("\0") if a
    ]
    env = dict(
        e.split("=", 1)
        for e in open(f"/proc/{pid}/environ", "rb").read().decode().split("\0")
        if "=" in e
    )
    cwd = os.readlink(f"/proc/{pid}/cwd")
    listening0 = len(_lines(bench, "gateway", r"Gateway listening"))
    os.kill(pid, signal.SIGKILL)
    wait_until(
        lambda: not os.path.exists(f"/proc/{pid}") or None,
        30,
        "the killed Gateway to exit",
    )
    with open(_log(bench, "gateway"), "a") as log:
        subprocess.Popen(
            argv,
            env=env,
            cwd=cwd,
            stdout=log,
            stderr=subprocess.STDOUT,
            stdin=subprocess.DEVNULL,
            start_new_session=True,
        )
    wait_until(
        lambda: len(_lines(bench, "gateway", r"Gateway listening")) > listening0
        or None,
        120,
        "the restarted Gateway to listen",
    )
    wait_until(
        lambda: _quiet(lambda: cluster.get("/registry/nodes")) or None,
        60,
        "the restarted Registry to answer",
    )


def _quiet(function):
    try:
        return function()
    except Exception:  # noqa: BLE001 - not up yet
        return None


def p2_region_link_restart(bench) -> None:
    """SE-2367, see the module docstring."""
    lease = 10
    if not _ready(bench, WINDOW_S, lease):
        return
    config = load()
    host = config.remote.name
    bench.start_cluster()
    bench.quiesce(timeout=120)
    bench.cluster.post("/automatic/pause")
    probes = {
        name: _spawn(bench, name, x)
        for name, x in (("node-2", 700000), ("node-3", 760000))
    }
    bench.quiesce(timeout=120)
    region_partitions = {name: _place(bench, grid)[1] for name, grid in probes.items()}
    for name, partition in region_partitions.items():
        bench.cluster.node(name, f"/save-capture?partition={partition}", method="POST")

    def main_copy(partition):
        newest = bench.cluster.get(f"/registry/saves/newest?partition={partition}")
        holders = set((newest or {}).get("LocationHolders", {}).values())
        return newest if holders & {"node-1", "wa-1"} else None

    for partition in region_partitions.values():
        wait_until(
            lambda p=partition: main_copy(p),
            180,
            f"a main-host copy of partition {partition}",
        )
    bench.cluster.post("/automatic/resume")
    time.sleep(10)

    started = time.time()
    netem.cut(config, True)
    timings: dict = {}
    after_restart: dict = {}
    into_region: list = []
    recovered = None
    try:
        time.sleep(max(0.0, 20 - (time.time() - started)))
        _restart_gateway(bench)
        restarted = time.time()
        timings["restartedAtS"] = round(restarted - started, 1)
        after_restart = _link(bench, host)
        timings["firstStatusAtS"] = round(time.time() - started, 1)
        # No automatic handover into a region node in the first lease TTL after the restart.
        while time.time() - restarted < lease:
            for row in bench.cluster.get("/registry/handovers") or []:
                if _field(row, "TargetNode") in REGION_NODES:
                    into_region.append(
                        {"atS": round(time.time() - started, 1), "row": row}
                    )
            time.sleep(0.5)
        deadline = started + 120
        while time.time() < deadline and recovered is None:
            owners = {name: _place(bench, grid) for name, grid in probes.items()}
            if all(o and o[0] not in REGION_NODES for o in owners.values()):
                recovered = owners
                timings["recoveredAtS"] = round(time.time() - started, 1)
            else:
                time.sleep(1)
        lost = _link(bench, host)
    finally:
        netem.cut(config, False)
        timings["cutS"] = round(time.time() - started, 1)
    states = bench.cluster.get("/registry/status")
    bench.record(
        "link-restart",
        {
            "timings": timings,
            "afterRestart": after_restart,
            "intoRegion": into_region[:5],
            "recovered": recovered,
            "lost": lost,
            "states": states,
        },
    )
    detail = json.dumps({"timings": timings, "afterRestart": after_restart})
    left = after_restart.get("holdSecondsLeft")
    bench.check(
        "right after the restart /admin/v1/regions says held",
        after_restart.get("state") == "held",
        detail,
    )
    bench.check(
        f"right after the restart about 10 to 20 s of the window are left ({left})",
        left is not None and 5 <= left <= 25,
        detail,
    )
    bench.check(
        "the region's partitions were recovered on the main host",
        recovered is not None,
        json.dumps(recovered),
    )
    at = timings.get("recoveredAtS")
    bench.check(
        f"they were recovered about 40 to 45 s after the cut ({at} s; 35 to 60 s passes)",
        at is not None and 35 <= at <= 60,
        detail,
    )
    bench.check(
        "no handover went into a region node in the first lease TTL after the restart",
        not into_region,
        json.dumps(into_region[:3])[:800],
    )
    bench.exercised(holdSeconds=WINDOW_S, leaseTtlSeconds=lease, timings=timings)


p2_region_link_restart.regular_nodes = 3


def p2_region_link_window_flap(bench) -> None:
    """SE-2417, see the module docstring."""
    lease = 20
    if not _ready(bench, WINDOW_S, lease):
        return
    config = load()
    bench.start_cluster()
    bench.quiesce(timeout=120)
    bench.start_client(2, remote_port=24159, gateway=multiregion.region_listen())
    bench.check("client 2 spawned", bool(bench.wait_spawned(2)))
    bench.cluster.post("/automatic/pause")
    where = wait_until(
        lambda: _place(bench, bench._server_character(2)),
        120,
        "client 2's character owner",
    )
    if where[0] != "node-2":
        bench.cluster.post(
            _handover_url(bench, where[1], source=where[0], target="node-2", client=2),
            timeout=300,
        )
        wait_until(
            lambda: (_place(bench, bench._server_character(2)) or ("",))[0] == "node-2"
            or None,
            300,
            "client 2's character on node-2",
        )
    bench.quiesce(timeout=120)
    bench.assert_move_probe(2, "client 2 before the freeze")

    watch = LogWatch(
        bench,
        {
            "opened": ("gateway", r"no heartbeat from any node of region host"),
            "back": ("gateway", r"link-loss: region host \S+ is back after"),
            "windowFlap": ("gateway", r"the link flapped: the window continues"),
            "silent": ("gateway", SILENT),
            "dead": ("gateway", DECLARED_DEAD_2),
            "relayWindowHold": (
                "relay",
                r"holding \d+ client\(s\) for the (\d+) s left of the link-loss window",
            ),
            "relayFreshHold": (
                "relay",
                r"holding \d+ client\(s\) for \d+ s on the last routing state",
            ),
            "relayForced": ("relay", r"the hold ended without ClusterGateway"),
            "gatewayWindowHold": (
                "gateway",
                r"left of the link-loss window the cut continues \(SE-2417\)",
            ),
        },
    ).start()
    started = time.time()
    frozen: list[str] = []
    cut_at = None
    left_at = None
    in_game_at_cut = None
    try:
        for node in REGION_NODES:
            frozen.append(multiregion.signal_node(bench, node, signal.SIGSTOP))
        wait_until(
            lambda: "opened" in watch.seen or None,
            60,
            "the link-loss window opens for the frozen region",
        )
        time.sleep(2)
    finally:
        for node in REGION_NODES:
            multiregion.signal_node(bench, node, signal.SIGCONT)
    try:
        wait_until(
            lambda: "back" in watch.seen or None,
            30,
            "the region host back inside its window",
        )
        time.sleep(
            3
        )  # the Gateway tells the relay about the window each second of the quiet
        in_game_at_cut = in_game(bench, 2)
        netem.cut(config, True)
        cut_at = time.time()
        deadline = cut_at + 70
        while time.time() < deadline:
            if left_at is None and not in_game(bench, 2):
                left_at = round(time.time() - started, 1)
            time.sleep(1)
    finally:
        netem.cut(config, False)
        watch.stop()
    time.sleep(15)
    bench.log_mirror and bench.log_mirror.sync()
    report = watch.report(started)
    forced, silent, dead = (
        watch.at("relayForced", started),
        watch.at("silent", started),
        watch.at("dead", started),
    )
    dead = min((t for t in (dead, silent) if t is not None), default=None)
    cut_s = round(cut_at - started, 2) if cut_at else None
    window_left = None
    if "relayWindowHold" in watch.seen:
        window_left = int(
            re.search(r"for the (\d+) s left", watch.seen["relayWindowHold"][1]).group(
                1
            )
        )
    bench.record(
        "link-window-flap",
        {
            "watch": report,
            "frozen": frozen,
            "cutS": cut_s,
            "client2InGameAtCut": in_game_at_cut,
            "client2LeftAtS": left_at,
            "windowLeftS": window_left,
        },
    )
    detail = json.dumps(report)[:1500]
    bench.check(
        "the window opened while the link was up (both region nodes frozen)",
        "opened" in watch.seen,
        detail,
    )
    bench.check(
        "the region host came back inside its window", "back" in watch.seen, detail
    )
    bench.check(
        "the cut continued the window (the link flapped)",
        "windowFlap" in watch.seen,
        detail,
    )
    bench.check(
        "node-2 was declared Dead by the continued window", dead is not None, detail
    )
    bench.check(
        "the relay's hold followed the window the cut continued (SE-2417 line), not a fresh hold",
        window_left is not None and "relayFreshHold" not in watch.seen,
        detail,
    )
    bench.check(
        "the Gateway's hold of the relay's sessions followed the window",
        "gatewayWindowHold" in watch.seen,
        detail,
    )
    bench.check(
        f"the relay's force-reconnect ({forced} s) came no later than node-2's Dead declaration ({dead} s)",
        forced is not None and dead is not None and forced <= dead,
        detail,
    )
    if in_game_at_cut:
        bench.check(
            f"client 2 left the game ({left_at} s) no later than 2 s after node-2's Dead declaration ({dead} s)",
            left_at is not None and dead is not None and left_at <= dead + 2,
            detail,
        )
    bench.exercised(
        holdSeconds=WINDOW_S,
        leaseTtlSeconds=lease,
        cutAtS=cut_s,
        forcedAtS=forced,
        deadAtS=dead,
        client2LeftAtS=left_at,
        client2InGameAtCut=in_game_at_cut,
    )


p2_region_link_window_flap.regular_nodes = 3


SCENARIOS_REGION_LINK_MODEL = {
    "P2-REGION-LINK-FLAP": (
        p2_region_link_flap,
        "SE-2364: a flapping link keeps one hold clock; the relay lets go when the node is Dead",
        "2",
    ),
    "P2-REGION-LINK-CAP": (
        p2_region_link_cap,
        "SE-2365: the held-source cap waits for the link-loss window of the target's host",
        "2",
    ),
    "P2-REGION-LINK-RESTART": (
        p2_region_link_restart,
        "SE-2367: the link-loss window survives a Gateway restart",
        "2",
    ),
    "P2-REGION-LINK-WINDOW-FLAP": (
        p2_region_link_window_flap,
        "SE-2417: a cut that continues a window the relay never held through ends the relay's hold by its end",
        "2",
    ),
}
