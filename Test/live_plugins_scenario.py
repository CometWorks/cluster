"""Starts the package with the Magnetar and the server plugins that a deployment's Quasar puts beside it, and checks
that Magnetar is the version which runs there now and that every plugin loads on a regular node and on the World
Authority.

    live_dependencies.sh SSH_TARGET QUASAR_DIR DEPENDENCIES
    CLUSTER_PACKAGE=... python live_plugins_scenario.py DEPENDENCIES

The other scenarios use the test host's own Magnetar and none of the server plugins, so they can't see a plugin that
refuses a new Magnetar: its check of the code it patches (EnsureCode) finds a "conflicting code change".
"""

from __future__ import annotations

import json
import os
import re
import sys
from datetime import datetime, timezone
from pathlib import Path

DEPENDENCIES = Path(sys.argv[1]).resolve()
os.environ["MAGNETAR_HOME"] = str(DEPENDENCIES / "Magnetar")
os.environ["CLUSTER_TEST_PLUGIN"] = "0"  # the frozen plugin set takes no extras

import bench as bench_module  # noqa: E402

os.environ["DIRECT_TRANSPORT_SOURCE"] = ""
os.environ["DIRECT_TRANSPORT_BINARIES"] = str(DEPENDENCIES / "DirectTransport")
os.environ["CLUSTER_COMMON_PLUGINS"] = str(DEPENDENCIES / "CommonPlugins")
os.environ["CLUSTER_HUB_PLUGINS"] = ""
os.environ["CLUSTER_EXTRA_PLUGINS"] = ""

# The game adds these two by itself; the log doesn't list them among the enabled plugins.
IMPLICIT = {"dotnet-compat", "linux-compat"}
REFUSED = re.compile(
    r"conflicting code changes:|Code change in|Failed to (?:load|init|instantiate)|"
    r"(?:Failed|Error|Exception).{0,40}(?:plugin|Plugin\.Init)|Could not load (?:file|type)|MissingMethodException",
)


def scenario(bench) -> None:
    running = (DEPENDENCIES / "running-magnetar").read_text().strip()
    release = json.loads(
        (DEPENDENCIES / "Magnetar/.quasar-magnetar-release.json").read_text()
    )
    taken = release["releaseTagName"].removeprefix("v")
    bench.check(
        "Magnetar is the version that runs now",
        taken == running,
        f"running {running}, the next deployment takes {taken}",
    )
    wanted = {p.name for p in (DEPENDENCIES / "CommonPlugins").iterdir()} - IMPLICIT
    bench.start_cluster()
    for node in ("node-1", "wa-1"):
        loader = "\n".join(
            p.read_text(errors="replace")
            for p in bench.run_root.glob(f"{node}-magnetar/info*.log")
        )
        enabled = set(re.findall(r"\(([\w.-]+)\)", loader_line(loader)))
        bench.check(
            f"{node}: every plugin is enabled",
            bool(wanted) and wanted <= enabled,
            f"{len(wanted)} wanted, missing {sorted(wanted - enabled)}",
        )
        logs = list(bench.run_root.glob(f"{node}-data*/SpaceEngineersDedicated*.log"))
        text = loader + "\n".join(p.read_text(errors="replace") for p in logs)
        started = re.search(r"startup: Magnetar=([\d.]+)", text)
        bench.check(
            f"{node}: runs that Magnetar",
            bool(started) and started[1] == taken,
            started[1] if started else "the log names no version",
        )
        scans = len(re.findall(r"Scanning for conflicting code changes", text))
        refused = sorted(
            {line[:300] for line in text.splitlines() if REFUSED.search(line)}
        )
        bench.record(f"{node}-refused", refused)
        bench.check(
            f"{node}: no plugin refuses to load",
            scans > 0 and not refused,
            f"{scans} plugins checked the game's code; {refused[:4]}",
        )


def loader_line(text: str) -> str:
    return "\n".join(line for line in text.splitlines() if "Enabled Plugins:" in line)


scenario.regular_nodes = 1


def main() -> int:
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime(
        "%Y%m%d-%H%M%SZ-live-plugins"
    )
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        scenario, "P2-LIVE-PLUGINS", "the deployment's plugins load", "2", results
    )
    print(json.dumps({"error": outcome.error, "results": str(results)}))
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
