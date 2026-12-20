#!/usr/bin/env python3
"""Check that plugin deployment is opt-in (SE-1858).

    python3 Test/check_build_deploy.py [--project node|wa|client ...] [-c Release]

For each plugin project, with the Magnetar config folder and the Pulsar folder pointed at a
scratch directory seeded with stand-in plugin files:

  1. a plain `dotnet build` leaves the scratch plugin folders byte-for-byte untouched,
  2. `-p:DeployPlugin=true -p:RunPostBuildEvent=Never` (the release scripts' guard) does too,
  3. `-p:DeployPlugin=true` deploys the build output,
  4. `-t:Deploy` deploys the build output.

The real configured plugin folders (MagnetarData/Local and Pulsar/*/Local as this checkout
resolves them) are never a build target here; they are only hashed before and after, and the
check fails if they changed. Needs the Dedicated Server (and, for the client plugin, the game)
assemblies the projects build against; a project whose game folder is missing is skipped.
MAGNETAR_HOME, as for Test/ClusterTestPlugin/build.sh, picks the Magnetar installation whose
PluginSdk the server plugins compile against (for example the Build/fetch-magnetar.sh download).
Prints PASS/FAIL/SKIP per project and exits non-zero on any FAIL.
"""

import argparse
import hashlib
import json
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
MAGNETAR = (
    [f"-p:Magnetar={os.environ['MAGNETAR_HOME']}"]
    if os.environ.get("MAGNETAR_HOME")
    else []
)

PROJECTS = {
    "node": ("ClusterNodePlugin/ClusterNodePlugin.csproj", "Dedicated64"),
    "wa": ("WorldAuthorityPlugin/WorldAuthorityPlugin.csproj", "Dedicated64"),
    "client": ("ClientDiagnosticsPlugin/ClientDiagnosticsPlugin.csproj", "Bin64"),
}

# label, extra build arguments, whether the step must deploy
STEPS = (
    ("plain build", [], False),
    (
        "-p:DeployPlugin=true -p:RunPostBuildEvent=Never",
        ["-p:DeployPlugin=true", "-p:RunPostBuildEvent=Never"],
        False,
    ),
    ("-p:DeployPlugin=true", ["-p:DeployPlugin=true"], True),
    ("-t:Deploy", ["-t:Deploy"], True),
)


def msbuild_props(project: Path, props: list[str], names: list[str]) -> dict[str, str]:
    out = subprocess.check_output(
        [
            "dotnet",
            "msbuild",
            str(project),
            "-nologo",
            *MAGNETAR,
            *props,
            *(f"-getProperty:{n}" for n in names),
        ],
        cwd=REPO,
        text=True,
    )
    if len(names) == 1:
        return {names[0]: out.strip()}
    return json.loads(out)["Properties"]


def snapshot(root: Path) -> dict[str, tuple[str, int]]:
    """Relative path -> (sha256, mtime_ns) of every file under root."""
    if not root.is_dir():
        return {}
    return {
        str(path.relative_to(root)): (
            hashlib.sha256(path.read_bytes()).hexdigest(),
            path.stat().st_mtime_ns,
        )
        for path in sorted(root.rglob("*"))
        if path.is_file()
    }


def real_plugin_dirs(project: Path) -> list[Path]:
    props = msbuild_props(project, [], ["MagnetarData", "Pulsar"])
    dirs = []
    if props["MagnetarData"]:
        dirs.append(Path(props["MagnetarData"]) / "Local")
    if props["Pulsar"]:
        dirs += [
            Path(props["Pulsar"]) / edition / "Local"
            for edition in ("Legacy", "Interim")
        ]
    return dirs


