import unittest

from benchmark_uid import plan


class PlanningTests(unittest.TestCase):
    def test_skip_only_with_valid_unchanged_state(self):
        for saved, current in [(None, (1, 3)), ((1, 3), (2, 3)), ((1, 3), (1, 2)),
                               ((0, 3), (0, 3)), ((1, 0), (1, 3)), ((1, 3), (1, None))]:
            self.assertEqual(plan(saved, current), "all")
        self.assertIsNone(plan((1, 3), (1, 3)))

    def test_include_first_new_uid_exclude_next_unassigned(self):
        self.assertEqual(plan((5, 23), (5, 24)), "23:23")
        self.assertEqual(plan((5, 23), (5, 70)), "23:69")

    def test_reconciliation_wins_over_unchanged_state(self):
        self.assertEqual(plan((1, 2), (1, 2), full=True), "all")
        self.assertEqual(plan((1, 2), (1, 2), incomplete=True), "all")
