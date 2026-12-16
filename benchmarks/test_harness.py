import hashlib
import json
from types import SimpleNamespace
from unittest.mock import patch
from pathlib import Path
import tempfile
import unittest

from reports import differential, rmut_records, stryker_records
from run import verify_coverage_queue, verify_block_witnesses, verify_uncovered, verify_uncovered_against_fresh, require_validator_inventory
from run import verify_nunit_compiler, verify_nunit_workspaces, attributed_overlap_seconds, verified_test_changes
from run import GATES, invoke, project_overlap_seconds, summarize, verify_attributed_build, verify_attributed_compiler, verify_clean_discovery, verify_edited_discovery, verify_xunit_host


class ProjectOverlapTests(unittest.TestCase):
    def test_prepared_workspaces_must_cover_the_exact_switched_ids(self):
        first, second = [f"Prepared NUnit workspace consumed {name}" for name in ("first", "second")]
        ids = ["first", "second"]
        self.assertEqual(2, verify_nunit_workspaces([second, first], ids))
        for log in ([], [first], [first, first], [first, second, first]):
            with self.assertRaises(ValueError):
                verify_nunit_workspaces(log, ids)

    def test_nunit_requires_matching_private_compiler_and_shutdown(self):
        pipe = "rmut-" + "a" * 32
        pgo = "Private NUnit baseline build dynamic PGO disabled."
        rebuild_pgo = "Private NUnit rebuild dynamic PGO disabled."
        rebuild_heap = "Private NUnit rebuild heap limit: 64 MiB per process."
        log = ["Private NUnit baseline build heap limit: 128 MiB per process.",
               f"NUnit baseline compiler pipe: {pipe}",
               f"NUnit switched compiler pipe: {pipe}",
               "NUnit compiler stopped before switched control.",
               "Restored original NUnit build before baseline tests.", "Baseline: Passed",
               "NUnit framework control matched 100 project tests."]
        log.append(rebuild_heap)
        for key in ("DOTNET_TieredPGO", "COMPlus_TieredPGO"):
            for value in ("0", "1"):
                self.assertEqual(pipe, verify_nunit_compiler(log, {key: value}))
                with self.assertRaisesRegex(ValueError, "PGO"):
                    verify_nunit_compiler([pgo, *log], {key: value})
        for invalid in (log, [pgo, *log], [rebuild_pgo, *log], [pgo, pgo, rebuild_pgo, *log]):
            with self.assertRaisesRegex(ValueError, "PGO"):
                verify_nunit_compiler(invalid, {})
        log.append(rebuild_pgo)
        self.assertEqual(pipe, verify_nunit_compiler([pgo, *log], {}))
        for bad in (log[:-2] + [rebuild_pgo], log + [rebuild_heap]):
            with self.assertRaisesRegex(ValueError, "rebuild heap"):
                verify_nunit_compiler([pgo, *bad], {})
        for key in ("DOTNET_GCHeapHardLimit", "COMPlus_GCHeapHardLimitPercent",
                    "DOTNET_GCHeapHardLimitSOHPercent", "COMPlus_GCHeapHardLimitLOH"):
            self.assertEqual(pipe, verify_nunit_compiler([pgo, *log[1:-2], rebuild_pgo], {key: "10"}))
            with self.assertRaises(ValueError):
                verify_nunit_compiler([pgo, *log], {key: "10"})
        with self.assertRaises(ValueError):
            verify_nunit_compiler([pgo, *log[1:]], {"DOTNET_GCHeapCount": "1"})
        for bad in (log[1:], log + [log[1]], log[:4] + log[4:][::-1],
                    log[:2] + [log[2][:-1] + "b"] + log[3:],
                    log[:2] + [log[5]] + log[2:5] + log[6:], log[:4] + log[5:],
                    log + ["Private compiler cleanup failed: timeout"]):
            with self.assertRaises(ValueError):
                verify_nunit_compiler([pgo, *bad], {})

    def test_ignored_block_requires_completed_nested_witness(self):
        block = {"id": "block", "outcome": "ignored", "details": "Enclosed executable mutant: edit"}
        for outcome in ("killed", "survived", "noCoverage"):
            verify_block_witnesses([block, {"id": "edit", "outcome": outcome}])
        for invalid in ([], [{"id": "other", "outcome": "noCoverage"}],
                        [{"id": "edit", "outcome": "buildFailed"}], [{"id": "edit", "outcome": "timedOut"}]):
            with self.assertRaises(ValueError):
                verify_block_witnesses([block, *invalid])

    def test_uncovered_requires_matching_id_and_complete_suite(self):
        target = "A" * 64
        mutants = [{"id": target, "outcome": "noCoverage"}]
        line = f"Verified uncovered {target} with 927 passing tests."
        self.assertEqual(target, verify_uncovered([line], mutants, [], 927))
        self.assertEqual(target, verify_uncovered([], mutants, [target], 927))
        for log in ([], [line, line], [line.replace("927", "15")], [line.replace(target, "B" * 64)]):
            with self.assertRaises(ValueError):
                verify_uncovered(log, mutants, [], 927)
        with self.assertRaises(ValueError):
            verify_uncovered([line], mutants, [target], 927)
        with self.assertRaises(ValueError):
            verify_uncovered([], [], [], 927)

    def test_since_filter_preserves_independent_coverage_evidence(self):
        row = {"id": "a", "outcome": "ignored", "details": "Removed by since filter",
               "rawOutcome": "noCoverage", "rawDetails": "Full suite passed without reaching the selected edit."}
        data = {"mutants": [row]}
        self.assertEqual("noCoverage", verified_test_changes(data)["mutants"][0]["outcome"])
        self.assertEqual("ignored", row["outcome"])
        for bad in ([], [row, row], [dict(row, rawOutcome="survived")], [dict(row, rawDetails=None)],
                    [dict(row, details=None)], [dict(row, outcome="killed")]):
            with self.assertRaises(ValueError):
                verified_test_changes({"mutants": bad})

    def test_fresh_survivor_must_be_the_identical_uncovered_edit(self):
        key = ("Code.cs", 1848, "body", "")
        fresh = {key: {"outcome": "survived"}}
        observed = {key: {"outcome": "noCoverage"}}
        verify_uncovered_against_fresh(differential(fresh, observed))
        for invalid in (fresh, {}, {key: {"outcome": "killed"}}, {key: {"outcome": "runnerError"}},
                        {("Code.cs", 1849, "body", ""): {"outcome": "noCoverage"}},
                        {**observed, ("extra",): {"outcome": "survived"}}):
            with self.assertRaises(ValueError):
                verify_uncovered_against_fresh(differential(fresh, invalid))
        with self.assertRaises(ValueError):
            verify_uncovered_against_fresh(differential(observed, fresh))

    def test_full_validator_cannot_substitute_survival_for_uncovered(self):
        spec = {"mutation_file": "Code.cs", "require_attributed_build_tests": 927}
        records = {("Code.cs", i, "+", "-"): {"outcome": "killed" if i < 18 else "ignored"}
                   for i in range(21)}
        key = ("Code.cs", 1848, "\r\n\t\t_regexFunc = x => CreateRegex(expression(x), options);\r\n\t", "")
        records[key] = {"outcome": "survived"}
        require_validator_inventory("rmut", records, spec, allow_no_coverage=True, fresh=True)
        with self.assertRaises(ValueError):
            require_validator_inventory("rmut", records, spec, allow_no_coverage=True)
        records[key] = {"outcome": "noCoverage"}
        require_validator_inventory("rmut", records, spec, allow_no_coverage=True)
        with self.assertRaises(ValueError):
            require_validator_inventory("rmut", records, spec, allow_no_coverage=True, fresh=True)

    def test_coverage_queue_needs_full_overlap_and_two_worker_limit(self):
        selected = [("15", "927", f"{i:064X}") for i in range(18)]
        uncovered = "F" * 64
        log = ["Coverage queue: 19.", f"Full test window: {uncovered}, 0, 10, 10.",
               *(f"Filtered test window: {mid}, {i}, {i+1}, 10." for i, (_, _, mid) in enumerate(selected))]
        self.assertEqual({"launches": 19, "peak": 2, "seconds": 1.0},
                         verify_coverage_queue(log, selected, uncovered))
        # A two-tick first run is valid if the next filtered run starts when it ends.
        longer = [*log[:2], f"Filtered test window: {selected[0][2]}, 0, 2, 10.",
                  *(f"Filtered test window: {mid}, {i+1}, {i+2}, 10."
                    for i, (_, _, mid) in enumerate(selected[1:], 1))]
        self.assertEqual({"launches": 19, "peak": 2, "seconds": 1.0},
                         verify_coverage_queue(longer, selected, uncovered))
        # At tick 1 the full suite and both filtered runs would be active.
        with self.assertRaisesRegex(ValueError, "within two workers"):
            verify_coverage_queue([*longer[:3], *log[3:]], selected, uncovered)
        for bad in (log[1:], log[:-1], log + [log[1]], log[:-1] + [log[2]],
                    [log[0], log[1].replace("0, 10, 10.", "18, 19, 10."), *log[2:]]):
            with self.assertRaises(ValueError):
                verify_coverage_queue(bad, selected, uncovered)
        with self.assertRaises(ValueError):
            verify_coverage_queue(log, selected, "E" * 64)

    def test_xunit_requires_every_filtered_witness(self):
        selected = [("15", "927", f"{i:064X}") for i in range(18)]
        log = ["xUnit control matched 15 filtered tests.", "Direct assembly test launched.",
               *(f"xUnit filtered mutant matched 15 tests for {mid}." for _, _, mid in selected)]
        self.assertEqual(18, verify_xunit_host(log, selected))
        uncovered = "F" * 64
        full = f"xUnit verification matched 927 tests for {uncovered}."
        self.assertEqual(18, verify_xunit_host(log + [full], selected, uncovered))
        for evidence in ([], [full, full], [full.replace("927", "926")],
                         [full.replace(uncovered, "E" * 64)], [full, "Retrying full xUnit verification through VSTest."]):
            with self.assertRaises(ValueError):
                verify_xunit_host(log + evidence, selected, uncovered)
        for bad in (log[1:], log + [log[0]], log[:-1], log[:-1] + [log[-2]], log + [log[1]],
                    log[:-1] + [log[-1].replace("15 tests", "14 tests")],
                    log + ["xUnit result unavailable. Retrying filtered tests through VSTest."]):
            with self.assertRaises(ValueError):
                verify_xunit_host(bad, selected)
        with self.assertRaises(ValueError):
            verify_xunit_host(log, selected[:-1])

    def test_attributed_compiler_requires_same_pipe_and_ordered_shutdown(self):
        pipe = "rmut-" + "a" * 32
        log = [f"Attributed baseline compiler pipe: {pipe}", "Baseline: Passed",
               f"Attributed switched compiler pipe: {pipe}", "Switched build: 1.0 s",
               "Attributed compiler stopped before switched control.",
               "Coverage test phase: coverage control, 1.0 s."]
        limit = "Private attributed build heap limit: 160 MiB per process."
        verify_attributed_compiler(log, {"COMPlus_GCHeapHardLimit": "10000000"})
        with self.assertRaises(ValueError):
            verify_attributed_compiler([limit, *log], {"DOTNET_GCHeapHardLimit": "10000000"})
        log = [limit, *log[:3], limit, *log[3:]]
        verify_attributed_compiler(log, {})
        for i in range(len(log)):
            with self.subTest(missing=i), self.assertRaises(ValueError):
                verify_attributed_compiler(log[:i] + log[i+1:], {})
        for bad in (log[:3] + [log[3].replace("a" * 32, "b" * 32)] + log[4:],
                    log[:6] + log[6:][::-1], log + [log[0]], log + ["Private compiler cleanup failed: timeout"]):
            with self.assertRaises(ValueError):
                verify_attributed_compiler(bad, {})

    def test_original_project_suite_must_pass_between_shutdown_and_control(self):
        pipe = "rmut-" + "a" * 32
        env = {"DOTNET_GCHeapHardLimit": "10000000"}
        log = [f"Attributed baseline compiler pipe: {pipe}", f"Attributed switched compiler pipe: {pipe}",
               "Switched build: 1.0 s", "Attributed compiler stopped before switched control.",
               "Restored original attributed build before baseline tests.", "Original baseline test: 2.0 s",
               "Baseline: Passed", "Coverage test phase: coverage control, 1.0 s."]
        verify_attributed_compiler(log, env, after_build=True)
        for i in range(len(log)):
            with self.assertRaises(ValueError):
                verify_attributed_compiler(log[:i] + log[i+1:], env, after_build=True)
        for i in range(len(log)-1):
            with self.assertRaises(ValueError):
                verify_attributed_compiler(log[:i] + log[i:i+2][::-1] + log[i+2:], env, after_build=True)
        window = "Outcome cache project preparation overlap: 0.750000 s"
        self.assertEqual(0.75, attributed_overlap_seconds([window]))
        for bad in ([], [window, window], [window.replace("750", "000")]):
            with self.assertRaises(ValueError):
                attributed_overlap_seconds(bad)

    def test_attributed_rebuild_requires_one_verified_suite(self):
        node = "MSBuild limited to one build node."
        build = "Switched build: 1.0 s"
        inventory = "Reused attributed build matched 927 original project tests."
        log = [node, node, build, inventory]
        verify_attributed_build(log, 927)
        for invalid in (log[:-1], log[1:], log + [build], log + [inventory], log[:-1] + [inventory.replace("927", "1")]):
            with self.subTest(log=invalid), self.assertRaises(ValueError):
                verify_attributed_build(invalid, 927)

    def test_incremental_attributed_build_checks_partial_hits(self):
        args = SimpleNamespace(scenario="incremental", timeout=1, measure=False)
        spec = {"require_attributed_build_tests": 927}
        mutants = [{"id": letter * 64, "outcome": outcome}
                   for letter, outcome in zip("ABC", ("killed", "survived", "ignored"))]
        partial = "Reused outcome " + mutants[0]["id"] + "\n"
        complete = partial + "Reused outcome " + mutants[1]["id"] + "\n"
        build = ("MSBuild limited to one build node.\n" * 2 + "Switched build: 1.0 s\n"
                 "Reused attributed build matched 927 original project tests.\n")
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            report = root / "report.json"
            report.write_text(json.dumps({"mutants": mutants}))
            with patch("run.tool_command", return_value=([], root, report)), \
                    patch("run.execute", return_value={"exit_code": 0}), \
                    patch("run.rmut_records", return_value={("file",): {"outcome": "killed"}}):
                with self.subTest("expected compiler evidence"):
                    (root / "tool.log").write_text(partial + build)
                    result, _ = invoke("rmut", args, dict(spec, verify_attributed_compiler=True), root, root)
                    self.assertIn("Expected one private compiler", result["error"])
                for log, valid in ((partial, False), (partial + build, True), (complete, True),
                                   (partial + build.replace("927", "1"), False)):
                    with self.subTest(log=log):
                        (root / "tool.log").write_text(log)
                        result, _ = invoke("rmut", args, spec, root, root)
                        if valid:
                            self.assertNotIn("error", result)
                        else:
                            self.assertIn("Expected one attributed rebuild", result["error"])

    def test_edited_discovery_only_for_a_restored_seed(self):
        reused = "Reused edited baseline discovery and test attribution."
        verify_edited_discovery([reused], True)
        verify_edited_discovery([], False)
        for log, restored in (([], True), ([reused], False), ([reused, reused], True)):
            with self.subTest(log=log, restored=restored), self.assertRaises(ValueError):
                verify_edited_discovery(log, restored)

    def test_clean_discovery_requires_both_evaluation_and_reuse(self):
        query = "Resolved clean test target alongside production discovery."
        reuse = "Reused evaluated test target for switched project."
        verify_clean_discovery([query, reuse], "clean")
        captured = "Captured clean project sources and targets during baseline compilation."
        verify_clean_discovery([captured, reuse], "clean", captured=True)
        inventory = "Switched NUnit control verified against the original project inventory."
        verify_clean_discovery([captured, reuse, inventory], "clean", captured=True, inventory=True)
        for log in ([captured, reuse], [captured, reuse, inventory, inventory], [query, reuse, inventory]):
            with self.subTest(log=log), self.assertRaises(ValueError):
                verify_clean_discovery(log, "clean", captured=True, inventory=True)
        for log in ([query, reuse], [captured], [captured, captured, reuse], [captured, query, reuse]):
            with self.subTest(log=log), self.assertRaises(ValueError):
                verify_clean_discovery(log, "clean", captured=True)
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
