"""Multi-host mode of the bench (SE-2190): with ``CLUSTER_MR=1`` every scenario's cluster spans the
main host (this one: Gateway, Registry, World Authority, some nodes) and the remote host of
``rigconfig`` (nodes only), and its second remote host when CLUSTER_MR_REMOTE2_HOST is set, through
a hosts file v2 and cluster-hostd (Docs/Gateway/NodeControl.md).

The bench calls three things:

* ``hosts_file`` before the cluster's Config is made: writes the scenario's hosts file;
* ``prepare`` before each start: the package, the test plugin and the plugin cache on each remote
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
import re
import shlex
import signal
import subprocess
import threading
import urllib.request
from pathlib import Path

from rigconfig import Remote, RigConfig, load

SSH = ["ssh", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10"]
MIRROR_SECONDS = 3.0

#: The package each remote host (by login) has a copy of.
_prepared_package: dict[str, str] = {}


def enabled() -> bool:
    return os.environ.get("CLUSTER_MR", "") == "1"


def ssh(config: RigConfig, script: str, timeout: float = 120, check: bool = True, host: Remote | None = None) -> str:
    """Run a script as a remote host's node login (the first remote host by default)."""
    login = (host or config.remotes[0]).ssh
    done = subprocess.run([*SSH, login, script], capture_output=True, text=True, timeout=timeout)
    if check and done.returncode:
        raise RuntimeError(f"{login}: {script[:120]} -> exit {done.returncode}: {done.stderr.strip()[-400:]}")
    return done.stdout


def signal_node(bench, node_id: str, sig: signal.Signals) -> str:
    """SIGSTOP or SIGCONT a node's own process wherever it runs: locally, or on a remote host over ssh (the node
    login owns its processes, no sudo). Returns "host:pid"."""
    pid = bench.cluster._node_pid(node_id)
    if pid:
        os.kill(pid, sig)
        return f"local:{pid}"
    config = load()
    pattern = shlex.quote(f"MagnetarInterim.*{re.escape(str(bench.cluster.config.root))}/{node_id}-data")
    for host in config.remotes:
        # The pgrep matches this script's own bash too; its comm is bash, so it is skipped like the launch wrapper.
        found = ssh(config, f'for p in $(pgrep -f {pattern}); do [ "$(cat /proc/$p/comm 2>/dev/null)" != bash ] '
                            f'&& echo $p; done', check=False, host=host).split()
        if found:
            ssh(config, f"kill -{sig.name.removeprefix('SIG')} {found[0]}", host=host)
            return f"{host.side.name}:{found[0]}"
    raise RuntimeError(f"no process of {node_id} found on any host")


def rsync(
    config: RigConfig, source: str, target: str, *options: str, pull: bool = False, host: Remote | None = None
) -> None:
    remote = f"{(host or config.remotes[0]).ssh}:{source if pull else target}"
    argv = ["rsync", "-a", *options, "-e", " ".join(SSH), remote if pull else source, target if pull else remote]
    done = subprocess.run(argv, capture_output=True, text=True, timeout=1800)
    if done.returncode not in (0, 23, 24):  # 23/24: some files vanished or were partial, fine for logs
        raise RuntimeError(f"rsync {source} -> {target}: {done.stderr.strip()[-400:]}")


