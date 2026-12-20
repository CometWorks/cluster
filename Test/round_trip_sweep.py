#!/usr/bin/env python3
"""SE-2611: the offline handover round-trip sweep.

Every partition save in a folder (Tools/round-trip-sweep/fetch_backup.py extracts the current save of each live
partition from a cluster backup) goes through an import dry run on a test node: dormant copies built on the import
workers, their builders compared with the source by the handover gate (ImportRoundTrip), then discarded
(ClusterControlServer.DryRun.cs). A residual here is one a real handover of that partition would be refused for.

The test cluster is the package's own (Gateway, wa-1, node-1) on the example world with the backup world's settings and
Workshop mods (staged into each process's Mods folder), so blocks build and inventories clamp as they do on live. The node gets
CLUSTER_ROUND_TRIP_SWEEP=1, which enables POST /cluster/round-trip.

Verdict: PASS = no residuals, KNOWN = only shapes whose every field an open ticket in --known covers, FAIL = a new
shape or an error. Output in --out: results.jsonl (one line per save), diffs/ (the source and target XML of the first save of each
shape), summary.json and summary.md. Exit code 0 = PASS or KNOWN, 1 = FAIL, 2 = the rig failed.

usage: round_trip_sweep.py --saves DIR --world-config Sandbox_config.sbc --workshop DIR --out DIR
                           [--cluster-config cluster-config.json] [--world-state world-state.xml]
                           [--node-dll ClusterNode.dll] [--timeout SECONDS]

The backup's cluster config (fetch_backup.py's cluster-config.json) goes to the test cluster before the sweep: what a
node writes into a builder can depend on it, like the bot ship stamp only cleanup.botShips=on keeps. Node plugins the
live nodes run beyond the package's (Octahedron, ...) come from CLUSTER_EXTRA_PLUGINS, as for every scenario.
"""

from __future__ import annotations

import argparse
import json
import re
import shutil
import sys
import time
import urllib.request
from collections import defaultdict
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import hostenv  # noqa: E402

hostenv.activate(hostenv.HOST)

from cluster import (
    Cluster,
    ClusterError,
    Config,
)  # noqa: E402  (the package's cli/cluster.py)

HOST = hostenv.HOST


def world_like(
    world_config: Path, target: Path, world_state: Path | None = None
) -> list[str]:
    """A copy of the package's example world whose Sandbox.sbc and Sandbox_config.sbc carry the <Settings> and <Mods> of
    the backup world's ``world_config``: an import clamps inventories to the world's multipliers and loads the mods'
    definitions, so both must be live's. ``world_state`` (fetch_backup.py's world-state.xml) adds live's identities and
    NPC identities to Sandbox.sbc and replaces its factions: an import drops a block owner the node does not know
    (MyCubeBlock.InitOwnership), clears IsNpcSpawnedGrid unless an NPC built a block (MyCubeGrid.Init), and Octahedron
    keeps a station's computerless block owners only for the OCT faction's stations. Returns the Workshop ids.
    """
    source = HOST.package / "examples/Cluster-Simple"
    if target.exists():
        shutil.rmtree(target)
    shutil.copytree(source, target)
    live = world_config.read_text()
    mods = re.search(r"<Mods\b[^>]*>.*?</Mods>", live, re.S)
    settings = re.search(r"<Settings\b[^>]*>.*?</Settings>", live, re.S)
    if mods is None or settings is None:
        raise SystemExit(f"no <Mods> or <Settings> in {world_config}")
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = target / name
        text = path.read_text()
        for element, value in (
            ("Mods", mods.group(0)),
            ("Settings", settings.group(0)),
        ):
            text, n = re.subn(
                rf"<{element}\b[^>]*/>|<{element}\b[^>]*>.*?</{element}>",
                lambda _: value,
                text,
                count=1,
                flags=re.S,
            )
            if n != 1:
                raise SystemExit(f"{path}: no <{element}> element to replace")
        if world_state and name == "Sandbox.sbc":
            text = with_world_state(text, world_state.read_text())
        path.write_text(text)
    return re.findall(r"<PublishedFileId>(\d+)</PublishedFileId>", mods.group(0))


