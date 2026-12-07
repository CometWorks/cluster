"""Generic T2 differential pilot: load each Workshop mod on a standalone server and on a cluster
(World Authority and two regular nodes) and compare what the generic ModDiffProbe observer and
the logs record, with no mod-specific code.

Probes, each SAME or DIFF per mod:
  load      scripts compiled per mod, mod session components, definition errors (per role)
  defs      SHA-256 of every definition's object builder (per role)
  errors    exception signatures in the logs that the unmodded baseline does not have (per role)
  entities  entity census by type after the settle time, standalone vs the sum of all roles
  messages  mod message handlers registered (per role) and channels sent on (standalone vs all)
  spawn     probe grids built from the mod's blocks: spawned, and their state on node-1
  handover  the probe grids' terminal values, mod storage and game logic after a forced handover
  crash     a cluster process exited

Soft probes, listed in the ``soft`` column and not in the result until the full run calibrates
them against the scan's breakage classes:
  spawn~ handover~  mod storage content hashes
  logic~            in-memory fields of the mod's game logic on node-1 against standalone
  logic-handover~   the same fields after the handover (B4: state lost when the component is recreated)
  registry~         collections held by mod session components differ between roles (B2)
  scan~             ModAPI world scans on the cluster return fewer entities than on standalone (B1)
  lookup~           entity lookups by id miss more often on the cluster (B3)
  traffic~          a mod message, chat line or notification is sent more often by the cluster's
                    roles together than by standalone (B6), or no longer at all
  storage~          world storage files or ModAPI variables differ between a role and standalone (B7)

A mod is ERROR when standalone cannot load it or the harness failed; the client node switch
probe is not part of this runner (see Docs/ModT2Pilot.md).

    uv run python mod_t2_pilot.py CORPUS RESULTS --catalog verdicts.tsv --top 100 --shard 0/2
    uv run python mod_t2_pilot.py CORPUS RESULTS --catalog verdicts.tsv --queue queue.tsv
    uv run python mod_t2_pilot.py --make-queue queue.tsv --catalog verdicts.tsv \
        --pilot ../Docs/ModCorpus/t2-pilot.tsv --mods TopSubscribedMods.tsv

Results are appended to RESULTS/t2.tsv; mods already there are skipped, so a run resumes. A mod
whose worker died is taken over by the next worker that reaches it.

No server goes to GitHub for the Magnetar hub: the baseline run fetches it once and saves the
hub snapshot (RESULTS/hub-snapshot, or MOD_T2_HUB_SNAPSHOT), and every later start is seeded
from that copy. A worker checks the snapshot before its first mod and stops at once when it is
missing or unusable, and stops after a mod whose start still failed on the hub fetch.
"""

import argparse
import csv
import json
import os
import re
import shutil
import socket
import subprocess
import tempfile
import threading
import time
import urllib.request
import xml.etree.ElementTree as ET
from datetime import datetime, timezone
from pathlib import Path

from bench import Bench, HOST
import magnetar_config  # noqa: E402, on the path once bench is imported
from cluster import ClusterError, wait_until
from mod_staging import FAILURES, NODES, build_plugin, stage, world_with_mods
from scenarios import force_handover
from scenarios_planet import start_standalone

SETTLE = float(os.environ.get("MOD_T2_SETTLE", "20"))
GAP = 10
COLUMNS = (
    "rank",
    "id",
    "title",
    "verdict",
    "result",
    "probes",
    "detail",
    "soft",
    "standalone_s",
    "cluster_s",
    "total_s",
    "host",
)


def ask(bench, role, name, timeout=120):
    """Give the probe on ``role`` a command and return its JSON answer."""
    folder = bench.cluster.config.root / f"{role}-data/ModDiffProbe"
    (folder / "cmd").mkdir(parents=True, exist_ok=True)
    (folder / "cmd" / f"{name}.txt").write_text("")
    return answer(bench, role, name, timeout)


def answer(bench, role, name, timeout=180):
    bench.cluster.wait_node_log(
        role, rf"mod_diff_probe {re.escape(name)} frame=", timeout
    )
    path = bench.cluster.config.root / f"{role}-data/ModDiffProbe/out/{name}.json"
    return json.loads(path.read_text())


EXCEPTION = re.compile(r"\b([A-Z]\w*Exception)\b")
FRAME = re.compile(r"^\s*at ([\w.`<>]+)")


def signatures(bench, role):
    """Exception type plus the first stack frame, numbers removed, from a role's logs."""
    root = bench.cluster.config.root
    found = set()
    for log in [root / f"{role}.log", *(root / f"{role}-data").glob("*.log")]:
        if not log.is_file():
            continue
        lines = log.read_text(errors="replace").splitlines()
        for i, line in enumerate(lines):
            match = EXCEPTION.search(line)
            if not match:
                continue
            frame = next(
                (m[1] for m in map(FRAME.match, lines[i + 1 : i + 4]) if m), ""
            )
            found.add(re.sub(r"\d+", "#", f"{match[1]} {frame}").strip())
    return found


def observe_standalone(bench, world, staged, plugins):
    stock = start_standalone(
        bench,
        world,
        ready=("Game ready",),
        local_plugins=plugins,
        staged_mods=staged,
        timeout=420,
    )
    try:
        facts = {"load": answer(bench, "stock", "load")}
        time.sleep(SETTLE)
        facts["census"] = ask(bench, "stock", "census-a")
        facts["spawn"] = ask(bench, "stock", "spawn")
        time.sleep(GAP)
        facts["state1"] = ask(bench, "stock", "state-1")
        time.sleep(GAP)
        facts["state2"] = ask(bench, "stock", "state-2")
        facts["census_b"] = ask(bench, "stock", "census-b")
        facts["errors"] = sorted(signatures(bench, "stock"))
        if os.environ.get("MOD_T2_ROUNDTRIP"):
            # Diagnostic: reload the probe grids on standalone, as a handover imports them.
            for step in ("roundtrip-a", "roundtrip-b", "roundtrip-c"):
                facts[step] = ask(bench, "stock", step)
                time.sleep(GAP)
            out = bench.cluster.config.root / "stock-data/ModDiffProbe/out"
            for xml in out.glob("roundtrip-*.xml"):
                shutil.copy2(xml, bench.dir / xml.name)
        return facts
    finally:
        stock.stop()


