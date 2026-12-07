"""Offline checks of the generic T2 runner: the soft breakage-class probes on counts recorded in
the pilot, the hub snapshot that keeps servers off GitHub, claims and the full-run queue.
"""

import os
import shutil
import subprocess
import tempfile
import threading
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path
from unittest.mock import patch

import mod_t2_pilot as t2

ROLES = ("wa-1", "node-1", "node-2")


def census(**values):
    return {"sends": {}, "handlers": [], **values}


def probes(stock, *roles):
    cluster = {r: {"census_b": c} for r, c in zip(ROLES, roles)}
    return {
        p: d for p, d in t2.class_probes({"census_b": stock}, cluster, {}).items() if d
    }


class Traffic(unittest.TestCase):
    """Send counts recorded on 2026-12-02 by the pilot (census-b of each role)."""

    def test_sleep_mod_broadcast_runs_on_every_role(self):
        key = "SendMessageToOthers:20101"
        found = probes(
            census(sends={key: 49}),
            census(sends={key: 77}),
            census(sends={key: 63}),
            census(sends={key: 64}),
        )
        self.assertEqual(found, {"traffic~": [f"dup {key} 49/[77, 63, 64]"]})

    def test_messages_that_follow_the_grid_are_not_duplicates(self):
        hover, shields = "SendMessageToOthers:45339", "SendMessageToOthers:5854"
        found = probes(
            census(sends={hover: 16, shields: 52}),
            census(),
            census(sends={hover: 16, shields: 52}),
            census(sends={shields: 29}),
        )
        self.assertEqual(found, {})

    def test_longer_cluster_uptime_is_not_duplication(self):
        key = "call:SendChatMessage"
        found = probes(
            census(calls={"SendChatMessage": 10}, frame=1000),
            census(calls={"SendChatMessage": 20}, frame=2000),
            census(calls={"SendChatMessage": 20}, frame=20000),
            census(frame=2000),
        )
        self.assertEqual(found, {})
        found = probes(
            census(calls={"SendChatMessage": 10}, frame=1000),
            census(calls={"SendChatMessage": 20}, frame=1000),
            census(calls={"SendChatMessage": 20}, frame=1000),
            census(frame=1000),
        )
        self.assertEqual(found, {"traffic~": [f"dup {key} 10/[20, 20, 0]"]})

    def test_a_sender_that_stops_on_the_cluster(self):
        found = probes(census(sends={"SendMessageToOthers:7": 5}), *[census()] * 3)
        self.assertEqual(
            found, {"traffic~": ["lost SendMessageToOthers:7 5/[0, 0, 0]"]}
        )

    def test_baseline_counts_are_subtracted(self):
        key = "SendMessageToOthers:48739"
        stock = {"census_b": census(sends={key: 4})}
        cluster = {r: {"census_b": census(sends={key: 4})} for r in ROLES}
        baseline = {"counts": {r: {key: 4} for r in ("stock", *ROLES)}}
        self.assertFalse(any(t2.class_probes(stock, cluster, baseline).values()))


class ClassProbes(unittest.TestCase):
    def test_scans_that_see_a_subset(self):
        found = probes(
            census(scans=[10, 300]),
            census(scans=[10, 20]),
            census(scans=[10, 120]),
            census(scans=[10, 10]),
        )
        self.assertEqual(found, {"scan~": ["mean 30.0/12.0 calls 10/[10, 10, 10]"]})

    def test_lookups_that_miss(self):
        found = probes(
            census(lookups=[20, 0]),
            census(lookups=[10, 6]),
            census(lookups=[10, 0]),
            census(),
        )
        self.assertEqual(found, {"lookup~": ["miss 0.00/0.30 of 20"]})

    def test_registry_held_per_node(self):
        found = probes(
            census(registry={"Core.Grids": 16, "Core.Config": 3}),
            census(registry={"Core.Grids": 0, "Core.Config": 3}),
            census(registry={"Core.Grids": 16, "Core.Config": 3}),
            census(registry={"Core.Grids": 0, "Core.Config": 3}),
        )
        self.assertEqual(found, {"registry~": ["Core.Grids 16/[0, 16, 0]"]})

    def test_world_storage_written_on_one_node(self):
        found = probes(
            census(storage=["Mod.dll/data.xml"], variables=["k"]),
            census(storage=[], variables=["k"]),
            census(storage=["Mod.dll/data.xml"], variables=["k"]),
            census(storage=[], variables=[]),
        )
        self.assertEqual(
            found,
            {
                "storage~": [
                    "wa-1:storage -1 +0",
                    "node-2:storage -1 +0",
                    "node-2:variables -1 +0",
                ]
            },
        )

    def test_pilot_facts_without_the_new_fields(self):
        self.assertEqual(probes(*[census(types={}, blocks=0)] * 4), {})