def seed(scratch: Path, assembly: str) -> None:
    """Fresh scratch Magnetar and Pulsar folders holding stand-ins of the plugin's files."""
    if scratch.exists():
        shutil.rmtree(scratch)
    magnetar = scratch / "Magnetar" / "Local"
    pulsar = scratch / "Pulsar" / "Interim" / "Local" / assembly
    for folder, names in (
        (magnetar, (f"{assembly}.dll", f"{assembly}.pdb", f"{assembly}.dll.xml")),
        (pulsar, ("plugin.dll", "plugin.pdb", "plugin.xml")),
    ):
        folder.mkdir(parents=True)
        for name in names:
            (folder / name).write_text("stand-in, must survive a plain build\n")


def build(project: Path, args: list[str]) -> str | None:
    """Runs one build; returns None on success, else its first error line."""
    cmd = ["dotnet", "build", str(project), "--nologo", "-v", "q", *MAGNETAR, *args]
    result = subprocess.run(cmd, cwd=REPO, text=True, capture_output=True)
    if result.returncode == 0:
        return None
    errors = [
        line.strip()
        for line in (result.stdout + result.stderr).splitlines()
        if "error" in line
    ]
    return "build failed: " + (errors[0] if errors else " ".join(cmd))


def dll_hashes(scratch: Path) -> set[str]:
    return {
        hashlib.sha256(path.read_bytes()).hexdigest() for path in scratch.rglob("*.dll")
    }


def check(key: str, configuration: str, work: Path) -> str:
    rel, game_prop = PROJECTS[key]
    project = REPO / rel
    scratch = work / key
    overrides = [
        f"-p:MagnetarData={scratch / 'Magnetar'}",
        f"-p:Pulsar={scratch / 'Pulsar'}",
    ]

    props = msbuild_props(
        project,
        [f"-p:Configuration={configuration}", *overrides],
        ["AssemblyName", "TargetPath", "DeployPlugin", game_prop],
    )
    if not props[game_prop] or not Path(props[game_prop]).is_dir():
        return f"SKIP {key}: {game_prop} folder {props[game_prop]!r} not found"
    if props["DeployPlugin"].lower() == "true":
        return (
            f"FAIL {key}: DeployPlugin evaluates to true without -p:DeployPlugin "
            "(set in Directory.Build.props.user?), so a plain build deploys"
        )
    assembly = props["AssemblyName"]
    target = Path(props["TargetPath"])

    failures = []
    for label, extra, deploys in STEPS:
        seed(scratch, assembly)
        before = snapshot(scratch)
        error = build(project, ["-c", configuration, *overrides, *extra])
        if error:
            failures.append(f"{label}: {error}")
        elif not deploys and snapshot(scratch) != before:
            failures.append(f"{label} modified the scratch plugin folders")
        elif deploys and hashlib.sha256(
            target.read_bytes()
        ).hexdigest() not in dll_hashes(scratch):
            failures.append(f"{label} did not deploy {target.name}")
    shutil.rmtree(scratch)

    if failures:
        return f"FAIL {key}: " + "; ".join(failures)
    return f"PASS {key}: plain build deploys nothing; -p:DeployPlugin=true and -t:Deploy deploy"


def main() -> int:
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    parser.add_argument(
        "--project",
        action="append",
        choices=sorted(PROJECTS),
        help="project to check (repeatable; default: all)",
    )
    parser.add_argument("-c", "--configuration", default="Release")
    args = parser.parse_args()
    keys = args.project or list(PROJECTS)

    real_dirs = sorted(
        {d for k in keys for d in real_plugin_dirs(REPO / PROJECTS[k][0])}
    )
    real_before = {d: snapshot(d) for d in real_dirs}

    results = []
    with tempfile.TemporaryDirectory(prefix="deploy-check-") as tmp:
        for key in keys:
            try:
                results.append(check(key, args.configuration, Path(tmp)))
            except subprocess.CalledProcessError as error:
                results.append(f"FAIL {key}: {error}")

    results += [
        f"FAIL real plugin folder {d} changed during the check"
        for d in real_dirs
        if snapshot(d) != real_before[d]
    ]

    print("\n".join(results))
    return 1 if any(r.startswith("FAIL") for r in results) else 0


if __name__ == "__main__":
    sys.exit(main())