def probe_partitions(bench, ids):
    sections = bench.sections(bench.diag("entities"))
    return {
        entity_id: [
            (node, partition["partitionId"])
            for node, section in sections.items()
            for partition in section["partitions"]
            if any(e["entityId"] == entity_id for e in partition["entities"] or [])
        ]
        for entity_id in ids
    }


def observe_cluster(bench, staged):
    config = bench.cluster.config
    for role in NODES:
        shutil.copytree(staged, config.root / f"{role}-data/Mods", dirs_exist_ok=True)
    bench.cluster.start()
    bench.cluster.wait_ready(timeout=420, serving=True)
    bench.cluster.post("/automatic/pause")
    facts = {role: {"load": answer(bench, role, "load")} for role in NODES}
    time.sleep(SETTLE)
    for role in NODES:
        facts[role]["census"] = ask(bench, role, "census-a")
    node = facts["node-1"]
    node["spawn"] = ask(bench, "node-1", "spawn")
    time.sleep(GAP)
    node["state1"] = ask(bench, "node-1", "state-1")
    time.sleep(GAP)
    node["state2"] = ask(bench, "node-1", "state-2")
    ids = [s["id"] for s in node["spawn"]["spawned"] if s.get("id")]
    handover = {"ids": ids}
    if ids:
        before = wait_until(
            lambda: (lambda found: found if all(found.values()) else None)(
                probe_partitions(bench, ids)
            ),
            60,
            "probe grids in partitions",
        )
        handover["before"] = {str(k): v for k, v in before.items()}
        for source, partition in sorted({p for v in before.values() for p in v}):
            if source != "node-2":
                force_handover(bench, source, "node-2", partition)
        after = wait_until(
            lambda: (
                lambda found: (
                    found
                    if all([n for n, _ in v] == ["node-2"] for v in found.values())
                    else None
                )
            )(probe_partitions(bench, ids)),
            90,
            "probe grids owned by node-2",
        )
        handover["after"] = {str(k): v for k, v in after.items()}
        time.sleep(GAP)
        facts["node-2"]["state3"] = ask(bench, "node-2", "state-3")
    facts["handover"] = handover
    for role in NODES:
        facts[role]["census_b"] = ask(bench, role, "census-b")
        facts[role]["errors"] = sorted(signatures(bench, role))
    return facts


def flatten(state):
    """grid name -> {key: value} of one state answer, entity ids left out. A mod storage entry
    counts by presence: records carry write times, so even their length differs between servers
    (the content hash under ``~`` is compared softly)."""
    flat = {}
    for name, grid in state.get("grids", {}).items():
        values = {f"grid.{k}": v for k, v in grid["grid"].items()}
        for i, block in enumerate(grid["blocks"]):
            values.update({f"{i}.{k}": v for k, v in block.items()})
        flat[name] = {
            k: "present" if k.split(".")[-1].startswith("s:") and "~" not in k else v
            for k, v in values.items()
        }
    return flat


def state_diff(a, b, volatile):
    """Differences between two flattened states, skipping keys that change on their own.
    Soft keys (``~``: mod storage content hashes) are returned in a list of their own.
    """
    out, soft = [], []
    for name in sorted(set(a) | set(b)):
        if name not in a or name not in b:
            out.append(f"{name} {'missing' if name not in b else 'extra'}")
            continue
        for key in sorted(set(a[name]) | set(b[name])):
            if (name, key) in volatile:
                continue
            if a[name].get(key) != b[name].get(key):
                (soft if "~" in key else out).append(f"{name}.{key}")
    return out, soft


def volatile(*pairs):
    keys = set()
    for a, b in pairs:
        for name in set(a) & set(b):
            for key in set(a[name]) | set(b[name]):
                if a[name].get(key) != b[name].get(key):
                    keys.add((name, key))
    return keys


DATA_PATH = re.compile(r"/\S*?/(?:stock|wa-\d+|node-\d+)-data/")


def def_diff(a, b):
    # Some definition ids are file paths (LCD textures) under the server's own data folder.
    a, b = ({DATA_PATH.sub("<data>/", k): v for k, v in d.items()} for d in (a, b))
    return {k for k in set(a) | set(b) if a.get(k) != b.get(k)}


# A world storage file a mod reads right after writing it on another thread (Real Gas Giants,
# Real Stars, Nuclear Weapons: the default config on first start) is missing or still open for
# writing, by timing, on any server; which of the two errors a run gets says nothing.
STORAGE_IO = re.compile(
    r"^(FileNotFoundException|IOException)"
    r"( ClientPlugin\.Patches\.PathHandling\.ModApiWrappers\.WrappedUtilities\..*)?$"
)


def storage_io(signatures):
    return {STORAGE_IO.sub("WorldStorageIOException", s) for s in signatures}


def census_delta(census, base):
    types = census["types"]
    delta = {
        t: types.get(t, 0) - base["types"].get(t, 0)
        for t in set(types) | set(base["types"])
    }
    delta["blocks"] = census["blocks"] - base["blocks"]
    return delta


