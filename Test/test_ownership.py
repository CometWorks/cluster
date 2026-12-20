"""SE-2199: the link-loss scenario's owner check still fails on a real double owner and passes on a frozen import
copy, and the discard/thaw order is read from the node logs."""

import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from ownership import copies, discard_vs_thaw, live_owners  # noqa: E402

GRID = 7


def _snapshot(*rows):
    """rows: (node, partition, frozen) for the grid; one other entity on node-1 as noise."""
    nodes = {}
    for node, partition, frozen in rows:
        grid = {"entityId": GRID, "frozen": frozen}
        nodes.setdefault(node, []).append(
            {"partitionId": partition, "entities": [grid]}
        )
    nodes.setdefault("node-1", []).append(
        {"partitionId": 9, "entities": [{"entityId": 99, "frozen": False}]}
    )
    return {
        "nodes": [{"nodeId": n, "section": {"partitions": p}} for n, p in nodes.items()]
        + [{"nodeId": "node-3", "section": None}]
    }


class OwnerCheck(unittest.TestCase):
    def test_two_live_copies_are_a_double_owner(self):
        found = copies(_snapshot(("node-1", 5, False), ("node-2", 5, False)), GRID)
        self.assertEqual(live_owners(found), [("node-1", 5), ("node-2", 5)])

    def test_frozen_import_copy_is_no_owner(self):
        found = copies(_snapshot(("node-1", 5, False), ("node-2", 5, True)), GRID)
        self.assertEqual(len(found), 2)  # the frozen double, kept as evidence
        self.assertEqual(live_owners(found), [("node-1", 5)])

    def test_both_frozen_is_no_double(self):
        found = copies(_snapshot(("node-1", 5, True), ("node-2", 5, True)), GRID)
        self.assertEqual(live_owners(found), [])

    def test_missing_frozen_field_counts_as_live(self):
        snapshot = {
            "nodes": [
                {
                    "nodeId": n,
                    "section": {
                        "partitions": [
                            {"partitionId": 5, "entities": [{"entityId": GRID}]}
                        ]
                    },
                }
                for n in ("node-1", "node-2")
            ]
        }
        self.assertEqual(len(live_owners(copies(snapshot, GRID))), 2)


class DiscardThaw(unittest.TestCase):
    TARGET = [
        "2026-12-04 14:31:14.134: [ClusterPlugin] handover_phase transferId=t1 partition=5 phase=discard "
        "gameThreadMs=14.5 entities=0 bytes=0",
        "2026-12-04 14:31:14.134 - Thread:   1 ->  [ClusterPlugin] handover_phase transferId=t1 partition=5 "
        "phase=discard gameThreadMs=14.5",
    ]

    def test_discard_before_thaw(self):
        source = [
            "2026-12-04 14:31:14.268: [ClusterPlugin] handover_phase transferId=t1 partition=5 phase=thaw "
            "gameThreadMs=2.4 entities=0 bytes=0"
        ]
        [row] = discard_vs_thaw(self.TARGET, source)
        self.assertEqual(row["discardBeforeThawMs"], 134)

    def test_thaw_first_is_negative(self):
        source = [
            "2026-12-04 14:31:14.034: [ClusterPlugin] handover_phase transferId=t1 partition=5 phase=thaw"
        ]
        self.assertEqual(
            discard_vs_thaw(self.TARGET, source)[0]["discardBeforeThawMs"], -100
        )

    def test_noop_discard_after_thaw_is_marked(self):
        target = [
            "2026-12-04 17:56:08.368: [ClusterPlugin] handover_phase transferId=t1 partition=5 phase=discard "
            "gameThreadMs=0.5 entities=0 bytes=0 error=KeyNotFoundException"
        ]
        source = [
            "2026-12-04 17:56:07.653: [ClusterPlugin] handover_phase transferId=t1 partition=5 phase=thaw"
        ]
        [row] = discard_vs_thaw(target, source)
        self.assertEqual((row["discardBeforeThawMs"], row["noop"]), (-715, True))
        self.assertFalse(discard_vs_thaw(self.TARGET, source)[0]["noop"])

    def test_unmatched_transfers_are_left_out(self):
        source = [
            "2026-12-04 14:31:14.268: [ClusterPlugin] handover_phase transferId=t2 partition=5 phase=thaw"
        ]
        self.assertEqual(discard_vs_thaw(self.TARGET, source), [])


if __name__ == "__main__":
    unittest.main()
