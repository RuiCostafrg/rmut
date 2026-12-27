import contextlib
import hashlib
import io
from pathlib import Path
import tempfile
import unittest
from unittest import mock

import conformance
import run
from reports import BLOCK_FILTER_REASON, differential, rmut_records, stryker_block_filter_audit, stryker_records
from run import GATES, exit_code, missed_targets, summarize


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

    def test_block_filter_replays_eligibility_before_block_exclusions(self):
        def row(start, end, operator, state, reason=None):
            return {
                "location": {"start": {"line": 1, "column": start},
                             "end": {"line": 1, "column": end}},
                "mutatorName": operator, "status": state, "statusReason": reason,
            }

        block = "Block removal mutation"
        report = {"files": {"Subject.cs": {"source": "{{x;}} {y;} {z;}", "mutants": [
            row(1, 7, block, "Ignored", BLOCK_FILTER_REASON),
            row(2, 6, block, "Ignored", BLOCK_FILTER_REASON),
            row(3, 5, "Statement mutation", "Killed"),
            row(8, 12, block, "CompileError"),
            row(9, 11, "Statement mutation", "Survived"),
            row(13, 17, block, "Survived"),
            row(14, 16, "Statement mutation", "CompileError"),
        ]}}}
        self.assertEqual(stryker_block_filter_audit(report), {
            "blocks": 4, "compile_errors": 1, "ignored": 2, "disagreements": [],
        })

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

    def test_missed_targets_fail_only_when_required(self):
        def summary(factor):
            pair = {"stryker": dict.fromkeys(GATES, 1.0), "rmut": dict.fromkeys(GATES, factor)}
            return {"equivalent": True, "performance": summarize([pair] * 5)}

        slow, fast = summary(1.1), summary(0.4)
        self.assertEqual(missed_targets(slow["performance"]), list(GATES))
        self.assertEqual([exit_code(slow, False), exit_code(slow, True)], [0, 1])
        self.assertEqual([exit_code(fast, False), exit_code(fast, True)], [0, 0])

    def test_disagreeing_tools_always_fail(self):
        summary = {"equivalent": False, "performance": None}
        self.assertEqual([exit_code(summary, False), exit_code(summary, True)], [1, 1])


class MemoryProfileTests(unittest.TestCase):
    def test_descendants_that_outlive_the_launcher_are_sampled(self):
        exited = []
        with tempfile.TemporaryDirectory() as folder:
            group = mock.MagicMock(path=Path(folder))
            group.__enter__.return_value = group
            group.populated.side_effect = [True, True, False]
            group.measure.return_value = {}
            with (mock.patch.object(run, "Cgroup", return_value=group),
                  mock.patch.object(run, "sample_memory", side_effect=lambda *_: exited.append(group.populated.call_count > 0))):
                result = run.execute(["/bin/true"], folder, Path(folder) / "tool.log", 10, Path(folder), profile=True)
        self.assertEqual(result["exit_code"], 0)
        self.assertEqual(exited.count(True), 2)


class ConformanceTests(unittest.TestCase):
    def test_a_failed_comparison_is_reported_and_the_others_still_run(self):
        started = []

        def compare(workload, *_):
            started.append(workload)
            if workload == "switched-assembly":
                raise AssertionError("different outcomes")

        with (mock.patch.object(conformance, "compare", side_effect=compare),
              contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO())):
            failed = conformance.run_group("fresh", None, Path("out"), Path("stryker"), Path("rmut"))
        self.assertEqual(started, list(conformance.GROUPS["fresh"]))
        self.assertEqual(failed, ["switched-assembly"])

    def test_the_workflow_runs_every_group_in_every_scenario(self):
        workflow = (conformance.ROOT / ".github/workflows/stryker-conformance.yml").read_text()
        groups = [group for group in conformance.GROUPS if group != "fresh"]
        self.assertIn(f"        group: [{', '.join(groups)}]\n"
                      f"        scenario: [{', '.join(conformance.SCENARIOS)}]\n"
                      "        include:\n          - group: fresh\n", workflow)


if __name__ == "__main__":
    unittest.main()
