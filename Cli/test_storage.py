"""SE-2282: cluster-storage beside the Gateway. Runs the real binary when the checkout has built it."""
import json
import os
from pathlib import Path
import signal
import socket
import tempfile
import time
import unittest
from unittest.mock import patch

import cluster

BINARY = Path(__file__).resolve().parent.parent / "GatewayRs/target/release/cluster-storage"


class StorageBinaryTest(unittest.TestCase):
    def test_binary_resolution(self):
        with tempfile.TemporaryDirectory() as temp:
            base = Path(temp)
            instance = cluster.Cluster(cluster.Config(root=base / "run"))
            packaged = base / "cluster-1.2.0/gateway-rs/cluster-storage"
            packaged.parent.mkdir(parents=True)
            packaged.write_text("#!/bin/sh\n")
            packaged.chmod(0o755)
            with patch.dict(os.environ, {"MAGNETAR_GATEWAY_DLL": str(base / "cluster-1.2.0/registry/ClusterRegistry.dll")}):
                os.environ.pop("CLUSTER_STORAGE_BIN", None)
                self.assertEqual(instance.storage_binary(), packaged.resolve())
                with patch.dict(os.environ, {"CLUSTER_STORAGE_BIN": str(base / "missing")}):
                    with self.assertRaisesRegex(cluster.ClusterError, "CLUSTER_STORAGE_SERVICE=off"):
                        instance.storage_binary()


@unittest.skipUnless(os.access(BINARY, os.X_OK), "cluster-storage is not built (Build/build-gateway-rs.sh)")
class StorageSupervisionTest(unittest.TestCase):
    def setUp(self):
        # Under the checkout's build folder: on disk, and the storage root must not be RAM (/tmp can be tmpfs).
        self.temp = tempfile.TemporaryDirectory(dir=BINARY.parent.parent)
        self.addCleanup(self.temp.cleanup)
        self.base = Path(self.temp.name)
        with socket.socket() as probe:
            probe.bind(("127.0.0.1", 0))
            base = probe.getsockname()[1] - cluster.STORAGE_PORT
        self.environment = patch.dict(os.environ, {
            "CLUSTER_STORAGE_BIN": str(BINARY),
            "CLUSTER_STORAGE_ARGS": "--min-free-gib 0",
            "ERROR_REPORTING_DIRECTORY": str(self.base / "diagnostics/runs/wrapper"),
            "ERROR_REPORTING_CONTEXT": json.dumps({"installationId": "a" * 32, "hostId": "host-1", "runId": "wrapper"}),
            "ERROR_REPORTING_POLICY_FILE": str(self.base / "missing-policy.json"),
        })
        self.environment.start()
        self.addCleanup(self.environment.stop)
        self.cluster = cluster.Cluster(cluster.Config(root=self.base / "run", port_base=base))
        self.cluster.config.root.mkdir(parents=True, exist_ok=True)
        self.addCleanup(self.cluster.kill)
        self.port = cluster.STORAGE_PORT + base

    def binary_pids(self):
        return [pid for pid in self.cluster.storage_pids()
                if Path(f"/proc/{pid}/cmdline").read_bytes().split(b"\0")[0] == str(BINARY).encode()]

    def listening(self) -> bool:
        try:
            socket.create_connection(("127.0.0.1", self.port), timeout=1).close()
            return True
        except OSError:
            return False

    def wait(self, condition, timeout=10.0):
        deadline = time.time() + timeout
        while time.time() < deadline:
            if condition():
                return True
            time.sleep(0.05)
        return condition()

    def test_started_restarted_replaced_and_ended(self):
        self.cluster._start_storage()
        self.assertTrue(self.listening(), "the start returns once the service listens")
        self.assertEqual(len(self.binary_pids()), 1)
        self.assertEqual(self.cluster.running_pids(), [], "a graceful stop must not wait for it")
        self.assertTrue((self.cluster.config.root / "shared/.uploads").is_dir(), "it serves the shared directory")
        log = (self.cluster.config.root / "cluster-storage.log").read_text()
        self.assertIn(f"listening on 127.0.0.1:{self.port}", log)
        self.assertNotIn(cluster.JOIN_TOKEN, " ".join(
            Path(f"/proc/{pid}/cmdline").read_text() for pid in self.cluster.storage_pids()), "the token is not an argument")

        # It dies: the loop starts it again, and the evidence names the role.
        first = self.binary_pids()[0]
        os.kill(first, signal.SIGKILL)
        self.assertTrue(self.wait(lambda: self.binary_pids() not in ([], [first]) and self.listening()))
        runs = [json.loads((run / "run.json").read_text()) for run in (self.base / "diagnostics/runs").iterdir()]
        self.assertTrue(all(run["context"]["role"] == "cluster-storage" for run in runs), runs)

        # A second start replaces it: one service, one lock on the root.
        before = self.binary_pids()
        self.cluster._start_storage()
        self.assertTrue(self.listening())
        self.assertEqual(len(self.binary_pids()), 1)
        self.assertNotEqual(self.binary_pids(), before)

        self.cluster.kill()
        self.assertTrue(self.wait(lambda: self.cluster.storage_pids() == [] and not self.listening()))


if __name__ == "__main__":
    unittest.main()
