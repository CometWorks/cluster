#!/usr/bin/env python3
"""Shared helpers of the scenario modules: node config PUTs that only ever reach a bench process, the bench
client's verified pids, the owner of an entity, and the survival copy of the example world.

The offline partition scenarios that lived here went with the partitions (SE-2946).
"""

from __future__ import annotations

import json
import math
from concurrent.futures import ThreadPoolExecutor
import os
import re
import signal
import shutil
import subprocess
import time
import urllib.request
from urllib.parse import quote
import uuid
from pathlib import Path

from bench import REMOTE_PASSWORD, REMOTE_USER
from cluster import ClusterError, ClusterHttpError
from hostenv import HOST
from se_remote import RemoteAPI
from scenarios_core import CLIENT_ID, _enter_nearest_cockpit, _join, _lines, _nodes
from scenarios_wa_ops import _authority, _client_identity, _poll, _require, _session, _wa_failover

#: Two sweeps (5 s apart) after the switch take an eligible partition; the rest is margin, and the
#: whole pause stays well under DirectTransport's 30 s DisconnectTimeout.
PAUSE_SECONDS = 18
REJOIN = f"{CLIENT_ID}-rejoin"


#: The LIVE gateway's control port. Nothing in this scenario may ever reach it.
LIVE_GATEWAY_PORT = 29416
#: The LIVE nodes' control ports (CM 2026-09-24 08:05:28). Nothing in this scenario may reach them either.
LIVE_NODE_PORTS = range(29417, 29423)


def _environ_value(pid: int, key: str) -> str | None:
    """One key of a process's environment, never the whole block."""
    try:
        for entry in Path(f"/proc/{pid}/environ").read_bytes().split(b"\0"):
            if entry.startswith(key.encode() + b"="):
                return entry.split(b"=", 1)[1].decode(errors="replace")
    except OSError:
        return None
    return None


def _under(path: str | None, root: Path) -> bool:
    return bool(path) and (Path(path).resolve() == root or root in Path(path).resolve().parents)


def _cwd(pid: int) -> str | None:
    try:
        return os.readlink(f"/proc/{pid}/cwd")
    except OSError:
        return None


def _listener_pid(port: int) -> int | None:
    out = subprocess.run(["ss", "-ltnpH", f"sport = :{port}"], capture_output=True, text=True).stdout
    match = re.search(r"pid=(\d+)", out)
    return int(match.group(1)) if match else None


def _assert_bench_endpoint(bench, endpoint: str) -> None:
    """CM condition (1): a config PUT reaches a BENCH process only - not the live gateway's port, and the
    process listening on it runs with CLUSTER_DATA_ROOT under the bench root."""
    port = int(endpoint.rsplit(":", 1)[1])
    pid = _listener_pid(port)
    root = _environ_value(pid, "CLUSTER_DATA_ROOT") if pid else None
    ok = (port != LIVE_GATEWAY_PORT and port not in LIVE_NODE_PORTS and pid is not None
          and _under(root, Path(bench.run_root).resolve()))
    if not ok:
        raise ClusterError(f"refusing a call to {endpoint}: port={port} pid={pid} CLUSTER_DATA_ROOT={root} "
                           f"bench root={bench.run_root}")


def _put_config(bench, node_id: str, values: dict) -> dict | str:
    endpoint = _nodes(bench)[node_id].control
    _assert_bench_endpoint(bench, endpoint)
    url = f"http://{endpoint}/cluster/config"
    # PUT replaces the entire override document. Preserve previous fixture settings when
    # changing one knob (e.g. Block -> Freeze must retain zero grace and quiet distance).
    with urllib.request.urlopen(url, timeout=30) as response:
        merged = json.load(response)["values"]
    merged.update(values)
    print(f"[offline fixture] PUT {url} changes={json.dumps(values)}", flush=True)
    request = urllib.request.Request(url, method="PUT", data=json.dumps(merged).encode(),
                                     headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=30) as response:
        text = response.read().decode(errors="replace")
    try:
        return json.loads(text)
    except ValueError:
        return text


