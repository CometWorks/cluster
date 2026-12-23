"""Unit flips count the simulation, not copies held as shadows."""

import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from ownership import flips, sim_overlap


def roles(*entries):
    return [
        {"wallMs": when, "role": role, "epoch": epoch} for when, role, epoch in entries
    ]


class OwnerCheck(unittest.TestCase):

    def setUp(self):
        self.events = {
            "a": roles((100, "sim", 1), (180, "stopped", 1), (190, "ghost", 1)),
            "b": roles((130, "shadow", 2), (180, "sim", 2)),
        }

    def test_exact_boundary_and_frozen_copy(self):
        self.assertIsNone(sim_overlap(self.events, 0))
        self.assertEqual(
            list(flips(self.events, 0)),
            [{"epoch": 2, "source": "a", "target": "b", "ms": 50}],
        )

    def test_one_ms_double_simulation(self):
        self.events["a"][1]["wallMs"] = 181
        self.assertIsNotNone(sim_overlap(self.events, 0))

    def test_aborted_flip_then_retry(self):
        self.events["b"] = roles(
            (130, "shadow", 2), (150, "ghost", 2), (160, "shadow", 3), (180, "sim", 3)
        )
        self.assertEqual(
            list(flips(self.events, 0)),
            [{"epoch": 3, "source": "a", "target": "b", "ms": 20}],
        )
        self.assertEqual(list(flips(self.events, 170)), [])

    def test_return_to_original_owner(self):
        self.events["a"].extend(roles((200, "shadow", 3), (250, "sim", 3)))
        self.events["b"].extend(roles((241, "stopped", 2)))
        self.assertIsNone(sim_overlap(self.events, 0))
        self.assertEqual(
            list(flips(self.events, 181)),
            [{"epoch": 3, "source": "b", "target": "a", "ms": 50}],
        )


if __name__ == "__main__":
    unittest.main()
