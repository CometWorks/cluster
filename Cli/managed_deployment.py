"""Nonlaunching production deployment preparation. Never refreshes an existing run root.

The same approved specification and seed are used on every host. Artifact acquisition,
activation and process supervision belong to Quasar.Host, not this module.
"""
from __future__ import annotations

import argparse
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from xml.sax.saxutils import quoteattr

# The package is hash-pinned; importing its helpers must not add __pycache__ files.
sys.dont_write_bytecode = True
import magnetar_config

# .NET garbage collector of the node processes (#1246), spec field nodeGarbageCollector. Workstation GC runs
# a blocking gen2 collection on one thread: under host CPU contention that froze 4-9 GB nodes for 10-51 s.
# Server GC collects on several threads; DATAS (the .NET 10 default for Server GC) sizes the heap count to
# the load instead of one heap per core. Several nodes share a host, so their GC threads are not pinned to
# the same cores. Both modes are explicit so a variable inherited from Quasar.Host cannot flip them.
NODE_GC_ENVIRONMENT = {
    "server": {"DOTNET_gcServer": "1", "DOTNET_GCDynamicAdaptationMode": "1", "DOTNET_GCNoAffinitize": "1"},
    "workstation": {"DOTNET_gcServer": "0"},
}

# SE-3374: how long the .NET runtime of the node processes waits without new methods before it optimizes the ones
# called often, spec field nodeFastTierUp. A fresh node keeps meeting new methods while it builds its first large
# base, so with the runtime's 100 ms the whole build ran unoptimized. The runtime reads the value as hexadecimal.
NODE_TIER_UP_ENVIRONMENT = {
    True: {"DOTNET_TC_CallCountingDelayMs": "0"},
    False: {"DOTNET_TC_CallCountingDelayMs": "64"},
}

# The game thread also processes Havok jobs. More workers than four gain little and compete with other nodes.
# Needs linux-native-wrappers v1.0.86: before it, all workers waited on one lock and four were slower than two.
PERFORMANCE_ID = "454B0F55-C727-4DAB-B1A9-5AE6050A0932"

# SE-2727: the Host kills a node that has not reported ready (Serving) within readyTimeoutSeconds. A regular node
# serves only after its voxel replica caught up, a wait it ends by itself after VOXEL_CATCHUP_MAX_SECONDS. So the
# deadline is the start (world load, registration) plus that wait, and the node gets the same wait in its
# environment, so the two cannot drift. A fixed 600 s killed every US region node of the 2026-12-12 deploy during
# its catch-up, every 10 minutes. Quasar.Host accepts at most 1800 s.
NODE_START_SECONDS = 600
VOXEL_CATCHUP_MAX_SECONDS = 1200
NODE_READY_TIMEOUT_SECONDS = NODE_START_SECONDS + VOXEL_CATCHUP_MAX_SECONDS
assert NODE_READY_TIMEOUT_SECONDS <= 1800


def node_havok(values: dict) -> dict:
    """Resolve Auto for managed nodes, including versions of Performance that size for the whole host."""
    values = json.loads(json.dumps(values))
    for entry in values.get("configurations", [values] if values else []):
        settings = entry["configuration"].get("values", {})
        if settings.get("havokThreadCountMode") == "Auto":
            settings.update(havokThreadCountMode="Manual", havokThreadCount=4)
    return values


def digest(path: Path) -> str:
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def link_or_copy(source, destination):
    """copytree's copy_function: a hard link, or a copy where the filesystem refuses one."""
    try:
        os.link(source, destination)
    except OSError:
        shutil.copy2(source, destination)


def link_read_only(source, destination):
    """copytree's copy_function for an input the staging tree must not share writable: a hard link of a file that
    nobody may write, like Quasar's content store objects, else a copy (SE-2874)."""
    if os.stat(source, follow_symlinks=False).st_mode & 0o222:
        shutil.copy2(source, destination)
    else:
        link_or_copy(source, destination)


def plain_path(path: Path) -> Path:
    path = path.absolute()
    if any(p.is_symlink() for p in (path, *path.parents)):
        raise ValueError(f"symbolic link is not allowed: {path}")
    return path


def inventory(root: Path, hashes: dict | None = None) -> dict[str, str]:
    """The SHA-256 of every file under root by relative path, in path order. Refuses links and special files.

    hashes: digests by file identity, shared by the inventories of one preparation, so the links of a file hash once
    (SE-2874). A write changes the identity's modification time."""
    plain_path(root)
    hashes = {} if hashes is None else hashes
    files = {}
    pending = [root]
    while pending:
        with os.scandir(pending.pop()) as entries:
            for entry in entries:
                if entry.is_symlink():
                    raise ValueError(f"symbolic link is not allowed: {entry.path}")
                if entry.is_dir():
                    pending.append(entry.path)
                    continue
                if not entry.is_file():
                    raise ValueError(f"unsupported file: {entry.path}")
                stat = entry.stat()
                key = (stat.st_dev, stat.st_ino, stat.st_size, stat.st_mtime_ns)
                if key not in hashes:
                    hashes[key] = digest(Path(entry.path))
                files[Path(entry.path).relative_to(root).as_posix()] = hashes[key]
                if len(files) > 200_000:
                    raise ValueError("deployment exceeds 200000 files")
    return dict(sorted(files.items(), key=lambda item: item[0].split("/")))


def read_json(path: Path, limit: int = 64 * 1024 * 1024):
    plain_path(path)
    if path.stat().st_size > limit:
        raise ValueError("JSON document is too large")
    return json.loads(path.read_bytes())


def write_json(path: Path, value) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("x") as stream:
        json.dump(value, stream, sort_keys=True, separators=(",", ":"))
        stream.flush()
        os.fsync(stream.fileno())


def installation(root: Path) -> dict:
    pins = read_json(root / "inputs.json")
    if digest(root / "inputs.json") != root.name:
        raise ValueError("installation path does not match its deployment input hash")
    actual = {f"{area}/{name}": sha for area in ("Package", "Dependencies")
              for name, sha in inventory(root / area).items()}
    if actual != {name: pin["sha256"] for name, pin in pins["files"].items()}:
        raise ValueError("installation no longer matches verified deployment inputs")
    return pins