def hosts_file(run_root: Path, regular_nodes: int, spare_nodes: int) -> Path:
    """The scenario's hosts file: each remote host serves its CLUSTER_MR_REMOTE*_SERVING of the
    scenario's regular nodes, the main host the rest plus the spares and the World Authority."""
    config = load()
    # The remote hosts start with no serving node and get their share once the main host's nodes serve
    # (start_remote_nodes): the first serving node recovers every seed partition, so this keeps the
    # fixture on node-1 on the main host, as the scenarios expect, and node-2 empty on the remote.
    main = max(regular_nodes - sum(shares(regular_nodes)), 1)
    slots = config.port_slots
    data = {
        "version": 2,
        "gateway": config.main.name,
        "worldAuthority": config.main.name,
        # Tunnel mode: the region relay's Direct frontend binds the underlay (_relay_endpoint), and the Gateway
        # refuses a Direct bind outside the internal networks, so the underlay's network is one of them too.
        "network": {"internalNetworks": [config.network, *_underlay_network()], "portBase": config.port_base},
        "hosts": {
            config.main.name: {
                "serving": main,
                "spares": spare_nodes,
                "address": config.main.address,
                "ssh": "local",
                "runRoot": str(run_root),
                "portSlots": slots,
            },
        },
    }
    for host in config.remotes:
        data["hosts"][host.side.name] = {
            "serving": 0,
            "spares": 0,
            "address": host.side.address,
            "ssh": host.ssh,
            "runRoot": str(run_root),
            "portSlots": slots,
            "serverEnv": f"{host.dir}/server-env.sh",
        }
    if regions():
        # A region per host (SE-2194): the main host's relay is the main one, each remote host runs a region relay
        # with a Direct Transport frontend on its own address (no Steam entry). The region link's round trip is
        # netem's main<->remote delay; the remote hosts' pair delay is no region link (relays talk to the Registry).
        data["hosts"][config.main.name]["region"] = MAIN_REGION
        data["gateways"] = [{"host": config.main.name}]
        for host, region in zip(config.remotes, REMOTE_REGIONS):
            data["hosts"][host.side.name]["region"] = region
            data["gateways"].append({"host": host.side.name, "direct": _relay_endpoint(config, host) or True})
        delayed = os.environ.get("CLUSTER_MR_DELAYED") == "1"
        data["network"]["regionLink"] = {"rttMs": 2 * (config.delay_ms + config.jitter_ms) if delayed else 0}
        # CLUSTER_MR_RESERVE="far=8,west=7": per-region slot reserves at admission (SE-2196, hosts file "regions").
        if os.environ.get("CLUSTER_MR_RESERVE"):
            data["regions"] = {name.strip(): {"reserve": int(count)} for name, count in
                               (pair.split("=") for pair in os.environ["CLUSTER_MR_RESERVE"].split(","))}
        if os.environ.get("CLUSTER_MR_HOLD_SECONDS"):
            data["network"]["regionLink"]["holdSeconds"] = int(os.environ["CLUSTER_MR_HOLD_SECONDS"])
    path = run_root.parent / f"hosts-{run_root.name}.json"
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, indent=1) + "\n")
    return path


MAIN_REGION, REMOTE_REGION, REMOTE2_REGION = "home", "far", "west"
REMOTE_REGIONS = (REMOTE_REGION, REMOTE2_REGION)


def regions() -> bool:
    """CLUSTER_MR_REGIONS=1: each remote host is a region of its own with a region relay."""
    return enabled() and os.environ.get("CLUSTER_MR_REGIONS") == "1"


def host_count() -> int:
    """Hosts of the run from the environment alone (usable at import time, before the rig's settings are complete)."""
    return 3 if os.environ.get("CLUSTER_MR_REMOTE2_HOST", "").strip() else 2


def region_names() -> list[str]:
    """The run's regions, the main one first."""
    return [MAIN_REGION, *REMOTE_REGIONS[: len(load().remotes)]]


def _underlay_network() -> list[str]:
    """Tunnel mode: CLUSTER_MR_UNDERLAY_NETWORK, the network the tunnel runs over (the hosts' LAN), by default just
    the two underlay addresses."""
    if os.environ.get("CLUSTER_MR_TUNNEL") != "wg":
        return []
    if os.environ.get("CLUSTER_MR_UNDERLAY_NETWORK"):
        return [os.environ["CLUSTER_MR_UNDERLAY_NETWORK"]]
    return [f"{os.environ[k]}/32" for k in ("CLUSTER_MR_UNDERLAY_MAIN", "CLUSTER_MR_UNDERLAY_REMOTE") if os.environ.get(k)]


def _relay_endpoint(config, host) -> str | None:
    """Tunnel mode (two hosts): the region relay binds the remote host's underlay address, so the region's players
    reach it outside the VPN, as they would on the relay host's public address, and a cut of the tunnel cuts the
    region link and not their link to their relay. None otherwise ("direct": true, the host's own address)."""
    underlay = os.environ.get("CLUSTER_MR_UNDERLAY_REMOTE") if os.environ.get("CLUSTER_MR_TUNNEL") == "wg" else None
    return f"{underlay}:{27116 + config.port_base}" if underlay and host is config.remotes[0] else None


def region_listen(region: str = REMOTE_REGION) -> str | None:
    """A region relay's Direct Transport endpoint (hosts file "direct": true); None for the main region, whose
    relay is the bench's default gateway."""
    config = load()
    if region == MAIN_REGION:
        return None
    host = config.remotes[REMOTE_REGIONS.index(region)]
    return _relay_endpoint(config, host) or f"{host.side.address}:{27116 + config.port_base}"


