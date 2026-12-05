"""SE-2326: a multi-host start resumes the Gateway once its own host has settled, while a region host is still in
its voxel catch-up. Inert: a fake self, no Gateway or nodes."""

import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

import cluster


def host(name, serving, target=2):
    return {"host": name, "serving": {"actual": serving, "target": target}, "spares": {"actual": 0, "target": 0}}


MAIN_READY = {"hosts": [host("eu", 2), host("us", 0)], "nodes": [{"host": "us", "state": "Starting"}]}
ALL_READY = {"hosts": [host("eu", 2), host("us", 2)], "nodes": []}


class Fake:
    def __init__(self, views):
        self.root = Path(tempfile.mkdtemp())
        (self.root / "gateway.log").write_text("Gateway listening\n")
        self.config = SimpleNamespace(root=self.root, topology=lambda: {"gateway": "eu"})
        self.views = list(views)
        self.posts = []

    def node_control(self):
        return self.views.pop(0) if len(self.views) > 1 else self.views[0]

    def post(self, path):
        self.posts.append((path, len(self.views)))


class SettleResumeTest(unittest.TestCase):
    def run_wait(self, fake, timeout, clock):
        with patch.object(cluster.time, "sleep", lambda s: clock.__setitem__(0, clock[0] + s)), patch.object(
            cluster.time, "time", lambda: clock[0]
        ):
            cluster.Cluster.wait_ready_multi_host(fake, timeout)

    def test_resumes_when_the_main_host_settles(self):
        fake = Fake([MAIN_READY] * 3 + [ALL_READY])
        self.run_wait(fake, 600, [0.0])
        self.assertEqual([p for p, _ in fake.posts], ["/resume"])
        self.assertEqual(fake.posts[0][1], 3, "resumed on the first view with the main host settled")

    def test_region_catch_up_past_the_timeout_is_waited_for(self):
        # 660 s of region catch-up (5 s per view) against a 600 s timeout: still ready, resumed early.
        fake = Fake([MAIN_READY] * 132 + [ALL_READY])
        self.run_wait(fake, 600, [0.0])
        self.assertEqual([p for p, _ in fake.posts], ["/resume"])

    def test_main_host_not_settling_fails_without_resume(self):
        stuck = {"hosts": [host("eu", 1), host("us", 0)], "nodes": []}
        fake = Fake([stuck])
        with self.assertRaises(cluster.ClusterError):
            self.run_wait(fake, 600, [0.0])
        self.assertEqual(fake.posts, [])


if __name__ == "__main__":
    unittest.main()