def name(value: str) -> str:
    if not isinstance(value, str) or not re.fullmatch(r"[A-Za-z0-9_-]{1,128}", value):
        raise ValueError("IDs must contain 1..128 ASCII letters, digits, underscores or hyphens")
    return value


def endpoint(value: str) -> int:
    address, separator, port = value.rpartition(":")
    if not separator or not 1 <= int(port) <= 65535:
        raise ValueError("endpoint requires an IP address and valid port")
    ipaddress.ip_address(address.strip("[]"))
    return int(port)


def variable(value: str) -> str:
    if not re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]{0,127}", value):
        raise ValueError("credential must name a host environment variable")
    return value


def plugin_configuration(values: dict) -> dict:
    """Validate canonical SDK config input without guessing plugin storage paths."""
    if not isinstance(values, dict) or set(values) - {"configType", "configuration", "configurations"}:
        raise ValueError("invalid plugin configuration fields")
    if "configurations" in values:
        if set(values) != {"configurations"} or not isinstance(values["configurations"], list):
            raise ValueError("configurations cannot be mixed with flat configuration fields")
        entries = values["configurations"]
    else:
        entries = [values] if values else []
    seen = set()
    for entry in entries:
        if not isinstance(entry, dict) or set(entry) != {"configType", "configuration"}:
            raise ValueError("each configuration requires configType and configuration")
        config_type = entry["configType"]
        if not isinstance(config_type, str) or not config_type.strip() or not isinstance(entry["configuration"], dict):
            raise ValueError("configuration requires a type name and object")
        if config_type in seen:
            raise ValueError("duplicate plugin configuration type")
        seen.add(config_type)
    return values


def staged_world_mods(world: Path) -> list[str]:
    """Require complete, exact local payloads for the checkpoint's mod list."""
    selections = None
    for filename in ("Sandbox.sbc", "Sandbox_config.sbc"):
        source = world / filename
        if not source.exists():
            continue
        found = []
        for item in ET.parse(source).iter():
            if item.tag.rsplit("}", 1)[-1] != "ModItem":
                continue
            fields = {child.tag.rsplit("}", 1)[-1]: (child.text or "").strip() for child in item}
            mod_id = fields.get("PublishedFileId", "")
            if not mod_id.isascii() or not mod_id.isdecimal() or int(mod_id) <= 0 \
                    or fields.get("Name") != f"{mod_id}.sbm":
                raise ValueError("managed world mods require verified local payload preparation")
            found.append(mod_id)
        if len(found) != len(set(found)) or selections is not None and found != selections:
            raise ValueError("managed world mod lists differ or contain duplicates")
        selections = found
    selected = selections or []
    payload = world / "Mods"
    actual = {entry.name for entry in payload.iterdir()} if payload.exists() else set()
    expected = {f"{mod_id}.sbm" for mod_id in selected}
    if actual != expected or any(not (payload / name).is_dir()
                                 or not any(path.is_file() for path in (payload / name).rglob("*")) for name in actual):
        raise ValueError("managed world mods require verified local payload preparation")
    return selected


def apply_profile_patch(world: Path, xml: str) -> None:
    desired = ET.fromstring(xml)
    if desired.tag.rsplit("}", 1)[-1] != "MyObjectBuilder_Checkpoint":
        raise ValueError("profile settings patch must be a checkpoint")
    fields = {child.tag.rsplit("}", 1)[-1]: child for child in desired}
    if set(fields) - {"SessionName", "Settings", "Mods"} or "Settings" not in fields or "Mods" not in fields:
        raise ValueError("profile settings patch has unsupported fields")
    for filename in ("Sandbox.sbc", "Sandbox_config.sbc"):
        target = world / filename
        if not target.exists():
            continue
        declared = {}
        for _, (prefix, uri) in ET.iterparse(target, events=("start-ns",)):
            declared.setdefault(prefix, uri)
        checkpoint = ET.parse(target)
        root = checkpoint.getroot()
        for name, replacement in fields.items():
            old = next((child for child in root if child.tag.rsplit("}", 1)[-1] == name), None)
            if old is not None and name == "Settings":
                for setting in replacement:
                    current = next((child for child in old if child.tag.rsplit("}", 1)[-1]
                                    == setting.tag.rsplit("}", 1)[-1]), None)
                    if current is not None:
                        old.remove(current)
                    old.append(ET.fromstring(ET.tostring(setting)))
            elif old is not None:
                index = list(root).index(old)
                root.remove(old)
                root.insert(index, ET.fromstring(ET.tostring(replacement)))
            else:
                root.append(ET.fromstring(ET.tostring(replacement)))
        write_checkpoint(root, target, declared)


def game_mode_tag(checkpoint: ET.ElementTree) -> str:
    """The gamemode Steam tag of the world, as MyDedicatedServer.SendGameTagsToSteam builds it: survival
    S<inventory>-<blocks inventory>-<assembler>-<refinery> (truncated to int), creative C. A missing field keeps
    MyObjectBuilder_SessionSettings' default (Creative; 3, 1, 3, 3) (#1529)."""
    found = checkpoint.getroot().find("Settings")
    settings = {element.tag.rsplit("}", 1)[-1]: (element.text or "").strip() for element in ([] if found is None else found)}
    if settings.get("GameMode", "Creative") != "Survival":
        return "C"
    return "S" + "-".join(str(int(float(settings.get(field) or default))) for field, default in (
        ("InventorySizeMultiplier", 3), ("BlocksInventorySizeMultiplier", 1),
        ("AssemblerSpeedMultiplier", 3), ("RefinerySpeedMultiplier", 3)))


