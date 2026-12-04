"""The multi-host rig's settings, from the environment or Test/host.env (see host.env.example,
"Multi-region rig"). The main host is the one that runs the suite: Gateway, Registry, World
Authority and its share of the nodes. The remote host runs nodes only, and so does the optional
second remote host (CLUSTER_MR_REMOTE2_*, a third region)."""

from __future__ import annotations

import os
import sys
from dataclasses import dataclass, field
from pathlib import Path

TEST_DIR = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(TEST_DIR))

import hostenv  # noqa: E402  (loads host.env into os.environ)


@dataclass
class Side:
    name: str  # the host's name in the hosts file (the main one must be this host's name)
    address: str  # LAN address, an IP literal
    sudo: str  # login with passwordless sudo for tc, "local", or "none" (no qdisc here, see netem.legs)
    login: str = ""  # login for commands without sudo (measuring) when sudo is "none"


@dataclass
class Remote:
    """A host that runs nodes only: its side, the login its nodes run as and its rig directory."""

    side: Side
    ssh: str
    dir: str
    serving: int
    prefix: str  # its env var prefix, for per-host extras like _MAGNETAR and _DOTNET_ROOT

    def env(self, key: str) -> str:
        return os.environ.get(f"{self.prefix}_{key}", "")


@dataclass
class RigConfig:
    main: Side
    remote: Side
    remote_ssh: str  # the login the remote nodes run as
    remote_dir: str  # rig files on the remote host: package copy, test plugin, server env
    network: str  # CIDR holding both addresses
    port_base: int
    port_slots: int
    remote_serving: int
    delay_ms: int
    jitter_ms: int
    #: The remote hosts: [remote] or [remote, remote2]. Each region host's delay to the main host is delay_ms.
    remotes: list[Remote] = field(default_factory=list)
    #: One way delay between the two remote hosts (three hosts only).
    pair_delay_ms: int = 75
    pair_jitter_ms: int = 10

    @property
    def remote2(self) -> Side | None:
        return self.remotes[1].side if len(self.remotes) > 1 else None

    def sides(self) -> list[Side]:
        return [self.main, *(remote.side for remote in self.remotes)]


def _need(name: str) -> str:
    value = os.environ.get(name, "").strip()
    if not value:
        raise SystemExit(f"{name} is not set (Test/host.env, see host.env.example: Multi-region rig)")
    return value


def load() -> RigConfig:
    env = os.environ.get
    config = RigConfig(
        main=Side(
            _need("CLUSTER_MR_MAIN_HOST"), _need("CLUSTER_MR_MAIN_ADDRESS"), env("CLUSTER_MR_MAIN_SUDO", "local")
        ),
        remote=Side(
            _need("CLUSTER_MR_REMOTE_HOST"),
            _need("CLUSTER_MR_REMOTE_ADDRESS"),
            _need("CLUSTER_MR_REMOTE_SUDO"),
            _need("CLUSTER_MR_REMOTE_SSH"),
        ),
        remote_ssh=_need("CLUSTER_MR_REMOTE_SSH"),
        remote_dir=_need("CLUSTER_MR_REMOTE_DIR"),
        network=_need("CLUSTER_MR_NETWORK"),
        port_base=int(env("CLUSTER_TEST_PORT_BASE", "100")),
        port_slots=int(env("CLUSTER_MR_PORT_SLOTS", "8")),
        remote_serving=int(env("CLUSTER_MR_REMOTE_SERVING", "1")),
        delay_ms=int(env("CLUSTER_MR_DELAY_MS", "110")),
        jitter_ms=int(env("CLUSTER_MR_JITTER_MS", "10")),
        pair_delay_ms=int(env("CLUSTER_MR_REMOTE_PAIR_DELAY_MS", "75")),
        pair_jitter_ms=int(env("CLUSTER_MR_REMOTE_PAIR_JITTER_MS", "10")),
    )
    config.remotes.append(
        Remote(config.remote, config.remote_ssh, config.remote_dir, config.remote_serving, "CLUSTER_MR_REMOTE")
    )
    if env("CLUSTER_MR_REMOTE2_HOST", "").strip():
        ssh = _need("CLUSTER_MR_REMOTE2_SSH")
        side = Side(
            _need("CLUSTER_MR_REMOTE2_HOST"), _need("CLUSTER_MR_REMOTE2_ADDRESS"), _need("CLUSTER_MR_REMOTE2_SUDO"), ssh
        )
        serving = int(env("CLUSTER_MR_REMOTE2_SERVING", "1"))
        config.remotes.append(Remote(side, ssh, _need("CLUSTER_MR_REMOTE2_DIR"), serving, "CLUSTER_MR_REMOTE2"))
        if side.name <= config.remote.name:
            raise SystemExit(f"CLUSTER_MR_REMOTE2_HOST {side.name!r} must sort after {config.remote.name!r}")
        if os.environ.get("CLUSTER_MR_TUNNEL"):
            raise SystemExit("CLUSTER_MR_TUNNEL supports two hosts only")
    # The Registry plans hosts in ordinal name order, so the first name gets node-1. The scenarios
    # expect node-1 to hold the fixture and hand over to node-2: the main host must sort first.
    if not config.main.name < config.remote.name:
        raise SystemExit(
            f"CLUSTER_MR_REMOTE_HOST {config.remote.name!r} must sort after the main host's name"
            f" {config.main.name!r} (e.g. 'us-{config.remote.name}'), so the main host's node is node-1"
        )
    return config