def compare(stock, cluster, baseline):
    """probe -> list of differences; an empty list is SAME."""
    probes = {p: [] for p in ("load", "defs", "errors", "entities", "messages")}
    probes.update(spawn=[], handover=[])
    base_defs = baseline["defs"]
    for role in NODES:
        load, ref = cluster[role]["load"], stock["load"]
        for key in ("scripts", "components", "errors"):
            if load.get(key) != ref.get(key):
                probes["load"].append(f"{role}:{key}")
        changed = def_diff(load["definitions"], ref["definitions"]) - set(
            base_defs.get(role, [])
        )
        if changed:
            probes["defs"].append(f"{role}:{len(changed)} e.g. {sorted(changed)[0]}")
        new = storage_io(cluster[role]["errors"]) - storage_io(
            baseline["errors"].get(role, [])
        )
        new -= storage_io(stock["errors"]) - storage_io(baseline["errors"]["stock"])
        if new:
            probes["errors"].append(f"{role}:{sorted(new)[0]}")
        # The cluster registers its own mod channel; only handlers the mod adds count.
        handlers = set(cluster[role]["census_b"]["handlers"]) - set(
            baseline["handlers"][role]
        )
        expected = set(stock["census_b"]["handlers"]) - set(
            baseline["handlers"]["stock"]
        )
        if role == "wa-1":
            # The WA holds no grids, so handlers that a mod's block logic registers when its
            # block initializes never exist there; it must have those of the session load.
            at_load = set(stock["load"]["handlers"]) - set(
                baseline["handlers"]["stock"]
            )
            if not at_load <= handlers <= expected:
                missing, extra = at_load - handlers, handlers - expected
                probes["messages"].append(f"{role}:handlers {sorted(missing | extra)}")
        elif handlers != expected:
            probes["messages"].append(f"{role}:handlers {sorted(handlers ^ expected)}")
    sent_stock = set(stock["census_b"]["sends"])
    sent_cluster = set().union(*(cluster[r]["census_b"]["sends"] for r in NODES))
    if sent_stock != sent_cluster:
        probes["messages"].append(f"sends {sorted(sent_stock ^ sent_cluster)[:4]}")
    want = census_delta(stock["census"], baseline["census"]["stock"])
    got = {}
    for role in NODES:
        for t, n in census_delta(
            cluster[role]["census"], baseline["census"][role]
        ).items():
            got[t] = got.get(t, 0) + n
    for t in sorted(set(want) | set(got)):
        # Entities a mod creates with Save off exist in each process on its own (render
        # proxies, effect anchors); every role has its own, so they do not add up.
        if t.endswith("~local"):
            continue
        if want.get(t, 0) != got.get(t, 0):
            probes["entities"].append(f"{t} {want.get(t, 0)}/{got.get(t, 0)}")
    node1 = cluster["node-1"]
    spawned = [
        (s["name"], s["block"], "id" in s and s["id"] is not None)
        for s in stock["spawn"]["spawned"]
    ]
    spawned_c = [
        (s["name"], s["block"], "id" in s and s["id"] is not None)
        for s in node1["spawn"]["spawned"]
    ]
    if spawned != spawned_c:
        probes["spawn"].append("spawn result differs")
    s1, s2 = flatten(stock["state1"]), flatten(stock["state2"])
    c1, c2 = flatten(node1["state1"]), flatten(node1["state2"])
    noise = volatile((s1, s2), (c1, c2))
    hard, soft = state_diff(s1, c1, noise)
    probes["spawn"] += hard
    probes["spawn~"], probes["logic~"] = split_fields(soft)
    if "state3" in cluster["node-2"]:
        hard, soft = state_diff(c2, flatten(cluster["node-2"]["state3"]), noise)
        probes["handover"] += hard
        probes["handover~"], probes["logic-handover~"] = split_fields(soft)
    elif cluster["handover"].get("ids"):
        probes["handover"].append("no state after handover")
    probes.update(class_probes(stock, cluster, baseline))
    return {p: d for p, d in probes.items() if d}


def split_fields(soft):
    """Soft state differences: (mod storage hashes, mod game logic fields)."""
    return [k for k in soft if ".f~" not in k], [k for k in soft if ".f~" in k]


def counts(census, base=None):
    """Mod activity counters of one census answer, minus the unmodded baseline's: mod messages
    sent, chat and notification calls, world scans and their results, entity lookups and misses.
    """
    out = dict(census.get("sends", {}))
    out.update({f"call:{k}": n for k, n in census.get("calls", {}).items()})
    for key, pair in (("scan", census.get("scans")), ("lookup", census.get("lookups"))):
        if pair:
            out[key], out[key + "-hit" if key == "scan" else key + "-miss"] = pair
    if base:
        out = {k: n - base.get(k, 0) for k, n in out.items()}
    return {k: n for k, n in out.items() if n > 0}


def class_probes(stock, cluster, baseline):
    """The soft probes for breakage classes B1, B2, B3, B6 and B7 from the census answers taken
    at the end of each run (census_b)."""
    probes = {}
    base = baseline.get("counts", {})
    s_census = stock["census_b"]
    c_census = {r: cluster[r]["census_b"] for r in NODES}
    s = counts(s_census, base.get("stock"))
    c = {r: counts(c_census[r], base.get(r)) for r in NODES}
    # Rates per frame where the census carries its frame (older facts do not; counts then).
    s_frames = s_census.get("frame") or 1
    c_frames = {r: c_census[r].get("frame") or 1 for r in NODES}
    traffic = []
    messages = [k for k in set(s).union(*c.values()) if ":" in k]
    for key in sorted(messages):
        per = [c[r].get(key, 0) for r in NODES]
        if s.get(key, 0) >= 3 and sum(per) == 0:
            traffic.append(f"lost {key} {s[key]}/{per}")
        elif s.get(key, 0) > 0 and sum(per) >= 3 and sum(n > 0 for n in per) >= 2:
            ratio = sum(c[r].get(key, 0) / c_frames[r] for r in NODES) / (
                s[key] / s_frames
            )
            if ratio >= 1.8:
                traffic.append(f"dup {key} {s[key]}/{per}")
    probes["traffic~"] = traffic
    scans = [c[r].get("scan", 0) for r in NODES]
    if s.get("scan", 0) >= 3 and s.get("scan-hit", 0) > 0:
        mean = s["scan-hit"] / s["scan"]
        best = max(
            (c[r].get("scan-hit", 0) / c[r]["scan"] for r in NODES if c[r].get("scan")),
            default=0,
        )
        if best < 0.8 * mean:
            probes["scan~"] = [f"mean {mean:.1f}/{best:.1f} calls {s['scan']}/{scans}"]
    looked = sum(c[r].get("lookup", 0) for r in NODES)
    if looked >= 5:
        missed = sum(c[r].get("lookup-miss", 0) for r in NODES) / looked
        expected = s.get("lookup-miss", 0) / max(s.get("lookup", 0), 1)
        if missed - expected >= 0.2:
            probes["lookup~"] = [f"miss {expected:.2f}/{missed:.2f} of {looked}"]
    registry = []
    reference = s_census.get("registry", {})
    for key in sorted(
        set(reference).union(*(x.get("registry", {}) for x in c_census.values()))
    ):
        per = [c_census[r].get("registry", {}).get(key, 0) for r in NODES]
        if reference.get(key, 0) and len(set(per)) > 1:
            registry.append(f"{key} {reference[key]}/{per}")
    probes["registry~"] = registry
    storage = []
    for kind in ("storage", "variables"):
        want = set(s_census.get(kind, []))
        for r in NODES:
            got = set(c_census[r].get(kind, []))
            if kind in c_census[r] and got != want:
                storage.append(f"{r}:{kind} -{len(want - got)} +{len(got - want)}")
    probes["storage~"] = storage
    return probes