def write_checkpoint(root: ET.Element, target: Path, declared: dict[str, str]) -> None:
    """ElementTree writes only the namespace declarations that tag and attribute names use. The game also
    names types in attribute values (xsi:type="xsd:string" on object-typed ScriptManager variables, which
    MES writes), and XmlSerializer refuses those without the original xmlns:xsd (#1371)."""
    text = ET.tostring(root, encoding="unicode")
    end = text.index(">")
    end -= text[end - 1] == "/"
    missing = "".join(f" xmlns:{prefix}={quoteattr(uri)}" for prefix, uri in declared.items()
                      if prefix and f"xmlns:{prefix}=" not in text[:end])
    target.unlink()  # a new file: never a write through a link, and a new identity for inventory's digests
    target.write_text("<?xml version='1.0' encoding='utf-8'?>\n" + text[:end] + missing + text[end:],
                      encoding="utf-8")


def convert(root: Path, source: Path, destination: Path) -> dict:
    installation(root)
    source, destination = plain_path(source), plain_path(destination)
    if destination.exists() or destination.is_relative_to(source):
        raise ValueError("conversion requires a new destination outside the source world")
    before = inventory(source)
    if "Sandbox.sbc" not in before:
        raise ValueError("source is not a Space Engineers world")
    destination.parent.mkdir(parents=True, exist_ok=True)
    staging = Path(tempfile.mkdtemp(prefix=".convert-", dir=destination.parent))
    try:
        output = staging / "world"
        ds = root / "Dependencies/payload/DedicatedServer/DedicatedServer64"
        tool = root / "Package/tools/MagnetarWorld/MagnetarWorld.dll"
        # SE-2302: the tool's game log beside the converted world (kept when it fails), not in TMPDIR (tmpfs on a
        # region host).
        subprocess.run(["dotnet", str(tool), "to-split", str(source), str(output)], check=True,
                       env={**os.environ, "SPACE_ENGINEERS_BIN64": str(ds), "SPACE_ENGINEERS_ROOT": str(ds.parent),
                            "MAGNETAR_WORLD_LOG": str(destination.parent / f"{destination.name}.world-tool.log")})
        if inventory(source) != before:
            raise ValueError("conversion changed the source world")
        pins = inventory(output)
        if "Sandbox.sbc" not in pins:
            raise ValueError("conversion produced no checkpoint")
        ET.parse(output / "Sandbox.sbc")
        output.rename(destination)
        return {"directory": str(destination), "files": pins}
    finally:
        shutil.rmtree(staging)


def fresh_registry(root: Path, staging: Path, run: Path) -> dict[str, str]:
    """SE-2946: a new cluster starts on units. Its registry is made here, in unit format 2, from the split world's
    units-seed/, and Quasar.Host seeds the runtime's gateway/registry with it before the Gateway first starts, as it
    seeds the world. A runtime that has a registry already keeps it: Quasar.Host never seeds over existing data."""
    if (run / "gateway/registry").exists():
        return {}
    seed = staging / "seed/world/units-seed"
    if not seed.is_dir():
        raise ValueError("the world has no units-seed/: a cluster release from before SE-2946 converted it, and a"
                         " cluster starts only on units; convert the world again with this release")
    done = subprocess.run(["dotnet", str(root / "Package/registry/ClusterRegistry.dll"), "--convert-units", "apply",
                           "--fresh", str(staging / "seed/registry"), str(seed)],
                          capture_output=True, text=True, timeout=1800)
    if done.returncode:
        raise ValueError("the registry could not be made from the world's units-seed/: "
                         + (done.stderr or done.stdout).strip()[-2000:])
    return {"gateway/registry": "seed/registry"}


REGION_NOTICE_KEYS = frozenset({"enabled", "delaySeconds", "repeatSeconds", "awayText", "backText",
                                "pausedText", "resumedText", "reconnectGraceSeconds"})
REGION_NAME = re.compile(r"[a-z][a-z0-9-]{0,15}")


# <runRoot>/gateway-relay.sock, named relative to the working directories: Quasar.Host runs the Gateway in
# <runRoot>/gateway and the main relay in <runRoot>/relay. A Unix socket path holds at most 107 bytes, and a
# Quasar Host's runRoot (<state>/conversions/<32 hex>/runtime) alone can take 100.
RELAY_SOCKET = "../gateway-relay.sock"


def gateway_relay(spec: dict, layout: dict | None) -> str:
    """SE-2684: the Gateway's main relay. "external" (the default) runs it as gateway-rs beside the Gateway, which
    is the only relay with the Network Stabilizer (SE-2677); "internal" keeps it in the Gateway's process. The spec's
    gatewayRelay picks it, else CLUSTER_RELAY in the preparing Host's environment, as for `cluster start`. Region
    relays connect to gateway-rs, so a region layout needs the external relay."""
    relay = spec.get("gatewayRelay") or os.environ.get("CLUSTER_RELAY") or "external"
    if relay not in ("external", "internal"):
        raise ValueError(f"gatewayRelay must be external or internal, not {relay!r}")
    if layout and relay != "external":
        raise ValueError("region relays need gatewayRelay external")
    return relay


