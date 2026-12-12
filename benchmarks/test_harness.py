import hashlib
from pathlib import Path
import tempfile
import unittest

from reports import differential, rmut_records, stryker_records
from run import GATES, project_overlap_seconds, summarize, verify_attributed_build, verify_clean_discovery


class ProjectOverlapTests(unittest.TestCase):
    def test_attributed_rebuild_requires_one_verified_suite(self):
        node = "MSBuild limited to one build node."
        build = "Switched build: 1.0 s"
        inventory = "Reused attributed build matched 927 original project tests."
        log = [node, node, build, inventory]
        verify_attributed_build(log, 927)
        for invalid in (log[:-1], log[1:], log + [build], log + [inventory], log[:-1] + [inventory.replace("927", "1")]):
            with self.subTest(log=invalid), self.assertRaises(ValueError):
                verify_attributed_build(invalid, 927)

    def test_clean_discovery_requires_both_evaluation_and_reuse(self):
        query = "Resolved clean test target alongside production discovery."
        reuse = "Reused evaluated test target for switched project."
        verify_clean_discovery([query, reuse], "clean")
        for log in ([query], [reuse], [query, query, reuse], [query, reuse, reuse]):
            with self.subTest(log=log), self.assertRaises(ValueError):
                verify_clean_discovery(log, "clean")
        with self.assertRaises(ValueError):
            verify_clean_discovery([query, reuse], "incremental")

    def test_requires_observed_overlap_and_reused_target_on_a_miss(self):
        target = "Reused evaluated test target for switched project."
        timing = "Outcome cache project preparation overlap: 1.231000 s"
        self.assertEqual(project_overlap_seconds([target, timing], []), 1.231)
        for log, hits in (([target], []), ([timing], []), ([target, timing], ["hit"]),
                          ([target, timing, timing], []), ([target, timing.replace("1.231", "0.000")], [])):
            with self.subTest(log=log, hits=hits), self.assertRaises(ValueError):
                project_overlap_seconds(log, hits)


class DifferentialTests(unittest.TestCase):
    def test_repeated_operators_keep_distinct_utf16_offsets(self):
        source = '/* 🧪 */ a + b + c'
        path = 'Subject/Expression.cs'
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root / path).parent.mkdir()
            (root / path).write_text(source, encoding="utf-8")
            stryker = {"files": {str(root / path): {
                "source": source,
                "mutants": [
                    {"location": {"start": {"line": 1, "column": 10},
                                  "end": {"line": 1, "column": 15}},
                     "replacement": "a - b", "status": "Killed"},
                    {"location": {"start": {"line": 1, "column": 10},
                                  "end": {"line": 1, "column": 19}},
                     "replacement": "a + b - c", "status": "Survived"},
                ],
            }}}
            rmut = {"baseline": {"outcome": "passed"}, "mutants": [
                {"path": path, "line": 1, "original": "+", "replacement": "-",
                 "id": hashlib.sha256(f"{offset}:+:-:{path}".encode()).hexdigest(),
                 "outcome": outcome}
                for offset, outcome in [(11, "killed"), (15, "survived")]
            ]}
            reference = stryker_records(stryker, root, "Subject/Subject.csproj")
            candidate = rmut_records(rmut, root)
        self.assertEqual(len(reference), 2)
        self.assertFalse(any(differential(reference, candidate).values()))

    def test_outcome_mismatch_and_missing_mutant_fail_the_gate(self):
        shared = ("Calculator.cs", 12, ">", ">=")
        extra = ("Calculator.cs", 12, ">", "<")
        reference = {shared: {"outcome": "noCoverage"}, extra: {"outcome": "noCoverage"}}
        candidate = {shared: {"outcome": "survived"}}
        result = differential(reference, candidate)
        self.assertEqual(result["stryker_only"], [list(extra)])
        self.assertEqual(result["outcome_mismatches"][0]["identity"], list(shared))

    def test_ignored_file_is_reported_even_without_mutants(self):
        report = {"files": {"Calculator.cs": {"language": "none", "mutants": []}}}
        records = stryker_records(report, Path("/unused"), "Project/Project.csproj")
        self.assertEqual(records[("Project/Calculator.cs", -1, "", "")]["outcome"], "ignored")


class PerformanceTests(unittest.TestCase):
    def test_variability_crossing_a_gate_is_inconclusive(self):
        reference = dict.fromkeys(GATES, 100)
        pairs = [{"stryker": reference, "rmut": dict.fromkeys(GATES, value)}
                 for value in (40, 42, 45, 49, 53)]
        summary = summarize(pairs)
        self.assertEqual(summary["elapsed_seconds"]["verdict"], "inconclusive")
        self.assertEqual(summary["elapsed_seconds"]["ratio_of_medians"], 0.45)
        self.assertEqual(summary["cpu_seconds"]["verdict"], "pass")


if __name__ == "__main__":
    unittest.main()