def disk_guard(*paths):
    """Stop before a mod when a run or results folder has less free disk than the floor."""
    floor = float(os.environ.get("MOD_T2_MIN_FREE_DISK_GB", "50"))
    for path in paths:
        free = shutil.disk_usage(path).free / 1e9
        if free < floor:
            raise SystemExit(
                f"STOP: {free:.0f} GB free at {path}, floor {floor:.0f} GB"
            )


def ram_guard():
    """Wait for RAM before a mod starts its servers, if the host provides a guard command."""
    guard = os.environ.get("MOD_T2_RAM_GUARD")
    if guard:
        subprocess.run(
            [*guard.split(), os.environ.get("MOD_T2_NEED_GIB", "14")], check=True
        )


HUB_FILE = "Hubs/CometWorks-magnetar-hub.bin"
#: Plugins every start loads from the hub: core plugins (Magnetar refuses to start without
#: error-reporting, and on Linux the compat pair) and the cluster's hub plugins.
HUB_REQUIRED = (
    "error-reporting",
    "dotnet-compat",
    "linux-compat",
    magnetar_config.TRANSPORT_ID,
    *magnetar_config.HUB_PLUGINS,
)


def hub_snapshot(results):
    return Path(os.environ.get("MOD_T2_HUB_SNAPSHOT") or results / "hub-snapshot")


def snapshot_problem(snapshot, now=None):
    """Why ``snapshot`` (sources.xml + Hubs/) cannot serve a Magnetar start without GitHub, or
    None. Magnetar reads the cached hub only while the hub entry has a Hash and a LastCheck
    younger than MaxSourceAge; otherwise it asks GitHub first."""
    sources, hub = snapshot / "sources.xml", snapshot / HUB_FILE
    if not sources.is_file() or not hub.is_file():
        return f"no hub snapshot at {snapshot}"
    entry = ET.parse(sources).getroot().find("RemoteHubSources/RemoteHub")
    if entry is None or not entry.findtext("Hash") or not entry.findtext("LastCheck"):
        return "the hub snapshot has no Hash or LastCheck, Magnetar would fetch the hub"
    stamp = re.sub(
        r"(\.\d{6})\d+", r"\1", entry.findtext("LastCheck").replace("Z", "+00:00")
    )
    checked = datetime.fromisoformat(stamp)
    if checked.tzinfo is None:
        checked = checked.replace(tzinfo=timezone.utc)
    age = ((now or datetime.now(timezone.utc)) - checked).total_seconds() / 3600
    if age > float(magnetar_config.MAX_SOURCE_AGE_HOURS):
        return f"the hub snapshot is {age:.0f} h old, older than MaxSourceAge"
    data = hub.read_bytes()
    missing = [i for i in HUB_REQUIRED if i.encode() not in data]
    if missing:
        return f"the hub snapshot lacks {', '.join(missing)}"
    return None


def save_snapshot(sources, results):
    """Keep the hub state a successful start wrote (its Sources folder) as the pinned snapshot."""
    target = hub_snapshot(results)
    problem = snapshot_problem(sources)
    if problem:
        raise SystemExit(f"STOP: cannot pin the hub after the baseline: {problem}")
    if target.exists():
        return
    temp = target.with_name(target.name + f".new{os.getpid()}")
    shutil.rmtree(temp, ignore_errors=True)
    (temp / "Hubs").mkdir(parents=True)
    shutil.copy2(sources / "sources.xml", temp / "sources.xml")
    shutil.copy2(sources / HUB_FILE, temp / HUB_FILE)
    temp.rename(target)


def seed_sources(root, snapshot):
    """Give every server of a run the pinned hub state before it starts. The stock server finds
    it in the run root (scenarios_planet._hub_snapshot) and starts with -noupdate."""
    for role in ("stock", *NODES):
        folder = root / f"{role}-magnetar" / "Sources"
        (folder / "Hubs").mkdir(parents=True, exist_ok=True)
        # A fresh mtime: _hub_snapshot takes the newest copy under the test root.
        shutil.copy(snapshot / "sources.xml", folder / "sources.xml")
        shutil.copy2(snapshot / HUB_FILE, folder / HUB_FILE)


def github_allowance():
    """Remaining GitHub API requests for this host (the rate_limit call itself is free).
    PULSAR_GITHUB_TOKEN, when set, is the token Magnetar uses too; it is never printed.
    """
    request = urllib.request.Request("https://api.github.com/rate_limit")
    token = os.environ.get("PULSAR_GITHUB_TOKEN")
    if token:
        request.add_header("Authorization", f"Bearer {token}")
    with urllib.request.urlopen(request, timeout=20) as response:
        core = json.load(response)["resources"]["core"]
    return core["remaining"], core["reset"]