class LogicFields(unittest.TestCase):
    def state(self, value):
        block = {"block": "X", "logic": "Mod.Logic", "f~Logic.charge": value}
        return {"grids": {"moddiff-00": {"id": 1, "grid": {}, "blocks": [block]}}}

    def test_field_lost_at_handover_is_a_soft_logic_difference(self):
        before, after = t2.flatten(self.state("42")), t2.flatten(self.state("0"))
        hard, soft = t2.state_diff(before, after, set())
        self.assertEqual(hard, [])
        storage, fields = t2.split_fields(soft)
        self.assertEqual((storage, fields), ([], ["moddiff-00.0.f~Logic.charge"]))


def write_snapshot(folder, last_check, content=None, hash_="abc"):
    (folder / "Hubs").mkdir(parents=True, exist_ok=True)
    stamp = f"<LastCheck>{last_check}</LastCheck>" if last_check else ""
    (folder / "sources.xml").write_text(
        "<SourcesConfig><RemoteHubSources><RemoteHub><Repo>CometWorks/magnetar-hub</Repo>"
        f"<Hash>{hash_}</Hash>{stamp}</RemoteHub></RemoteHubSources></SourcesConfig>"
    )
    if content is None:
        content = b"\0".join(i.encode() for i in t2.HUB_REQUIRED)
    (folder / t2.HUB_FILE).write_bytes(content)