def client_gateway() -> str | None:
    """With CLUSTER_MR_CLIENT_REGION set, the relay of that region is where a scenario's clients join by default, so a
    single-host scenario runs its player through a region relay (SE-2199). None: the bench's main relay."""
    region = os.environ.get("CLUSTER_MR_CLIENT_REGION")
    return region_listen(region) if region and enabled() else None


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


def shares(regular_nodes: int) -> list[int]:
    """Each remote host's serving nodes, in order; the main host keeps at least one."""
    left, out = max(regular_nodes - 1, 0), []
    for host in load().remotes:
        out.append(min(host.serving, left))
        left -= out[-1]
    return out


def remote_share(regular_nodes: int) -> int:
    return shares(regular_nodes)[0]


def start_remote_nodes(cluster, regular_nodes: int, timeout: float = 600) -> None:
    """Raise each remote host to its share of serving nodes, one host after the other (so node-2 is on the first),
    and wait until they serve."""
    for host, share in zip(load().remotes, shares(regular_nodes)):
        if share:
            cluster.nodes_set(host.side.name, serving=share)
            cluster.wait_ready_multi_host(timeout)


def server_env(config: RigConfig, package: str, cache: str, host: Remote | None = None) -> str:
    """What the remote host sources before its cluster CLI runs: the same package and test plugin as
    here (at the remote paths), the remote's own game install and Magnetar."""
    host = host or config.remotes[0]
    lines = [
        "# written by the SE-2190 rig (Test/multiregion/remote.py) for every run; do not edit",
        # CLUSTER_MR_REMOTE*_EXPORTS ("HOME=/srv/x DOTNET_CLI_HOME=/srv/x"), first, so $HOME below follows it: a
        # host whose test files must all stay in one folder points HOME there (SE-2199, the US region host).
        *(f"export {item}" for item in host.env("EXPORTS").split()),
        "export SPACE_ENGINEERS_SERVER=$HOME/.steam/steam/steamapps/common/SpaceEngineersDedicatedServer",
        # Expanded here: the remote shell does not have CLUSTER_MR_REMOTE*_MAGNETAR.
        "export MAGNETAR_HOME="
        + (shlex.quote(host.env("MAGNETAR")) if host.env("MAGNETAR") else "$HOME/.config/Magnetar"),
        f"export MAGNETAR_GITHUB_CACHE={shlex.quote(cache)}",
        f"export CLUSTER_ARCHIVE={shlex.quote(package)}",
        f"export DIRECT_TRANSPORT_SOURCE={shlex.quote(os.environ.get('DIRECT_TRANSPORT_SOURCE', 'hub'))}",
        "export DOTNET_CLI_TELEMETRY_OPTOUT=1",
        # The main host's hub snapshot, so both hosts run the same hub pins and a remote node needs
        # no hub fetch (cluster.seed_sources).
        f"export CLUSTER_PREWARM_SOURCES={shlex.quote(host.dir + '/hub-snapshot')}",
    ]
    if os.environ.get("CLUSTER_EXTRA_PLUGINS"):
        lines.append(f"export CLUSTER_EXTRA_PLUGINS={shlex.quote(os.environ['CLUSTER_EXTRA_PLUGINS'])}")
    dotnet = host.env("DOTNET_ROOT")
    if dotnet:
        lines += [f"export DOTNET_ROOT={shlex.quote(dotnet)}", f"export PATH={shlex.quote(dotnet)}:$PATH"]
    return "\n".join(lines) + "\n"


def push_snapshot(config: RigConfig, sources: Path, host: Remote | None = None) -> None:
    """This run's World Authority hub snapshot (Magnetar Sources: sources.xml + Hubs/) to the remote's
    CLUSTER_PREWARM_SOURCES, so a remote node pins exactly what the main host's nodes pin. Never an
    older snapshot: a node whose pins are not in the plugin cache fetches them, and offline that fails."""
    host = host or config.remotes[0]
    snapshot = shlex.quote(f"{host.dir}/hub-snapshot")
    ssh(config, f"rm -rf {snapshot} && mkdir -p {snapshot}", host=host)
    rsync(config, f"{sources}/", f"{host.dir}/hub-snapshot", "--delete", host=host)


def prepare(run_root: Path, package: Path, test_root: Path) -> None:
    """Make the remote hosts ready for this scenario's start (idempotent, cheap after the first)."""
    config = load()
    for host in config.remotes:
        _prepare_host(config, host, run_root, package, test_root)