def with_world_state(text: str, state: str) -> str:
    identity = r"<MyObjectBuilder_Identity>.*?</MyObjectBuilder_Identity>"
    known = set(re.findall(r"<IdentityId>(-?\d+)</IdentityId>", text))
    added = [
        element
        for element in re.findall(identity, state, re.S)
        if re.search(r"<IdentityId>(-?\d+)</IdentityId>", element).group(1) not in known
    ]
    text = text.replace("</Identities>", "\n".join(added) + "\n</Identities>", 1)
    listed = re.search(r"<NonPlayerIdentities>(.*?)</NonPlayerIdentities>", state, re.S)
    npcs = "".join(re.findall(r"<long>-?\d+</long>", listed.group(1))) if listed else ""
    text = re.sub(
        r"<NonPlayerIdentities\s*/>|</NonPlayerIdentities>",
        lambda m: ("" if m.group(0).startswith("</") else "<NonPlayerIdentities>")
        + npcs
        + "</NonPlayerIdentities>",
        text,
        count=1,
    )
    if factions := re.search(r"^  <Factions>.*?^  </Factions>", state, re.S | re.M):
        text, n = re.subn(
            r"^  <Factions>.*?^  </Factions>",
            lambda _: factions.group(0),
            text,
            count=1,
            flags=re.S | re.M,
        )
        if n != 1:
            raise SystemExit("the example world has no <Factions> to replace")
    return text


def stage_mods(cluster: Cluster, ids: list[str], workshop: Path) -> None:
    """LocalWorldModsPatch loads each world mod from <data>/Mods/<id>.sbm and never downloads (T-0290). ``workshop`` is
    a Workshop content/244850 folder (<id>/) or a node's Mods folder (<id>.sbm/, fetch_backup.py --mods).
    """
    sources = {
        mod: next(
            (f for f in (workshop / f"{mod}.sbm", workshop / mod) if f.is_dir()), None
        )
        for mod in ids
    }
    missing = [mod for mod, source in sources.items() if source is None]
    if missing:
        raise SystemExit(f"Workshop items missing in {workshop}: {', '.join(missing)}")
    for node in cluster.config.nodes:
        folder = cluster.config.root / f"{node.node_id}-data" / "Mods"
        folder.mkdir(parents=True, exist_ok=True)
        for mod in ids:
            link = folder / f"{mod}.sbm"
            if not link.exists():
                link.symlink_to(sources[mod])


def control(node, path: str, method: str = "GET") -> dict:
    request = urllib.request.Request(
        f"http://{node.control}/cluster{path}",
        method=method,
        data=b"" if method == "POST" else None,
    )
    with urllib.request.urlopen(request, timeout=30) as response:
        return json.loads(response.read())


def apply_config(cluster: Cluster, node, document: dict) -> None:
    """The live config document, fanned out by the Gateway; waits until node-1 runs with it."""
    cluster.handover_config(document)
    deadline = time.time() + 60
    while True:
        running = control(node, "/config")
        running = running.get("values", running)
        if all(str(running.get(key)) == str(value) for key, value in document.items()):
            return
        if time.time() > deadline:
            wrong = {
                key: running.get(key)
                for key, value in document.items()
                if str(running.get(key)) != str(value)
            }
            raise ClusterError(f"node-1 did not take the cluster config: {wrong}")
        time.sleep(1)


def load_known(path: Path | None) -> list[tuple[str, re.Pattern]]:
    """known-shapes.txt: `<ticket> <regex>` per line; a residual field (as ResidualShape normalizes it) that matches a
    regex belongs to that open ticket."""
    if path is None:
        return []
    rows = [
        line.split(None, 1)
        for line in path.read_text().splitlines()
        if line.strip() and not line.startswith("#")
    ]
    return [(ticket, re.compile(pattern)) for ticket, pattern in rows]


