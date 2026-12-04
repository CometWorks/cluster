"""The two-host rig's settings, from the environment or Test/host.env (see host.env.example,
"Multi-region rig"). The main host is the one that runs the suite: Gateway, Registry, World
Authority and its share of the nodes. The remote host runs nodes only."""

from __future__ import annotations

import os
import sys
from dataclasses import dataclass
from pathlib import Path

TEST_DIR = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(TEST_DIR))

import hostenv  # noqa: E402  (loads host.env into os.environ)


@dataclass
class Side:
    name: str  # the host's name in the hosts file (the main one must be this host's name)
    address: str  # LAN address, an IP literal
    sudo: str  # login with passwordless sudo for tc, or "local"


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
            _need("CLUSTER_MR_REMOTE_HOST"), _need("CLUSTER_MR_REMOTE_ADDRESS"), _need("CLUSTER_MR_REMOTE_SUDO")
        ),
        remote_ssh=_need("CLUSTER_MR_REMOTE_SSH"),
        remote_dir=_need("CLUSTER_MR_REMOTE_DIR"),
        network=_need("CLUSTER_MR_NETWORK"),
        port_base=int(env("CLUSTER_TEST_PORT_BASE", "100")),
        port_slots=int(env("CLUSTER_MR_PORT_SLOTS", "8")),
        remote_serving=int(env("CLUSTER_MR_REMOTE_SERVING", "1")),
        delay_ms=int(env("CLUSTER_MR_DELAY_MS", "110")),
        jitter_ms=int(env("CLUSTER_MR_JITTER_MS", "10")),
    )
    # The Registry plans hosts in ordinal name order, so the first name gets node-1. The scenarios
    # expect node-1 to hold the fixture and hand over to node-2: the main host must sort first.
    if not config.main.name < config.remote.name:
        raise SystemExit(
            f"CLUSTER_MR_REMOTE_HOST {config.remote.name!r} must sort after the main host's name"
            f" {config.main.name!r} (e.g. 'us-{config.remote.name}'), so the main host's node is node-1"
        )
    return config
