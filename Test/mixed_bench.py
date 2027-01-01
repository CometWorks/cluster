#!/usr/bin/env python3
"""Mixed-build bench (SE-2094): run two builds side by side in one test cluster.

An online roll-out (SE-2093) replaces the nodes and the World Authority one at a time, so for a
while two builds run in one cluster. This bench is the precondition for such a roll: it takes the
build that runs now (``--old``) and the candidate (``--new``), both unpacked release packages, and

1. compares their compatibility contracts (``compatibility`` in ``cli/deployment-capabilities.json``,
   Docs/Compatibility.md): each build must read what the other writes, on every surface;
2. runs scenarios with the Gateway on the old build and the nodes split between the two:

   * ``MIX-WA-ROLL`` / ``MIX-WA-BACK``   the World Authority on one build serves nodes on the other,
     then restarts on the nodes' build and loads the global save the first one wrote;
   * ``MIX-WA-STANDBY``                  SE-2096: the old World Authority hands over to a warm standby on the
     new build with a short global freeze while the nodes keep sending global commands, then a standby on
     the old build takes it back (the rollback). No command may fail; the freezes are measured. SE-3067: voxel
     edits made up to each swap and a mod's Storage file must be on the promoted World Authority, whose slot has a
     disk of its own.
   * ``MIX-UNIT-ABOARD``                 a ship moves old -> new with its pilot seated, then new -> old with the player
     standing on it. The session and the body follow the ship and nobody reconnects; each move is timed.
   * ``MIX-UNIT-FLIGHT``                 ships under a script, under AI and docking to a station move old -> new -> old
     in mid-flight and are compared with equal ships that stay (flight_handover_scenario.py).
   * ``MIX-UNIT-BLOCKS``                 every functional block type moves old -> new -> old and stays the same.
   * ``MIX-GW-SWAP``                     SE-2104: the Gateway process is replaced by the new build with a short
     global freeze (POST /admin/v1/gateway/swap) while the nodes send global commands and two clients play,
     then swapped back. No node restarts, no command fails, both clients come back to their characters on
     their own; the freeze and each client's outage are measured.

It prints ``MIXED-BUILD PASS <result file>`` or ``MIXED-BUILD FAIL <result file>`` and exits 0 only
on a pass. The result file names both builds by the hash of their plugins, so a pass cannot be
reused for another pair.

``--expect-refusal`` is for a pair whose contracts do NOT match: the bench then passes when the
Gateway refuses the new build's node and the old node keeps serving.

``--old-extra`` / ``--new-extra`` add local plugins per build (``node:/path/Plugin`` or
``wa:/path/Plugin``, as ``CLUSTER_EXTRA_PLUGINS``), to roll another plugin than the cluster's: give
the same cluster package twice and the two builds of the plugin as extras, and name the two builds
with ``--old-label`` / ``--new-label`` (the plugin's commits): the deploy tooling matches a result to
a release by the cluster package's version, or by these labels when another component rolls.

Usage::

    uv run python mixed_bench.py --old ~/pkg/cluster-0.3.41 --new ~/pkg/cluster-0.3.42
    uv run python mixed_bench.py --old A --new B MIX-WA-STANDBY       # a selection
    uv run python mixed_bench.py --old A --new B --expect-refusal
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import random
import sys
import threading
import time
import uuid
from datetime import datetime, timezone
from pathlib import Path

OLD, NEW = "old", "new"


def contract(package: Path) -> dict | None:
    """The package's compatibility contract, or None when the build declares none."""
    path = package / "cli/deployment-capabilities.json"
    return json.loads(path.read_text()).get("compatibility") if path.is_file() else None


def mismatch(
    a: dict | None, b: dict | None, a_name: str = OLD, b_name: str = NEW
) -> str | None:
    """Why the two contracts may not run together, or None when each reads what the other writes.
    The rule of Shared/Cluster/Compatibility.cs and of scripts/deploy-octahedron/compat.py.
    """
    for side, name in ((a, a_name), (b, b_name)):
        if not side or not isinstance(side.get("surfaces"), dict):
            return f"the {name} build declares no compatibility contract"
    for writer, reader, writer_name, reader_name in (
        (a, b, a_name, b_name),
        (b, a, b_name, a_name),
    ):
        for surface, written in writer["surfaces"].items():
            if not written["writes"]:
                continue
            read = reader["surfaces"].get(surface)
            if read is None:
                return f"{surface}: {writer_name} writes {written['writes']}, {reader_name} does not know the surface"
            low, high = read["reads"]
            if not low <= written["writes"] <= high:
                return f"{surface}: {writer_name} writes {written['writes']}, {reader_name} reads {low}-{high}"
    return None


def identity(package: Path, extras: list[str], label: str | None = None) -> dict:
    """What names a build in the result: its manifest and the hash of every plugin file it loads."""
    digest = hashlib.sha256()
    roots = [package / "plugins"] + [
        Path(entry.partition(":")[2] or entry).expanduser() for entry in extras
    ]
    for root in roots:
        for path in sorted(root.rglob("*")):
            if path.is_file():
                digest.update(str(path.relative_to(root)).encode())
                digest.update(path.read_bytes())
    manifest = package / "manifest.json"
    return {
        "package": str(package),
        "manifest": json.loads(manifest.read_text()) if manifest.is_file() else None,
        "extras": extras,
        "label": label,
        "plugins": digest.hexdigest(),
        "compatibility": contract(package),
    }


