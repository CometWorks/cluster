"""Times a whole Host preparation, Quasar.Host's `deployment configure`, as a Quasar deploy runs it (SE-2874).

    prepare_bench_quasar.py install --variant NAME --cli DIR --source INSTALLATION --ds DIR --fix DIR --work DIR
    prepare_bench_quasar.py run --variant NAME --host-binary FILE --world DIR --mods DIR --work DIR [--nodes 13] [--runs 3]

`install` copies a Quasar Host's installation (inputs.json, Package, Dependencies without the Dedicated Server) into
<work>/state/conversions/installations, takes the Dedicated Server from --ds (with the files of --fix laid over it and
any file the pins don't name left out), puts --cli's managed_deployment.py and magnetar_config.py into the package,
pins them in a new inputs.json and names the installation by its hash. Quasar.Host verifies it against these pins.

`run` lays the mod payload out as Quasar does: links of read-only content store objects named by their SHA-256, in the
store that Quasar.Host adopts the configuration into. Then it prepares --runs times into new configuration folders
next to each other (Quasar keeps its last preparations) and prints the wall time of each.
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import prepare_bench  # noqa: E402

CLI_FILES = ("managed_deployment.py", "magnetar_config.py")


def install(args) -> None:
    md = prepare_bench.managed(args.cli)
    pins = json.loads((args.source / "inputs.json").read_text())
    stage = args.work / "state/conversions/installations/.stage"
    shutil.copytree(args.source / "Package", stage / "Package")
    shutil.copytree(
        args.source / "Dependencies",
        stage / "Dependencies",
        ignore=lambda folder, names: ["DedicatedServer"] if Path(folder).name == "payload" else [],
    )
    ds = stage / "Dependencies/payload/DedicatedServer"
    prefix = "Dependencies/payload/DedicatedServer/"
    for name in pins["files"]:
        if name.startswith(prefix):
            relative = name[len(prefix) :]
            source = args.fix / name if (args.fix / name).exists() else args.ds / relative
            (ds / relative).parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(source, ds / relative)
    for name in CLI_FILES:
        target = stage / "Package/cli" / name
        target.unlink()
        shutil.copy2(args.cli / name, target)
        pins["files"][f"Package/cli/{name}"].update(sha256=md.digest(target), bytes=target.stat().st_size)
    for name, pin in pins["files"].items():
        (stage / name).chmod(0o555 if pin["executable"] else 0o444)
    inputs = stage / "inputs.json"
    inputs.write_text(json.dumps(pins, separators=(",", ":")))
    target = stage.parent / md.digest(inputs)
    environment = {
        "SPACE_ENGINEERS_BIN64": "Dependencies/payload/DedicatedServer/DedicatedServer64",
        "MAGNETAR_HOME": "Dependencies/payload/Magnetar",
        "DIRECT_TRANSPORT_BINARIES": "Dependencies/payload/DirectTransport",
        "CLUSTER_COMMON_PLUGINS": "Dependencies/payload/CommonPlugins",
        "CLUSTER_PLUGIN_BINARIES": "Package/plugins",
        "MAGNETAR_GATEWAY_DLL": "Package/registry/ClusterRegistry.dll",
        "MAGNETAR_WORLD_TOOL": "Package/tools/MagnetarWorld/MagnetarWorld.dll",
    }
    environment = {key: f"{target}/{value}" for key, value in environment.items()}
    environment.update(
        CLUSTER_PLUGIN_SOURCE="", DIRECT_TRANSPORT_SOURCE="", CLUSTER_EXTRA_PLUGINS="", CLUSTER_HUB_PLUGINS=""
    )
    (stage / "launch-environment.json").write_text(json.dumps(environment, separators=(",", ":")))
    stage.rename(target)
    (args.work / f"installation-{args.variant}").write_text(str(target))
    print(target)


def store_mods(mods: Path, store: Path, snapshot: Path, md) -> None:
    """Quasar's mod snapshot: every file a link of the read-only object <sha256>-x|-r in the content store."""
    store.mkdir(parents=True, exist_ok=True)
    for path in sorted(mods.rglob("*")):
        target = snapshot / path.relative_to(mods)
        if path.is_dir():
            target.mkdir(parents=True, exist_ok=True)
            continue
        executable = bool(path.stat().st_mode & 0o100)
        stored = store / (md.digest(path) + ("-x" if executable else "-r"))
        if not stored.exists():
            shutil.copyfile(path, stored)
            stored.chmod(0o555 if executable else 0o444)
        os.link(stored, target)


def run(args) -> None:
    root = Path((args.work / f"installation-{args.variant}").read_text())
    md = prepare_bench.managed(root / "Package/cli")
    pins = json.loads((root / "inputs.json").read_text())
    cluster = args.work / f"state/conversions/{args.variant}"
    snapshot = args.work / f"state/conversions/mods-{args.variant}"
    if not snapshot.exists():
        store_mods(args.mods, cluster / ".objects", snapshot, md)
    args.mods = snapshot
    spec = prepare_bench.specification(md, args, args.work / f"run-{args.variant}")
    spec["clusterId"] = pins["clusterId"]
    spec_path = args.work / f"spec-{args.variant}.json"
    spec_path.unlink(missing_ok=True)
    md.write_json(spec_path, spec)
    sha = md.digest(spec_path)
    temporary = args.work / "tmp"
    temporary.mkdir(exist_ok=True)
    for index in range(args.runs):
        destination = cluster / f"config-{index}"
        if destination.exists():  # an earlier run's folder would make this run a replay check instead of a preparation
            subprocess.run(["chmod", "-R", "u+w", str(destination)], check=True)
            shutil.rmtree(destination)
        command = [
            str(args.host_binary),
            "deployment",
            "configure",
            "--installation",
            str(root),
            "--file",
            str(spec_path),
            "--sha256",
            sha,
            "--host",
            "host-1",
            "--world",
            str(args.world),
            "--directory",
            str(destination),
            "--mods",
            str(snapshot),
        ]
        started = time.monotonic()
        subprocess.run(command, check=True, stdout=subprocess.DEVNULL, env={**os.environ, "TMPDIR": str(temporary)})
        print(f"run {index + 1}: {time.monotonic() - started:.1f} s", flush=True)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    path = lambda value: Path(value).absolute()  # noqa: E731
    installing = commands.add_parser("install")
    for option in ("--cli", "--source", "--ds", "--fix", "--work"):
        installing.add_argument(option, required=True, type=path)
    installing.add_argument("--variant", required=True)
    running = commands.add_parser("run")
    for option in ("--host-binary", "--world", "--mods", "--work"):
        running.add_argument(option, required=True, type=path)
    running.add_argument("--variant", required=True)
    running.add_argument("--nodes", type=int, default=13)
    running.add_argument("--runs", type=int, default=3)
    args = parser.parse_args()
    install(args) if args.command == "install" else run(args)


if __name__ == "__main__":
    main()