def preflight(results):
    """Stop before the first mod when no server could get the hub without GitHub. Without a
    snapshot yet, the baseline run fetches the hub once: check GitHub would answer it.
    """
    snapshot = hub_snapshot(results)
    if snapshot.exists():
        problem = snapshot_problem(snapshot)
        if problem:
            raise SystemExit(f"STOP: {problem}; delete {snapshot} to fetch a new one")
        return
    if (results / "baseline.json").exists():
        raise SystemExit(f"STOP: baseline exists but no hub snapshot at {snapshot}")
    if (results / "claims" / "VANILLA").exists():
        return  # another worker is making the baseline and the snapshot
    need = int(os.environ.get("MOD_T2_GITHUB_NEED", "10"))
    try:
        remaining, reset = github_allowance()
    except OSError as exc:
        raise SystemExit(f"STOP: GitHub unreachable for the hub fetch: {exc}")
    if remaining < need:
        when = datetime.fromtimestamp(reset, timezone.utc).strftime("%H:%M UTC")
        raise SystemExit(
            f"STOP: {remaining} GitHub API requests left, the baseline needs {need}; resets {when}"
        )


HUB_FETCH_FAILED = re.compile(r"Error while fetching repository hash")


def hub_fetch_failed(folder):
    return any(
        HUB_FETCH_FAILED.search(log.read_text(errors="replace"))
        for log in folder.glob("*.log")
    )


def claim(claims, mod):
    """Take ``mod`` for this worker: True when it is ours. A claim whose worker is gone (its pid
    no longer runs on this host) is taken over; claims without an owner are pilot leftovers.
    """
    folder = claims / mod
    try:
        folder.mkdir()
    except FileExistsError:
        try:
            pid = int((folder / "owner").read_text())
        except (OSError, ValueError):
            return False
        try:
            os.kill(pid, 0)
            return False
        except ProcessLookupError:
            pass
        except PermissionError:
            return False
        stale = folder.with_name(f"{mod}.stale{os.getpid()}")
        try:
            folder.rename(stale)  # one worker wins the takeover
        except OSError:
            return False
        shutil.rmtree(stale, ignore_errors=True)
        try:
            folder.mkdir()
        except FileExistsError:
            return False
    (folder / "owner").write_text(str(os.getpid()))
    return True


def release(claims, mod):
    shutil.rmtree(claims / mod, ignore_errors=True)


QUEUE_COLUMNS = ("rank", "id", "title", "verdict", "kind")


def make_queue(catalog, pilot, mods_table, data_every=20):
    """The full run, in order: the pilot's infra ERROR rows, the scripted ranked mods the pilot
    did not run, then every ``data_every``-th ranked data-only mod (the ticket's ~5% sample,
    systematic over the ranking so it spans popular and rare mods alike). Each part by rank.
    Returns (queue rows, catalogue rows to sync: the queue, the pilot's mods and dependencies).
    """
    verdicts = {r["id"]: r for r in read_tsv(catalog)}
    ran = {r["id"]: r for r in read_tsv(pilot)}
    ranked = sorted(
        (r for r in verdicts.values() if r["rank"] != "0"), key=lambda r: int(r["rank"])
    )
    reruns = [verdicts[i] for i, r in ran.items() if r["probes"] == "infra"]
    scripted = [r for r in ranked if r["il_sha256"] and r["id"] not in ran]
    data = [r for r in ranked if not r["il_sha256"]][::data_every]
    queue = [
        {**{c: r[c] for c in QUEUE_COLUMNS[:-1]}, "kind": kind}
        for kind, part in (("rerun", reruns), ("scripted", scripted), ("data", data))
        for r in sorted(part, key=lambda r: int(r["rank"]))
    ]
    catalogue = {r["id"]: r for r in read_tsv(mods_table)}
    wanted, order = set(), []

    def visit(item):
        if item in wanted:
            return
        wanted.add(item)
        for dep in filter(None, catalogue.get(item, {}).get("requires", "").split(",")):
            visit(dep.strip())
        if item in catalogue:
            order.append(catalogue[item])

    for item in [r["id"] for r in queue] + list(ran):
        visit(item)
    return queue, order


def write_tsv(path, columns, rows):
    with path.open("w") as out:
        out.write("\t".join(columns) + "\n")
        for row in rows:
            out.write("\t".join(row.get(c, "") for c in columns) + "\n")


#: Multi-region timing tests have precedence on a host: their processes and netem delays.
MULTIREGION = re.compile(
    r"multiregion/(?:rig|netns-bed|netem|wgtunnel)|netns-bed\.sh|netem\.py|wgtunnel\.py"
    r"|P2-(?:REGION|REMOTE|THREE)"
    # Rehearsals that run a region over the WireGuard tunnel from their own tools (SE-2276).
    r"|SE-2276/phase3|/var/tmp/se2276"
)


def multiregion_seen():
    """What shows a multi-region test running on this host, or None."""
    for proc in Path("/proc").iterdir():
        if not proc.name.isdigit():
            continue
        try:
            command = (proc / "cmdline").read_bytes().replace(b"\0", b" ").decode()
        except OSError:
            continue
        # Agent shells quote these names in their own scripts; this runner never runs them.
        if "shell-snapshots" in command or "mod_t2" in command:
            continue
        if MULTIREGION.search(command):
            return command[:160]
    tc = shutil.which("tc") or "/sbin/tc"
    try:
        qdiscs = subprocess.run(
            [tc, "qdisc", "show"], capture_output=True, text=True
        ).stdout
    except OSError:
        qdiscs = ""
    return "netem qdisc" if "netem" in qdiscs else None


def hold_for_multiregion(results):
    """Before a mod starts: wait while a multi-region test runs here, until it has been gone
    for MOD_T2_QUIET_MIN (30) minutes. RESULTS/hold-<host>-<pid> exists while holding.
    """
    seen = multiregion_seen()
    if not seen:
        return
    quiet = float(os.environ.get("MOD_T2_QUIET_MIN", "30")) * 60
    marker = results / f"hold-{socket.gethostname()}-{os.getpid()}"
    marker.write_text(f"{datetime.now(timezone.utc):%FT%TZ} {seen}\n")
    print("HOLD multi-region test:", seen, flush=True)
    last = time.monotonic()
    while time.monotonic() - last < quiet:
        time.sleep(60)
        if multiregion_seen():
            last = time.monotonic()
    marker.unlink(missing_ok=True)
    print("RESUME after", quiet / 60, "quiet minutes", flush=True)


