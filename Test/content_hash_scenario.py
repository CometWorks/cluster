"""SE-2849: every process of a cluster calculates the same content hash, whenever it was started (P2-CONTENT-HASH).

    CONTENT_MODS=<folder with *.sbm> python Test/content_hash_scenario.py   (Test/'s virtualenv, host.env done)

A parked unit is only credited if the node that loads it has the content hash of the node that parked it. WA + node-1 +
node-2 in a survival world with the mods of the folder and a sun that takes 120 minutes. Node-2 starts ten minutes after
node-1, then node-1 starts anew. Each process is asked for what the hash reads of every block, item and blueprint
definition, node-1 also a second time, and for the rest of the hash. All answers have to be the same. The full answers
stay in the results folder, and the first difference of each differing definition is printed.
"""

from __future__ import annotations

import json
import os
import re
import shutil
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

import bench as bench_module
from cluster import wait_until
from scenarios_offline import _survival_template
from unit_lifecycle_scenario import N1, N2, node

APART_SECONDS = int(os.environ.get("CONTENT_APART_SECONDS", "600"))


def world(bench, mods: list[Path]) -> None:
    _survival_template(bench, sun_rotation_minutes=120)
    items = "".join(
        f'<ModItem FriendlyName="{mod.stem}"><Name>{mod.name}</Name><PublishedFileId>{mod.stem}</PublishedFileId>'
        "<PublishedServiceName>Steam</PublishedServiceName></ModItem>"
        for mod in mods
    )
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = bench.cluster.config.world_template / name
        text, count = re.subn(
            r"<Mods\s*/>", f"<Mods>{items}</Mods>", path.read_text(), count=1
        )
        if count != 1:
            raise AssertionError(f"{name}: no empty <Mods /> to replace")
        path.write_text(text)
    bench.cluster.kill()
    bench.cluster.prepare(wipe=True)
    for process in ("wa-1", N1, N2):
        for mod in mods:
            target = bench.run_root / f"{process}-data" / "Mods" / mod.name
            shutil.copytree(mod, target, dirs_exist_ok=True)


def difference(first: str, second: str) -> str:
    at = next(
        (i for i, (a, b) in enumerate(zip(first, second)) if a != b),
        min(len(first), len(second)),
    )
    field = re.findall(r"(\w+)=", first[:at])[-1:]
    return f"after {field}: {first[max(0, at - 30):at + 60]!r} / {second[max(0, at - 30):at + 60]!r}"


def run(bench) -> None:
    mods = sorted(Path(os.environ["CONTENT_MODS"]).glob("*.sbm"))
    world(bench, mods)
    taken = {}

    def take(label: str, name: str) -> None:
        def answer():
            found = node(bench, name, "/offline-test-definitions")
            return found if found["hash"] else None

        taken[label] = wait_until(answer, 300, f"{label}: the mod files are hashed", 3)
        bench.record(label, taken[label])

    bench.cluster.start(["wa-1", N1])
    bench.cluster.wait_ready(nodes=["wa-1", N1], serving=True)
    take("node-1", N1)
    time.sleep(APART_SECONDS)
    take("node-1 later", N1)
    bench.cluster.start_node(N2)
    bench.cluster.wait_ready(serving=True)
    take("node-2", N2)
    bench.cluster.restart_node(N1)
    time.sleep(10)
    bench.cluster.wait_ready(serving=True)
    take("node-1 anew", N1)

    first = taken["node-1"]
    bench.check(
        "the mods are loaded",
        len(first["definitions"]) > 3000,
        f"{len(mods)} mods, {len(first['definitions'])} definitions",
    )
    for label, other in list(taken.items())[1:]:
        differ = [
            f"{key}: {difference(text, other['definitions'].get(key, ''))}"
            for key, text in first["definitions"].items()
            if other["definitions"].get(key) != text
        ]
        for line in differ[:20]:
            print(f"{label}: {line}", flush=True)
        bench.check(
            f"{label}: the definitions are those of node-1",
            not differ,
            f"{len(differ)} of {len(first['definitions'])} differ; the text id of the refinery's name is "
            f"{first['texts']} and {other['texts']}",
        )
        bench.check(
            f"{label}: mod files and settings are those of node-1",
            other["hash"] == first["hash"],
            f"{first['hash'][:33]} / {other['hash'][:33]}",
        )


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-content-hash")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    run.regular_nodes = 2
    outcome = bench_module.run_scenario(
        run,
        "P2-CONTENT-HASH",
        "SE-2849: every process calculates the same content hash",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    for item in outcome.checks:
        print(
            ("ok     " if item.passed else "FAILED ")
            + item.label
            + (f" - {item.detail}" if item.detail else "")
        )
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
