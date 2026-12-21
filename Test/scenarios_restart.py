"""Shared helpers for rigs that stop and restart the cluster: graceful shutdown, waits for every process to exit,
restarts on fresh data roots, saved logs and world tool calls. The snapshot, shutdown and restart scenarios that
lived here tested partition saves and went with the partitions (SE-2946).
"""

from __future__ import annotations

import json
import subprocess
from pathlib import Path

from cluster import ClusterError, wait_until
from scenarios_core import HANDOVER_TIMEOUT
from scenarios_recovery import RECOVERY_TIMEOUT

#: The bash lanes' SERVER_TIMEOUT: the budget for a (re)started process to reach Game ready. It also
#: bounds how far the warm WA clock may run past the restored checkpoint. The bash lane used 180 s
#: against the recompiled server; Magnetar nodes load slower, so this is the CLI's wait_ready budget.
SERVER_TIMEOUT = 300
PROCESSES = ("node-1", "node-2", "wa-1", "gateway")


# -- shared plumbing ------------------------------------------------------------------------


def _tool(bench, *args: str) -> subprocess.CompletedProcess:
    """MagnetarWorld with the game assemblies it resolves (the CLI's tool environment)."""
    return subprocess.run(["dotnet", str(bench.cluster.config.world_tool), *args], capture_output=True, text=True,
                          timeout=300, env=bench.cluster._tool_env())


def _tool_json(bench, *args: str) -> dict:
    result = _tool(bench, *args)
    if result.returncode != 0:
        raise ClusterError(f"MagnetarWorld {args[0]} failed: {(result.stdout + result.stderr)[-400:]}")
    return json.loads(result.stdout)


def _verifies(bench, path) -> bool:
    return _tool(bench, "verify-mps", str(path)).returncode == 0


def _entity_ids(bench, path) -> list[int]:
    return _tool_json(bench, "verify-mps", str(path))["entityIds"]


def _values(collection) -> list:
    """jq's `.X[]` iterates an array or an object's values alike."""
    return list(collection.values()) if isinstance(collection, dict) else list(collection or [])


def _try(call, default=None):
    try:
        return call()
    except (ClusterError, OSError, ValueError):
        return default


def _retry_post(bench, node_id: str, path: str, timeout: float = HANDOVER_TIMEOUT) -> bool:
    """The lanes' `for ...; do curl -X POST ... && break; sleep 1; done`: a busy game thread may
    refuse a capture request for a moment."""
    def accepted():
        try:
            bench.cluster.node(node_id, path, method="POST")
            return True
        except ClusterError:
            return False

    try:
        wait_until(accepted, timeout, f"{node_id} to accept POST {path}")
        return True
    except ClusterError:
        return False


def _sequence(save) -> int:
    if not isinstance(save, dict):
        return 0
    return (save.get("SaveId") or {}).get("Sequence") or 0


def _newest(bench, path: str):
    return _try(lambda: bench.cluster.get(path))


def _alive(bench, name: str) -> bool:
    process = bench.cluster.processes.get(name)
    return process is not None and process.poll() is None


def _preserve_logs(bench, suffix: str) -> dict[str, Path]:
    """The next spawn rotates each process log aside, and bench.close copies only the live ones:
    keep the first incarnation's logs as evidence."""
    kept = {}
    for name in PROCESSES:
        source = bench.run_root / f"{name}.log"
        if source.is_file():
            target = bench.dir / f"{name}-{suffix}.log"
            target.write_bytes(source.read_bytes()[-2_000_000:])
            bench.result.artifacts.append(target.name)
            kept[name] = target
    return kept


def _graceful_shutdown(bench, record: str) -> dict:
    """Graceful drain: every partition writes a Final save, the WA registers a final global
    snapshot, and every process (Gateway included) exits."""
    shutdown = bench.cluster.post(f"/registry/shutdown/graceful?timeoutSeconds={RECOVERY_TIMEOUT}&forceAfterSeconds=0",
                                  timeout=RECOVERY_TIMEOUT + 30)
    bench.record(record, shutdown)
    last = (shutdown or {}).get("LastShutdown") or {}
    if not (shutdown.get("Phase") == 4 and last.get("Dirty") == [] and last.get("GlobalRef") is not None):
        raise ClusterError(f"graceful shutdown did not produce a clean global snapshot: {json.dumps(shutdown)[:400]}")
    return shutdown


def _wait_all_exited(bench, label: str) -> None:
    try:
        wait_until(lambda: not any(_alive(bench, name) for name in PROCESSES), RECOVERY_TIMEOUT,
                   "every cluster process to exit")
    except ClusterError:
        pass
    alive = [name for name in PROCESSES if _alive(bench, name)]
    for name in PROCESSES:
        bench.check(f"{name} exited {label}", name not in alive)
    if alive:
        # Nothing after this can run: the restart needs the ports and the data roots.
        raise ClusterError(f"still running {label}: {', '.join(alive)}")


def _start_gateway(bench) -> None:
    """The Gateway alone, on the retained (warm) or wiped (rebuild) registry directory."""
    bench.cluster.start(nodes=[])
    bench.cluster.wait_node_log("gateway", "Gateway listening", timeout=SERVER_TIMEOUT)


def _start_restarted(bench, order: list[str], env: dict[str, dict[str, str]], wa_world: Path | None = None) -> None:
    config = bench.cluster.config
    for node_id, extra in env.items():
        config.node_env_by_id[node_id] = {**config.node_env_by_id.get(node_id, {}), **extra}
    if wa_world is not None:
        # The WA loads the warm world (its checkpoint rewritten from the Final global save) as its
        # premade world; CLUSTER_WORLD stays the split world, as in the shell lane.
        wa = next(node for node in config.nodes if node.node_id == "wa-1")
        config.node_data(wa).mkdir(parents=True, exist_ok=True)
        bench.cluster.seed_dedicated_config(wa)
        cfg = config.node_data(wa) / "SpaceEngineers-Dedicated.cfg"
        text = cfg.read_text()
        seeded = f"<PremadeCheckpointPath>{config.premade_world(wa)}</PremadeCheckpointPath>"
        if seeded not in text:
            raise ClusterError(f"the seeded WA config names no per-node premade path: {cfg}")
        cfg.write_text(text.replace(seeded, f"<PremadeCheckpointPath>{wa_world}</PremadeCheckpointPath>"))
    for node_id in order:
        bench.cluster.start_node(node_id)