def region_layout(spec: dict, hosts: dict, ports: dict) -> dict | None:
    """SE-2205: the multi-region keys Quasar writes (SE-2198): hosts[].region, regions, gateways and regionLink.
    None for a single-region specification. Quasar validates the layout; this re-checks what the bundle relies on
    and reserves the relay ports. The Gateway gets the region relays file (ClusterRegistry RegionRelayOptions and
    RegionPolicy), the gateway host a "relay" entry for the main gateway-rs, each region relay host one for its
    region's."""
    gateways = spec.get("gateways")
    if gateways is None and spec.get("regions") is None:
        return None
    regions = spec.get("regions")
    if not isinstance(regions, dict) or not regions or not isinstance(gateways, list):
        raise ValueError("a region layout needs regions and gateways")
    for region, entry in regions.items():
        reserve = entry.get("reserve", 0) if isinstance(entry, dict) else None
        if not REGION_NAME.fullmatch(region) or not isinstance(reserve, int) or isinstance(reserve, bool) or reserve < 0:
            raise ValueError(f"invalid region {region!r}")
    host_regions = {}
    for host_id, host in hosts.items():
        if host.get("region") not in regions:
            raise ValueError(f"host {host_id} is in no known region")
        host_regions[host_id] = host["region"]
    gateway_host = spec["gatewayHost"]
    home = host_regions[gateway_host]
    link = spec.get("regionLink") or {}
    rtt, hold, mtu = link.get("rttMs", 0), link.get("holdSeconds", 180), link.get("mtu")
    if mtu == 0 and not isinstance(mtu, bool):
        mtu = None  # Quasar writes 0 for the cluster's default (CometWorks/quasar#500 ClusterRegionLink.Mtu)
    if not 0 <= rtt <= 2000 or not 10 <= hold <= 3600:
        raise ValueError("regionLink rttMs or holdSeconds out of range")
    # SE-2220: the VPN's path MTU, as the hosts file's network.regionLink.mtu; the node links cap at it when small.
    if mtu is not None and (isinstance(mtu, bool) or not isinstance(mtu, int) or not 576 <= mtu <= 9000):
        raise ValueError("regionLink mtu must be an integer 576..9000")
    dead = max(10.0, 3 + 4 * rtt / 1000)  # Plan/MultiRegion.md §4.2, as cluster.py's hosts file
    # SE-2196 §12.2: the cross-region chat notice, the same keys as the hosts file's regionNotice.
    notice = spec.get("regionNotice")
    if notice is not None and (not isinstance(notice, dict) or set(notice) - REGION_NOTICE_KEYS):
        raise ValueError(f"regionNotice takes only {sorted(REGION_NOTICE_KEYS)}")
    relays, seen, ipc_ports = {}, set(), []
    for entry in gateways:
        host_id, region = entry.get("host"), entry.get("region")
        if host_id not in hosts or region != host_regions[host_id] or region in seen or host_id in relays:
            raise ValueError(f"invalid gateways entry {entry!r}")
        seen.add(region)
        if host_id == gateway_host:
            continue
        steam, direct, ipc = entry.get("steam"), entry.get("direct"), entry.get("ipcListen")
        if not ipc or not (steam or direct):
            raise ValueError(f"region relay {host_id} needs ipcListen and steam or direct")
        for address in (steam, direct):
            if address:
                port = endpoint(address)
                if port in ports[host_id]:
                    raise ValueError(f"region relay {host_id}: port {port} collides")
                ports[host_id].add(port)
        port = endpoint(ipc)
        if port in ports[gateway_host]:
            raise ValueError(f"region relay {host_id}: ipcListen port {port} collides on the gateway host")
        ports[gateway_host].add(port)
        ipc_ports.append(port)
        relays[host_id] = {"region": region, "steam": steam, "direct": direct, "ipcListen": ipc,
                           "serverName": entry.get("serverName")}
    if gateway_host not in {entry.get("host") for entry in gateways}:
        raise ValueError("gateways has no entry for the gateway host")
    if not relays:
        return None
    return {"home": home, "relays": relays, "deadSeconds": dead, "ipcPorts": ipc_ports,
            "linkMtu": mtu or 0,
            "file": {"regions": regions, "hostRegions": host_regions, "regionLink": {"rttMs": round(rtt)},
                     **({"regionNotice": notice} if notice is not None else {}), "relays": [
                {"id": host_id, "region": r["region"], "ipcListen": r["ipcListen"], "steam": r["steam"],
                 "direct": r["direct"], "serverName": r["serverName"], "holdSeconds": hold, "deadSeconds": dead,
                 "linkMtu": mtu or 0}
                for host_id, r in sorted(relays.items())]}}


