"""Two-host mode of the bench (SE-2190): with ``CLUSTER_MR=1`` every scenario's cluster spans the
main host (this one: Gateway, Registry, World Authority, some nodes) and the remote host of
``rigconfig`` (nodes only), through a hosts file v2 and cluster-hostd (Docs/Gateway/NodeControl.md).

The bench calls three things:

* ``hosts_file`` before the cluster's Config is made: writes the scenario's hosts file;
* ``prepare`` before each start: the package, the test plugin and the plugin cache on the remote
  host, its server env, and a wiped remote run root;
* ``LogMirror``: copies the remote nodes' stdout and game logs into the local run root every few
  seconds, so the checks that read ``<node>.log`` and ``<node>-data/SpaceEngineersDedicated_*.log``
  see remote nodes too; ``collect`` takes the remote host's own logs into the evidence at the end.

The run root has to be the same absolute path on both hosts (a hosts file v2 rule), so
CLUSTER_TEST_ROOT must name a path both logins can create, like one under /var/tmp.
"""

from __future__ import annotations

import json
import os
import shlex
import subprocess
import threading
import urllib.request
from pathlib import Path

from rigconfig import RigConfig, load

SSH = ["ssh", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10"]
MIRROR_SECONDS = 3.0

_prepared_package: str | None = None


def enabled() -> bool:
    return os.environ.get("CLUSTER_MR", "") == "1"


def ssh(config: RigConfig, script: str, timeout: float = 120, check: bool = True) -> str:
    done = subprocess.run([*SSH, config.remote_ssh, script], capture_output=True, text=True, timeout=timeout)
    if check and done.returncode:
        raise RuntimeError(
            f"{config.remote_ssh}: {script[:120]} -> exit {done.returncode}: {done.stderr.strip()[-400:]}"
        )
    return done.stdout


def rsync(config: RigConfig, source: str, target: str, *options: str, pull: bool = False) -> None:
    remote = f"{config.remote_ssh}:{source if pull else target}"
    argv = ["rsync", "-a", *options, "-e", " ".join(SSH), remote if pull else source, target if pull else remote]
    done = subprocess.run(argv, capture_output=True, text=True, timeout=1800)
    if done.returncode not in (0, 23, 24):  # 23/24: some files vanished or were partial, fine for logs
        raise RuntimeError(f"rsync {source} -> {target}: {done.stderr.strip()[-400:]}")


def hosts_file(run_root: Path, regular_nodes: int, spare_nodes: int) -> Path:
    """The scenario's hosts file: the remote host serves CLUSTER_MR_REMOTE_SERVING of the scenario's
    regular nodes, the main host the rest plus the spares and the World Authority."""
    config = load()
    # The remote host starts with no serving node and gets its share once the main host's nodes serve
    # (start_remote_nodes): the first serving node recovers every seed partition, so this keeps the
    # fixture on node-1 on the main host, as the scenarios expect, and node-2 empty on the remote.
    main = max(regular_nodes - remote_share(regular_nodes), 1)
    slots = config.port_slots
    data = {
        "version": 2,
        "gateway": config.main.name,
        "worldAuthority": config.main.name,
        "network": {"internalNetworks": [config.network], "portBase": config.port_base},
        "hosts": {
            config.main.name: {
                "serving": main,
                "spares": spare_nodes,
                "address": config.main.address,
                "ssh": "local",
                "runRoot": str(run_root),
                "portSlots": slots,
            },
            config.remote.name: {
                "serving": 0,
                "spares": 0,
                "address": config.remote.address,
                "ssh": config.remote_ssh,
                "runRoot": str(run_root),
                "portSlots": slots,
                "serverEnv": f"{config.remote_dir}/server-env.sh",
            },
        },
    }
    if regions():
        # Two regions (SE-2194): the main host's relay is the main one, the remote host runs a region relay with a
        # Direct Transport frontend on its own address (no Steam entry). The region link's round trip is netem's.
        data["hosts"][config.main.name]["region"] = MAIN_REGION
        data["hosts"][config.remote.name]["region"] = REMOTE_REGION
        data["gateways"] = [{"host": config.main.name}, {"host": config.remote.name, "direct": True}]
        delayed = os.environ.get("CLUSTER_MR_DELAYED") == "1"
        data["network"]["regionLink"] = {"rttMs": 2 * (config.delay_ms + config.jitter_ms) if delayed else 0}
        if os.environ.get("CLUSTER_MR_HOLD_SECONDS"):
            data["network"]["regionLink"]["holdSeconds"] = int(os.environ["CLUSTER_MR_HOLD_SECONDS"])
    path = run_root.parent / f"hosts-{run_root.name}.json"
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, indent=1) + "\n")
    return path


MAIN_REGION, REMOTE_REGION = "home", "far"


def regions() -> bool:
    """CLUSTER_MR_REGIONS=1: the remote host is a region of its own with a region relay."""
    return enabled() and os.environ.get("CLUSTER_MR_REGIONS") == "1"


