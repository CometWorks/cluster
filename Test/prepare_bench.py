"""Times `Cli/managed_deployment.py prepare` on a full-size host, as Quasar.Host runs it (SE-2874).

    prepare_bench.py install --package DIR --dependencies DIR --work DIR
    prepare_bench.py run --cli DIR --installation DIR --world DIR --mods DIR --work DIR [--nodes 13] [--runs 3] [--profile]

`install` builds a read-only installation like Quasar's content store from a cluster package and its dependency
snapshot, named by its inputs hash. `run` writes a specification with all nodes on one host and a profile patch that
lists the payload's mods, then prepares into a new destination per run with `--cli`'s generator in a subprocess. It
prints the wall time of each run and, for the last, what Quasar.Host hashes afterwards: the bytes of distinct files
(its inspection hashes each inode once), and the bytes it hashes again while it adopts files that are not yet links
of the mod payload's objects. `--profile` adds the cumulative times of the generator's own functions.
"""

from __future__ import annotations

import argparse
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path


def managed(cli: Path):
    sys.path.insert(0, str(cli))
    import managed_deployment

    return managed_deployment


def install(args) -> None:
    md = managed(Path(__file__).resolve().parent.parent / "Cli")
    stage = args.work / "installation"
    shutil.copytree(args.package, stage / "Package")
    shutil.copytree(args.dependencies, stage / "Dependencies")
    files = {name: {"sha256": sha} for name, sha in md.inventory(stage).items()}
    md.write_json(stage / "inputs.json", {"clusterId": "bench", "files": files})
    for path in stage.rglob("*"):
        if path.is_file():
            path.chmod(0o555 if os.access(path, os.X_OK) else 0o444)
    target = args.work / md.digest(stage / "inputs.json")
    stage.rename(target)
    print(target)


def specification(md, args, run_root: Path) -> dict:
    mods = sorted(entry.name.removesuffix(".sbm") for entry in args.mods.iterdir())
    items = "".join(
        f"<ModItem FriendlyName='{mod}'><Name>{mod}.sbm</Name><PublishedFileId>{mod}</PublishedFileId></ModItem>"
        for mod in mods
    )
    regular = args.nodes - 2
    nodes = [
        {
            "slotKey": f"node-{i}" if i < regular else f"wa-{i}",
            "nodeId": f"node-{i}" if i < regular else f"wa-{i}",
            "host": "host-1",
            "role": "regular" if i < regular else "WA",
            "catalogSlot": i + 1,
            "backend": f"127.0.0.1:{28100 + i}",
            "control": f"127.0.0.1:{29100 + i}",
        }
        for i in range(args.nodes)
    ]
    return {
        "schemaVersion": 1,
        "clusterId": "bench",
        "worldId": "bench-world",
        "serverName": "Bench",
        "binaryVersion": "bench",
        "memberLimit": 64,
        "administrators": [],
        "hosts": [{"id": "host-1", "runRoot": str(run_root), "executorTokenEnvironmentVariable": "EXECUTOR_TOKEN"}],
        "gatewayHost": "host-1",
        "gatewayControl": "127.0.0.1:29099",
        "directListen": "127.0.0.1:28099",
        "internalNetworks": ["127.0.0.0/8"],
        "joinTokenEnvironmentVariable": "JOIN_TOKEN",
        "adminTokenEnvironmentVariable": "ADMIN_TOKEN",
        "adminTokensFileEnvironmentVariable": "ADMIN_TOKENS_FILE",
        "worldFiles": md.inventory(args.world),
        "modFiles": md.inventory(args.mods),
        "profileSettingsXml": f"<MyObjectBuilder_Checkpoint><Settings/><Mods>{items}</Mods></MyObjectBuilder_Checkpoint>",
        "nodes": nodes,
    }


def hashed_afterwards(destination: Path, mods: Path) -> tuple[int, int]:
    """Bytes of distinct inodes, and bytes in files that are not links of a mod payload object."""
    payload = {(s.st_dev, s.st_ino) for s in (p.stat() for p in mods.rglob("*") if p.is_file())}
    seen, distinct, adopt = set(), 0, 0
    for path in destination.rglob("*"):
        if not path.is_file():
            continue
        stat = path.stat()
        identity = (stat.st_dev, stat.st_ino)
        if identity not in seen:
            seen.add(identity)
            distinct += stat.st_size
        if identity not in payload:
            adopt += stat.st_size
    return distinct, adopt


def run(args) -> None:
    md = managed(args.cli)
    args.work.mkdir(parents=True, exist_ok=True)
    spec_path = args.work / "spec.json"
    spec_path.unlink(missing_ok=True)
    md.write_json(spec_path, specification(md, args, args.work / "run"))
    sha = md.digest(spec_path)
    for index in range(args.runs):
        destination = args.work / f"config-{index}"
        if destination.exists():
            shutil.rmtree(destination)
        command = [sys.executable, "-B"]
        if args.profile and index == args.runs - 1:
            command += ["-m", "cProfile", "-o", str(args.work / "prepare.prof")]
        command += [
            str(args.cli / "managed_deployment.py"),
            "--installation",
            str(args.installation),
            "prepare",
            "--spec",
            str(spec_path),
            "--sha256",
            sha,
            "--host",
            "host-1",
            "--world",
            str(args.world),
            "--mods",
            str(args.mods),
            "--destination",
            str(destination),
        ]
        started = time.monotonic()
        subprocess.run(command, check=True, stdout=subprocess.DEVNULL, env={**os.environ, "CLUSTER_HUB_PLUGINS": ""})
        elapsed = time.monotonic() - started
        paths = sum(1 for _ in destination.rglob("*"))
        print(f"run {index + 1}: {elapsed:.1f} s, {paths} paths", flush=True)
    distinct, adopt = hashed_afterwards(destination, args.mods)
    print(
        f"Quasar.Host then hashes {distinct / 2**30:.2f} GiB of distinct files; "
        f"{adopt / 2**30:.2f} GiB are not links of the mod payload's objects"
    )
    if args.profile:
        import pstats

        stats = pstats.Stats(str(args.work / "prepare.prof")).stats
        rows = [
            (key, value)
            for key, value in stats.items()
            if key[0].startswith(str(args.cli)) or key[2] in ("copytree", "file_digest", "copy2", "rglob")
        ]
        for (file, _, function), (_, calls, _, cumulative, _) in sorted(rows, key=lambda r: -r[1][3])[:20]:
            print(f"{cumulative:8.1f} s {calls:8d}x {Path(file).name}:{function}")
    for index in range(args.runs):
        shutil.rmtree(args.work / f"config-{index}", ignore_errors=True)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    installing = commands.add_parser("install")
    for option in ("--package", "--dependencies", "--work"):
        installing.add_argument(option, required=True, type=lambda value: Path(value).absolute())
    running = commands.add_parser("run")
    for option in ("--cli", "--installation", "--world", "--mods", "--work"):
        running.add_argument(option, required=True, type=lambda value: Path(value).absolute())
    running.add_argument("--nodes", type=int, default=13)
    running.add_argument("--runs", type=int, default=3)
    running.add_argument("--profile", action="store_true")
    args = parser.parse_args()
    install(args) if args.command == "install" else run(args)


if __name__ == "__main__":
    main()
