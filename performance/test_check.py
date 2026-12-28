import contextlib
import io
import sys
import time
import unittest
from unittest import mock

import check

SAME = {"base": 10, "head": 10}


def verdict(base, head, limit=1.05, accepted=None, mutants=SAME):
    return check.judge("x", base, head, limit, accepted or {}, mutants)["verdict"]


class Verdicts(unittest.TestCase):
    def test_a_clear_slowdown_fails(self):
        self.assertEqual(verdict([100], [103], 1.02), "SLOWER")
        self.assertEqual(verdict([10, 11, 10, 12, 10], [12, 13, 12, 14, 12]), "SLOWER")

    def test_a_small_change_or_a_speedup_passes(self):
        self.assertEqual(verdict([100], [101], 1.02), "ok")
        self.assertEqual(verdict([10, 11, 10, 12, 10], [8, 9, 8, 9, 8]), "ok")

    def test_noise_does_not_fail(self):
        self.assertIn("too noisy", verdict([10] * 5, [9, 10, 11, 10, 20]))

    def test_a_shared_drift_cancels_within_pairs(self):
        base = [10, 20, 30, 40, 50]
        self.assertEqual(verdict(base, [value * 1.1 for value in base]), "SLOWER")

    def test_more_mutants_compare_the_cost_per_mutant(self):
        more = {"base": 10, "head": 20}
        self.assertEqual(verdict([100], [200], mutants=more), "ok")
        self.assertEqual(verdict([100], [220], mutants=more), "SLOWER")

    def test_fewer_mutants_compare_the_total_cost(self):
        fewer = {"base": 20, "head": 10}
        self.assertEqual(verdict([100], [70], mutants=fewer), "ok")
        self.assertEqual(verdict([100], [110], mutants=fewer), "SLOWER")


class Acceptance(unittest.TestCase):
    def test_only_lines_added_by_head_count(self):
        old = "# comment\na 1.5 old reason\n"
        self.assertEqual(check.accepted_limits(old, old + "\nb 1.2 PR #1: safer reads\n"),
                         {"b": (1.2, "PR #1: safer reads")})

    def test_a_reason_is_required(self):
        with self.assertRaises(SystemExit):
            check.accepted_limits("", "a 1.5\n")

    def test_acceptance_is_visible_and_bounded(self):
        accepted = {"x": (1.2, "safer reads")}
        self.assertEqual(verdict([100], [115], accepted=accepted), "ACCEPTED up to 1.2: safer reads")
        self.assertEqual(verdict([100], [130], accepted=accepted), "SLOWER")


class Report(unittest.TestCase):
    def run_report(self, head, mutants=SAME, report_only=False):
        rows = [check.judge("x", [100], [head], 1.02, {}, mutants)]
        with contextlib.redirect_stdout(io.StringIO()) as output:
            return check.report("Title", rows, mutants, {}, report_only), output.getvalue()

    def test_the_suggested_line_accepts_the_slowdown(self):
        status, text = self.run_report(115)
        self.assertEqual(status, 1)
        line = next(line for line in text.splitlines() if line.startswith("x "))
        self.assertIn("ACCEPTED", verdict([100], [115], accepted=check.accepted_limits("", line)))

    def test_report_only_shows_the_slowdown_without_failing(self):
        status, text = self.run_report(115, report_only=True)
        self.assertEqual(status, 0)
        self.assertIn("SLOWER", text)

    def test_a_changed_mutant_count_is_reported(self):
        status, text = self.run_report(200, mutants={"base": 10, "head": 20})
        self.assertEqual(status, 0)
        self.assertIn("changed from 10 to 20", text)


class Session(unittest.TestCase):
    def test_usage_covers_the_children(self):
        child = "bytearray(80 << 20); sum(range(5_000_000))"
        parent = f"import subprocess, sys; subprocess.run([sys.executable, '-c', {child!r}]); sys.exit(3)"
        code, usage = check.measure_in_session([sys.executable, "-c", parent])
        self.assertEqual(code, 3)
        self.assertGreater(usage["cpu"], 0.02)
        self.assertGreaterEqual(usage["elapsed"], 0.02)
        self.assertTrue(80 < usage["memory"] < 400, usage)

    def test_a_run_that_hangs_is_stopped(self):
        started = time.monotonic()
        with mock.patch.object(check, "TIMEOUT", 0.2):
            code, _ = check.measure_in_session([sys.executable, "-c", "import time; time.sleep(30)"])
        self.assertEqual(code, -9)
        self.assertLess(time.monotonic() - started, 10)


if __name__ == "__main__":
    unittest.main()
