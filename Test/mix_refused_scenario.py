"""A node of another release is refused, whichever of the two is the newer one.

OLD_PACKAGE=folder python Test/mix_refused_scenario.py   (Test/'s virtualenv, host.env; CLUSTER_PACKAGE is the new one)
"""

import os
import subprocess
import sys
from pathlib import Path


def main() -> int:
    new, old = os.environ["CLUSTER_PACKAGE"], os.environ["OLD_PACKAGE"]
    results = Path(os.environ["CLUSTER_TEST_RESULTS"])
    failed = 0
    for name, runs, joins in (
        ("the new node at the old cluster", old, new),
        ("the old node at the new cluster", new, old),
    ):
        command = [
            sys.executable,
            "-u",
            str(Path(__file__).with_name("mixed_bench.py")),
        ]
        command += ["--old", runs, "--new", joins, "--expect-refusal"]
        command += ["--results", str(results / name.replace(" ", "-"))]
        code = subprocess.run(command).returncode
        failed += code != 0
        print(f"{'FAILED' if code else 'ok'} {name} is refused", flush=True)
    print("FAIL" if failed else "PASS")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