def clean_run_root(root):
    """Delete a finished run root except each Magnetar instance's GitHub link. Magnetar's plugin
    cache records its assets by absolute path through the instance that built it; were that path
    gone, the next start would rebuild the plugin under the other workers' running servers.
    """
    if not root.is_dir():
        return
    for entry in root.iterdir():
        if (
            entry.name.endswith("-magnetar")
            and entry.is_dir()
            and not entry.is_symlink()
        ):
            for item in entry.iterdir():
                if item.name == "GitHub" and item.is_symlink():
                    continue
                if item.is_dir() and not item.is_symlink():
                    shutil.rmtree(item, ignore_errors=True)
                else:
                    item.unlink(missing_ok=True)
        elif entry.is_dir() and not entry.is_symlink():
            shutil.rmtree(entry, ignore_errors=True)
        else:
            entry.unlink(missing_ok=True)


def kill_leftovers(root):
    """Kill processes still running from this worker's own test root (its servers and Gateway
    live there; no other worker or session uses it)."""
    marker = str(root) + "/"
    for proc in Path("/proc").iterdir():
        if not proc.name.isdigit() or int(proc.name) == os.getpid():
            continue
        try:
            command = (proc / "cmdline").read_bytes().replace(b"\0", b" ").decode()
        except OSError:
            continue
        if marker in command and "mod_t2_pilot.py" not in command:
            try:
                os.kill(int(proc.name), 9)
            except OSError:
                pass


def abort_on_multiregion(done, seen, every=60):
    """While a mod runs: check for a multi-region test every minute; once one shows up, note it
    in ``seen`` and keep killing this worker's servers until ``done`` is set, so the test gets
    the host's timing to itself. The mod then counts as infra and is left for a rerun.
    """
    while not done.wait(every):
        what = multiregion_seen()
        if what:
            seen.append(what)
            print("ABORT multi-region test:", what, flush=True)
            while not done.wait(min(5, every)):
                kill_leftovers(HOST.test_root)
            return


def run_mod(corpus, results, mods, plugins, baseline=None):
    """Observe ``mods`` (dependencies first) on standalone and cluster; return (facts, times)."""
    name = "T2-" + (mods[-1] if mods else "VANILLA")
    os.environ["CLUSTER_TEST_PLUGIN"] = "0"
    bench = Bench(name, "Generic T2 differential", "2", results)
    times = {}
    facts = {"mods": mods}
    started = time.monotonic()
    with tempfile.TemporaryDirectory(dir=results) as temp:
        work = Path(temp)
        try:
            staged = work / "Mods"
            staged.mkdir()
            for mod in mods:
                stage(corpus / "244850" / mod, staged)
            if os.environ.get("MOD_T2_PLACEMENT"):
                # Diagnostic: an admin placement file for every role (Docs/ModCompat.md).
                shutil.copy(
                    os.environ["MOD_T2_PLACEMENT"],
                    staged / "cluster-mod-placement.txt",
                )
            world = work / "World"
            world_with_mods(HOST.package / "examples/Cluster-Simple", world, mods)
            config = bench.cluster.config
            config.world_template = world
            for role in ("node", "wa"):
                config.extra_plugins[role].append(plugins[1])
            bench.cluster.prepare(wipe=True)
            if hub_snapshot(results).exists():
                seed_sources(config.root, hub_snapshot(results))
            ram_guard()
            try:
                facts["stock"] = observe_standalone(bench, world, staged, plugins)
            except FAILURES as exc:
                facts["error"] = f"standalone: {exc}"
                return facts, times
            finally:
                times["standalone"] = time.monotonic() - started
            middle = time.monotonic()
            try:
                facts["cluster"] = observe_cluster(bench, staged)
            except FAILURES as exc:
                crashed = [
                    role
                    for role in NODES
                    if (p := bench.cluster.processes.get(role)) is not None
                    and p.poll() is not None
                ]
                facts["cluster_error"] = str(exc)
                facts["crashed"] = crashed
            finally:
                times["cluster"] = time.monotonic() - middle
        except FAILURES as exc:
            facts["error"] = str(exc)
        finally:
            times["total"] = time.monotonic() - started
            bench.record("facts", facts)
            bench.close()
            ok = "error" not in facts and "cluster_error" not in facts
            if not mods and ok:
                # The unmodded baseline is the one run allowed to fetch the hub; pin what it got.
                save_snapshot(bench.run_root / "wa-1-magnetar" / "Sources", results)
            # A crashed start can leave its other processes running on this worker's ports.
            kill_leftovers(HOST.test_root)
            if os.environ.get("MOD_T2_KEEP_RUN_ROOT"):
                # Diagnostic reruns keep the worlds, saves and the gate's handover-diff dumps.
                try:
                    shutil.copytree(
                        bench.run_root,
                        bench.dir / "run-root",
                        symlinks=True,
                        ignore=shutil.ignore_patterns(
                            "Mods", "*-magnetar", "*.log", "*.sock"
                        ),
                        dirs_exist_ok=True,
                    )
                except shutil.Error as exc:
                    print(f"run root kept in part: {exc}"[:500])
            # The logs are in the results; the run root (worlds, node data) would fill the disk.
            clean_run_root(bench.run_root)
    return facts, times


def make_baseline(corpus, results, plugins):
    path = results / "baseline.json"
    try:
        (results / "claims").mkdir(parents=True, exist_ok=True)
        (results / "claims" / "VANILLA").mkdir()
    except FileExistsError:
        # Another worker on this results folder runs it; wait for its file.
        wait_until(path.exists, 1800, "baseline from another worker")
        return json.loads(path.read_text())
    facts, _ = run_mod(corpus, results, [], plugins)
    if "error" in facts or "cluster_error" in facts:
        raise SystemExit(
            f"baseline failed: {facts.get('error') or facts.get('cluster_error')}"
        )
    stock, cluster = facts["stock"], facts["cluster"]
    baseline = {
        "census": {
            "stock": stock["census"],
            **{r: cluster[r]["census"] for r in NODES},
        },
        "errors": {
            "stock": stock["errors"],
            **{r: cluster[r]["errors"] for r in NODES},
        },
        "handlers": {
            "stock": stock["census_b"]["handlers"],
            **{r: cluster[r]["census_b"]["handlers"] for r in NODES},
        },
        "counts": {
            "stock": counts(stock["census_b"]),
            **{r: counts(cluster[r]["census_b"]) for r in NODES},
        },
        "defs": {
            r: sorted(
                def_diff(
                    cluster[r]["load"]["definitions"], stock["load"]["definitions"]
                )
            )
            for r in NODES
        },
    }
    path.write_text(json.dumps(baseline, indent=1))
    return baseline