def prepare(root: Path, spec_path: Path, expected_sha: str, host_id: str, world: Path, destination: Path,
            mod_payload: Path | None = None) -> dict:
    root, destination, world = plain_path(root), plain_path(destination), plain_path(world)
    if digest(spec_path) != expected_sha:
        raise ValueError("deployment specification hash mismatch")
    spec = read_json(spec_path)
    pins = installation(root)
    hashes = {}
    checked = subprocess.run(["dotnet", str(root / "Package/registry/ClusterRegistry.dll"),
        "--check-plugin-sdk", str(root / "Dependencies/payload/Magnetar/Libraries/MagnetarInterim/PluginSdk.dll")],
        capture_output=True, text=True, timeout=60)
    if checked.returncode:
        raise ValueError("Magnetar SDK is incompatible: " + (checked.stderr or checked.stdout).strip())
    if spec["schemaVersion"] != 1 or spec["clusterId"] != pins["clusterId"]:
        raise ValueError("deployment specification does not match installation")
    name(spec["clusterId"])
    name(spec["worldId"])
    hosts = {name(host["id"]): host for host in spec["hosts"]}
    if len(hosts) != len(spec["hosts"]) or host_id not in hosts or spec["gatewayHost"] not in hosts:
        raise ValueError("invalid host inventory")
    nodes = spec["nodes"]
    authorities = sum(node["role"] == "WA" for node in nodes)
    if not 2 <= len(nodes) <= 256 or authorities not in (1, 2):
        raise ValueError("deployment requires regular nodes and one World Authority, or two with a warm standby")
    if len({name(node["slotKey"]) for node in nodes}) != len(nodes) or len({name(node["nodeId"]) for node in nodes}) != len(nodes):
        raise ValueError("duplicate node or slot")
    # catalogSlot (Quasar writes it) once picked a node's partitions in the world's catalog seed. Since SE-2946 it
    # only numbers the nodes: their epoch (CLUSTER_NODE_EPOCH) and their order on a host (CLUSTER_NODE_LOCAL_INDEX).
    if len({node["catalogSlot"] for node in nodes}) != len(nodes):
        raise ValueError("catalog slots must be unique")
    ports = {host: set() for host in hosts}
    for node in nodes:
        if node["host"] not in hosts or node["role"] not in ("regular", "WA") or not 0 < node["catalogSlot"] < 65536:
            raise ValueError("invalid node placement, role or catalog slot")
        if not isinstance(node.get("spare", False), bool) or node.get("spare") and node["role"] != "regular":
            raise ValueError("only regular nodes can be hot spares")
        for address in (node["backend"], node["control"]):
            port = endpoint(address)
            if port in ports[node["host"]]:
                raise ValueError("node port collision")
            ports[node["host"]].add(port)
    if all(node["role"] != "regular" or node.get("spare") for node in nodes):
        raise ValueError("deployment requires a regular node that is not a hot spare")
    # Client frontends. Steam is the production frontend. directListen enables the Direct Transport
    # frontend, which admits every client (development and test only): the Gateway refuses to bind
    # it to a publicly reachable interface. Either may be left out, not both.
    steam_listen, direct_listen = spec.get("steamListen"), spec.get("directListen")
    if not steam_listen and not direct_listen:
        raise ValueError("deployment requires a client frontend: steamListen or directListen")
    for address in (spec["gatewayControl"], steam_listen, direct_listen):
        if not address:
            continue
        port = endpoint(address)
        if port in ports[spec["gatewayHost"]]:
            raise ValueError("gateway port collision")
        ports[spec["gatewayHost"]].add(port)
    layout = region_layout(spec, hosts, ports)
    external = gateway_relay(spec, layout) == "external"
    node_gc = NODE_GC_ENVIRONMENT.get(spec.get("nodeGarbageCollector", "server"))
    if node_gc is None:
        raise ValueError("nodeGarbageCollector must be 'server' or 'workstation'")
    fast_tier_up = spec.get("nodeFastTierUp", True)
    if not isinstance(fast_tier_up, bool):
        raise ValueError("nodeFastTierUp must be true or false")
    node_runtime = {**node_gc, **NODE_TIER_UP_ENVIRONMENT[fast_tier_up]}
    # SE-1830: every node's dedicated server log limits, WA included; Magnetar's defaults when unset.
    log_args = magnetar_config.log_retention_args(root / "Dependencies/payload/Magnetar/MagnetarInterim.bin",
                                                  magnetar_config.log_retention(spec.get("logRetention")))
    # Shown to players only; worldId stays the identity. Specs without them keep the old cfg and admission.
    world_name = spec.get("worldName") or spec["worldId"]
    motd = {tag: spec.get(key) or "" for tag, key in
            (("MessageOfTheDay", "messageOfTheDay"), ("MessageOfTheDayUrl", "messageOfTheDayUrl"))}
    if not isinstance(world_name, str) or not all(isinstance(value, str) for value in motd.values()):
        raise ValueError("worldName, messageOfTheDay and messageOfTheDayUrl must be strings")
    if inventory(world, hashes) != spec["worldFiles"] or "Sandbox.sbc" not in spec["worldFiles"]:
        raise ValueError("world seed hash mismatch")
    run = Path(hosts[host_id]["runRoot"])
    if not run.is_absolute() or run == root or run.is_relative_to(root) or destination.is_relative_to(run) or run.is_relative_to(destination):
        raise ValueError("runtime, artifacts and generated configuration must be separate absolute directories")
    plain_path(run)
    if mod_payload is not None:
        mod_payload = plain_path(mod_payload)
        if inventory(mod_payload, hashes) != spec.get("modFiles"):
            raise ValueError("mod payload hash mismatch")
    elif spec.get("modFiles") is not None:
        raise ValueError("mod payload is missing")
    join_ref = variable(spec["joinTokenEnvironmentVariable"])
    admin_ref = variable(spec["adminTokenEnvironmentVariable"])
    tokens_ref = variable(spec["adminTokensFileEnvironmentVariable"])
    # SE-2104: the optional Steam game server login token, by its host environment-variable name. A token allows one
    # logon at a time, so only the process that runs the main Steam GameServer gets it: gateway-rs with the external
    # relay, the Gateway with the in-process one, never a region relay (which logs on anonymously).
    steam_token_ref = spec.get("steamLoginTokenEnvironmentVariable")
    if steam_token_ref is not None:
        if not isinstance(steam_token_ref, str) or not steam_listen:
            raise ValueError("steamLoginTokenEnvironmentVariable needs steamListen and a variable name")
        steam_token_ref = variable(steam_token_ref)
    steam_token = {"CLUSTER_STEAM_LOGIN_TOKEN": steam_token_ref} if steam_token_ref else {}
    variable(hosts[host_id]["executorTokenEnvironmentVariable"])
    revision = hashlib.sha256((expected_sha + digest(root / "inputs.json")).encode()).hexdigest()
    destination.parent.mkdir(parents=True, exist_ok=True)
    staging = Path(tempfile.mkdtemp(prefix=".deployment-", dir=destination.parent))
    try:
        shutil.copytree(world, staging / "seed/world")
        if inventory(staging / "seed/world", hashes) != spec["worldFiles"]:
            raise ValueError("world seed changed during copy")
        if "profileSettingsXml" in spec:
            apply_profile_patch(staging / "seed/world", spec["profileSettingsXml"])
            if mod_payload is None and (staging / "seed/world/Mods").exists():
                shutil.rmtree(staging / "seed/world/Mods")
        if mod_payload is not None:
            if (staging / "seed/world/Mods").exists():
                shutil.rmtree(staging / "seed/world/Mods")
            # SE-2874: Quasar's mod payload is links of its read-only content store objects. Linking them saves a
            # 1.7 GB copy here, and Quasar adopts the node seeds' links of its own objects without hashing each.
            shutil.copytree(mod_payload, staging / "seed/world/Mods", copy_function=link_read_only)
            if inventory(staging / "seed/world/Mods", hashes) != spec["modFiles"]:
                raise ValueError("mod payload changed during copy")
        mods = staged_world_mods(staging / "seed/world")
        # SE-2874: every node's premade world below links these files. Read-only, so a write cannot reach the other
        # nodes' seeds; Quasar.Host copies them into each node's data folder anyway, and only links the mods.
        for path in (staging / "seed/world").rglob("*"):
            mode = path.lstat().st_mode
            if path.is_file() and mode & 0o222:
                path.chmod(mode & 0o7555)
        checkpoint = ET.parse(staging / "seed/world/Sandbox.sbc")
        sync_distance = next(float(element.text) for element in checkpoint.iter()
                             if element.tag.rsplit("}", 1)[-1] == "SyncDistance")
        if not 0 < sync_distance <= 1000000:
            raise ValueError("invalid world SyncDistance")
        seeds = {"world": "seed/world"}
        if host_id == spec["gatewayHost"]:
            seeds.update(fresh_registry(root, staging, run))
        ds = root / "Dependencies/payload/DedicatedServer/DedicatedServer64"
        replication_hash = hashlib.sha256(b"".join((ds / assembly).read_bytes() for assembly in
            ("Sandbox.Common.dll", "Sandbox.Game.dll", "SpaceEngineers.Game.dll", "SpaceEngineers.ObjectBuilders.dll", "VRage.dll", "VRage.Game.dll", "VRage.Library.dll"))).hexdigest().upper()
        environment = {"CLUSTER_ID": spec["clusterId"], "CLUSTER_WORLD_ID": spec["worldId"],
            "CLUSTER_SAVE_FOLDER": spec["worldId"],
            "CLUSTER_CONFIG_HASH": revision, "CLUSTER_WORLD": str(run / "world"),
            "CLUSTER_SYNC_DISTANCE": str(sync_distance), "CLUSTER_PROJECTILE_DISTANCE_CAP": str(sync_distance),
            "SPACE_ENGINEERS_BIN64": str(ds), "SPACE_ENGINEERS_ROOT": str(ds.parent),
            "CLUSTER_INTERNAL_NETWORKS": ",".join(spec["internalNetworks"])}
        # PluginSdk's PluginStorage (T-0256). Optional: the nodes span hosts, so only the operator knows a
        # path that is the same shared mount on every one. Without it, plugins asking for shared storage
        # get an error instead of a directory only their own node sees.
        shared = None
        if spec.get("sharedStorageRoot"):
            shared = Path(spec["sharedStorageRoot"])
            if not shared.is_absolute():
                raise ValueError("sharedStorageRoot must be an absolute path")
            plain_path(shared)
        # SE-2282: with storageListen the Gateway host runs the storage service (the "storage" entry below) on
        # that address, and every node's plugins reach their shared data through it. The directory itself then
        # exists on the Gateway host only (sharedStorageRoot, default <runRoot>/plugin-shared), so only that
        # host's nodes also get it as a path, for plugins that still read files.
        storage = None
        if spec.get("storageListen"):
            listen = spec["storageListen"]
            address = ipaddress.ip_address(listen.rpartition(":")[0].strip("[]"))
            if address.is_unspecified or not any(address in ipaddress.ip_network(n) for n in spec["internalNetworks"]) and not address.is_loopback:
                raise ValueError("storageListen must be an address inside internalNetworks")
            environment["CLUSTER_STORAGE"] = "tcp://" + listen
            if host_id == spec["gatewayHost"]:
                shared = shared or run / "plugin-shared"
                listens = ["--listen", listen] + ([] if address.is_loopback else ["--listen", f"127.0.0.1:{endpoint(listen)}"])
                storage = {"executable": "Package/gateway-rs/cluster-storage", "workingDirectory": "{runRoot}",
                    "arguments": ["serve", "--root", str(shared), *listens, "--registry", "http://" + spec["gatewayControl"],
                                  *(part for network in spec["internalNetworks"] for part in ("--allow", network))],
                    "environment": {}, "secretEnvironment": {"CLUSTER_STORAGE_TOKEN": join_ref},
                    "reservedPorts": [endpoint(listen)]}
            else:
                shared = None
        if shared:
            environment["CLUSTER_SHARED_ROOT"] = str(shared)
        if layout and layout["linkMtu"]:
            environment["CLUSTER_LINK_MTU"] = str(layout["linkMtu"])
        for network in spec["internalNetworks"]:
            ipaddress.ip_network(network)
        descriptions = []
        regular_slots = sorted(
            n["catalogSlot"]
            for n in nodes
            if n["host"] == host_id and n["role"] == "regular"
        )
        local_indices = {slot: str(i) for i, slot in enumerate(regular_slots)}
        for node in nodes:
            if node["host"] != host_id:
                continue
            key = node["slotKey"]
            slot_dir = run / "nodes" / hashlib.sha256(key.encode()).hexdigest()[:24]
            config_relative = f"config/{key}"
            config = staging / config_relative
            role = "wa" if node["role"] == "WA" else "node"
            # SE-2874: the plugins link the installation's read-only files instead of 140 MB of copies per node.
            # Quasar.Host copies a node's configuration seed into its own folder.
            magnetar_config.write_config(config, role=role, binaries=root / "Package/plugins",
                transport_binaries=root / "Dependencies/payload/DirectTransport",
                common_plugins=root / "Dependencies/payload/CommonPlugins", copy_function=link_read_only)
            entries = []
            for folder in sorted((config / "Local").iterdir()):
                if not folder.is_dir():
                    continue
                xml = ET.parse(folder / (folder.name + ".xml"))
                plugin_id = xml.getroot().findtext("Id")
                values = spec.get("pluginConfigurations", {}).get(plugin_id)
                if values is None and (folder / "canonical-configuration.json").is_file():
                    # A bundled plugin outside the profile, like Concealment, ships its defaults (SE-1078).
                    values = read_json(folder / "canonical-configuration.json")
                values = plugin_configuration(values or {})
                if plugin_id == PERFORMANCE_ID:
                    values = node_havok(values)
                assembly = folder / (folder.name + ".dll")
                entries.append({"id": plugin_id, "assemblySha256": inventory(folder, hashes)[assembly.name], **values})
            canonical = config / "canonical.json"
            write_json(canonical, {"schemaVersion": 2 if any("configurations" in entry for entry in entries) else 1,
                "revision": revision, "plugins": entries})
            seed = staging / "seed" / key
            # The local loader reads data/Mods, not the checkpoint folder's.
            shutil.copytree(staging / "seed/world", seed / "premade-world", copy_function=link_read_only,
                            ignore=lambda folder, names: ["Mods"] if Path(folder) == staging / "seed/world" else [])
            if mods:
                # #1397: one inode per mod file across the node seeds of this private staging tree; Quasar
                # replaces each with a link to its content store when it adopts the configuration anyway.
                shutil.copytree(staging / "seed/world/Mods", seed / "Mods", copy_function=link_or_copy)
            else:
                (seed / "Mods").mkdir()
            (seed / "Mods/.quasar-profile-mods").unlink(missing_ok=True)  # never write through a shared link
            (seed / "Mods/.quasar-profile-mods").write_text(revision)
            cfg = ET.Element("MyConfigDedicated")
            for tag, value in {"LoadWorld": "", "IP": "0.0.0.0", "SteamPort": "8766",
                "ServerPort": str(endpoint(node["backend"])), "ServerName": spec["serverName"],
                "WorldName": world_name, "PauseGameWhenEmpty": "false", "AutoRestartEnabled": "false",
                "AutoUpdateEnabled": "false", "IgnoreLastSession": "true", "RemoteApiEnabled": "false",
                "AutodetectDependencies": "true", "NetworkType": "steam",
                "PremadeCheckpointPath": str(slot_dir / "data/premade-world"),
                **{tag: value for tag, value in motd.items() if value}}.items():
                ET.SubElement(cfg, tag).text = value
            admins = ET.SubElement(cfg, "Administrators")  # vanilla reads only <unsignedLong> items (#1212)
            for admin in spec["administrators"]:
                ET.SubElement(admins, "unsignedLong").text = str(int(admin))
            ET.ElementTree(cfg).write(seed / "SpaceEngineers-Dedicated.cfg", encoding="utf-8", xml_declaration=True)
            seeds[str((slot_dir / "data").relative_to(run))] = f"seed/{key}"
            descriptions.append({"slotKey": key, "nodeId": node["nodeId"],
                "role": "WorldAuthority" if role == "wa" else "Regular",
                "executable": "Dependencies/payload/Magnetar/MagnetarInterim.bin", "workingDirectory": "{runDirectory}",
                "configurationSeed": config_relative,
                "arguments": ["-config", str(slot_dir / "config"), "-ds64", str(ds),
                    "-profile", magnetar_config.PROFILES[role], "-noupdate", "-multiInstance", "-noconsent",
                    "-noconsole", "-ignorelastsession", "-port", str(endpoint(node["backend"])),
                    "-path", str(slot_dir / "data"), *log_args],
                "environment": {**environment, **node_runtime, "SE_DIRECT_TRANSPORT": "1", "CLUSTER_NODE_ENDPOINT": node["backend"],
                    "CLUSTER_CONTROL_BIND": node["control"].rpartition(":")[0].strip("[]"),
                    "CLUSTER_CONTROL_PORT": str(endpoint(node["control"])), "CLUSTER_NODE_EPOCH": str(node["catalogSlot"]),
                    "CLUSTER_VOXEL_BASE_CACHE": str(run / "voxel-base-cache"),
                    "CLUSTER_DATA_ROOT": str(slot_dir / "data"), "CLUSTER_PLUGIN_CONFIGURATION": str(destination / config_relative / "canonical.json"),
                    "CLUSTER_PLUGIN_CONFIGURATION_SHA256": digest(canonical),
                    "CLUSTER_VOXEL_CATCHUP_MAX_SECONDS": str(VOXEL_CATCHUP_MAX_SECONDS),
                    # SE-2155: with two World Authority slots both start as the warm standby; the first one to ask
                    # is promoted because no World Authority serves yet, the other one waits for a swap or failover.
                    **({"CLUSTER_WA_STANDBY": "1"} if role == "wa" and authorities == 2 else {})},
                "secretEnvironment": {"CLUSTER_JOIN_TOKEN": join_ref, "CLUSTER_ADMIN_TOKEN": admin_ref},
                "reservedPorts": [endpoint(node["backend"]), endpoint(node["control"])],
                # Only a regular node waits for the voxel catch-up; a World Authority that hangs must die as before.
                "readyTimeoutSeconds": NODE_START_SECONDS if role == "wa" else NODE_READY_TIMEOUT_SECONDS})
            if role == "node":
                descriptions[-1]["environment"]["CLUSTER_NODE_LOCAL_INDEX"] = (
                    local_indices[node["catalogSlot"]]
                )
        gateway = None
        if host_id == spec["gatewayHost"]:
            write_json(staging / "managed.json", {"revision": revision, "slots": [
                {"slotKey": n["slotKey"], "host": n["host"], "node": n["nodeId"], "endpoint": n["backend"],
                 "role": "WA" if n["role"] == "WA" else "Regular", **({"spare": True} if n.get("spare") else {})}
                for n in nodes]})
            # The browser row's world fields (#1529): without them the Gateway advertised its defaults, gamemodeS1-1-1-1
            # view3000 mods0 modsTotalSize0, whatever the world ran. The Gateway sums the mods' Workshop sizes itself.
            write_json(staging / "admission.json", {"serverName": spec["serverName"], "worldName": world_name,
                "gameMode": game_mode_tag(checkpoint), "syncDistance": sync_distance,
                "modCount": len(mods), "modIds": [int(mod) for mod in mods],
                "memberLimit": spec["memberLimit"], "administrators": spec["administrators"], "familySharing": True})
            gateway = {"executable": "Package/registry/ClusterRegistry", "workingDirectory": "{runRoot}",
                "reservedPorts": [endpoint(address) for address in (spec["gatewayControl"], steam_listen, direct_listen) if address],
                "arguments": (["--steam", steam_listen] if steam_listen else [])
                    + (["--direct", "--listen", direct_listen] if direct_listen else [])
                    + ["--control", spec["gatewayControl"],
                    "--backend", next(n["backend"] for n in nodes if n["role"] == "regular"),
                    "--registry", str(run / "gateway/registry"), "--admission", str(destination / "admission.json"),
                    "--export-root", str(run / "gateway/exports"), "--lease-ttl-seconds", "15"],
                "environment": {**environment, "CLUSTER_MANAGED_DEPLOYMENT": str(destination / "managed.json"),
                    "CLUSTER_DIRECT": "true" if direct_listen else "false", "CLUSTER_PAUSED": "false",
                    "CLUSTER_ALLOW_TEST_ACCEPT_ALL": "true" if direct_listen else "false",
                    "CLUSTER_BINARY_VERSION": spec["binaryVersion"], "CLUSTER_REPLICATION_TABLE_HASH": replication_hash},
                "secretEnvironment": {"CLUSTER_JOIN_TOKEN_CURRENT": join_ref, "CLUSTER_ADMIN_TOKEN": admin_ref,
                    "CLUSTER_ADMIN_TOKENS": tokens_ref, **({} if external else steam_token)}}
            if external:
                # SE-2684: the Gateway runs its main relay as gateway-rs beside it (the "relay" entry below), which
                # holds the client ports. SE-2205: with region relays it also takes their TCP connections on their
                # ipcListen ports.
                gateway["arguments"] += ["--relay", "external", "--relay-socket", RELAY_SOCKET]
                gateway["reservedPorts"] = [endpoint(spec["gatewayControl"])]
            if layout:
                write_json(staging / "region-relays.json", layout["file"])
                gateway["arguments"] += ["--region", layout["home"], "--region-relays", str(destination / "region-relays.json")]
                gateway["reservedPorts"] += layout["ipcPorts"]
            export_roots = spec.get("exportDataRoots")
            if export_roots is None and len(hosts) == 1:
                export_roots = [str(run / "nodes" / hashlib.sha256(n["slotKey"].encode()).hexdigest()[:24] / "data") for n in nodes]
            if export_roots:
                if not isinstance(export_roots, list) or any(not Path(p).is_absolute() or "," in p for p in export_roots):
                    raise ValueError("exportDataRoots must contain absolute Gateway-visible paths")
                gateway["arguments"] += ["--world", str(run / "world"), "--export-data-roots", ",".join(export_roots)]
                gateway["environment"]["MAGNETAR_WORLD_TOOL"] = str(root / "Package/tools/MagnetarWorld/MagnetarWorld.dll")
                # SE-2302: the exports' game log on disk beside the Gateway's registry, not in TMPDIR.
                gateway["environment"]["MAGNETAR_WORLD_LOG"] = str(run / "gateway/world-tool.log")
        relay = None
        if external and host_id == spec["gatewayHost"]:
            relay = {"executable": "Package/gateway-rs/gateway-rs", "workingDirectory": "{runRoot}",
                "arguments": ["--socket", RELAY_SOCKET], "environment": {},
                **({"secretEnvironment": steam_token} if steam_token else {}),
                "reservedPorts": [endpoint(a) for a in (steam_listen, direct_listen) if a]}
        elif layout and (entry := layout["relays"].get(host_id)):
            relay = {"executable": "Package/gateway-rs/gateway-rs", "workingDirectory": "{runRoot}",
                "arguments": ["--ipc", "tcp://" + entry["ipcListen"], "--gateway-id", host_id,
                    "--region", entry["region"], "--ipc-dead-seconds", str(layout["deadSeconds"])],
                "environment": {}, "secretEnvironment": {"CLUSTER_RELAY_TOKEN": join_ref},
                "reservedPorts": [endpoint(a) for a in (entry["steam"], entry["direct"]) if a]}
        # Local manifests contain absolute asset paths; publish their final location before hashing.
        # The files are links or read-only copies of the installation's, so write a new file instead of through them.
        for path in (staging / "config").rglob("*.xml"):
            text = path.read_text().replace(str(staging), str(destination))
            path.unlink()
            path.write_text(text)
        bundle = {"schemaVersion": 1, "revision": revision, "artifactRoot": str(root),
            "clusterId": spec["clusterId"], "hostId": host_id,
            "runtimeRoot": str(run), "initialDirectories": seeds,
            "profileContent": {"settingsSeed": "seed/world/Sandbox.sbc", "modIds": mods,
                               "nodeModSeeds": {node["slotKey"]: f"seed/{node['slotKey']}/Mods"
                                                for node in nodes if node["host"] == host_id}},
            "storageFormats": read_json(Path(__file__).with_name("deployment-capabilities.json"))["storageFormats"],
            "files": [{"path": file, "sha256": pin["sha256"]} for file, pin in pins["files"].items()],
            "configFiles": [{"path": file, "sha256": sha} for file, sha in inventory(staging, hashes).items()],
            "nodes": descriptions, "gateway": gateway, "requiredHosts": sorted(hosts),
            **({"relay": relay} if relay else {}), **({"storage": storage} if storage else {})}
        write_json(staging / "bundle.json", bundle)
        if destination.exists():
            if inventory(staging, hashes) != inventory(destination, hashes):
                raise ValueError("prepared deployment differs from approved inputs")
        else:
            staging.rename(destination)
        return {"manifest": str(destination / "bundle.json"), "sha256": digest(destination / "bundle.json"), "revision": revision}
    finally:
        if staging.exists():
            shutil.rmtree(staging)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--installation", required=True, type=Path)
    commands = parser.add_subparsers(dest="command", required=True)
    conversion = commands.add_parser("convert")
    conversion.add_argument("--source", required=True, type=Path)
    conversion.add_argument("--destination", required=True, type=Path)
    preparing = commands.add_parser("prepare")
    preparing.add_argument("--spec", required=True, type=Path)
    preparing.add_argument("--sha256", required=True)
    preparing.add_argument("--host", required=True)
    preparing.add_argument("--world", required=True, type=Path)
    preparing.add_argument("--mods", type=Path)
    preparing.add_argument("--destination", required=True, type=Path)
    args = parser.parse_args()
    if args.command == "convert":
        result = convert(args.installation, args.source, args.destination)
    else:
        result = prepare(args.installation, args.spec, args.sha256, args.host, args.world, args.destination, args.mods)
    print(json.dumps(result))


if __name__ == "__main__":
    main()
