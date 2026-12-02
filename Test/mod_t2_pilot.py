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

A mod is ERROR when standalone cannot load it or the harness failed; the client node switch
probe is not part of this runner (see Docs/ModT2Pilot.md).

    uv run python mod_t2_pilot.py CORPUS RESULTS --catalog verdicts.tsv --top 100 --shard 0/2

Results are appended to RESULTS/t2.tsv; mods already there are skipped, so a run resumes.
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
import time
from pathlib import Path

from bench import Bench, HOST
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
        new = set(cluster[role]["errors"]) - set(baseline["errors"].get(role, []))
        new -= set(stock["errors"]) - set(baseline["errors"]["stock"])
        if new:
            probes["errors"].append(f"{role}:{sorted(new)[0]}")
        # The cluster registers its own mod channel; only handlers the mod adds count.
        handlers = set(cluster[role]["census_b"]["handlers"]) - set(
            baseline["handlers"][role]
        )
        expected = set(stock["census_b"]["handlers"]) - set(
            baseline["handlers"]["stock"]
        )
        if handlers != expected:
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
    hard, probes["spawn~"] = state_diff(s1, c1, noise)
    probes["spawn"] += hard
    if "state3" in cluster["node-2"]:
        hard, probes["handover~"] = state_diff(
            c2, flatten(cluster["node-2"]["state3"]), noise
        )
        probes["handover"] += hard
    elif cluster["handover"].get("ids"):
        probes["handover"].append("no state after handover")
    return {p: d for p, d in probes.items() if d}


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
            world = work / "World"
            world_with_mods(HOST.package / "examples/Cluster-Simple", world, mods)
            config = bench.cluster.config
            config.world_template = world
            for role in ("node", "wa"):
                config.extra_plugins[role].append(plugins[1])
            bench.cluster.prepare(wipe=True)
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


INFRA = re.compile(r"rate limit exceeded|'xmlns:xsi' is a duplicate attribute")


def infrastructure(folder):
    """A Magnetar start that failed on the host, not on the mod: the hub's GitHub fetch hit the
    anonymous rate limit, or the sources config it then wrote was broken."""
    return any(
        INFRA.search(log.read_text(errors="replace")) for log in folder.glob("*.log")
    )


def verdict(facts, baseline, folder=None):
    failed = "error" in facts or "cluster_error" in facts
    if failed and folder is not None and infrastructure(folder):
        return "ERROR", "infra", "Magnetar hub fetch rate limited; rerun", ""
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
    soft = ",".join(p for p in diffs if p.endswith("~"))
    diffs = {p: d for p, d in diffs.items() if not p.endswith("~")}
    if not diffs:
        return "SAME", "", "", soft
    detail = "; ".join(f"{p}: {', '.join(d[:3])}" for p, d in diffs.items())
    return "DIFF", ",".join(diffs), detail[:400], soft


def rescore(results):
    table = results / "t2.tsv"
    baseline = json.loads((results / "baseline.json").read_text())
    rows = list(csv.DictReader(table.open(), delimiter="\t"))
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
    rows = list(csv.DictReader(table.open(), delimiter="\t"))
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
    ap.add_argument("corpus", type=Path, help="folder with catalogue.tsv and 244850/")
    ap.add_argument("results", type=Path)
    ap.add_argument(
        "--catalog", type=Path, required=True, help="Docs/ModCorpus/verdicts.tsv"
    )
    ap.add_argument("--top", type=int, default=100)
    ap.add_argument(
        "--shard", default="0/1", help="k[,k...]/n: this host's shares of the list"
    )
    ap.add_argument("--only", nargs="*", help="Workshop ids to run instead of the list")
    ap.add_argument(
        "--rescore",
        action="store_true",
        help="recompute RESULTS/t2.tsv from the saved facts without running anything",
    )
    args = ap.parse_args()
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
    mods = [
        r for i, r in enumerate(top_scripted(args.catalog, args.top)) if i % n in shares
    ]
    if args.only:
        mods = [r for r in mods if r["id"] in args.only]
    with tempfile.TemporaryDirectory(dir=args.results) as temp:
        plugins = [
            build_plugin("ModStaging", Path(temp)),
            build_plugin("ModDiffProbe", Path(temp)),
        ]
        baseline = make_baseline(args.corpus, args.results, plugins)
        table = args.results / "t2.tsv"
        claims = args.results / "claims"
        claims.mkdir(exist_ok=True)
        for row in mods:
            disk_guard(args.results, HOST.test_root.parent)
            try:
                (claims / row["id"]).mkdir()
            except FileExistsError:
                continue  # another worker on this results folder has it, or it is done
            facts, times = run_mod(
                args.corpus, args.results, requirements(requires, row["id"]), plugins
            )
            result, probes, detail, soft = verdict(
                facts, baseline, args.results / f"T2-{row['id']}"
            )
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


if __name__ == "__main__":
    main()