INFRA = re.compile(
    r"rate limit exceeded|'xmlns:xsi' is a duplicate attribute"
    # Loader start failures seen before any mod loads (SE-1846 reruns, 2026-12-05): the Linux
    # compatibility plugin not finding its native libraries, and Harmony's patch sorter failing.
    r"|Missing native dependencies|PatchSortingWrapper\.GetHashCode"
    r"|Unable to load shared library '(?:lib)?Havok"
    r"|Failed to load \w+ \([\w-]+\) because of an error: System\.Threading\.Tasks\.TaskCanceled"
    # A port of this worker still held by a process an earlier crashed run left behind.
    r"|Address already in use|a cluster is already up on"
)


def infrastructure(folder):
    """A Magnetar start that failed on the host, not on the mod: the hub's GitHub fetch hit the
    anonymous rate limit, the sources config it then wrote was broken, or the loader failed
    before loading any mod."""
    logs = list(folder.glob("*.log"))
    # No log at all: the run was cut off before a server wrote one.
    return not logs or any(
        INFRA.search(log.read_text(errors="replace")) for log in logs
    )


def verdict(facts, baseline, folder=None):
    failed = "error" in facts or "cluster_error" in facts
    message = facts.get("error", "") + facts.get("cluster_error", "")
    if failed and (
        INFRA.search(message) or (folder is not None and infrastructure(folder))
    ):
        return "ERROR", "infra", "Magnetar start failed on the host; rerun", ""
    if "error" in facts:
        return "ERROR", "", facts["error"][:200], ""
    if "cluster_error" in facts:
        crashed = facts.get("crashed") or []
        probes = "crash" if crashed else "cluster"
        if "/handover?" in facts["cluster_error"]:
            probes = "handover"
        detail = ",".join(crashed) + " " + facts["cluster_error"]
        return "DIFF", probes, detail[:200], ""
    diffs = compare(facts["stock"], facts["cluster"], baseline)
    soft = {p: d for p, d in diffs.items() if p.endswith("~")}
    hard = {p: d for p, d in diffs.items() if not p.endswith("~")}
    detail = "; ".join(f"{p}: {', '.join(d[:3])}" for p, d in hard.items())[:400]
    # Soft details follow, so the calibration can read them from the table.
    detail = "; ".join(
        filter(None, [detail, *(f"{p} {', '.join(d[:2])}" for p, d in soft.items())])
    )[:600]
    return ("DIFF" if hard else "SAME"), ",".join(hard), detail, ",".join(soft)


def read_tsv(path):
    with path.open() as f:
        return list(csv.DictReader(f, delimiter="\t"))


def latest(table):
    """One row per mod, the last one written: a rerun replaces an infra ERROR."""
    return list({r["id"]: r for r in read_tsv(table)}.values())


def rescore(results):
    table = results / "t2.tsv"
    baseline = json.loads((results / "baseline.json").read_text())
    rows = latest(table)
    for row in rows:
        facts = json.loads((results / f"T2-{row['id']}" / "facts.json").read_text())
        result, probes, detail, soft = verdict(
            facts, baseline, results / f"T2-{row['id']}"
        )
        row.update(result=result, probes=probes, detail=clean(detail), soft=soft)
    with table.open("w") as out:
        out.write("\t".join(COLUMNS) + "\n")
        for row in rows:
            out.write("\t".join(row[c] for c in COLUMNS) + "\n")


def clean(text):
    return text.replace("\t", " ").replace("\n", " ")


# Scan classes that predict the same behavior on a cluster as on standalone (Docs/ModCompat.md).
SAFE = {"A", "B", "B-state", "S"}


def report(table):
    """Markdown: result counts, probe counts, scan verdict against result, disagreements."""
    rows = latest(table)
    results = ("SAME", "DIFF", "ERROR")
    lines = ["| Result | Mods |", "|---|---|"]
    lines += [f"| {r} | {sum(x['result'] == r for x in rows)} |" for r in results]
    probes = {}
    for row in rows:
        for probe in filter(None, row["probes"].split(",")):
            probes[probe] = probes.get(probe, 0) + 1
    lines += ["", "| Probe | DIFF mods |", "|---|---|"]
    lines += [f"| {p} | {n} |" for p, n in sorted(probes.items(), key=lambda i: -i[1])]
    verdicts = sorted({r["verdict"] for r in rows})
    lines += ["", "| Scan | " + " | ".join(results) + " |", "|---" * 4 + "|"]
    for v in verdicts:
        counts = [
            sum(r["verdict"] == v and r["result"] == x for r in rows) for x in results
        ]
        lines.append(f"| {v} | " + " | ".join(map(str, counts)) + " |")
    lines += ["", "| Rank | Mod | Scan | T2 | Probes |", "|---|---|---|---|---|"]
    for row in rows:
        safe = row["verdict"] in SAFE
        if (safe and row["result"] == "DIFF") or (
            row["verdict"] == "D" and row["result"] == "SAME"
        ):
            lines.append(
                f"| {row['rank']} | {row['title']} ({row['id']}) | {row['verdict']} "
                f"| {row['result']} | {row['probes']} |"
            )
    return "\n".join(lines) + "\n"


def top_scripted(catalog, top):
    # Rank 0 rows are dependencies outside the subscription ranking.
    rows = [
        r
        for r in csv.DictReader(catalog.open(), delimiter="\t")
        if r["il_sha256"] and r["rank"] != "0"
    ]
    return sorted(rows, key=lambda r: int(r["rank"]))[:top]


def requirements(corpus_catalog, mod):
    """The mod's Workshop dependencies, deepest first, from the corpus catalogue."""
    order, seen = [], set()

    def visit(item):
        if item in seen:
            return
        seen.add(item)
        for dep in filter(None, corpus_catalog.get(item, "").split(",")):
            visit(dep.strip())
        order.append(item)

    visit(mod)
    return order


