"""Observe a delayed World Authority append from the same simulated host."""


class AppendHold:
    def __init__(self, bench, peers=()):
        # Configure before launch. The append comes from a different host, so TestLinkDelay
        # serves it on its worker. Otherwise it sleeps on the WA listener and even a GET
        # of the held count queues behind the write it is supposed to observe.
        self.cluster = bench.cluster
        config = self.cluster.config
        controls = {n.node_id: n.control for n in config.nodes}
        self.control = controls["wa-1"]
        local = ("wa-1", *peers)
        ports = ",".join(sorted(controls[name].rpartition(":")[2] for name in local))
        self.headers = {"X-Cluster-Test-Link-Group": "ports:" + ports}
        for name in local:
            config.node_env_by_id.setdefault(name, {}).update(
                CLUSTER_TEST_LINK_DELAY_MS="1", CLUSTER_TEST_LINK_PEER_PORTS=ports
            )

    def _get(self, path):
        return self.cluster._request(
            "GET", "/cluster" + path, self.control, headers=self.headers
        )

    def tails(self):
        return self._get("/voxel-journal-tails")

    def pending(self, storage):
        return storage in self.tails()["pending"]

    def status(self):
        return self._get("/voxel-test-append-delay")