def summarize(
    out: Path, label: str, known: list[tuple[str, re.Pattern]] | None = None
) -> dict:
    lines = [
        json.loads(line)
        for line in (out / "results.jsonl").read_text().splitlines()
        if line.strip()
    ]
    shapes: dict[str, dict] = {}
    errors = []
    for line in lines:
        if line.get("error"):
            errors.append(
                {
                    "file": line["file"],
                    "partition": line.get("partition"),
                    "error": line["error"],
                }
            )
            continue
        if not line.get("residuals"):
            continue
        shape = shapes.setdefault(
            line["shape"],
            {
                "shape": line["shape"],
                "fields": line["fields"],
                "partitions": [],
                "residuals": 0,
                "entities": set(),
                "diff": None,
            },
        )
        shape["partitions"].append(line["partition"])
        shape["residuals"] += line["residuals"]
        shape["entities"].update(
            filter(
                None,
                line.get("entityIds", "").replace("residual-entities=", "").split(","),
            )
        )
        shape["diff"] = shape["diff"] or line.get("diff")
        shape.setdefault("sample", line["residualLines"][:5])
    for shape in shapes.values():
        shape["entities"] = sorted(shape["entities"])
        # A shape is known when an open ticket covers every one of its fields.
        tickets = [
            next((ticket for ticket, regex in known or [] if regex.search(field)), None)
            for field in shape["fields"]
        ]
        shape["known"] = sorted(set(tickets)) if all(tickets) else None
    new = [shape for shape in shapes.values() if not shape["known"]]
    walls = sorted(line.get("wallMs", 0) for line in lines if "wallMs" in line)
    biggest = max(
        (line for line in lines if "wallMs" in line),
        key=lambda line: line["wallMs"],
        default=None,
    )
    summary = {
        "label": label,
        # PASS: no residuals; KNOWN: residuals of open tickets only; FAIL: a new shape or an error.
        "verdict": "FAIL" if new or errors else "KNOWN" if shapes else "PASS",
        "newShapes": len(new),
        "saves": len(lines),
        "clean": sum(
            1 for line in lines if line.get("residuals") == 0 and not line.get("error")
        ),
        "red": sum(len(shape["partitions"]) for shape in shapes.values()),
        "errors": errors,
        "shapes": sorted(shapes.values(), key=lambda shape: -len(shape["partitions"])),
        "entities": sum(line.get("entities", 0) for line in lines),
        "wallMsTotal": round(sum(walls)),
        "wallMsMax": biggest
        and {
            "partition": biggest["partition"],
            "entities": biggest["entities"],
            "ms": biggest["wallMs"],
            "stageMs": biggest["stageMs"],
            "collectMs": biggest["collectMs"],
            "compareMs": biggest["compareMs"],
        },
    }
    (out / "summary.json").write_text(json.dumps(summary, indent=2, default=list))
    md = [
        f"# Round-trip sweep {label}: {summary['verdict']}",
        "",
        f"{summary['saves']} saves, {summary['entities']} entities: {summary['clean']} clean, "
        f"{summary['red']} with residuals in {len(shapes)} shapes, {len(errors)} errors.",
        "",
    ]
    for shape in summary["shapes"]:
        md += [
            f"## shape {shape['shape']}: {len(shape['partitions'])} partitions, {shape['residuals']} residuals, "
            + ("known: " + ", ".join(shape["known"]) if shape["known"] else "NEW"),
            "",
            "fields: " + " | ".join(shape["fields"]),
            "partitions: "
            + ", ".join(map(str, shape["partitions"][:20]))
            + (" ..." if len(shape["partitions"]) > 20 else ""),
            "entities: "
            + ", ".join(shape["entities"][:20])
            + (" ..." if len(shape["entities"]) > 20 else ""),
            f"diff: diffs/{shape['diff']}-source.xml.gz, -target.xml.gz",
            "",
            "```",
            *shape["sample"],
            "```",
            "",
        ]
    for error in errors[:50]:
        md.append(
            f"- error in {error['file']} (partition {error['partition']}): {error['error']}"
        )
    (out / "summary.md").write_text("\n".join(md) + "\n")
    return summary


