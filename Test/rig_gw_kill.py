"""SE-2199 round 13 rig: SIGKILL the Gateway alone with a client joined and World Authority traffic.

No suite scenario kills the Gateway with a client: P2-WAR-02 (the only one that SIGKILLs it alone) runs node-1 and
wa-1 without one. This adds RIG-GW-KILL to run_suite's table and runs it like any scenario:

    uv run python rig_gw_kill.py RIG-GW-KILL

Checks: the client keeps playing or reconnects, WA banking commands flow again after the restart, exactly one
gateway-rs restart loop and one gateway-rs binary run after the restart, and the cluster then stops cleanly.
"""

import json
import random
import subprocess
import sys

import run_suite
from bench import wait_until
from scenarios import _session
from scenarios_core import CLIENT_ID, _join
from scenarios_recovery import _kill_gateway
from scenarios_wa import _balances, _post, _poll

TIMEOUT = 120


def _gateway_rs(bench) -> list[str]:
    """`pgrep -af gateway-rs` for this run root, without the pgrep line itself."""
    done = subprocess.run(["pgrep", "-af", "gateway-rs"], capture_output=True, text=True)
    marker = f"{bench.cluster.config.root}/gateway-relay.sock"
    return [line for line in done.stdout.splitlines() if marker in line and "pgrep" not in line]


def rig_gw_kill(bench) -> None:
    _join(bench)
    bench.cluster.post("/automatic/pause")
    owner = 940000000000000000 + random.randrange(32768)
    _post(bench, "node-1", f"/banking-test-create?ownerId={owner}&balance=1000")
    bench.check("before the kill: the account holds 1000 on every role",
                _poll(lambda: _balances(bench, owner, 1000), TIMEOUT) is not None)
    before = _gateway_rs(bench)
    bench.record("gateway-rs-before", before)
    session_before = _session(bench, CLIENT_ID)
    bench.record("session-before", session_before)
    bench.assert_move_probe(CLIENT_ID, "before-kill")

    _kill_gateway(bench)
    # cluster.start(nodes=[]) starts the Gateway --paused and only wait_ready resumes it; a real restart resumes.
    bench.cluster.post("/resume")

    def back():
        session = _session(bench, CLIENT_ID)
        return session if session and session.get("admissionState") == "Ready" and session.get("worldReady") else None

    session_after = wait_until(back, 180, "the client's session to be Ready on the restarted Gateway")
    bench.record("session-after", session_after)
    bench.check("the client keeps playing or reconnects: its session is Ready again",
                session_after is not None, json.dumps(session_after)[:300])
    bench.check("the client's character is alive after the restart", bench.living_character(CLIENT_ID) is not None)
    bench.assert_move_probe(CLIENT_ID, "after-restart")

    _post(bench, "node-1", f"/banking-test-change?ownerId={owner}&amount=-300")
    flowed = _poll(lambda: _balances(bench, owner, 700, ("node-1", "node-2", "wa-1")), TIMEOUT)
    bench.check("WA commands flow again after the restart: a debit of 300 reaches every role", flowed is not None)

    after = _gateway_rs(bench)
    bench.record("gateway-rs-after", after)
    # Each line is "PID ARGV...": the launch wrapper (bash -c), the restart loop (python gateway_supervisor.py) and
    # the binary (.../gateway-rs/gateway-rs).
    def kind(line: str) -> str:
        program = line.split()[1]
        if program == "bash":
            return "wrapper"
        return "binary" if program.endswith("/gateway-rs") else "loop"
    kinds = [kind(line) for line in after]
    bench.record("gateway-rs-kinds", {"before": [kind(line) for line in before], "after": kinds})
    bench.check("one gateway-rs restart loop and one gateway-rs binary after the restart",
                kinds.count("loop") == 1 and kinds.count("binary") == 1, json.dumps(after))
    bench.check("the gateway-rs processes are the ones from before the kill", sorted(after) == sorted(before),
                json.dumps({"before": before, "after": after}))

    shutdown = bench.cluster.post("/registry/shutdown/graceful?timeoutSeconds=180&forceAfterSeconds=0", timeout=210)
    bench.record("shutdown", shutdown)
    last = (shutdown or {}).get("LastShutdown") or {}
    bench.check("the cluster then stops cleanly", shutdown.get("Phase") == 4 and last.get("Dirty") == [],
                json.dumps(shutdown)[:400])
    bench.exercised(route="client joined + banking -> SIGKILL of the Gateway alone -> restart -> client, WA, relay, stop")


run_suite.SCENARIOS["RIG-GW-KILL"] = (rig_gw_kill, "SE-2199 rig: Gateway SIGKILL with a client and WA traffic", "3")

if __name__ == "__main__":
    sys.exit(run_suite.main(sys.argv[1:]))