class HubSnapshot(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.now = datetime(2026, 12, 4, tzinfo=timezone.utc)

    def tearDown(self):
        self.temp.cleanup()

    def test_a_usable_snapshot(self):
        write_snapshot(self.root, "2026-12-02T12:22:00.8126543Z")
        self.assertIsNone(t2.snapshot_problem(self.root, self.now))

    def test_problems(self):
        self.assertIn("no hub snapshot", t2.snapshot_problem(self.root, self.now))
        write_snapshot(self.root, None)
        self.assertIn("no Hash or LastCheck", t2.snapshot_problem(self.root, self.now))
        write_snapshot(self.root, (self.now - timedelta(days=400)).isoformat())
        self.assertIn(
            "older than MaxSourceAge", t2.snapshot_problem(self.root, self.now)
        )
        write_snapshot(self.root, "2026-12-02T00:00:00Z", content=b"bugfixes")
        self.assertIn("lacks error-reporting", t2.snapshot_problem(self.root, self.now))

    def test_baseline_pins_then_every_role_is_seeded(self):
        source = self.root / "wa-1-magnetar/Sources"
        write_snapshot(source, datetime.now(timezone.utc).isoformat())
        results = self.root / "results"
        with patch.dict(os.environ, {"MOD_T2_HUB_SNAPSHOT": ""}):
            t2.save_snapshot(source, results)
            snapshot = t2.hub_snapshot(results)
            self.assertIsNone(t2.snapshot_problem(snapshot))
            run = self.root / "run"
            t2.seed_sources(run, snapshot)
        for role in ("stock", *ROLES):
            self.assertIsNone(t2.snapshot_problem(run / f"{role}-magnetar/Sources"))

    def test_preflight_stops_on_a_bad_snapshot_or_no_allowance(self):
        results = self.root / "results"
        with patch.dict(os.environ, {"MOD_T2_HUB_SNAPSHOT": ""}):
            write_snapshot(results / "hub-snapshot", None)
            with self.assertRaisesRegex(SystemExit, "no Hash or LastCheck"):
                t2.preflight(results)
            write_snapshot(
                results / "hub-snapshot", datetime.now(timezone.utc).isoformat()
            )
            t2.preflight(results)
            shutil.rmtree(results / "hub-snapshot")
            with patch.object(t2, "github_allowance", return_value=(3, 0)):
                with self.assertRaisesRegex(SystemExit, "3 GitHub API requests left"):
                    t2.preflight(results)
            with patch.object(t2, "github_allowance", return_value=(60, 0)):
                t2.preflight(results)


class Multiregion(unittest.TestCase):
    def test_what_counts_as_a_multi_region_test(self):
        found = [
            "python Test/multiregion/rig.py --bed netns --delay on P2-REGION-AUTHORITY-FENCE",
            "bash /x/Test2366/multiregion/netns-bed.sh /var/tmp/bed /var/tmp/runs",
            "python run_suite.py P2-REMOTE-JOIN",
            "python run_suite.py P2-THREE-REGIONS",
            "/x/.se-test/SE-2276/phase3/magnetar/MagnetarInterim.bin -config /var/tmp/se2276/wa-1",
        ]
        ignored = [
            "python run_suite.py --package se1host/package/se2362 P1-REC-14 P3-HND-03",
            "/x/se2199-magnetar/MagnetarInterim.bin -config /var/tmp/se1host/runs/p1-rec-14",
        ]
        self.assertTrue(all(t2.MULTIREGION.search(c) for c in found))
        self.assertFalse(any(t2.MULTIREGION.search(c) for c in ignored))

    def test_a_test_starting_mid_mod_aborts_it(self):
        kills, seen, done = [], [], threading.Event()
        found = iter([None, "netns-bed.sh /var/tmp/bed"])
        with patch.object(t2, "multiregion_seen", lambda: next(found)), patch.object(
            t2, "kill_leftovers", lambda root: kills.append(root) or done.set()
        ):
            t2.abort_on_multiregion(done, seen, every=0.01)
        self.assertEqual(seen, ["netns-bed.sh /var/tmp/bed"])
        self.assertEqual(len(kills), 1)

    def test_a_quiet_mod_is_not_aborted(self):
        seen, done = [], threading.Event()
        done.set()
        t2.abort_on_multiregion(done, seen, every=0.01)
        self.assertEqual(seen, [])

    def test_a_worker_runs_more_than_one_mod(self):
        # SE-1846: the abort watcher's event once shadowed the finished-id set, and every
        # worker died with a TypeError after its first mod.
        with tempfile.TemporaryDirectory() as temp:
            corpus, results, queue = (
                Path(temp, "corpus"),
                Path(temp, "r"),
                Path(temp, "q.tsv"),
            )
            ids = ["11", "22"]
            for i in ids:
                (corpus / "244850" / i).mkdir(parents=True)
                (corpus / "244850" / i / "mod.sbc").touch()
            (corpus / "catalogue.tsv").write_text("id\trequires\n11\t\n22\t\n")
            queue.write_text("rank\tid\ttitle\tverdict\n1\t11\ta\tA\n2\t22\tb\tA\n")
            argv = [
                "mod_t2_pilot.py",
                str(corpus),
                str(results),
                "--catalog",
                str(queue),
            ]
            argv += ["--queue", str(queue)]
            stubs = {
                "preflight": lambda r: None,
                "build_plugin": lambda name, d: d,
                "make_baseline": lambda *a: {},
                "hold_for_multiregion": lambda r: None,
                "disk_guard": lambda *a: None,
                "multiregion_seen": lambda: None,
                "run_mod": lambda *a: ({}, {}),
                "verdict": lambda *a: ("SAME", "", "", ""),
                "hub_fetch_failed": lambda f: False,
            }
            with patch("sys.argv", argv), patch.multiple(t2, **stubs):
                t2.main()
            self.assertEqual([r["id"] for r in t2.read_tsv(results / "t2.tsv")], ids)


class RunRoot(unittest.TestCase):
    def test_only_the_instances_github_links_stay(self):
        with tempfile.TemporaryDirectory() as temp:
            root, cache = Path(temp) / "t2-1", Path(temp) / "cache"
            (cache / "LinuxCompat/Bin").mkdir(parents=True)
            for name in ("stock-magnetar", "wa-1-magnetar"):
                (root / name / "Local").mkdir(parents=True)
                (root / name / "GitHub").symlink_to(cache)
                (root / name / "sources.xml").write_text("x")
            (root / "wa-1-data/Saves").mkdir(parents=True)
            (root / "wa-1.log").write_text("x")
            t2.clean_run_root(root)
            left = sorted(str(p.relative_to(root)) for p in root.rglob("*"))
            self.assertEqual(
                left,
                [
                    "stock-magnetar",
                    "stock-magnetar/GitHub",
                    "wa-1-magnetar",
                    "wa-1-magnetar/GitHub",
                ],
            )
            self.assertTrue((cache / "LinuxCompat/Bin").is_dir())


class Claims(unittest.TestCase):
    def test_takeover_only_from_a_dead_worker(self):
        with tempfile.TemporaryDirectory() as temp:
            claims = Path(temp)
            self.assertTrue(t2.claim(claims, "1"))
            self.assertFalse(t2.claim(claims, "1"))  # this process is alive
            dead = subprocess.Popen(["true"])
            dead.wait()
            (claims / "1/owner").write_text(str(dead.pid))
            self.assertTrue(t2.claim(claims, "1"))
            (claims / "2").mkdir()  # a pilot claim: no owner, finished
            self.assertFalse(t2.claim(claims, "2"))


class Queue(unittest.TestCase):
    def test_reruns_then_scripted_then_data_sample(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            verdicts = [
                ("1", "a", "x"),
                ("2", "b", ""),
                ("3", "c", "x"),
                ("4", "d", "x"),
            ]
            verdicts += [(str(5 + i), f"e{i}", "") for i in range(40)]
            verdicts += [("0", "dep", "x")]
            (root / "v.tsv").write_text(
                "rank\tid\ttitle\tverdict\til_sha256\n"
                + "".join(f"{r}\t{i}\tT{i}\tD\t{h}\n" for r, i, h in verdicts)
            )
            (root / "p.tsv").write_text(
                "rank\tid\tresult\tprobes\n1\ta\tSAME\t\n4\td\tERROR\tinfra\n"
            )
            (root / "m.tsv").write_text(
                "rank\tid\tfile_size\trequires\n"
                "1\ta\t1\t\n3\tc\t1\tdep\n4\td\t1\t\n0\tdep\t1\t\n2\tb\t1\t\n"
            )
            queue, catalogue = t2.make_queue(
                root / "v.tsv", root / "p.tsv", root / "m.tsv"
            )
        self.assertEqual(
            [(r["id"], r["kind"]) for r in queue],
            [
                ("d", "rerun"),
                ("c", "scripted"),
                ("b", "data"),
                ("e19", "data"),
                ("e39", "data"),
            ],
        )
        self.assertEqual([r["id"] for r in catalogue], ["d", "dep", "c", "b", "a"])


if __name__ == "__main__":
    unittest.main()


def run_facts(**over):
    """Minimal standalone and cluster facts in which every probe is SAME, with overrides."""

    def role(**extra):
        load = {
            "scripts": {},
            "components": [],
            "errors": [],
            "definitions": {},
            "handlers": [],
        }
        found = {"load": load, "errors": [], "census": census(types={}, blocks=0)}
        found["census_b"] = census(types={}, blocks=0)
        found.update(extra)
        return found

    stock = role(spawn={"spawned": []}, state1={"grids": {}}, state2={"grids": {}})
    cluster = {r: role() for r in ROLES}
    cluster["node-1"].update(
        spawn={"spawned": []}, state1={"grids": {}}, state2={"grids": {}}
    )
    cluster["handover"] = {}
    for path, value in over.items():
        target = stock if path.startswith("stock.") else cluster[path.split(".")[0]]
        *keys, last = path.split(".")[1:]
        for key in keys:
            target = target[key]
        target[last] = value
    zero = {"types": {}, "blocks": 0}
    baseline = {
        "defs": {},
        "errors": {r: [] for r in ("stock", *ROLES)},
        "handlers": {r: [] for r in ("stock", *ROLES)},
        "census": {r: zero for r in ("stock", *ROLES)},
    }
    return {p: d for p, d in t2.compare(stock, cluster, baseline).items() if d}


class HardProbes(unittest.TestCase):
    """The SE-1846 DIFF root causes that were the harness's, not the cluster's or the mod's."""

    def test_handlers_of_block_logic_are_not_expected_on_the_wa(self):
        # FSD Supercruise registers three handlers when its first warp drive initializes.
        late = {
            "stock.load.handlers": [4376, 4389],
            "stock.census_b.handlers": [4374, 4375, 4376, 4378, 4389],
            "wa-1.census_b.handlers": [4376, 4389],
            "node-1.census_b.handlers": [4374, 4375, 4376, 4378, 4389],
            "node-2.census_b.handlers": [4374, 4375, 4376, 4378, 4389],
        }
        self.assertEqual(run_facts(**late), {})
        late["wa-1.census_b.handlers"] = [4389]
        self.assertEqual(run_facts(**late), {"messages": ["wa-1:handlers [4376]"]})

    def test_unsaved_entities_are_per_process(self):
        local = census(types={"MyEntity~local": 2}, blocks=0)
        same = {f"{r}.census": local for r in ROLES}
        self.assertEqual(run_facts(**{"stock.census": local}, **same), {})
        saved = census(types={"MyEntity": 1}, blocks=0)
        self.assertEqual(
            run_facts(
                **{"stock.census": saved},
                **{"node-1.census": saved, "node-2.census": saved},
            ),
            {"entities": ["MyEntity 1/2"]},
        )

    def test_a_storage_read_race_is_one_error(self):
        wrapper = "ClientPlugin.Patches.PathHandling.ModApiWrappers.WrappedUtilities.x"
        found = run_facts(
            **{
                "stock.errors": ["IOException " + wrapper],
                "node-1.errors": ["FileNotFoundException " + wrapper],
                "node-2.errors": ["FileNotFoundException"],
            }
        )
        self.assertEqual(found, {})
        # Without a failed read on standalone, the cluster's is still a difference.
        self.assertEqual(
            run_facts(**{"node-1.errors": ["FileNotFoundException"]}),
            {"errors": ["node-1:WorldStorageIOException"]},
        )