def main() -> int:
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    parser.add_argument("--saves", type=Path, required=True)
    parser.add_argument(
        "--world-config",
        type=Path,
        required=True,
        help="the backup world's Sandbox_config.sbc",
    )
    parser.add_argument(
        "--workshop",
        type=Path,
        required=True,
        help="a Workshop content/244850 or a node's Mods folder",
    )
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument(
        "--world-state",
        type=Path,
        help="the backup's identities and factions (world-state.xml)",
    )
    parser.add_argument(
        "--cluster-config",
        type=Path,
        help="the backup's cluster config document (JSON)",
    )
    parser.add_argument(
        "--node-dll",
        type=Path,
        help="a ClusterNode.dll to swap into node-1 (an A/B of the gate)",
    )
    parser.add_argument("--label", default="")
    parser.add_argument(
        "--known",
        type=Path,
        help="open tickets' residual fields (known-shapes.txt); their shapes do not fail the run",
    )
    parser.add_argument("--timeout", type=float, default=3600)
    args = parser.parse_args()
    saves, out = args.saves.resolve(), args.out.resolve()
    out.mkdir(parents=True, exist_ok=True)
    root = HOST.test_root / "round-trip-sweep"
    world = HOST.test_root / "round-trip-sweep-world"
    ids = world_like(args.world_config, world, args.world_state)
    cluster = Cluster(
        Config(
            root=root,
            regular_nodes=1,
            world_template=world,
            steam_listen=None,
            node_control=False,
            node_env={"CLUSTER_ROUND_TRIP_SWEEP": "1"},
            # A big partition's dry run holds the game thread for seconds (the Moon: ~6 s on nas
            # with the live plugins); the 15 s test lease fenced node-1 mid-sweep.
            lease_ttl_seconds=600,
        )
    )
    started = time.time()
    try:
        cluster.kill()
        cluster.prepare(wipe=True)
        hostenv.repoint_cached_assets()
        stage_mods(cluster, ids, args.workshop.resolve())
        if args.node_dll:
            # The node loads the plugin from the package's plugins/ClusterNode folder (CLUSTER_PLUGIN_BINARIES).
            swapped = HOST.test_root / "round-trip-sweep-plugins"
            if swapped.exists():
                shutil.rmtree(swapped)
            shutil.copytree(HOST.package / "plugins", swapped)
            shutil.copy2(args.node_dll, swapped / "ClusterNode" / "ClusterNode.dll")
            cluster.config.plugin_binaries = swapped
        cluster.start(["wa-1", "node-1"])
        cluster.wait_ready(timeout=900, nodes=["wa-1", "node-1"], serving=True)
        ready = time.time() - started
        node = next(n for n in cluster.config.nodes if n.node_id == "node-1")
        if args.cluster_config:
            apply_config(cluster, node, json.loads(args.cluster_config.read_text()))
        (out / "done.json").unlink(missing_ok=True)
        print(
            "[sweep] start", control(node, f"/round-trip?dir={saves}&out={out}", "POST")
        )
        deadline = time.time() + args.timeout
        last = None
        while not (out / "done.json").exists():
            if time.time() > deadline:
                raise ClusterError(f"sweep not done within {args.timeout:.0f} s")
            status = control(node, "/round-trip")
            bucket = status.get("done", 0) // 250
            if bucket != last:
                print("[sweep]", status, flush=True)
                last = bucket
            time.sleep(5)
        final = json.loads((out / "done.json").read_text())
        if final["state"] != "done":
            raise ClusterError("sweep failed: " + str(final.get("error")))
    except (ClusterError, OSError) as error:
        print(f"[sweep] RIG FAILED: {error}", file=sys.stderr)
        return 2
    finally:
        cluster.stop(grace=30)
        for log in ("node-1.log", "wa-1.log", "gateway.log"):
            if (root / log).exists():
                shutil.copy2(root / log, out / log)
    summary = summarize(out, args.label, load_known(args.known))
    summary["readySeconds"] = round(ready)
    summary["sweepSeconds"] = final["seconds"]
    (out / "summary.json").write_text(json.dumps(summary, indent=2, default=list))
    print(
        f"[sweep] {summary['verdict']}: {summary['saves']} saves, {summary['red']} red in {len(summary['shapes'])} "
        f"shapes ({summary['newShapes']} new), {len(summary['errors'])} errors; ready {ready:.0f} s, "
        f"sweep {final['seconds']:.0f} s"
    )
    return 1 if summary["verdict"] == "FAIL" else 0


if __name__ == "__main__":
    sys.exit(main())
