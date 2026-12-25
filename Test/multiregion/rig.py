#!/usr/bin/env python3
"""SE-2190 two-host rig: run cluster scenarios across the main and the remote host, with or without
a netem delay on the cluster traffic between them, and print a pass/fail summary per scenario.

    uv run python multiregion/rig.py --delay off             # the core set at LAN latency
    uv run python multiregion/rig.py --delay on              # the same at 110 +-10 ms each way
    uv run python multiregion/rig.py --delay on P1-HND-03    # a selection
    uv run python multiregion/rig.py --delay on --set all    # every scenario of run_suite.py
    uv run python multiregion/rig.py --summary RESULTS_DIR   # print a finished run's summary again

Order of a run: settings and both hosts' free RAM, netem cleared, then applied and measured (with
--delay on) or measured clear (off), run_suite.py with CLUSTER_MR=1, netem measured again and
cleared. The delay is cleared in a ``finally`` and on SIGTERM/SIGINT/SIGHUP; if the rig dies without
that, each host's watchdog clears it within netem.LEASE_STALE_SECONDS. Results go to
CLUSTER_TEST_RESULTS/mr-<delay>-<UTC time>/: the suite's evidence, netem-before.json,
netem-after.json, multiregion-summary.json and Summary-multiregion.md.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import signal
import subprocess
import sys
import threading
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import netem  # noqa: E402
from rigconfig import TEST_DIR, load  # noqa: E402
import hostenv  # noqa: E402

#: Scenarios whose traffic crosses the two hosts in the ways the multi-region plan worries about:
#: handovers and client moves, characters, balancing, drain and recovery, saves and replicas, the
#: World Authority's commands and broadcasts, chat. Each starts its own cluster (about 2-6 min).
CORE = [
    "P1-CTL",
    "P1-HND-03",
    "P1-HND-01",
    "P1-AUTO",
    "P1-HND-SEAT",
    "P1-HND-04",
    "P1-HND-05",
    "P1-HND-02",
    "P1-INF-01",
    "P1-CHR-01",
    "P1-CHR-02",
    "P1-CHR-04",
    "P1-BAL-01",
    "P1-GWY-08",
    "P1-REC-02b",
    "P1-REC-04",
    "P1-REC-06",
    "P1-DRAIN-01",
    "P1-REC-05a",
    "P1-REC-01",
    "P1-SAV-01",
    "P1-SAV-06",
    "P1-SAV-07",
    "P1-SAV-09",
    "P1-FAST-03",
    "P1-MOD-LOCAL",
    "P2-WA-00",
    "P2-WA-01",
    "P2-WA-ECON",
    "P2-WA-STORE-TIMEOUT",
    "P2-WA-NODE-WAIT",
    "P2-WA-REP-BURST",
    "P2-WA-06b",
    "P2-CHAT-LATENCY",
    "P3-HND-01",
    "P3-HND-CREW",
    "P3-ID-01",
]
#: GiB a scenario's processes may take on each host (a node ~4, a no-render client ~3.7).
NEED_MAIN_GB, NEED_REMOTE_GB = 16, 6
FLOOR_MAIN_GB = float(os.environ.get("CLUSTER_MR_MAIN_FLOOR_GB", "16"))
FLOOR_REMOTE_GB = float(os.environ.get("CLUSTER_MR_REMOTE_FLOOR_GB", "10"))

#: How a failed scenario's first failure reads, for the triage column. Order matters: first match wins.
CAUSES = [
    ("rig: staged start", r"needs node control: no explicit node selection"),
    ("rig: node id reuse", r"node_id_retired|node_not_planned"),
    ("rig: node restart", r"was not started by this bench"),
    ("rig: setup", r"^SETUP:"),
    (
        "rig: layout",
        r"fixture layout|reports no \w+ partition it owns|expected on node-\d",
    ),
    ("start", r"multi-host start not settled|did not start on|staging the world"),
    (
        "timeout",
        r"[Tt]imed? ?out|did not .* within|not settled within|TimeoutExpired|deadline",
    ),
    ("lease", r"[Ll]ease"),
    ("handover", r"[Hh]andover|HandoverBlocked|transfer"),
    ("hitch", r"[Hh]itch|frame|sim speed|sim ratio"),
    ("connection", r"[Cc]onnection (refused|reset)|unreachable|ECONN"),
]


def available_gb(side_login: str | None) -> float:
    script = "awk '/MemAvailable/ {print $2}' /proc/meminfo"
    argv = (
        ["bash", "-c", script]
        if side_login is None
        else [*netem.SSH_BASE, side_login, script]
    )
    return (
        int(
            subprocess.run(
                argv, capture_output=True, text=True, timeout=30
            ).stdout.strip()
        )
        / 1048576
    )


def classify(entry: dict) -> tuple[str, str]:
    """(cause, first failure text) of a failed scenario run."""
    failed = [check for check in entry.get("checks", []) if not check.get("passed")]
    text = entry.get("error") or ""
    if failed:
        first = failed[0]
        text = f"{first['label']}: {first.get('detail', '')}" + (
            f" | {text}" if text else ""
        )
    for cause, pattern in CAUSES:
        if re.search(pattern, text):
            return cause, text
    return "other", text


def summarize(results: Path) -> dict:
    if (results / "results.json").is_file():
        data = json.loads((results / "results.json").read_text())
    else:
        # A stopped suite writes no results.json: take each finished scenario's own result.json, in run order.
        files = sorted(results.glob("*/result.json"), key=lambda f: f.stat().st_mtime)
        data = [
            {**json.loads(f.read_text()), "directory": f.parent.name} for f in files
        ]
    rows = []
    for entry in data:
        checks = entry.get("checks", [])
        row = {
            "scenario": entry["directory"],
            "passed": entry["passed"],
            "seconds": round(entry.get("seconds", 0)),
            "checks": f"{sum(1 for c in checks if c.get('passed'))}/{len(checks)}",
        }
        if not entry["passed"]:
            row["cause"], row["failure"] = classify(entry)
        rows.append(row)
    return {
        "results": str(results),
        "rows": rows,
        "passed": sum(r["passed"] for r in rows),
        "total": len(rows),
    }


def print_summary(summary: dict, out=sys.stdout) -> None:
    print(
        f"\nScenario summary ({summary['passed']}/{summary['total']} passed) - {summary['results']}",
        file=out,
    )
    for row in summary["rows"]:
        verdict = "PASS" if row["passed"] else "FAIL"
        extra = "" if row["passed"] else f"  [{row['cause']}] {row['failure'][:160]}"
        print(
            f"  {verdict}  {row['scenario']:24} {row['checks']:>7} {row['seconds']:>5}s{extra}",
            file=out,
        )


def markdown(summary: dict, delay: bool, config, before: dict, after: dict) -> str:
    remote2 = ""
    if config.remote2:
        remote2 = f", remote2 {config.remote2.name} {config.remote2.address}"
        if delay:
            remote2 += f" ({config.pair_delay_ms}±{config.pair_jitter_ms} ms each way between the remotes)"
    lines = [
        f"# Multi-region rig run ({'delay ' + str(config.delay_ms) + '±' + str(config.jitter_ms) + ' ms each way' if delay else 'no delay'})",
        "",
        f"Main {config.main.name} {config.main.address}, remote {config.remote.name} {config.remote.address}"
        f"{remote2}. "
        f"{summary['passed']}/{summary['total']} scenario runs passed.",
        "",
        "## Measured latency",
        "",
        "| When | Direction | ping avg (min-max) ms | cluster port TCP avg ms | ssh TCP avg ms |",
        "|---|---|---|---|---|",
    ]
    for label, data in (("before", before), ("after", after)):
        for direction, values in data.items():
            if direction == "expected":
                continue
            ping, port, ssh = (
                values["ping"],
                values["tcp-cluster-port"],
                values["tcp-ssh"],
            )
            lines.append(
                f"| {label} | {direction} | {ping.get('avg')} ({ping.get('min')}-{ping.get('max')}) | "
                f"{port.get('avg')} | {ssh.get('avg')} |"
            )
    lines += [
        "",
        "## Scenarios",
        "",
        "| Scenario | Result | Checks | Time | Cause | First failure |",
        "|---|---|---|---|---|---|",
    ]
    for row in summary["rows"]:
        failure = row.get("failure", "").replace("|", "/").replace("\n", " ")[:300]
        lines.append(
            f"| `{row['scenario']}` | {'PASS' if row['passed'] else '**FAIL**'} | {row['checks']} | "
            f"{row['seconds']}s | {row.get('cause', '')} | {failure} |"
        )
    return "\n".join(lines) + "\n"


def compare(without: str, with_delay: str) -> str:
    """Markdown: every scenario of two runs side by side, the ones that fail only with the delay first.
    Each side may name several results folders (shards), comma-separated; a later run of a scenario
    wins over an earlier one."""
    rows = {}
    for key, folders in (("off", without), ("on", with_delay)):
        for folder in sorted(
            folders.split(","), key=lambda f: Path(f).expanduser().name
        ):
            for row in summarize(Path(folder).expanduser())["rows"]:
                rows.setdefault(row["scenario"], {})[key] = row

    def verdict(row):
        return (
            "-"
            if row is None
            else ("PASS" if row["passed"] else f"FAIL ({row['cause']})")
        )

    def order(item):
        off, on = item[1].get("off"), item[1].get("on")
        delay_only = bool(off and on and off["passed"] and not on["passed"])
        return (
            not delay_only,
            bool(off and on and off["passed"] == on["passed"]),
            item[0],
        )

    lines = [
        f"Without delay: `{without}`  ",
        f"With delay: `{with_delay}`",
        "",
        "| Scenario | No delay | Delay | First failure with delay |",
        "|---|---|---|---|",
    ]
    for name, pair in sorted(rows.items(), key=order):
        on = pair.get("on")
        failure = (
            ""
            if on is None or on["passed"]
            else on["failure"].replace("|", "/").replace("\n", " ")[:240]
        )
        lines.append(
            f"| `{name}` | {verdict(pair.get('off'))} | {verdict(on)} | {failure} |"
        )
    return "\n".join(lines) + "\n"


class Lease(threading.Thread):
    """Refreshes the netem watchdogs' lease while the run lasts, and every 30 s checks that the delay is still in
    place: a qdisc removed under the run (a manual clear, a watchdog) makes the run fail instead of passing
    undelayed."""

    def __init__(self, config):
        super().__init__(daemon=True, name="netem-lease")
        self.config, self.stopped, self.losses = config, threading.Event(), []

    def run(self):
        tick = 0
        while not self.stopped.wait(30):
            tick += 1
            if tick % 2 == 0:
                netem.touch_lease(self.config)
            try:
                gone = netem.lost(self.config)
            except (
                Exception
            ) as error:  # noqa: BLE001 - a failed check is not a lost delay
                print(f"[rig] netem check failed: {error}")
                continue
            if gone and not self.stopped.is_set():
                at = datetime.now(timezone.utc).strftime("%H:%M:%SZ")
                self.losses.append({"at": at, "devices": gone})
                print(f"[rig] the delay is GONE at {at} on {', '.join(gone)}")


class Impairer(threading.Thread):
    """CLUSTER_MR_IMPAIR=spikes: 500 ms on top of the delay for 2 s every 30 s, and a 2 s stall (100 % loss) every
    minute, half a minute after the spikes. Each change is logged with its UTC time to impairments.log.
    """

    def __init__(self, config, log: Path):
        super().__init__(daemon=True, name="netem-impair")
        self.config, self.log, self.stopped = config, log, threading.Event()

    def _do(self, what: str, **change) -> None:
        if netem.cut_marker().exists():  # a scenario holds the link cut
            return
        netem.impair(self.config, **change)
        with open(self.log, "a") as out:
            out.write(
                f"{datetime.now(timezone.utc).strftime('%H:%M:%S.%f')[:-3]} {what}\n"
            )

    def run(self):
        tick = 0
        while not self.stopped.wait(15):
            tick += 1
            if tick % 2 == 0:  # every 30 s
                self._do("spike 500 ms", extra_ms=500)
            elif tick % 4 == 1 and tick > 1:  # every 60 s, offset 15 s from a spike
                self._do("stall", lost=True)
            else:
                continue
            self.stopped.wait(2)
            self._do("normal")


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    parser.add_argument("scenarios", nargs="*", help="scenario ids (default: --set)")
    parser.add_argument(
        "--delay",
        choices=("on", "off", "real"),
        help="apply the netem delay for the run; real: a real long link, no netem, latency measured only "
        "(with CLUSTER_MR_REAL_CUT=1 a 0 ms netem tree, which the cut scenarios need)",
    )
    parser.add_argument(
        "--set",
        choices=("core", "all"),
        default="core",
        help="scenario set without ids (core)",
    )
    parser.add_argument(
        "--bed",
        choices=("hosts", "netns"),
        default="hosts",
        help="hosts: the two hosts of host.env; netns: both on this host in namespaces (no sudo)",
    )
    parser.add_argument(
        "--compare",
        nargs=2,
        metavar=("OFF", "ON"),
        help="side by side table of two runs",
    )
    parser.add_argument(
        "--summary",
        help="print the summary of a finished run's results directory and exit",
    )
    args = parser.parse_args(argv)
    if args.compare:
        print(compare(args.compare[0], args.compare[1]), end="")
        return 0
    if args.summary:
        print_summary(summarize(Path(args.summary).expanduser()))
        return 0
    if not args.delay:
        parser.error("--delay on|off|real is required")
    delay = args.delay == "on"
    real = args.delay == "real"
    if not os.environ.get("PULSAR_GITHUB_TOKEN"):
        # Every node start asks GitHub for its hub pins' hashes. Anonymous, that is 60 requests an
        # hour per public address, which a few parallel beds use up in minutes, after which nodes
        # fail "Failed to load core plugin". Hosts keep the token in .bashrc (docs/test-hosts.md).
        token = (
            os.environ.get("GITHUB_TOKEN")
            or subprocess.run(
                ["bash", "-ic", 'printf %s "${PULSAR_GITHUB_TOKEN:-$GITHUB_TOKEN}"'],
                capture_output=True,
                text=True,
                stdin=subprocess.DEVNULL,
            ).stdout.strip()
        )
        if token:
            os.environ["PULSAR_GITHUB_TOKEN"] = token
        else:
            print(
                "[rig] warning: no PULSAR_GITHUB_TOKEN; parallel beds will hit GitHub's anonymous rate limit"
            )
    if args.bed == "netns" and os.environ.get("CLUSTER_MR_BED") != "netns":
        state = hostenv.HOST.test_root.parent / "netns-bed"
        bed = Path(__file__).resolve().parent / "netns-bed.sh"
        os.environ.setdefault(
            "CLUSTER_MR_PYTHON", sys.executable
        )  # the venv's, with pyroute2 for the tunnel
        os.execvp(
            "bash",
            [
                "bash",
                str(bed),
                str(state),
                str(hostenv.HOST.test_root),
                "--",
                sys.executable,
                str(Path(__file__).resolve()),
                *argv,
            ],
        )
    # A cut is a netem change (100 % loss), so a real link gets a 0 ms tree for scenarios that cut it, such as
    # P2-REGION-LINK-HOLD. The suite's own netem calls load the config again: the zeros go through the environment.
    realcut = real and os.environ.get("CLUSTER_MR_REAL_CUT") == "1"
    if realcut:
        for name in (
            "DELAY_MS",
            "JITTER_MS",
            "REMOTE_PAIR_DELAY_MS",
            "REMOTE_PAIR_JITTER_MS",
        ):
            os.environ["CLUSTER_MR_" + name] = "0"
    config = load()
    netns = os.environ.get("CLUSTER_MR_BED") == "netns"
    selection = args.scenarios or (CORE if args.set == "core" else [])

    runner = [str(TEST_DIR / "run_suite.py")]
    if any(name.startswith("MIX-") for name in selection):
        if (
            not all(name.startswith("MIX-") for name in selection)
            or os.environ.get("CLUSTER_MR_REGIONS") != "1"
        ):
            parser.error(
                "run the MIX- scenarios without others, with CLUSTER_MR_REGIONS=1"
            )
        # The builds: CLUSTER_PACKAGE is the old one, CLUSTER_MR_NEW_PACKAGE the new one (default: the same).
        if hostenv.HOST.package is None:
            parser.error("the MIX- scenarios need an unpacked CLUSTER_PACKAGE")
        old = str(hostenv.HOST.package)
        runner = [
            str(TEST_DIR / "mixed_bench.py"),
            "--old",
            old,
            "--new",
            os.environ.get("CLUSTER_MR_NEW_PACKAGE") or old,
        ]

    main_gb = available_gb(None)
    # In the netns bed every remote side shares this machine: each one gets what the sides before it left.
    remote_gb = {
        host.side.name: (
            available_gb(host.ssh)
            if not netns
            else main_gb - NEED_MAIN_GB - index * NEED_REMOTE_GB
        )
        for index, host in enumerate(config.remotes)
    }
    print(
        f"[rig] available RAM: {config.main.name} {main_gb:.1f} GB, "
        + ", ".join(f"{name} {gb:.1f} GB" for name, gb in remote_gb.items())
    )
    if (
        main_gb - NEED_MAIN_GB < FLOOR_MAIN_GB
        or min(remote_gb.values()) - NEED_REMOTE_GB < FLOOR_REMOTE_GB
    ):
        print(
            f"[rig] not enough free RAM (need {NEED_MAIN_GB}+{FLOOR_MAIN_GB:.0f} / {NEED_REMOTE_GB}+{FLOOR_REMOTE_GB:.0f} GB)"
        )
        return 4

    stamp = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ")
    impair = os.environ.get("CLUSTER_MR_IMPAIR", "")
    if os.environ.get("CLUSTER_MR_TUNNEL"):
        impair = (
            f"{os.environ['CLUSTER_MR_TUNNEL']}{os.environ.get('CLUSTER_MR_TUNNEL_MTU', '1420')}"
            + (f"-{impair}" if impair else "")
        )
    results = (
        hostenv.HOST.results
        / f"mr-{args.bed if not netns else 'netns'}-{args.delay}{'-' + impair if impair else ''}-{stamp}"
    )
    results.mkdir(parents=True, exist_ok=True)
    lease = Lease(config)

    def on_signal(number, _frame):
        raise KeyboardInterrupt(f"signal {number}")

    for number in (signal.SIGTERM, signal.SIGHUP, signal.SIGINT):
        signal.signal(number, on_signal)

    suite = None
    code = 1
    try:
        if (
            not real or realcut
        ):  # no qdisc on a real link without the cut tree, and none to clear
            netem.clear(config)
        if delay or realcut:
            netem.apply(config)
            lease.start()
        ok, before = netem.verify(config, delayed=delay, real=real)
        (results / "netem-before.json").write_text(json.dumps(before, indent=1))
        print(
            f"[rig] latency before the run: {'PASS' if ok else 'FAIL'} "
            + "; ".join(
                f"{k} ping {v['ping'].get('avg')} ms, cluster port {v['tcp-cluster-port'].get('avg')} ms,"
                f" ssh {v['tcp-ssh'].get('avg')} ms"
                for k, v in before.items()
                if k != "expected"
            )
        )
        if not ok:
            print("[rig] the measured latency is not what the run needs; stopping")
            return 5
        env = {
            **os.environ,
            "CLUSTER_MR": "1",
            "CLUSTER_MR_DELAYED": "1" if delay or real else "0",
            "PYTHONUNBUFFERED": "1",
        }
        with open(results / "suite.log", "w") as log:
            suite = subprocess.Popen(
                [sys.executable, *runner, "--results", str(results), *selection],
                cwd=TEST_DIR,
                env=env,
                stdout=log,
                stderr=subprocess.STDOUT,
                start_new_session=True,
            )
            print(f"[rig] suite running (pid {suite.pid}), log {results / 'suite.log'}")
            impairer = (
                Impairer(config, results / "impairments.log")
                if delay and netem.profile() == "spikes"
                else None
            )
            if impairer:
                impairer.start()
            code = suite.wait()
            if impairer:
                impairer.stopped.set()
                impairer.join()
                netem.impair(config)
        suite = None
        if lease.losses:
            (results / "netem-lost.json").write_text(json.dumps(lease.losses, indent=1))
            print(
                f"[rig] the delay was lost during the run ({lease.losses[0]['at']} first); the run does not count"
            )
            code = code or 6
        ok, after = netem.verify(config, delayed=delay, real=real)
        (results / "netem-after.json").write_text(json.dumps(after, indent=1))
        print(f"[rig] latency after the run: {'PASS' if ok else 'FAIL'}")
    except KeyboardInterrupt as stop:
        print(f"[rig] interrupted ({stop}); stopping the suite and clearing the delay")
        if suite is not None and suite.poll() is None:
            os.killpg(suite.pid, signal.SIGINT)
            try:
                suite.wait(timeout=300)
            except subprocess.TimeoutExpired:
                os.killpg(suite.pid, signal.SIGKILL)
        after = {}
    finally:
        lease.stopped.set()
        if (not real or realcut) and not netem.clear(config):
            print(
                "[rig] WARNING: the delay is still set on a host; run `multiregion/netem.py clear`"
            )
    summary = summarize(results)
    (results / "multiregion-summary.json").write_text(json.dumps(summary, indent=1))
    before_data = (
        json.loads((results / "netem-before.json").read_text())
        if (results / "netem-before.json").is_file()
        else {}
    )
    (results / "Summary-multiregion.md").write_text(
        markdown(summary, delay, config, before_data, after or {})
    )
    print_summary(summary)
    print(f"[rig] suite exit {code}; {results / 'Summary-multiregion.md'}")
    return code


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
