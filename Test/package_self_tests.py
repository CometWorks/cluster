"""The self-tests that the package's own programs bring along, as Build/release.sh runs them (CLUSTER_PACKAGE, host.env)."""

import os
import subprocess
import sys
from pathlib import Path

PROGRAMS = (
    "registry/ClusterRegistry.dll",
    "cli/ClusterRegistry.Cli/ClusterRegistry.Cli.dll",
    "tools/MagnetarWorld/MagnetarWorld.dll",
)


def main() -> int:
    package = Path(os.environ["CLUSTER_PACKAGE"]).resolve()
    env = {**os.environ, "GATEWAY_RS_BIN": str(package / "gateway-rs/gateway-rs")}
    failed = 0
    for program in PROGRAMS:
        done = subprocess.run(
            ["dotnet", program, "--self-test"],
            cwd=package,
            env=env,
            capture_output=True,
            text=True,
        )
        print(done.stdout[-3000:], done.stderr[-2000:])
        failed += done.returncode != 0
        print(f"{'FAILED' if done.returncode else 'ok'} self-test of {program}")
    print("FAIL" if failed else "PASS")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