def _prepare_host(config: RigConfig, host: Remote, run_root: Path, package: Path, test_root: Path) -> None:
    remote_package = f"{host.dir}/package/{package.name}"
    # The netns bed is one machine: the remote shares the bench's cache, as nodes on one host do.
    shared = os.environ.get("CLUSTER_MR_BED") == "netns" and os.environ.get("MAGNETAR_GITHUB_CACHE")
    cache = os.environ["MAGNETAR_GITHUB_CACHE"] if shared else f"{host.dir}/magnetar-github"
    if _prepared_package.get(host.ssh) != str(package):
        ssh(config, f"mkdir -p {shlex.quote(remote_package)} {shlex.quote(cache)}", host=host)
        rsync(config, f"{package}/", remote_package, "--delete", "--checksum", host=host)
        _prepared_package[host.ssh] = str(package)
    # The bench's own plugin cache (hostenv._isolate_magnetar_cache), which the warm-up of this host
    # filled; the remote nodes then compile the same pins and need no network for them.
    local_cache = os.environ.get("MAGNETAR_GITHUB_CACHE", "")
    if local_cache and Path(local_cache).is_dir() and not shared:
        rsync(config, f"{local_cache}/", cache, host=host)
        # The manifests name the bench's paths; point them at this host's copy, or a remote node
        # downloads linux-compat again (hostenv.repoint_cached_assets).
        quoted = shlex.quote(cache)
        ssh(config, f"for m in {quoted}/*/manifest.xml; do [ -e \"$m\" ] && "
                    f"sed -i -E 's#<Path>[^<]*/([^/<]+-[0-9a-f]{{8}}/)#<Path>'{quoted}'/\\1#g' \"$m\"; done; true", host=host)
    plugin = test_root / "test-plugin"
    if plugin.is_dir():  # the same absolute path on every host, so CLUSTER_EXTRA_PLUGINS carries over
        ssh(config, f"mkdir -p {shlex.quote(str(plugin))}", host=host)
        rsync(config, f"{plugin}/", str(plugin), "--delete", host=host)
    env = server_env(config, remote_package, cache, host)
    ssh(
        config,
        f"mkdir -p {shlex.quote(host.dir)} && cat > {shlex.quote(host.dir)}/server-env.sh <<'EOF'\n{env}EOF",
        host=host,
    )
    # A stopped scenario leaves its node dirs behind; the start refuses a busy host, and a fresh start
    # must not see an earlier start's node data.
    root = shlex.quote(str(run_root))
    if not str(run_root).startswith(str(test_root) + "/"):
        raise RuntimeError(f"{run_root} is not under the test root {test_root}")
    ssh(config, f"rm -rf {root} && mkdir -p {root}", host=host)


def node_specs(cluster, run_root: Path) -> list:
    """The cluster's live nodes on every host as the bench's NodeSpecs. A multi-host start leaves only the
    World Authority in the local Config (cluster-hostd plans the regular nodes), but the scenarios look
    nodes up by id for their endpoints."""
    from cluster import NodeSpec

    config = load()
    sides = [(json.loads((run_root / "node-set.json").read_text()), config.main.address)]
    for host in config.remotes:
        text = ssh(config, f"cat {shlex.quote(str(run_root))}/node-set.json 2>/dev/null || true", host=host)
        sides.append((json.loads(text) if text.strip() else {"nodes": []}, host.side.address))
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
        for host in self.config.remotes:
            try:
                rsync(self.config, f"{self.run_root}/", str(self.run_root), *self.INCLUDE, pull=True, host=host)
            except Exception as error:  # evidence only, never a gate
                print(f"  (remote log mirror {host.side.name}: {error})")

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
                    for host in self.config.remotes:
                        push_snapshot(self.config, sources, host)
                    pushed = stamp
                except Exception as error:
                    print(f"  (hub snapshot to a remote host: {error})")

    def stop(self) -> None:
        self._stop.set()
        self._thread.join(timeout=30)
        self.sync()


def collect(run_root: Path, evidence: Path) -> list[str]:
    """Each remote host's own files of the run into the evidence: hostd log, hosts and launch spec."""
    config = load()
    files = []
    for host in config.remotes:
        target = evidence / f"remote-{host.side.name}"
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
                host=host,
            )
        except Exception as error:
            print(f"  (collecting remote logs {host.side.name}: {error})")
        files += [str(path.relative_to(evidence)) for path in sorted(target.rglob("*")) if path.is_file()]
    return files