def _verified_client_pids(bench, client) -> list[int]:
    """CM condition (2): the processes of THIS bench client, each proven three ways - its HOME is the
    client's own home under the bench root, the group leader's argv carries the fixture client-id (never
    a live pilot's 76561199500000001-74), and it is in the client's own process group. Never by name.
    Any process of the group that fails a test refuses the whole pause."""
    root = Path(bench.run_root).resolve()
    leader = client.process.pid
    group = os.getpgid(leader)
    argv = Path(f"/proc/{leader}/cmdline").read_bytes().split(b"\0")
    if b"--client-id" not in argv or argv[argv.index(b"--client-id") + 1] != str(CLIENT_ID).encode():
        raise ClusterError(f"refusing to signal: pid {leader} does not carry --client-id {CLIENT_ID}")
    if 76561199500000001 <= CLIENT_ID <= 76561199500000074:
        raise ClusterError(f"refusing to signal: fixture client-id {CLIENT_ID} is a live pilot's")
    pids = []
    for proc in Path("/proc").iterdir():
        if not proc.name.isdigit():
            continue
        pid = int(proc.name)
        try:
            if os.getpgid(pid) != group:
                continue
        except OSError:
            continue
        # No cwd leg: the game chdirs to its install dir (SpaceEngineers/Bin64), so a cwd-under-root test is
        # blind to exactly the processes this pauses (CM 07:42:47, 3rd pair). Group + HOME + client-id suffice.
        home = _environ_value(pid, "HOME")
        if home != str(client.home) or not _under(home, root):
            raise ClusterError(f"refusing to signal: pid {pid} in group {group} has HOME={home} cwd={_cwd(pid)}")
        pids.append(pid)
    if leader not in pids:
        raise ClusterError(f"refusing to signal: the client's own pid {leader} failed verification")
    bench.record("paused-pids", {"pids": pids, "group": group, "clientId": CLIENT_ID, "home": str(client.home)})
    return pids


def _owner_of(bench, entity_id: int) -> tuple[str, int] | None:
    owners = bench.entity_owner(bench.diag(), entity_id)
    return owners[0] if len(owners) == 1 else None


def _character(api) -> dict | None:
    try:
        return api.get_character()
    except Exception:  # noqa: BLE001 - NO_CHARACTER is a 503, and exactly the answer being looked for
        return None


def _survival_template(bench, *, sun_rotation_minutes=None):
    source = Path(bench.cluster.config.world_template or HOST.package / "examples/Cluster-Simple")
    target = bench.run_root.parent / (bench.run_root.name + "-templates") / "survival"
    if target.exists():
        shutil.rmtree(target)
    shutil.copytree(source, target)
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = target / name
        text, count = re.subn(r"<GameMode>Creative</GameMode>", "<GameMode>Survival</GameMode>", path.read_text())
        if not count and "<GameMode>Survival</GameMode>" not in text:
            raise ClusterError(f"{path}: no explicit game mode")
        path.write_text(text)
        if sun_rotation_minutes is not None:
            import xml.etree.ElementTree as ET
            tree = ET.parse(path)
            settings = tree.getroot().find("Settings")
            for key, value in {"EnableSunRotation": "true", "SunRotationIntervalMinutes": str(sun_rotation_minutes), "WeatherSystem": "false"}.items():
                field = settings.find(key)
                if field is None: field = ET.SubElement(settings, key)
                field.text = value
            tree.write(path, encoding="utf-8", xml_declaration=True)
    bench.cluster.config.world_template = target


def _offline_row(bench, partition):
    try:
        return bench.cluster.get(f"/registry/partitions/offline?partition={partition}")
    except ClusterHttpError as error:
        if error.status == 404:
            return None
        raise