def main():
    ap = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    ap.add_argument(
        "corpus", type=Path, nargs="?", help="folder with catalogue.tsv and 244850/"
    )
    ap.add_argument("results", type=Path, nargs="?")
    ap.add_argument(
        "--catalog", type=Path, required=True, help="Docs/ModCorpus/verdicts.tsv"
    )
    ap.add_argument("--top", type=int, default=100)
    ap.add_argument(
        "--queue", type=Path, help="run this queue (--make-queue) instead of --top"
    )
    ap.add_argument(
        "--shard", default="0/1", help="k[,k...]/n: this host's shares of the list"
    )
    ap.add_argument("--only", nargs="*", help="Workshop ids to run instead of the list")
    ap.add_argument(
        "--rescore",
        action="store_true",
        help="recompute RESULTS/t2.tsv from the saved facts without running anything",
    )
    ap.add_argument(
        "--print-items",
        action="store_true",
        help="print the corpus paths the selected mods need (rsync --files-from) and exit",
    )
    ap.add_argument(
        "--make-queue", type=Path, metavar="QUEUE", help="write the full-run queue"
    )
    ap.add_argument("--pilot", type=Path, help="with --make-queue: the pilot's t2.tsv")
    ap.add_argument(
        "--mods",
        type=Path,
        help="with --make-queue: TopSubscribedMods.tsv (sizes, requires)",
    )
    args = ap.parse_args()
    if args.make_queue:
        queue, catalogue = make_queue(args.catalog, args.pilot, args.mods)
        write_tsv(args.make_queue, QUEUE_COLUMNS, queue)
        sync = args.make_queue.with_name(args.make_queue.stem + "-catalogue.tsv")
        with args.mods.open() as f:
            columns = f.readline().rstrip("\n").split("\t")
        write_tsv(sync, columns, catalogue)
        kinds = {
            k: sum(r["kind"] == k for r in queue) for k in ("rerun", "scripted", "data")
        }
        size = sum(int(r["file_size"] or 0) for r in catalogue) / 1e9
        print(
            f"{len(queue)} mods {kinds}; {len(catalogue)} catalogue rows, {size:.1f} GB"
        )
        return
    args.results.mkdir(parents=True, exist_ok=True)
    if args.rescore:
        rescore(args.results)
        print(report(args.results / "t2.tsv"), end="")
        return
    shares, n = args.shard.split("/")
    shares, n = {int(k) for k in shares.split(",")}, int(n)
    requires = {
        r["id"]: r["requires"]
        for r in csv.DictReader((args.corpus / "catalogue.tsv").open(), delimiter="\t")
    }
    if args.queue:
        listed = read_tsv(args.queue)
    else:
        listed = top_scripted(args.catalog, args.top)
    mods = [r for i, r in enumerate(listed) if i % n in shares]
    if args.only:
        mods = [r for r in mods if r["id"] in args.only]
    if args.print_items:
        # The corpus folders this shard needs, for copying only them to a host.
        items = {i for r in mods for i in requirements(requires, r["id"])}
        print("catalogue.tsv", *sorted(f"244850/{i}" for i in items), sep="\n")
        return
    # An empty folder is missing too: the world would load without the mod (SE-1846).
    missing = [
        r["id"] for r in mods if not any((args.corpus / "244850" / r["id"]).glob("*"))
    ]
    if missing:
        raise SystemExit(
            f"STOP: {len(missing)} mods not in the corpus, e.g. {missing[:5]}"
        )
    preflight(args.results)
    table = args.results / "t2.tsv"
    done = (
        {r["id"] for r in latest(table) if r["probes"] != "infra"}
        if table.exists()
        else set()
    )
    with tempfile.TemporaryDirectory(dir=args.results) as temp:
        plugins = [
            build_plugin("ModStaging", Path(temp)),
            build_plugin("ModDiffProbe", Path(temp)),
        ]
        baseline = make_baseline(args.corpus, args.results, plugins)
        claims = args.results / "claims"
        claims.mkdir(exist_ok=True)
        for row in mods:
            if row["id"] in done:
                continue
            if (args.results / "drain").exists():
                raise SystemExit(
                    "drained: RESULTS/drain exists; remove it and relaunch"
                )
            hold_for_multiregion(args.results)
            disk_guard(args.results, HOST.test_root.parent)
            if not claim(claims, row["id"]):
                continue  # another worker on this results folder has it, or it is done
            folder = args.results / f"T2-{row['id']}"
            finished, seen = threading.Event(), []
            watch = threading.Thread(
                target=abort_on_multiregion, args=(finished, seen), daemon=True
            )
            watch.start()
            try:
                facts, times = run_mod(
                    args.corpus,
                    args.results,
                    requirements(requires, row["id"]),
                    plugins,
                )
            finally:
                finished.set()
                watch.join()
            result, probes, detail, soft = verdict(facts, baseline, folder)
            if seen:
                result, probes, soft = "ERROR", "infra", ""
                detail = f"aborted: a multi-region test started on the host ({seen[0][:80]}); rerun"
            values = [
                row["rank"],
                row["id"],
                row["title"],
                row["verdict"],
                result,
                probes,
                clean(detail),
                soft,
                *(
                    f"{times.get(key, 0):.0f}"
                    for key in ("standalone", "cluster", "total")
                ),
                socket.gethostname(),
            ]
            new = not table.exists()
            with table.open("a") as out:
                if new:
                    out.write("\t".join(COLUMNS) + "\n")
                out.write("\t".join(values) + "\n")
            print(row["rank"], row["id"], result, probes, flush=True)
            # A finished claim has no owner, so no worker takes it over once this one exits.
            (claims / row["id"] / "owner").unlink(missing_ok=True)
            if probes == "infra":
                release(claims, row["id"])  # left for a rerun pass
            if hub_fetch_failed(folder):
                raise SystemExit(
                    f"STOP: {row['id']} failed on the Magnetar hub fetch; check the snapshot"
                )


if __name__ == "__main__":
    main()