def region_listen() -> str:
    """The remote region relay's Direct Transport endpoint (hosts file "direct": true)."""
    config = load()
    return f"{config.remote.address}:{27116 + config.port_base}"


class NodeToken(urllib.request.BaseHandler):
    """A multi-host start's nodes answer their LAN-bound control endpoints only with the admin token. Scenarios
    written for one host call them with plain urllib; this adds the token to exactly those endpoints."""

    def __init__(self, cluster) -> None:
        self.cluster = cluster

    def http_request(self, request):
        token = self.cluster.config.admin_token()
        if token and not request.has_header("Authorization") and request.host in {
            node.control for node in self.cluster.config.nodes
        }:
            request.add_unredirected_header("Authorization", "Bearer " + token)
        return request


def install_node_token(cluster) -> None:
    urllib.request.install_opener(urllib.request.build_opener(NodeToken(cluster)))


def remote_share(regular_nodes: int) -> int:
    return min(load().remote_serving, max(regular_nodes - 1, 0))


def start_remote_nodes(cluster, regular_nodes: int, timeout: float = 600) -> None:
    """Raise the remote host to its share of serving nodes and wait until they serve."""
    share = remote_share(regular_nodes)
    if share:
        cluster.nodes_set(load().remote.name, serving=share)
        cluster.wait_ready_multi_host(timeout)


def server_env(config: RigConfig, package: str, cache: str) -> str:
    """What the remote host sources before its cluster CLI runs: the same package and test plugin as
    here (at the remote paths), the remote's own game install and Magnetar."""
    lines = [
        "# written by the SE-2190 rig (Test/multiregion/remote.py) for every run; do not edit",
        "export SPACE_ENGINEERS_SERVER=$HOME/.steam/steam/steamapps/common/SpaceEngineersDedicatedServer",
        # Expanded here: the remote shell does not have CLUSTER_MR_REMOTE_MAGNETAR.
        "export MAGNETAR_HOME="
        + (shlex.quote(os.environ["CLUSTER_MR_REMOTE_MAGNETAR"]) if os.environ.get("CLUSTER_MR_REMOTE_MAGNETAR") else "$HOME/.config/Magnetar"),
        f"export MAGNETAR_GITHUB_CACHE={shlex.quote(cache)}",
        f"export CLUSTER_ARCHIVE={shlex.quote(package)}",
        f"export DIRECT_TRANSPORT_SOURCE={shlex.quote(os.environ.get('DIRECT_TRANSPORT_SOURCE', 'hub'))}",
        "export DOTNET_CLI_TELEMETRY_OPTOUT=1",
        # The main host's hub snapshot, so both hosts run the same hub pins and a remote node needs
        # no hub fetch (cluster.seed_sources).
        f"export CLUSTER_PREWARM_SOURCES={shlex.quote(config.remote_dir + '/hub-snapshot')}",
    ]
    if os.environ.get("CLUSTER_EXTRA_PLUGINS"):
        lines.append(f"export CLUSTER_EXTRA_PLUGINS={shlex.quote(os.environ['CLUSTER_EXTRA_PLUGINS'])}")
    dotnet = os.environ.get("CLUSTER_MR_REMOTE_DOTNET_ROOT", "")
    if dotnet:
        lines += [f"export DOTNET_ROOT={shlex.quote(dotnet)}", f"export PATH={shlex.quote(dotnet)}:$PATH"]
    return "\n".join(lines) + "\n"


def push_snapshot(config: RigConfig, sources: Path) -> None:
    """This run's World Authority hub snapshot (Magnetar Sources: sources.xml + Hubs/) to the remote's
    CLUSTER_PREWARM_SOURCES, so a remote node pins exactly what the main host's nodes pin. Never an
    older snapshot: a node whose pins are not in the plugin cache fetches them, and offline that fails."""
    ssh(
        config,
        f"rm -rf {shlex.quote(config.remote_dir)}/hub-snapshot && mkdir -p {shlex.quote(config.remote_dir)}/hub-snapshot",
    )
    rsync(config, f"{sources}/", f"{config.remote_dir}/hub-snapshot", "--delete")