def _arguments(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    parser.add_argument(
        "scenarios", nargs="*", help="scenario ids; default: all of them"
    )
    parser.add_argument(
        "--old",
        required=True,
        help="unpacked package of the build that runs now (also the Gateway)",
    )
    parser.add_argument(
        "--new", required=True, help="unpacked package of the candidate build"
    )
    parser.add_argument(
        "--old-extra",
        action="append",
        default=[],
        help="extra local plugin of the old build",
    )
    parser.add_argument(
        "--new-extra",
        action="append",
        default=[],
        help="extra local plugin of the new build",
    )
    parser.add_argument(
        "--old-label",
        help="names the old build of the extras in the result, e.g. its commit",
    )
    parser.add_argument(
        "--new-label", help="names the new build of the extras in the result"
    )
    parser.add_argument(
        "--expect-refusal",
        action="store_true",
        help="the contracts must not match and the Gateway must refuse the new build",
    )
    parser.add_argument(
        "--results",
        help="results directory (default CLUSTER_TEST_RESULTS/mixed-<run id>)",
    )
    parser.add_argument(
        "--list", action="store_true", help="list the scenarios and exit"
    )
    return parser.parse_args(argv)


ARGS = _arguments(sys.argv[1:]) if __name__ == "__main__" else None
if ARGS is not None:
    # The old package is the bench's package: its Gateway, CLI and tools run, as in a real roll. It must
    # reach hostenv before anything imports it.
    os.environ["CLUSTER_PACKAGE"] = str(Path(ARGS.old).expanduser().resolve())
sys.path.insert(0, str(Path(__file__).resolve().parent))

import doctor  # noqa: E402
import run_suite  # noqa: E402
from bench import HOST, LEGACY_REMOTE_PORT, run_scenario  # noqa: E402
from clients import REMOTE_PASSWORD, REMOTE_USER  # noqa: E402
from se_remote import RemoteAPI  # noqa: E402
from cluster import ClusterError, wait_until  # noqa: E402
from scenarios_core import (
    CLIENT_ID,
    _character,
    _join,
    _lines,
    _no_reconnect,
    _owners,
)  # noqa: E402

#: build name -> (plugin binaries folder, extra plugins per role); filled per scenario by main().
BUILDS: dict[str, tuple[Path, dict[str, list[Path]]]] = {}


def _extras(entries: list[str], base: dict[str, list[Path]]) -> dict[str, list[Path]]:
    """The bench's own extras (the test plugin) plus one build's, in CLUSTER_EXTRA_PLUGINS syntax."""
    plugins = {role: list(folders) for role, folders in base.items()}
    for entry in entries:
        role, separator, path = entry.partition(":")
        roles = [role] if separator and role in plugins else list(plugins)
        for name in roles:
            plugins[name].append(
                Path(path if separator and role in plugins else entry).expanduser()
            )
    return plugins


def _test_plugin_for(
    base: dict[str, list[Path]], package: Path
) -> dict[str, list[Path]]:
    """The extras with the test plugin built against ``package``: it binds to that build's ClusterNode and
    WorldAuthority assembly versions, so a release package of another version cannot load the other's build.
    """
    import dataclasses

    import testplugin

    if not any(
        folder.name in testplugin.ROLES.values()
        for folders in base.values()
        for folder in folders
    ):
        return base
    out = testplugin.build(dataclasses.replace(HOST, package=package))
    return {
        role: [f for f in folders if f.name not in testplugin.ROLES.values()]
        + ([out / testplugin.ROLES[role]] if role in testplugin.ROLES else [])
        for role, folders in base.items()
    }


def assign(bench, builds: dict[str, str]) -> dict[str, str]:
    """Make every node of this bench load the build ``builds`` names for it, at each start and
    restart. The returned dict is live: change an entry, then restart that node.

    The CLI installs one plugin folder for all nodes (Config.plugin_binaries). It rewrites a node's
    Magnetar config at every start, through prepare_magnetar_config, so the folder is swapped there.
    """
    cluster = bench.cluster
    prepare = cluster.prepare_magnetar_config

    def prepare_build(node):
        cluster.config.plugin_binaries, cluster.config.extra_plugins = BUILDS[
            builds[node.node_id]
        ]
        return prepare(node)

    cluster.prepare_magnetar_config = prepare_build
    bench.exercised(builds=dict(builds))
    return builds


def _balance(bench, node: str, owner: int):
    try:
        return bench.cluster.node(node, f"/banking-test-status?ownerId={owner}").get(
            "balance"
        )
    except (
        Exception
    ):  # noqa: BLE001 - a node that does not answer yet is not at the balance
        return None


def _account(
    bench, label: str, creator: str, readers: tuple[str, ...], balance: int
) -> int:
    """A global command from ``creator`` to the WA, and the WA's broadcast back to ``readers``."""
    owner = 920940000000000000 + random.randrange(1_000_000)
    bench.cluster.node(
        creator, f"/banking-test-create?ownerId={owner}&balance={balance}", "POST"
    )
    for node in ("wa-1", *readers):
        try:
            wait_until(
                lambda: _balance(bench, node, owner) == balance,
                60,
                f"{node} to hold the account",
            )
            reached = True
        except ClusterError:
            reached = False
        bench.check(
            f"{label}: the account {creator} created reached {node}",
            reached,
            str(_balance(bench, node, owner)),
        )
    return owner


def _wa_swap(first: str, nodes: str):
    """The WA on ``first`` serves nodes on ``nodes``, then restarts on the nodes' build."""

    def run(bench) -> None:
        builds = assign(bench, {"wa-1": first, "node-1": nodes, "node-2": nodes})
        api = _join(bench)
        owner = _account(
            bench, f"WA {first}, nodes {nodes}", "node-1", ("node-1", "node-2"), 1000
        )

        # A save that holds the account, written by the first build.
        def saved():
            operation = str(uuid.uuid4())
            bench.cluster.node("node-1", f"/plugin-global-save?op={operation}&ms=25000")
            return (
                wait_until(
                    lambda: bench.cluster.node(
                        "node-1", f"/plugin-global-save?op={operation}"
                    )["code"],
                    55,
                    "the answer to the save request",
                )
                == "Success"
                or None
            )

        wait_until(saved, 180, f"a global save of the {first} WA")
        before = bench.cluster.get("/registry/global-saves")
        bench.record("global-saves-before", before)

        builds["wa-1"] = nodes
        started = time.time()
        bench.cluster.restart_node("wa-1")
        bench.cluster.wait_ready(nodes=["wa-1"])
        try:
            wait_until(
                lambda: _balance(bench, "wa-1", owner) == 1000,
                120,
                "the restarted WA to hold the account",
            )
            kept = True
        except ClusterError:
            kept = False
        bench.check(
            f"the {nodes} WA loaded the global state the {first} WA saved",
            kept,
            str(_balance(bench, "wa-1", owner)),
        )
        _account(
            bench, f"after the swap to {nodes}", "node-2", ("node-1", "node-2"), 2000
        )
        bench.check(
            "the client's character is alive after the WA swap",
            _character(api) is not None,
        )
        _no_reconnect(bench, "WA swap")
        bench.exercised(waSwapSeconds=round(time.time() - started, 1))

    return run


def _standby(bench) -> str | None:
    return (
        bench.cluster.get("/registry/world-authority/standby").get("Standby") or {}
    ).get("Node")


def _admin(bench, method: str, path: str, body: dict | None = None) -> dict:
    headers = {"Idempotency-Key": str(uuid.uuid4())} if method != "GET" else None
    return bench.cluster._request(
        method,
        "/admin/v1" + path,
        bench.cluster.config.gateway_control,
        60,
        body=body,
        headers=headers,
    )["data"]


class _Load:
    """Global commands from the regular nodes while a swap runs, each timed: a journaled banking transfer
    from each node in a loop (``/banking-test-command``, the asking node waits for the answer) and a plugin
    global command (``ExecuteGlobalAsync``) from node-1, both off the node's one control listener
    (``async=1``), and game-thread balance changes on both nodes (``/test-wa-command-burst``, the production
    path and timeout: the node's simulation waits for each answer)."""

    def __init__(self, bench, source: int, sink: int, burst: int):
        self.bench, self.source, self.sink, self.burst = bench, source, sink, burst
        self.stop = threading.Event()
        self.rows: list[dict] = []
        self.lock = threading.Lock()
        self.threads = [
            threading.Thread(target=self._banking, args=(node,), daemon=True)
            for node in ("node-1", "node-2")
        ]
        self.threads.append(threading.Thread(target=self._plugin, daemon=True))

    def _record(
        self, kind: str, node: str, started: float, ok: bool, detail: str
    ) -> None:
        with self.lock:
            self.rows.append(
                {
                    "kind": kind,
                    "node": node,
                    "start": started,
                    "ms": round((time.time() - started) * 1000),
                    "ok": ok,
                    "detail": detail[:200],
                }
            )

    def _outcome(self, node: str, op: str) -> dict:
        """The outcome of a route started with async=1."""
        deadline = time.time() + 180
        while time.time() < deadline:
            try:
                # The node's one control listener is busy while a route waits on its frozen game thread: ask again.
                answer = self.bench.cluster.node(
                    node, f"/test-async-result?op={op}", timeout=30
                )
            except Exception:  # noqa: BLE001
                continue
            if answer.get("done"):
                return answer
            time.sleep(0.1)
        return {"error": "no outcome in 180 s"}

    def _banking(self, node: str) -> None:
        while not self.stop.is_set():
            started, op = time.time(), str(uuid.uuid4())
            try:
                self.bench.cluster.node(
                    node,
                    f"/banking-test-command?from={self.source}&to={self.sink}&amount=1"
                    f"&operationId={op}&timeoutMs=5000&async=1",
                    "POST",
                    timeout=60,
                )
                outcome = self._outcome(node, op)
                self._record(
                    "banking",
                    node,
                    started,
                    (outcome.get("result") or {}).get("success") is True,
                    json.dumps(outcome),
                )
            except Exception as error:  # noqa: BLE001 - a failed command is the finding
                self._record("banking", node, started, False, str(error))
            time.sleep(0.2)

    def _plugin(self) -> None:
        while not self.stop.is_set():
            started, op = time.time(), str(uuid.uuid4())
            try:
                self.bench.cluster.node(
                    "node-1", f"/plugin-global?run=swap&op={op}&async=1", timeout=60
                )
                outcome = self._outcome("node-1", op)
                self._record(
                    "plugin",
                    "node-1",
                    started,
                    (outcome.get("result") or {}).get("code") == "Success",
                    json.dumps(outcome),
                )
            except Exception as error:  # noqa: BLE001
                self._record("plugin", "node-1", started, False, str(error))
            time.sleep(0.5)

    def __enter__(self):
        for node in ("node-1", "node-2"):
            self.bench.cluster.node(
                node, f"/test-wa-command-burst?ownerId={self.burst}&ms=40000", "POST"
            )
        for thread in self.threads:
            thread.start()
        return self

    def __exit__(self, *_):
        self.stop.set()
        for thread in self.threads:
            thread.join(timeout=200)

    def bursts(self) -> dict:
        """Each node's game-thread burst, once it ended."""
        return {
            node: wait_until(
                lambda node=node: (lambda row: row if row.get("done") else None)(
                    self.bench.cluster.node(node, "/test-wa-command-burst")
                ),
                90,
                f"the burst on {node}",
            )
            for node in ("node-1", "node-2")
        }


def _register_plugin_command(bench, node: str) -> bool:
    try:
        return (
            bench.cluster.node(node, "/plugin-global?register=1", timeout=5).get(
                "registered"
            )
            is True
        )
    except Exception:  # noqa: BLE001 - not up yet
        return False


def _check_pause(bench, nodes, label):
    # Older release pairs use this bench too. Their Gateway only freezes global commands.
    if "maintenance-pause" not in (contract(Path(ARGS.old).expanduser()) or {}).get(
        "surfaces", {}
    ):
        return None

    def sample():
        try:
            rows = [
                bench.cluster.node(node, "/node-state", timeout=3) for node in nodes
            ]
        except (
            OSError,
            ClusterError,
        ):  # a server busy with its last save answers late: ask again
            return None
        if all(row.get("maintenanceId") and row["simulationHeld"] for row in rows):
            return [row["frame"] for row in rows]
        return None

    first = wait_until(sample, 10, f"{label} simulation pause", interval=0.1)
    time.sleep(0.25)
    second = wait_until(sample, 10, f"{label} simulation still paused", interval=0.1)
    bench.check(
        f"{label}: gameplay frames stopped on {nodes}",
        first == second,
        f"{first} -> {second}",
    )
    return first


def _check_resumed(bench, nodes, frames, label):
    if frames is None:
        return

    def resumed():
        try:
            rows = [
                bench.cluster.node(node, "/node-state", timeout=3) for node in nodes
            ]
        except (OSError, ClusterError):
            return False
        return all(
            not row["simulationHeld"] and row["frame"] > frame
            for row, frame in zip(rows, frames)
        )

    wait_until(resumed, 15, f"{label} simulation resume", interval=0.2)


class _WaData:
    """SE-3067: what only the World Authority's disk holds: the voxel journal and the mods' Storage files."""

    CUBE, CUBES = 16, [(x * 32, y * 32, 0) for x in range(2) for y in range(2)]

    def __init__(self, bench):
        self.bench, self.passes, self.files = bench, 0, []
        self.storage = self._node(
            "wa-1",
            "/voxel-test-spawn-asteroid?x=400000&y=400000&z=400000&radius=60&seed=23",
            "POST",
        )["name"]
        wait_until(lambda: self._hashes("node-1"), 300, "the asteroid on node-1")

    def _node(self, node: str, path: str, method: str = "GET"):
        return self.bench.cluster.node(node, path, method=method, timeout=60)

    def _hashes(self, node: str) -> list | None:
        try:
            return [
                self._node(
                    node,
                    f"/voxel-range-hash?storage={self.storage}&x={x}&y={y}&z={z}&size={self.CUBE}",
                )["hash"]
                for x, y, z in self.CUBES
            ]
        except Exception:  # noqa: BLE001 - the node does not hold the asteroid yet
            return None

    def _entries(self, wa: str) -> dict:
        """The journal's rows of the asteroid, sequence -> (operation, hash). A row whose cubes a later edit covers
        keeps its place and operation as an empty stub: no hash."""
        rows = self._node(wa, f"/voxel-journal-entries?storage={self.storage}")
        return {
            row["sequence"]: (
                row["operationId"],
                row["hash"] if row["payloadBytes"] else None,
            )
            for row in rows
        }

    def edit(self) -> None:
        self.passes += 1
        for x, y, z in self.CUBES:
            self._node(
                "node-1",
                f"/voxel-test-write?storage={self.storage}&x={x}&y={y}&z={z}&size={self.CUBE}"
                f"&content={40 + self.passes * 37 % 200}&material={1 + self.passes % 5}",
                "POST",
            )

    def before(self, wa: str) -> None:
        """Edits that the World Authority has and a Storage file. ``edit`` then writes just before the swap."""
        start = len(self._entries(wa))
        self.edit()
        self.rows = wait_until(
            lambda: (lambda rows: rows if len(rows) > start else None)(
                self._entries(wa)
            ),
            60,
            f"the edits in {wa}'s journal",
        )
        name = f"SE3067-{wa}-{self.passes}.txt"
        folder = self.bench.cluster.config.root / f"{wa}-data" / "Storage"
        folder.mkdir(parents=True, exist_ok=True)
        (folder / name).write_text(name)
        self.files.append(name)

    def after(self, wa: str, label: str) -> None:
        # The World Authority does not load the asteroid, so its journal is what is compared: it feeds every node.
        def settled():
            status = self._node("node-1", "/voxel-journal-status")
            return status.get("outboundQueued") == 0 and status.get("dirtyRanges") == 0

        try:
            sent = bool(wait_until(settled, 90, "node-1 to send its last edits"))
        except ClusterError:
            sent = False
        now = self._entries(wa)
        lost = {
            sequence: (row, now.get(sequence))
            for sequence, row in self.rows.items()
            if now.get(sequence) not in (row, (row[0], None))
        }
        self.bench.check(
            f"{label}: {wa} goes on with the journal of the slot before it",
            not lost,
            f"{len(self.rows)} rows before, lost or changed {json.dumps(lost)}",
        )
        self.bench.check(
            f"{label}: {wa} holds the edits made just before the swap too",
            sent and max(now, default=0) > max(self.rows),
            f"rows {sorted(self.rows)} before, {sorted(now)} after",
        )
        folder = self.bench.cluster.config.root / f"{wa}-data" / "Storage"
        missing = [name for name in self.files if not (folder / name).is_file()]
        self.bench.check(
            f"{label}: {wa} has the mods' Storage files",
            not missing,
            json.dumps(missing),
        )


def _swap(
    bench,
    old: str,
    new: str,
    source: int,
    sink: int,
    burst: int,
    moved: int,
    label: str,
    data: _WaData,
) -> int:
    """One swap from the serving World Authority ``old`` to the standby ``new`` under load; returns how many
    units the transfers have moved in all."""
    wait_until(
        lambda: _standby(bench) == new,
        300,
        f"{new} waiting as the standby World Authority",
    )
    data.before(old)
    with _Load(bench, source, sink, burst) as load:
        time.sleep(3)
        data.edit()
        asked = time.time()
        operation = _admin(bench, "POST", "/world-authority/swap", {"standby": new})
        regulars = ("node-1", "node-2")
        frames = _check_pause(bench, regulars, label)
        # The test plugin registers its global command at runtime: register it on the new World Authority as
        # soon as its control server answers, before the thaw sends it the queued commands.
        registered = False

        def done():
            nonlocal registered
            registered = registered or _register_plugin_command(bench, new)
            row = _admin(bench, "GET", f"/operations/{operation['operationId']}")
            return row if row["state"] in ("Succeeded", "Failed") else None

        result = wait_until(done, 180, f"the swap {label}")
        _check_resumed(bench, regulars, frames, label)
        time.sleep(5)
    rows = load.rows
    bursts = load.bursts()
    bench.record(
        f"swap-{label}", {"operation": result, "commands": rows, "bursts": bursts}
    )
    bench.check(
        f"{label}: no game-thread command failed or timed out",
        all(
            row["failed"] == 0 and row["timedOut"] == 0 and row["sent"] > 0
            for row in bursts.values()
        ),
        json.dumps(bursts),
    )
    phases = result.get("result") or {}
    bench.check(
        f"{label}: the swap succeeded",
        result["state"] == "Succeeded",
        json.dumps(result)[:500],
    )
    freeze = int(phases.get("freezeMs", -1))
    failed = [row for row in rows if not row["ok"]]
    during = [row for row in rows if row["start"] >= asked]
    held = [row for row in during if row["ms"] >= 1000]
    bench.check(
        f"{label}: no global command failed ({len(rows)} sent, {len(during)} after the freeze began)",
        not failed and len(during) > 0,
        json.dumps(failed[:5]),
    )
    bench.check(
        f"{label}: commands were held across the freeze, not refused",
        len(held) > 0,
        f"{len(held)} held, slowest {max((row['ms'] for row in rows), default=0)} ms",
    )
    bench.check(
        f"{label}: the freeze took {freeze} ms", 0 < freeze <= 30000, json.dumps(phases)
    )
    data.after(new, label)
    moved += sum(1 for row in rows if row["kind"] == "banking" and row["ok"])
    try:
        wait_until(
            lambda: _balance(bench, new, sink) == 1 + moved,
            60,
            f"{new} to hold every transfer",
        )
        exact = True
    except ClusterError:
        exact = False
    bench.check(
        f"{label}: the new World Authority holds every transfer exactly once ({moved})",
        exact,
        f"sink {_balance(bench, new, sink)}, source {_balance(bench, new, source)}",
    )
    process = bench.cluster.processes.get(old)
    try:
        code = process.wait(timeout=60) if process else None
    except Exception:  # noqa: BLE001 - still running is the failure
        code = "running"
    bench.check(
        f"{label}: the old World Authority exited cleanly", code == 0, str(code)
    )
    bench.exercised(
        **{
            f"freezeMs {label}": freeze,
            f"phases {label}": phases,
            f"bursts {label}": bursts,
            f"commands {label}": len(rows),
            f"slowestMs {label}": max((row["ms"] for row in rows), default=0),
        }
    )
    return moved


def wa_standby(bench) -> None:
    """SE-2096: the old World Authority with nodes on the new build hands over to a warm standby on the new build,
    then a standby on the old build takes it back. Global commands run on both nodes all along.
    """
    cluster = bench.cluster
    builds = assign(bench, {"wa-1": OLD, "wa-2": NEW, "node-1": NEW, "node-2": NEW})
    api = _join(bench)
    source = _account(bench, "swap source", "node-1", ("node-1", "node-2"), 1_000_000)
    sink = _account(bench, "swap sink", "node-2", ("node-1", "node-2"), 1)
    burst = _account(bench, "burst", "node-1", ("node-1", "node-2"), 1000)
    wait_until(
        lambda: _register_plugin_command(bench, "wa-1"),
        60,
        "the plugin command on wa-1",
    )
    data = _WaData(bench)
    spec = cluster.config.node_spec(
        "wa-2", max(node.epoch for node in cluster.config.nodes) + 1, role="WA"
    )
    cluster.config.nodes.append(spec)
    standby = {"CLUSTER_WA_STANDBY": "1"}
    cluster.config.node_env_by_id["wa-2"] = standby
    try:
        cluster.seed_sources(spec)
        cluster.start_node("wa-2")
        moved = _swap(
            bench, "wa-1", "wa-2", source, sink, burst, 0, f"{OLD}->{NEW}", data
        )
        builds["wa-1"] = OLD
        cluster.config.node_env_by_id["wa-1"] = standby
        cluster.start_node("wa-1")
        _swap(bench, "wa-2", "wa-1", source, sink, burst, moved, f"{NEW}->{OLD}", data)
        bench.check(
            "the client's character is alive after both swaps",
            _character(api) is not None,
        )
        _no_reconnect(bench, "WA standby swaps")
    finally:
        cluster.config.nodes.remove(spec)
        cluster.config.node_env_by_id.pop("wa-2", None)
        cluster.config.node_env_by_id.pop("wa-1", None)


def _contract_text(package: Path) -> str:
    """The build's contract as the Gateway reads it (name=writes:from-to;...)."""
    surfaces = contract(package)["surfaces"]
    return ";".join(
        f"{name}={row['writes']}:{row['reads'][0]}-{row['reads'][1]}"
        for name, row in surfaces.items()
    )


class _Watch:
    """Each client's character, polled while the Gateway is swapped: when it was last seen before the swap,
    when it came back (alive, in game), and what the client showed meanwhile."""

    def __init__(self, bench, clients: list[int]):
        self.bench, self.clients = bench, clients
        # Short calls of its own: the bench's client calls wait up to 180 s, longer than the outage it measures.
        self.apis = {
            client: RemoteAPI(
                bench.apis[client].base_url,
                username=REMOTE_USER,
                password=REMOTE_PASSWORD,
                timeout=3,
            )
            for client in clients
        }
        self.stop = threading.Event()
        self.rows = {
            client: {"lostAt": None, "backAt": None, "screens": set(), "last": None}
            for client in clients
        }
        # One thread per client: a client reloading its world stalls its calls for seconds, which must not hide
        # another client's outage.
        self.threads = [
            threading.Thread(target=self._run, args=(client,), daemon=True)
            for client in clients
        ]

    def _run(self, client: int) -> None:
        row, previous = self.rows[client], None
        while not self.stop.is_set():
            try:
                # In game: the world loaded (a loading client already reports its character) and the character lives.
                state = self.apis[client].get_state()
                character = (
                    self.apis[client].get_character() if state.get("ready") else None
                )
                row["last"] = {
                    "ready": state.get("ready"),
                    "state": character and character.get("state"),
                }
                # A new session starts its frame counter again: a reload that fell between two polls.
                frames, row["frames"] = state.get("frameCounter"), state.get(
                    "frameCounter"
                )
                if (
                    frames is not None
                    and previous is not None
                    and frames < previous
                    and row["lostAt"] is None
                ):
                    row["lostAt"] = time.time()
                previous = frames if frames is not None else previous
            except (
                Exception
            ) as error:  # noqa: BLE001 - busy while the client reconnects
                character = None
                row["last"] = type(error).__name__
            alive = bool(character) and character.get("state") != "dead"
            if not alive and row["lostAt"] is None:
                row["lostAt"] = time.time()
            if alive and row["lostAt"] is not None and row["backAt"] is None:
                row["backAt"] = time.time()
            if not alive:
                try:
                    row["screens"].update(
                        s.get("type") for s in self.apis[client].list_screens()
                    )
                except (
                    Exception
                ):  # noqa: BLE001 - the Remote API is busy while the client reloads
                    pass
            time.sleep(0.25)

    def __enter__(self):
        for thread in self.threads:
            thread.start()
        return self

    def __exit__(self, *_):
        self.stop.set()
        for thread in self.threads:
            thread.join(timeout=10)

    def report(self) -> dict:
        return {
            c: {**row, "screens": sorted(filter(None, row["screens"]))}
            for c, row in self.rows.items()
        }


def _gateway_swap(
    bench,
    launch: dict,
    source: int,
    sink: int,
    burst: int,
    moved: int,
    clients: list[int],
    to: str,
    label: str,
) -> int:
    """One Gateway swap onto the build ``to`` under load, as Quasar.Host runs it: the swap's old process exits,
    the new one starts on the same arguments (without --paused, as a managed Gateway) from the other package.
    """
    cluster = bench.cluster
    nodes = ("wa-1", "node-1", "node-2")
    pids = {node: cluster.processes[node].pid for node in nodes}
    before = _admin(bench, "GET", "/gateway/swap")
    package = Path(BUILDS[to][0]).parent
    dll = str(package / "registry/ClusterRegistry.dll")
    argv = [
        dll if arg.endswith("registry/ClusterRegistry.dll") else arg
        for arg in launch["argv"]
        if arg != "--paused"
    ]
    started = time.time()
    with _Watch(bench, clients) as watch, _Load(bench, source, sink, burst) as load:
        time.sleep(3)
        operation = _admin(
            bench, "POST", "/gateway/swap", {"compatibility": _contract_text(package)}
        )
        # As the pause begins: later the load's held commands block each node's one control listener until the thaw.
        frames = _check_pause(bench, nodes, label)
        code = cluster.processes["gateway"].wait(timeout=130)
        exited = time.time()
        cluster._spawn("gateway", argv, launch["env"])

        def thawed():
            try:
                row = _admin(bench, "GET", "/gateway/swap")
            except Exception:  # noqa: BLE001 - not listening yet
                return None
            return (
                row
                if row["instance"] != before["instance"]
                and not row["frozen"]
                and not row["running"]
                else None
            )

        status = wait_until(thawed, 130, f"the {label} Gateway to thaw", interval=0.2)
        _check_resumed(bench, nodes, frames, label)
        respawned = time.time()
        result = _admin(bench, "GET", f"/operations/{operation['operationId']}")
        try:
            wait_until(
                lambda: all(row["backAt"] for row in watch.rows.values()),
                240,
                f"every client back in its character after the {label} swap",
            )
        except ClusterError:
            print(
                f"  clients after the {label} swap: {json.dumps(watch.report())}",
                flush=True,
            )
            raise
        time.sleep(5)
    rows, bursts = load.rows, load.bursts()
    phases = status.get("lastSwap") or {}
    outages = {
        client: (
            round(row["backAt"] - row["lostAt"], 1)
            if row["backAt"] and row["lostAt"]
            else None
        )
        for client, row in watch.rows.items()
    }
    bench.record(
        f"gw-swap-{label}",
        {
            "operation": result,
            "status": status,
            "commands": rows,
            "bursts": bursts,
            "clients": {
                c: {**row, "screens": sorted(filter(None, row["screens"]))}
                for c, row in watch.rows.items()
            },
            "exitedS": round(exited - started, 1),
            "respawnedS": round(respawned - started, 1),
        },
    )
    bench.check(
        f"{label}: the swap succeeded and the old Gateway exited with 0",
        result["state"] == "Succeeded" and code == 0,
        f"exit {code} {json.dumps(result)[:400]}",
    )
    bench.check(
        f"{label}: the new Gateway resumed the freeze and thawed with every node linked",
        phases.get("linksBack") == "true" and int(phases.get("freezeMs", -1)) > 0,
        json.dumps(phases),
    )
    bench.check(
        f"{label}: no node restarted",
        all(
            cluster.processes[node].pid == pid
            and cluster.processes[node].poll() is None
            for node, pid in pids.items()
        ),
        json.dumps(pids),
    )
    bench.check(
        f"{label}: no game-thread command failed or timed out",
        all(
            row["failed"] == 0 and row["timedOut"] == 0 and row["sent"] > 0
            for row in bursts.values()
        ),
        json.dumps(bursts),
    )
    failed = [row for row in rows if not row["ok"]]
    held = [row for row in rows if row["start"] >= started + 3 and row["ms"] >= 1000]
    bench.check(
        f"{label}: no global command failed ({len(rows)} sent)",
        not failed and rows,
        json.dumps(failed[:5]),
    )
    bench.check(
        f"{label}: commands were held across the swap, not refused",
        len(held) > 0,
        f"{len(held)} held, slowest {max((row['ms'] for row in rows), default=0)} ms",
    )
    moved += sum(1 for row in rows if row["kind"] == "banking" and row["ok"])
    try:
        wait_until(
            lambda: _balance(bench, "wa-1", sink) == 1 + moved,
            60,
            "the World Authority to hold every transfer",
        )
        exact = True
    except ClusterError:
        exact = False
    bench.check(
        f"{label}: the World Authority holds every transfer exactly once ({moved})",
        exact,
        f"sink {_balance(bench, 'wa-1', sink)}",
    )
    bench.check(
        f"{label}: every client is back in its character on its own",
        all(outage is not None for outage in outages.values()),
        json.dumps(outages),
    )
    bench.exercised(
        **{
            f"freezeMs {label}": phases.get("freezeMs"),
            f"phases {label}": phases,
            f"clientOutageS {label}": outages,
            f"commands {label}": len(rows),
            f"slowestMs {label}": max((row["ms"] for row in rows), default=0),
        }
    )
    return moved


def gateway_swap(bench) -> None:
    """SE-2104: the Gateway on the old build is swapped onto the new build under load with two clients in game,
    then back. The nodes and the World Authority run the new build throughout."""
    cluster = bench.cluster
    assign(bench, {"wa-1": NEW, "node-1": NEW, "node-2": NEW})
    launch: dict = {}
    spawn = cluster._spawn

    def capture(name, argv, env, cwd=None):
        if name == "gateway" and not launch:
            launch.update(argv=list(argv), env=dict(env))
        return spawn(name, argv, env, cwd)

    cluster._spawn = capture
    api = _join(bench)
    second = CLIENT_ID + 1
    bench.start_client(second, remote_port=LEGACY_REMOTE_PORT + 1)
    bench.wait_spawned(second)
    clients = [CLIENT_ID, second]
    source = _account(bench, "swap source", "node-1", ("node-1", "node-2"), 1_000_000)
    sink = _account(bench, "swap sink", "node-2", ("node-1", "node-2"), 1)
    burst = _account(bench, "burst", "node-1", ("node-1", "node-2"), 1000)
    wait_until(
        lambda: _register_plugin_command(bench, "wa-1"),
        60,
        "the plugin command on wa-1",
    )
    moved = _gateway_swap(
        bench, launch, source, sink, burst, 0, clients, NEW, f"{OLD}->{NEW}"
    )
    _gateway_swap(
        bench, launch, source, sink, burst, moved, clients, OLD, f"{NEW}->{OLD}"
    )
    bench.check(
        "the first client's character is alive after both swaps",
        _character(api) is not None,
    )


def unit_aboard(bench) -> None:
    """SE-3067: a player aboard a ship that changes nodes between the two builds, both ways: seated, then standing."""
    import rotation_aboard_scenario as aboard

    assign(bench, {"wa-1": OLD, "node-1": OLD, "node-2": NEW})
    build = {"node-1": OLD, "node-2": NEW}
    api, unit = aboard.setup(bench)
    if not api or not unit:
        return
    times = {}
    for posture in ("seated", "standing"):
        if posture == "standing" and not aboard.stand_up(bench, api, unit):
            return
        time.sleep(5)
        source = aboard.owner(bench, unit)
        target = "node-2" if source == "node-1" else "node-1"
        label = f"{build.get(source)}->{build[target]}, {posture}"
        before = _character(api)
        started = time.time()
        bench.cluster.post(f"/registry/units/pin?unit={unit}&node={target}")

        def there():
            body = aboard.row(bench)
            return (
                aboard.owner(bench, unit) == target
                and body.get("Node") == target
                and not body.get("Transit")
                and aboard.node_at(bench, aboard.session(bench).get("backend"))
                == target
            )

        try:
            moved = bool(
                wait_until(
                    there,
                    120,
                    f"the ship, the body and the session on {target}",
                    interval=0.2,
                )
            )
        except ClusterError:
            moved = False
        times[label] = round(time.time() - started, 1)
        aboard.snapshot(bench, f"after-{posture}", unit)
        bench.check(
            f"{label}: the ship, its player and the session moved to {target} in {times[label]} s",
            moved,
            json.dumps({"owner": aboard.owner(bench, unit), "row": aboard.row(bench)})[
                :400
            ],
        )
        time.sleep(5)
        after = _character(api) or {}
        bench.check(
            f"{label}: the player is alive and still aboard, as before the move",
            aboard.row(bench).get("Carrier") == unit
            and (after.get("state") == "sitting")
            == ((before or {}).get("state") == "sitting"),
            json.dumps({"before": before, "after": after})[:400],
        )
    _no_reconnect(bench, "moves between the builds")
    bench.exercised(moveSeconds=times)


def _unit_flight(bench) -> None:
    """SE-3067: ships in mid-flight change nodes old -> new -> old."""
    import flight_handover_scenario as flight

    assign(bench, {"wa-1": OLD, "node-1": OLD, "node-2": NEW})
    flight.run(bench, ["script", "dock", "patrol"], "flip", proxies=False)


def unit_blocks(bench) -> None:
    """SE-3067: a unit with each functional block type (pistons, rotors and wheels with their tops) changes nodes
    old -> new -> old and is the same after each move. No node may fail at an end marker.
    """
    from scenarios_blocks import _setup, partitions_of, wait_settled

    assign(bench, {"wa-1": OLD, "node-1": OLD, "node-2": NEW})
    fixtures = _setup(bench)[2]
    units = sorted({unit for _, unit in partitions_of(bench, fixtures.grids).values()})
    # Both ways start from the same node.
    for unit in units:
        bench.cluster.post(f"/registry/units/pin?unit={unit}&node=node-1")
    _all_on(bench, units, "node-1")
    for target, label in (("node-2", f"{OLD}->{NEW}"), ("node-1", f"{NEW}->{OLD}")):
        time.sleep(5)
        before = fixtures.snapshot()
        for unit in units:
            bench.cluster.post(f"/registry/units/pin?unit={unit}&node={target}")
        _all_on(bench, units, target)
        wait_settled(bench, fixtures.grids)
        time.sleep(5)
        fixtures.compare(label, before, fixtures.snapshot())
        failing = {
            key: legs[label]
            for key, legs in fixtures.results.items()
            if legs.get(label, "").startswith("fail")
        }
        bench.check(
            f"{label}: each of {len(fixtures.rows)} block types is the same after its move",
            not failing,
            json.dumps(failing)[:3000],
        )
    markers = [
        line[:400]
        for node in ("node-1", "node-2")
        for line in (bench.cluster.config.root / f"{node}.log")
        .read_text(errors="replace")
        .splitlines()
        if "end marker of unit" in line
    ]
    bad = [
        line for line in markers if ": 200 " not in line or '"repeated":true' in line
    ]
    bench.check(
        "every end marker was applied at once",
        bool(markers) and not bad,
        json.dumps(bad)[:3000],
    )
    bench.exercised(units=len(units), endMarkers=len(markers))


def _all_on(bench, units: list[int], target: str) -> None:
    def there() -> bool:
        rows, held = {row["Unit"]: row for row in _owners(bench)}, bench.node_units(
            target
        )
        return all(
            rows[unit]["Node"] == target
            and not rows[unit]["Grant"]
            and held.get(unit, {}).get("role") == "sim"
            for unit in units
        )

    wait_until(there, 600, f"{len(units)} units on {target}")


def refused(bench) -> None:
    """Contracts that do not match: the Gateway refuses the new build's node, the old one serves."""
    assign(bench, {"wa-1": OLD, "node-1": OLD, "node-2": NEW})
    bench.cluster.kill()
    bench.cluster.prepare(wipe=True)
    bench.cluster.start(["wa-1", "node-1"])
    bench.cluster.wait_ready(nodes=["wa-1", "node-1"], serving=True)
    # Started after the others, so it needs the plugin list handed over: without it, it exits before it asks to join.
    nodes = {node.node_id: node for node in bench.cluster.config.nodes}
    bench.cluster.propagate_sources(nodes["wa-1"], [nodes["node-2"]])
    process = bench.cluster.start_node("node-2")
    pattern = r"Node admission rejected: compatibility: [^\"]+"
    try:
        line = wait_until(
            lambda: next(
                iter(
                    _lines(bench, "node-2", pattern) + _lines(bench, "gateway", pattern)
                ),
                None,
            ),
            300,
            "the admission refusal",
        )
    except ClusterError as error:
        line = None
        bench.check("the Gateway refused the new build's node", False, str(error))
    if line:
        bench.check("the Gateway refused the new build's node", True, line[-250:])
    try:
        process.wait(timeout=120)
        exited = True
    except Exception:  # noqa: BLE001 - still running is the failure
        exited = False
    bench.check("the refused node exited", exited)
    registered = json.dumps(bench.cluster.get("/registry/nodes"))
    bench.check(
        "the refused node is not registered",
        '"node-2"' not in registered,
        registered[:300],
    )
    api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    bench.check("a client still plays on the old node", _character(api) is not None)


SCENARIOS = {
    "MIX-WA-ROLL": (
        _wa_swap(OLD, NEW),
        "Old WA with new nodes, then the WA restarts on the new build",
        "mix",
    ),
    "MIX-WA-BACK": (
        _wa_swap(NEW, OLD),
        "New WA with old nodes, then the WA restarts on the old build",
        "mix",
    ),
    "MIX-WA-STANDBY": (
        wa_standby,
        "The WA swaps to a warm standby on the new build and back, under load",
        "mix",
    ),
    "MIX-UNIT-ABOARD": (
        unit_aboard,
        "A ship with a player aboard moves between the builds, both ways",
        "mix",
    ),
    "MIX-UNIT-FLIGHT": (
        _unit_flight,
        "Ships in mid-flight move between the builds, both ways",
        "mix",
    ),
    "MIX-UNIT-BLOCKS": (
        unit_blocks,
        "Every functional block type moves between the builds, both ways",
        "mix",
    ),
    "MIX-GW-SWAP": (
        gateway_swap,
        "The Gateway is swapped onto the new build and back, under load, two clients",
        "mix",
    ),
}
REFUSAL = {
    "MIX-REFUSED": (
        refused,
        "The Gateway refuses a build whose contract does not match",
        "mix",
    )
}


def main(args: argparse.Namespace) -> int:
    scenarios = REFUSAL if args.expect_refusal else SCENARIOS
    if args.list:
        for scenario, (_, title, _) in {**SCENARIOS, **REFUSAL}.items():
            print(f"{scenario:13} {title}")
        return 0
    unknown = [scenario for scenario in args.scenarios if scenario not in scenarios]
    if unknown:
        print(
            "unknown scenario(s): " + ", ".join(unknown) + " (see --list)",
            file=sys.stderr,
        )
        return 2
    old, new = (Path(value).expanduser().resolve() for value in (args.old, args.new))
    run_id = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ")
    results_root = (
        Path(args.results).expanduser()
        if args.results
        else HOST.results / f"mixed-{run_id}"
    )
    results_root.mkdir(parents=True, exist_ok=True)
    result_file = results_root / "mixed-bench.json"
    result = {
        "run": run_id,
        "host": os.uname().nodename,
        "old": identity(old, args.old_extra, args.old_label),
        "new": identity(new, args.new_extra, args.new_label),
        "expectRefusal": args.expect_refusal,
        # A selection proves less than the whole bench: only a complete run may gate a roll.
        "complete": not args.scenarios,
        "scenarios": [],
        "passed": False,
    }
    result["contract"] = mismatch(
        result["old"]["compatibility"], result["new"]["compatibility"]
    )

    def finish(passed: bool, reason: str = "") -> int:
        result["passed"], result["reason"] = passed, reason
        result_file.write_text(json.dumps(result, indent=2, default=str))
        if reason:
            print(reason)
        print(f"MIXED-BUILD {'PASS' if passed else 'FAIL'} {result_file}")
        return 0 if passed else 1

    if args.expect_refusal and result["contract"] is None:
        return finish(False, "the contracts match: nothing to refuse")
    if not args.expect_refusal and result["contract"] is not None:
        return finish(
            False, "the contracts do not match, no online roll: " + result["contract"]
        )

    report = doctor.check()
    if report["failures"]:
        return finish(
            False,
            "doctor: the host does not meet the contract: "
            + "; ".join(report["failures"]),
        )
    (results_root / "host.json").write_text(json.dumps(report, indent=2, default=str))

    for scenario in args.scenarios or list(scenarios):
        free = run_suite.free_gb()
        if free < HOST.min_free_gb:
            return finish(
                False,
                f"stopped before {scenario}: {free:.1f} GB available, below the {HOST.min_free_gb} GB floor",
            )
        function, title, tier = scenarios[scenario]

        def with_builds(bench, function=function):
            base = dict(
                bench.cluster.config.extra_plugins
            )  # the test plugin, built against the old package
            BUILDS[OLD] = (
                old / "plugins",
                _extras(args.old_extra, _test_plugin_for(base, old)),
            )
            BUILDS[NEW] = (
                new / "plugins",
                _extras(args.new_extra, _test_plugin_for(base, new)),
            )
            function(bench)

        outcome = run_scenario(with_builds, scenario, title, tier, results_root)
        result["scenarios"].append(
            {
                "scenario": scenario,
                "passed": outcome.passed,
                "seconds": outcome.seconds,
                "error": outcome.error,
                "exercised": outcome.exercised,
                "failed": [check.label for check in outcome.checks if not check.passed],
            }
        )
        print(
            f"{scenario}: {'PASS' if outcome.passed else 'FAIL'} ({outcome.seconds:.0f} s)",
            flush=True,
        )
        doctor.sweep_test_root()
        time.sleep(3)
    return finish(all(row["passed"] for row in result["scenarios"]))


if __name__ == "__main__":
    sys.exit(main(ARGS))