def prepare(run_root: Path, package: Path, test_root: Path) -> None:
    """Make the remote host ready for this scenario's start (idempotent, cheap after the first)."""
    global _prepared_package
    config = load()
    remote_package = f"{config.remote_dir}/package/{package.name}"
    # The netns bed is one machine: the remote shares the bench's cache, as nodes on one host do.
    shared = os.environ.get("CLUSTER_MR_BED") == "netns" and os.environ.get("MAGNETAR_GITHUB_CACHE")
    cache = os.environ["MAGNETAR_GITHUB_CACHE"] if shared else f"{config.remote_dir}/magnetar-github"
    if _prepared_package != str(package):
        ssh(config, f"mkdir -p {shlex.quote(remote_package)} {shlex.quote(cache)}")
        rsync(config, f"{package}/", remote_package, "--delete", "--checksum")
        _prepared_package = str(package)
    # The bench's own plugin cache (hostenv._isolate_magnetar_cache), which the warm-up of this host
    # filled; the remote nodes then compile the same pins and need no network for them.
    local_cache = os.environ.get("MAGNETAR_GITHUB_CACHE", "")
    if local_cache and Path(local_cache).is_dir() and not shared:
        rsync(config, f"{local_cache}/", cache)
    plugin = test_root / "test-plugin"
    if plugin.is_dir():  # the same absolute path on both hosts, so CLUSTER_EXTRA_PLUGINS carries over
        ssh(config, f"mkdir -p {shlex.quote(str(plugin))}")
        rsync(config, f"{plugin}/", str(plugin), "--delete")
    env = server_env(config, remote_package, cache)
    ssh(
        config,
        f"mkdir -p {shlex.quote(config.remote_dir)} && cat > {shlex.quote(config.remote_dir)}/server-env.sh"
        f" <<'EOF'\n{env}EOF",
    )
    # A stopped scenario leaves its node dirs behind; the start refuses a busy host, and a fresh start
    # must not see an earlier start's node data.
    root = shlex.quote(str(run_root))
    if not str(run_root).startswith(str(test_root) + "/"):
        raise RuntimeError(f"{run_root} is not under the test root {test_root}")
    ssh(config, f"rm -rf {root} && mkdir -p {root}")


def node_specs(cluster, run_root: Path) -> list:
    """The cluster's live nodes on both hosts as the bench's NodeSpecs. A multi-host start leaves only the
    World Authority in the local Config (cluster-hostd plans the regular nodes), but the scenarios look
    nodes up by id for their endpoints."""
    from cluster import NodeSpec

    config = load()
    remote_text = ssh(config, f"cat {shlex.quote(str(run_root))}/node-set.json 2>/dev/null || true")
    sides = [
        (json.loads((run_root / "node-set.json").read_text()), config.main.address),
        (json.loads(remote_text) if remote_text.strip() else {"nodes": []}, config.remote.address),
    ]
    specs = {}
    for data, address in sides:
        for entry in data.get("nodes", []):
            if entry.get("retired"):
                continue
            slot, base = entry["slot"], config.port_base
            specs[entry["id"]] = NodeSpec(
                entry["id"],
                entry.get("epoch", slot),
                f"{address}:{28416 + base + slot}",
                f"{address}:{29416 + base + slot}",
                role=entry.get("role", "regular"),
            )
    return sorted(specs.values(), key=lambda spec: (spec.role == "WA", spec.node_id))


class LogMirror:
    """Copies the remote nodes' logs into the local run root until stopped."""

    INCLUDE = [
        "--include=node-*.log",
        "--include=node-*.log.*",
        "--include=node-*-data/",
        "--include=node-*-data/SpaceEngineersDedicated_*.log",
        "--exclude=*",
    ]

    def __init__(self, run_root: Path):
        self.run_root = run_root
        self.config = load()
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._loop, daemon=True, name="mr-log-mirror")

    def start(self) -> "LogMirror":
        self._thread.start()
        return self

    def sync(self) -> None:
        try:
            rsync(self.config, f"{self.run_root}/", str(self.run_root), *self.INCLUDE, pull=True)
        except Exception as error:  # evidence only, never a gate
            print(f"  (remote log mirror: {error})")

    def _loop(self) -> None:
        pushed = None
        while not self._stop.wait(MIRROR_SECONDS):
            self.sync()
            sources = self.run_root / "wa-1-magnetar" / "Sources"
            try:
                stamp = (sources / "sources.xml").stat().st_mtime if (sources / "Hubs").is_dir() else None
            except OSError:
                stamp = None
            if stamp is not None and stamp != pushed:
                try:
                    push_snapshot(self.config, sources)
                    pushed = stamp
                except Exception as error:
                    print(f"  (hub snapshot to the remote host: {error})")

    def stop(self) -> None:
        self._stop.set()
        self._thread.join(timeout=30)
        self.sync()


def collect(run_root: Path, evidence: Path) -> list[str]:
    """The remote host's own files of the run into the evidence: hostd log, hosts and launch spec."""
    config = load()
    target = evidence / f"remote-{config.remote.name}"
    target.mkdir(parents=True, exist_ok=True)
    try:
        rsync(
            config,
            f"{run_root}/",
            str(target),
            "--include=*.log",
            "--include=hostd/",
            "--include=hostd/*.json",
            "--include=hostd-status.json",
            "--exclude=*",
            pull=True,
        )
    except Exception as error:
        print(f"  (collecting remote logs: {error})")
    return [str(path.relative_to(evidence)) for path in sorted(target.rglob("*")) if path.is_file()]
