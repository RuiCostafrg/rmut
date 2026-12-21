import run
import hashlib
import json
from pathlib import Path
import tempfile
import unittest
from types import SimpleNamespace
from unittest.mock import patch

from aggregate_pairs import aggregate, split_requests
from reports import BLOCK_FILTER_REASON, differential, rmut_records, stryker_block_filter_audit, stryker_records
from run import (GATES, verify_shared_client, verify_warning_plans, verify_dependency_passes, verify_selected_server, baseline_tasks, verify_concurrent_audit, reference_savings, compiler_windows, compiler_gc, verify_switched_replay, compiler_budget, compiler_client_seconds, verify_xunit_baseline, verify_downstream_analyzers, verify_private_heaps, verify_direct_xunit_control, verify_compiler_shutdown, profile_intervals, verify_prefix_rejection, verify_baseline_mode, verify_build_pgo, compiler_costs, compiler_counters, selected_batch_positions, emission_costs, invoke, run_tool, request_costs, outcome_agreement, raw_control_differential, since_projection,
                 summarize, switched_count, verify_baseline_seed, verify_compiler_audit, verify_local_compiler, verify_memory_edits, verify_snapshot_route, verify_warm_compiler, verify_xunit_inventory)


class SnapshotRouteTests(unittest.TestCase):
    def test_warning_control_restores_flags_after_failure(self):
        def fail(tool, args, spec, directory):
            self.assertEqual((tool, directory), ("rmut", Path("pair/standard")))
            self.assertEqual([run.ENV[k] for k in run.WARNING_FLAGS], ["0", "0"])
            raise OSError("control failed")

        with patch.dict(run.ENV, dict.fromkeys(run.WARNING_FLAGS, "1")), patch.object(run, "run_tool", fail):
            with self.assertRaisesRegex(OSError, "control failed"):
                run.run_warning_control(None, {}, Path("pair"))
            self.assertEqual([run.ENV[k] for k in run.WARNING_FLAGS], ["1", "1"])

    def test_one_client_handles_switched_replay_and_all_selected_edits(self):
        marker = "Shared switched and selected SDK client responses: 9\n"
        self.assertEqual(verify_shared_client(marker, True), 9)
        self.assertEqual(verify_shared_client("", False), 0)
        for log, expected in ((marker, False), ("", True), (marker * 2, True),
                              (marker.replace("9", "8"), True), (marker.replace("9", "10"), True)):
            with self.assertRaises(ValueError):
                verify_shared_client(log, expected)

    def test_baseline_warning_trial_is_exclusive_to_the_edited_run(self):
        marker = "Verified pinned warning analyzer omission in both private baseline projects.\n"
        self.assertTrue(verify_warning_plans(marker, True))
        self.assertFalse(verify_warning_plans("", False))
        for log, expected in ((marker, False), ("", True), (marker * 2, True)):
            with self.assertRaises(ValueError):
                verify_warning_plans(log, expected)

    def test_compiler_shutdown_requires_a_separate_switched_control(self):
        marker = "Private build compiler stopped before switched control.\n"
        control = "Isolated xUnit control matched 118 project tests.\n"
        timing = "Incremental phase pre-control compiler shutdown: 1 calls, 0.123 elapsed seconds.\n"
        log = marker + control + timing
        console = {"command": ["dotnet", "exec", "vstest.console.dll"]}
        server = {"command": ["VBCSCompiler", "-pipename:private"]}
        baseline = {"processes": [console, server, {"command": ["dotnet", "test", "Tests.csproj"]}]}
        switched = {"processes": [console], "sampled_peak_bytes": 100, "approx_cpu_seconds": 1.1}
        self.assertEqual(verify_compiler_shutdown(log, {"intervals": [baseline, switched]}),
                         {"seconds": .123, "sampled_control_peak_bytes": 100, "approx_control_cpu_seconds": 1.1})
        for bad in (control + marker + timing, marker + log, marker + control, log + timing):
            with self.assertRaises(ValueError):
                verify_compiler_shutdown(bad)
        for rows in ([baseline], [switched, dict(switched, processes=[console, server])]):
            with self.assertRaises(ValueError):
                verify_compiler_shutdown(log, {"intervals": rows})

    def test_baseline_inventory_and_execution_are_separate(self):
        seed = "Recorded xUnit project inventory from baseline TRX.\n"
        run = "Fresh xUnit baseline matched 118 seed project tests.\n"
        self.assertEqual(verify_xunit_baseline(seed, 118, True, False), 0)
        self.assertEqual(verify_xunit_baseline(run, 118, False, False), 118)
        self.assertEqual(verify_xunit_baseline("", 118, False, True), 0)
        for log in ("", seed, seed + run, run * 2, run.replace("118", "117")):
            with self.assertRaises(ValueError):
                verify_xunit_baseline(log, 118, False, False)
        for initial, fresh in [(True, False), (False, True)]:
            with self.assertRaises(ValueError):
                verify_xunit_baseline(run, 118, initial, fresh)

    def test_direct_xunit_control_requires_a_single_verified_run_before_compilation(self):
        marker = "Switched xUnit control verified against original project inputs.\n"
        timing = "Incremental phase xunit control tests: 1 calls, 0.321 elapsed seconds.\n"
        log = ("Private build compiler stopped before switched control.\n"
               "Isolated xUnit control matched 118 project tests.\n"
               "Incremental phase pre-control compiler shutdown: 1 calls, 0.111 elapsed seconds.\n"
               + marker + timing)
        self.assertTrue(verify_direct_xunit_control(log))
        for bad in (timing, log + marker, log + timing, log.replace("tests: 1", "tests: 2"),
                    log + "Incremental phase switched control: 1 calls, 1.000 elapsed seconds.\n"):
            with self.assertRaises(ValueError):
                verify_direct_xunit_control(bad)

        def sample(*names):
            return {"processes": [{"command": ["dotnet", "exec", name]} for name in names],
                    "sampled_peak_bytes": 100, "approx_cpu_seconds": .2}
        control = sample("--depsfile")
        mutant = sample("--depsfile", "Rmut.Cli.dll")
        result = verify_compiler_shutdown(log, {"intervals": [control, mutant]}, direct_xunit=True)
        self.assertEqual(result["approx_control_cpu_seconds"], .2)
        for rows in ([mutant], [sample("vstest.console.dll"), control], [sample("VBCSCompiler.dll", "--depsfile")]):
            with self.assertRaises(ValueError):
                verify_compiler_shutdown(log, {"intervals": rows}, direct_xunit=True)

    def test_profile_intervals_keep_peak_processes_and_account_for_cpu_tail(self):
        def sample(cpu, memory, *pids):
            return {"cpu_usec": cpu, "memory_current_bytes": memory,
                    "processes": [{"pid": pid, "pss_kib": memory} for pid in pids]}
        rows = [sample(100, 4, 1, 2), sample(400, 6, 2, 1), sample(600, 5, 1, 2), sample(800, 3, 1)]
        result = profile_intervals(rows, .001)
        self.assertEqual(result["before_first_sample_cpu_seconds"], .0001)
        first, last = result["intervals"]
        self.assertEqual(first["processes"], rows[1]["processes"])
        self.assertEqual(first["sampled_peak_bytes"], 6)
        self.assertEqual([first["approx_cpu_seconds"], last["approx_cpu_seconds"]], [.0007, .0002])
        self.assertEqual(profile_intervals([], 1)["before_first_sample_cpu_seconds"], 1)

    def test_switched_replay_requires_production_plan_and_only_one_msbuild(self):
        plan = "Switched compilation replayed the full baseline production plan.\n"
        ready = "Incremental compiler replay ready.\n"
        build = "Incremental switched build ready.\n"
        log = plan + ready + build
        self.assertTrue(verify_switched_replay(log, True))
        trial = "Switched compilation omitted the verified pinned warning analyzer.\n" + ready + build
        self.assertTrue(verify_switched_replay(trial, True, trimmed=True))
        for bad, trimmed in ((trial, False), (log, True), (trial + plan, True), (trial + plan, False)):
            with self.assertRaises(ValueError):
                verify_switched_replay(bad, True, trimmed=trimmed)
        self.assertFalse(verify_switched_replay("", False))
        for bad in (ready + build, plan + build, plan + ready, plan + log, log + ready,
                    log + build, log + "Compiler replay skipped."):
            with self.assertRaises(ValueError):
                verify_switched_replay(bad, True)
        with self.assertRaises(ValueError):
            verify_switched_replay(log, False)
        env = {"RMUT_MEMORY_EDITS": "1"}
        heap = "Private baseline build requested 128 MiB managed heap per process.\n"
        pgo = "Private incremental builds requesting TieredPGO=0: 1\n"
        self.assertEqual(verify_private_heaps(heap, True, env, replay=True), {"baseline": 128})
        self.assertEqual(verify_build_pgo(pgo, True, env, replay=True), 1)
        with self.assertRaises(ValueError):
            verify_private_heaps(heap + heap.replace("baseline", "switched").replace("128", "64"),
                                 True, env, replay=True)
        with self.assertRaises(ValueError):
            verify_build_pgo(pgo.replace(": 1", ": 2"), True, env, replay=True)

    def test_heap_requests_are_scoped_and_ordered(self):
        baseline = "Private baseline build requested 128 MiB managed heap per process.\n"
        switched = "Private switched build requested 64 MiB managed heap per process.\n"
        env = {"RMUT_MEMORY_EDITS": "1"}
        log = baseline + switched
        self.assertEqual(verify_private_heaps(log, True, env), {"baseline": 128, "switched": 64})
        for bad in ("", switched, baseline, log * 2, switched + baseline, log.replace("64", "128")):
            with self.assertRaises(ValueError):
                verify_private_heaps(bad, True, env)
        for scoped, settings in [(False, env), (True, {}), (True, dict(env, DOTNET_GCHeapHardLimit="0x1")),
                                 (True, dict(env, COMPlus_GCHeapHardLimitPOHPercent="10"))]:
            self.assertEqual(verify_private_heaps("", scoped, settings), {})
            with self.assertRaises(ValueError):
                verify_private_heaps(log, scoped, settings)

    def test_private_build_pgo_requires_both_builds_and_respects_overrides(self):
        marker = "Private incremental builds requesting TieredPGO=0: 2\n"
        env = {"RMUT_MEMORY_EDITS": "1"}
        self.assertEqual(verify_build_pgo(marker, True, env), 2)
        for bad in ("", marker * 2, marker.replace(": 2", ": 1")):
            with self.assertRaises(ValueError):
                verify_build_pgo(bad, True, env)
        for settings in ({}, dict(env, DOTNET_TieredPGO="1"), dict(env, COMPlus_TieredPGO="0")):
            self.assertEqual(verify_build_pgo("", True, settings), 0)
        with self.assertRaises(ValueError):
            verify_build_pgo(marker, False, env)

    def test_preserves_route_failure_before_reading_incomplete_results(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root / "input").mkdir()
            args = SimpleNamespace(scenario="incremental", output=root, manifest=root / "manifest.json")
            seed = {"cache_state": "empty", "reused_outcomes": 0}
            rows = {("Example.cs", 1): {"outcome": "killed"}}

            def execute(tool, options, spec, workspace, directory, **flags):
                if flags.get("seed"):
                    (directory.parent / "outcomes.bin").touch()
                    return seed, rows
                return {"error": "Unexpected incremental production emission count"}, rows

            with patch("run.subprocess.run"), patch("run.subprocess.check_output", return_value="Example.cs\0"), \
                    patch("run.invoke", side_effect=execute):
                result, _ = run_tool("rmut", args, {"cache_inputs": {}, "incremental_patch": "edit.patch"}, root / "run")
            self.assertEqual(result["error"], "Unexpected incremental production emission count")
            self.assertNotIn("fresh", result)

    def test_prefix_rejection_cannot_coexist_with_a_hit(self):
        marker = "Changed input prefix rejected cached outcomes before dependency hashing.\n"
        invalidated = "Outcome cache: invalidated.\n"
        log = marker + invalidated
        self.assertTrue(verify_prefix_rejection(log))
        for bad in (marker, invalidated, log + marker, log + "Outcome cache hit.\n",
                    log + "Outcome cache: matched.\n"):
            with self.assertRaises(ValueError):
                verify_prefix_rejection(bad)

    def test_combined_restore_requires_a_successful_private_build(self):
        marker = "Baseline build mode: Default\n"
        separate = "Baseline build mode: SeparateRestore\n"
        self.assertTrue(verify_baseline_mode(marker, "Default"))
        self.assertTrue(verify_baseline_mode(separate, "SeparateRestore"))
        for bad in ("", separate, marker + marker, marker + separate,
                    marker + "Incremental phase separate restore: 1 calls, 0.715 elapsed seconds."):
            with self.assertRaises(ValueError):
                verify_baseline_mode(bad, "Default")

    def test_compiler_costs_reconcile_each_route(self):
        rows = [f"Compiler cost {route}: {count} calls, CPU 36.00 ms, JIT 12.30 ms, allocated 789 bytes.\n"
                for route, count in (("emitted", 3), ("rejected", 2), ("downstream", 1))]
        log = "".join(rows)
        self.assertEqual(compiler_costs(log, 3, 2, 1)["emitted"]["cpu_ms_per_call"], 12)
        for bad in (log + rows[0], "".join(rows[:2]), log.replace("2 calls", "3 calls"),
                    log.replace("36.00", "-1.0"), log.replace("emitted", "unknown")):
            with self.assertRaises(ValueError):
                compiler_costs(bad, 3, 2, 1)

    def test_repeated_references_exclude_first_image_and_materialized_outputs(self):
        log = "Compiler repeated references: 3, 38400 raw bytes omitted.\n"
        self.assertEqual(reference_savings(log, 6, 2),
                         {"repeated": 3, "reference_bytes": 12800, "raw_bytes_saved": 38400})
        for bad in ("", log + log, log.replace(": 3,", ": 4,"), log.replace("38400", "0"),
                    log.replace("38400", "38399")):
            with self.assertRaises(ValueError):
                reference_savings(bad, 6, 2)

    def test_compiler_windows_separate_startup_and_partial_tail(self):
        def row(n):
            return (f"Compiler checkpoint {n}: CPU {2*n}.00 ms, JIT {n}.00 ms, "
                    f"{n} methods, {10*n} IL bytes, GC {n}.00 ms.\n")
        log = row(1) + row(32)
        self.assertEqual([x["calls"] for x in compiler_windows(log, 32)], [1, 31])
        self.assertEqual(compiler_windows(log + row(35), 35)[-1],
                         {"through_call": 35, "calls": 3, "cpu_ms_per_call": 2,
                          "jit_ms": 3, "compiled_methods": 3, "il_bytes": 30, "gc_pause_ms": 3})
        for bad in (row(32), log + row(32), log.replace("320 IL", "1 IL"), row(32) + row(1)):
            with self.assertRaises(ValueError):
                compiler_windows(bad, 32)

    def test_compiler_gc_requires_complete_samples_and_respects_overrides(self):
        log = ("Compiler GC: 269 responses, 351.67 ms paused, 33484800 bytes max observed committed, "
               "100663296 bytes available.\n")
        self.assertEqual(compiler_gc(log, 269, compact=True)["pause_ms"], 351.67)
        override = log.replace("100663296", "536870912")
        self.assertEqual(compiler_gc(override, 269, compact=False)["available_bytes"], 536870912)
        for bad in ("", log + log, override, log.replace("269", "260"), log.replace("33484800", "0")):
            with self.assertRaises(ValueError):
                compiler_gc(bad, 269, compact=True)

    def test_compiler_counters_are_one_cumulative_sample(self):
        line = "Compiler client through last edit: PGO disabled, JIT 12.30 ms, allocated 789 bytes, collections 8/2/0.\n"
        self.assertEqual(compiler_counters(line), {"tiered_pgo": "disabled", "jit_ms": 12.3,
                         "allocated_bytes": 789, "collections_by_generation": [8, 2, 0]})
        self.assertEqual(compiler_counters(line.replace("disabled", "inherited"))["tiered_pgo"], "inherited")
        for bad in ("", line + line, line.replace("789", "0"), line.replace("/0", "")):
            with self.assertRaises(ValueError):
                compiler_counters(bad)

    def test_emission_timings_include_each_success_and_rejection(self):
        log = "".join(f"Roslyn {phase}: 260 calls, 123.00 ms total, 0.30 ms p50, 0.90 ms p95.\n"
                      for phase in ("inputs", "generators", "analyzers", "emission"))
        self.assertEqual(emission_costs(log, 260)["emission"]["p95_ms"], .9)
        downstream = "Roslyn downstream client: 9 calls, 123.00 ms total, 0.30 ms p50, 0.90 ms p95.\n"
        self.assertEqual(emission_costs(log + downstream, 260, 9)["downstream client"]["calls"], 9)
        early = downstream.replace("downstream client: 9", "empty body rejection: 36")
        split = log.replace("emission: 260", "emission: 224") + downstream
        self.assertEqual(emission_costs(split + early, 260, 9, 36)["empty body rejection"]["calls"], 36)
        for bad in (split, split + early * 2, log + downstream + early, split + early.replace("36", "35")):
            with self.assertRaises(ValueError):
                emission_costs(bad, 260, 9, 36)
        for bad in (log, log + downstream * 2, log + downstream.replace("9 calls", "11 calls")):
            with self.assertRaises(ValueError):
                emission_costs(bad, 260, 9)
        for bad in (log * 2, log.replace("inputs", "unknown"), log.replace("260", "195", 1),
                    log.replace("0.90", "0.12"), log.replace("123.00", "0.10")):
            with self.assertRaises(ValueError):
                emission_costs(bad, 260)

    def test_compiler_budget_counts_only_client_time_and_cpu(self):
        log = ("Incremental phase persistent compiler client: 2 calls, 3.000 elapsed seconds.\n"
               "Incremental phase fresh request: 2 calls, 4.000 elapsed seconds.\n")
        for bad in ("", log + log, log.replace("2 calls", "1 calls")):
            with self.assertRaises(ValueError):
                compiler_client_seconds(bad, 2)
        pair = {"stryker": {"elapsed_seconds": 10, "cpu_seconds": 10, "peak_memory_bytes": 100},
                "rmut": {"elapsed_seconds": 10, "cpu_seconds": 9, "peak_memory_bytes": 81,
                         "persistent_compilations": 2, "compiler_client_seconds": compiler_client_seconds(log, 2),
                         "compiler_costs": {"emitted": {"calls": 1, "cpu_ms": 1500, "jit_ms": 300},
                                            "rejected": {"calls": 1, "cpu_ms": 500}}}}
        costs = compiler_budget(pair)
        self.assertEqual(costs["elapsed_seconds"]["savings_needed_outside_compiler"], 2)
        self.assertEqual(costs["cpu_seconds"]["compiler"], 2)
        self.assertEqual(costs["cpu_seconds"]["savings_needed_outside_compiler"], 0)
        self.assertEqual(costs["peak_memory_bytes"], {"savings_needed": 1})
        for key, value in (("persistent_compilations", 3), ("compiler_client_seconds", 11), ("cpu_seconds", 1)):
            with self.assertRaises(ValueError):
                compiler_budget({**pair, "rmut": {**pair["rmut"], key: value}})

    def test_audit_projects_disjoint_requests_without_subtracting_client_twice(self):
        candidate = dict(elapsed_seconds=12, cpu_seconds=9, peak_memory_bytes=81,
                         persistent_compilations=2, compiler_client_seconds=4,
                         compiler_costs={"emitted": {"calls": 2, "cpu_ms": 1500}},
                         classification_audit=dict(unchanged_request_seconds=5, probe_seconds=1),
                         request_costs={"requests": {"fresh request": {"elapsed_seconds": 6},
                                                     "block probe": {"elapsed_seconds": 1}}})
        pair = {"rmut": candidate, "stryker": dict(elapsed_seconds=10, cpu_seconds=10, peak_memory_bytes=100)}
        scenarios = compiler_budget(pair)["elapsed_seconds"]["zero_cost_scenarios"]
        self.assertEqual(scenarios["edits"]["remaining_seconds"], 7)
        self.assertEqual(scenarios["edits_and_probes"]["additional_savings_needed"], 1)
        candidate["classification_audit"]["probe_seconds"] = 2
        with self.assertRaises(ValueError):
            compiler_budget(pair)

    def test_baseline_profile_requires_two_compiles_and_restore(self):
        compiler = "Baseline task Csc: 2 calls, 800 ms.\n"
        restore = "Baseline task RestoreTask: 1 calls, 320 ms.\n"
        log = restore + compiler
        self.assertEqual(list(baseline_tasks(log)), ["Csc", "RestoreTask"])
        for bad in (compiler, restore, log + compiler, log.replace("2 calls", "1 calls")):
            with self.assertRaises(ValueError):
                baseline_tasks(bad)

    def test_parallel_digest_trial_requires_both_passes_and_final_timing(self):
        marker = "Parallel dependency fingerprints: 2\n"
        timing = "Incremental phase final cache validation: 1 calls, 0.310 elapsed seconds.\n"
        self.assertEqual(verify_dependency_passes(marker + timing, True), {"passes": 2, "final_seconds": .31})
        self.assertIsNone(verify_dependency_passes(timing, False))
        for bad in (marker, timing, marker * 2 + timing, marker + timing * 2, marker.replace("2", "1") + timing):
            with self.assertRaises(ValueError):
                verify_dependency_passes(bad, True)
        with self.assertRaises(ValueError):
            verify_dependency_passes(marker + timing, False)

    def test_concurrent_audit_requires_one_verified_load(self):
        combined = "Incremental phase concurrent tests and audit: 1 calls, 1.500 elapsed seconds.\n"
        accepted = "Incremental phase accepted concurrent audit: 1 calls, 0.020 elapsed seconds.\n"
        proof = "Classification seed fingerprint reconstructed.\n"
        log = combined + accepted + proof
        self.assertEqual(verify_concurrent_audit(log, True),
                         {"combined_seconds": 1.5, "post_test_validation_seconds": .02})
        self.assertIsNone(verify_concurrent_audit("", False))
        for marker in (combined, accepted, proof):
            for bad in (log.replace(marker, ""), log + marker):
                with self.assertRaises(ValueError):
                    verify_concurrent_audit(bad, True)
        with self.assertRaises(ValueError):
            verify_concurrent_audit(log, False)

    def test_cache_recheck_is_separate_from_baseline_and_nested_validation(self):
        log = """Incremental phase baseline request: 1 calls, 3.000 elapsed seconds.
Incremental phase baseline cache: 1 calls, 0.500 elapsed seconds.
Incremental phase final cache validation: 1 calls, 1.250 elapsed seconds."""
        costs = request_costs(log, 5)
        self.assertEqual(costs["by_elapsed"], ["baseline request", "final cache validation"])
        self.assertEqual(costs["other_seconds"], 0.75)

    def test_phase_breakdown_requires_complete_nonoverlapping_children(self):
        requests = {"baseline request": {"elapsed_seconds": 8}}
        log = "".join(f"Incremental phase baseline {phase}: 1 calls, {seconds}.000 elapsed seconds.\n"
                      for phase, seconds in zip(("setup", "build", "snapshot", "tests", "cache"), (1, 3, 1, 1, 1)))
        times = split_requests(log + "Incremental phase concurrent tests and audit: 1 calls, 0.900 elapsed seconds.\n",
                               requests)
        self.assertEqual(sum(times.values()), 8)
        self.assertEqual(times["baseline build"], 3)
        self.assertEqual(times["baseline request overhead"], 1)
        for incomplete in (log + log, log.replace("3.000", "6.000"), log.replace("build", "unknown")):
            self.assertEqual(split_requests(incomplete, requests), {"baseline request": 8})

    def test_request_costs_do_not_double_count_nested_work(self):
        log = """Incremental phase batch request: 2 calls, 1.500 elapsed seconds.
Incremental phase block probe: 3 calls, 3.000 elapsed seconds.
Incremental phase persistent compiler client: 3 calls, 2.500 elapsed seconds.
"""
        costs = request_costs(log, 5)
        self.assertEqual(costs["by_elapsed"], ["block probe", "batch request"])
        self.assertEqual(costs["requests"]["batch request"]["mean_ms"], 750)
        self.assertEqual(costs["other_seconds"], .5)
        for bad in (log + log, log.replace("2 calls", "0 calls"), log.replace("1.500", "3.500")):
            with self.assertRaises(ValueError):
                request_costs(bad, 5)

    def test_baseline_seed_requires_one_reuse_and_no_independent_seed(self):
        reuse = "Incremental phase baseline seed reuse: 1 calls, 0.012 elapsed seconds.\n"
        seed = "Incremental phase snapshot seed: 1 calls, 2.001 elapsed seconds.\n"
        discovery = "Production sources read from the original build.\n"
        self.assertTrue(verify_baseline_seed(discovery + reuse, True))
        self.assertFalse(verify_baseline_seed(seed, False))
        for log in ("", reuse, discovery, discovery * 2 + reuse, discovery + reuse * 2,
                    discovery + reuse + seed, discovery + reuse.replace("1 calls", "2 calls")):
            with self.assertRaises(ValueError):
                verify_baseline_seed(log, True)
        with self.assertRaises(ValueError):
            verify_baseline_seed(reuse, False)

    def test_selected_batches_precede_unrelated_classifications(self):
        check = "Fresh compile-only classification reused the verified test reference.\n"
        batch = "Switched batch completed with 2 workers.\n"
        log = (check * 2 + batch) * 4 + check * 12
        self.assertEqual(selected_batch_positions(log, 8), [2, 4, 6, 8])
        for bad in (check + log, log.replace(check, "", 1), log.replace(batch, "", 1), log + batch):
            with self.assertRaises(ValueError):
                selected_batch_positions(bad, 8)

    def test_xunit_requires_a_control_and_one_suite_per_switch(self):
        control = "Isolated xUnit control matched 118 project tests.\n"
        execution = "".join(f"Switched execution {char * 64}\n" for char in "ABCDEF01")
        host = "".join(f"Isolated xUnit execution {char * 64}\n" for char in "ABCDEF01")
        batch = "Switched batch completed with 2 workers.\n"
        timing = "Incremental phase batch request: 4 calls, 3.000 elapsed seconds.\n"
        execution += batch * 4 + timing
        self.assertEqual(verify_xunit_inventory(control + execution + host, 118, 8), 8)
        for log in (execution + host, control * 2 + execution + host, control + execution,
                    control + execution.replace(batch, "", 1) + host,
                    control + execution.replace("4 calls", "5 calls") + host,
                    control + execution + host.replace("A", "B"), control + (execution + host) * 2):
            with self.assertRaises(ValueError):
                verify_xunit_inventory(log, 118, 8)

    def test_warm_selected_requires_same_server_and_eight_independent_references(self):
        pipe = "rmut-" + "c" * 32
        log = (f"Transferred baseline compiler pipe: {pipe}\nFresh compiler pipe: {pipe}\n" +
               "Fresh compile-only classification reused the verified test reference.\n" * 8 +
               "Incremental phase persistent compiler client: 8 calls, 1.200 elapsed seconds.\n")
        for phase in ("snapshot reset", "verified compile reset", "pre-compile validation", "post-compile validation"):
            n = 7 if phase == "verified compile reset" else 8
            log += f"Incremental phase {phase}: {n} calls, 0.100 elapsed seconds.\n"
        def window(pid, command):
            return {"processes": [{"pid": pid, "command": ["VBCSCompiler", "-pipename:" + pipe]},
                                  {"pid": 42, "command": command}]}
        build = window(13, ["dotnet", "build", "test.csproj"])
        client = ["dotnet", "exec", "Rmut.Cli.dll"]
        profile = {"intervals": [build, window(13, client)]}
        self.assertEqual(verify_selected_server(log, 8, profile)["sampled_server_pid"], 13)
        staged = (log + "Released selected compiler before mutant tests.\n" +
                  "Switched batch completed with 2 workers.\n" * 4 +
                  "Incremental phase selected compiler shutdown: 1 calls, 0.121 elapsed seconds.\n")
        hosts = [{"pid": i, "command": ["dotnet", "exec", "--depsfile"]} for i in range(8)]
        windows = [build, window(13, client)] + [{"processes": hosts[i:i+2]} for i in range(0, 8, 2)]
        proof = verify_selected_server(staged, 8, {"intervals": windows}, staged=True)
        self.assertEqual(proof["sampled_mutant_hosts"], 8)
        self.assertEqual(selected_batch_positions(staged, 8, staged=True), [8] * 4)
        for incomplete in (windows[:-1], windows + [{"processes": [hosts[0], build["processes"][0]]}]):
            with self.assertRaises(ValueError):
                verify_selected_server(staged, 8, {"intervals": incomplete}, staged=True)
        with self.assertRaises(ValueError):
            verify_selected_server(log, 8, profile, staged=True)
        for bad in (log.replace("7 calls", "6 calls"), log.replace("reference.", "reference!", 1),
                    log + "Incremental phase pre-control compiler shutdown: 1 calls, 0.020 elapsed seconds."):
            with self.assertRaises(ValueError):
                verify_selected_server(bad, 8, profile)
        for intervals in ([build], [build, window(99, client)]):
            with self.assertRaises(ValueError):
                verify_selected_server(log, 8, {"intervals": intervals})

    def test_local_compiler_requires_every_response_and_no_fresh_pipe(self):
        pipe = "rmut-" + "c" * 32
        transfer = f"Transferred baseline compiler pipe: {pipe}\n"
        replies = "Local SDK compiler responses: 271\n"
        self.assertEqual(verify_local_compiler(transfer + replies, 271), 271)
        for log in (replies, transfer, transfer + replies * 2, transfer + replies.replace("271", "270"),
                    transfer + replies + f"Fresh compiler pipe: {pipe}\n"):
            with self.assertRaises(ValueError):
                verify_local_compiler(log, 271)

    def test_incremental_emission_accounts_for_the_remaining_sdk_requests(self):
        transfer = "Transferred baseline compiler pipe: rmut-" + "c" * 32 + "\n"
        replies = "Local SDK compiler responses: 74\n"
        emitted = "Incremental production emissions: 195\n"
        self.assertEqual(verify_local_compiler(transfer + replies + emitted, 269, 195), 74)
        rejected = "Incremental production rejections: 65\n"
        accepted = transfer + replies.replace("74", "9") + emitted
        self.assertEqual(verify_local_compiler(accepted + rejected, 269, 195, 65), 9)
        for log in (accepted, accepted + rejected * 2, accepted.replace("9\n", "10\n") + rejected.replace("65", "64")):
            with self.subTest(log=log), self.assertRaises(ValueError):
                verify_local_compiler(log, 269, 195, 65)
        for log in (replies, replies + emitted * 2, replies.replace("74", "269") + emitted,
                    replies.replace("74", "75") + emitted.replace("195", "194")):
            with self.subTest(log=log), self.assertRaises(ValueError):
                verify_local_compiler(transfer + log, 269, 195)
        with self.assertRaises(ValueError):
            verify_local_compiler(transfer + replies + emitted, 74)

    def test_emission_audit_requires_all_production_requests(self):
        line = "SDK emission comparisons: 260 in 24.503 seconds.\n"
        self.assertEqual(verify_compiler_audit(line, 260), {"count": 260, "elapsed_seconds": 24.503})
        for log in ("", line * 2, line.replace("260", "259"), line.replace("24.503", "0.000")):
            with self.subTest(log=log), self.assertRaises(ValueError):
                verify_compiler_audit(log, 260)

    def test_warm_compiler_requires_matching_unique_pipes(self):
        pipe = "rmut-" + "a" * 32
        transfer = f"Transferred baseline compiler pipe: {pipe}\n"
        fresh = f"Fresh compiler pipe: {pipe}\n"
        self.assertEqual(verify_warm_compiler(transfer + fresh), pipe)
        for log in (fresh, transfer, transfer * 2 + fresh, transfer + fresh * 2,
                    transfer + fresh.replace(pipe, "rmut-" + "b" * 32)):
            with self.subTest(log=log), self.assertRaises(ValueError):
                verify_warm_compiler(log)

    def test_full_run_switches_must_be_distinct_reported_mutants(self):
        mutants = [{"id": char * 64} for char in "AB"]
        a, b, unknown = [f"Switched execution {char * 64}\n" for char in "ABC"]
        self.assertEqual(switched_count(a + b, mutants, 2), 2)
        self.assertEqual(switched_count(a, mutants, 0), 1)
        for log in (a, a + a, a + unknown):
            with self.subTest(log=log), self.assertRaises(ValueError):
                switched_count(log, mutants, 2)

    def test_incremental_invoke_rejects_missing_snapshot_capture(self):
        args = SimpleNamespace(scenario="incremental", timeout=60, cgroup=None)
        spec = {"reported_outcomes": True, "require_captured_snapshot": True}
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root / "Example.cs").write_text("a + b")
            report = root / "report.json"
            report.write_text(json.dumps({"baseline": {"outcome": "passed"}, "mutants": [
                {"id": "A" * 64, "path": "Example.cs", "offset": 2, "original": "+",
                 "replacement": "-", "outcome": "killed"}
            ]}))
            log = """Block probe [1/1]
Incremental phase persistent compiler client: 1 calls, 1 elapsed seconds.
Incremental phase verified block probe replay: 1 calls, 1 elapsed seconds.
"""
            with patch("run.tool_command", return_value=(["rmut"], root, report)), \
                    patch("run.execute", return_value={"exit_code": 0, "elapsed_seconds": 2}):
                (root / "tool.log").write_text(log)
                result, _ = invoke("rmut", args, spec, root, root)
                self.assertEqual(result.get("error"), "Expected output paths from a single snapshot build")

                (root / "tool.log").write_text("Fresh snapshot used output paths captured during compilation.\n" + log)
                result, _ = invoke("rmut", args, spec, root, root)
                self.assertNotIn("error", result)
                self.assertEqual(result["persistent_compilations"], 1)
                spec["verify_warning_analyzer"] = True
                base = (root / "tool.log").read_text()
                for count in (0, 1, 2):
                    marker = "Compile-only replay omitted verified warning-only SonarAnalyzer.CSharp.\n"
                    (root / "tool.log").write_text(base + marker * count)
                    result, _ = invoke("rmut", args, spec, root, root)
                    if count == 1:
                        self.assertTrue(result["omitted_warning_analyzer"])
                        self.assertNotIn("error", result)
                    else:
                        self.assertIn("warning-only analyzer", result["error"])

    def test_analyzer_omissions_require_exact_downstream_count(self):
        marker = "Downstream requests omitting verified warning-only SonarAnalyzer.CSharp: 9\n"
        self.assertEqual(verify_downstream_analyzers(marker, 9), 9)
        for log in ("", marker + marker, marker.replace(": 9", ": 8"), marker.replace(": 9", ": 11")):
            with self.assertRaises(ValueError):
                verify_downstream_analyzers(log, 9)

    def test_only_selected_emissions_remain_after_project_reuse(self):
        log = "Fresh compile-only classification reused the verified test reference.\n" * 8 + """
Transferred baseline compiler pipe: rmut-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
Incremental production emissions: 8
Roslyn attached analyzer requests: 8
Incremental phase in-memory classification: 8 calls, 2.000 elapsed seconds.
Incremental phase retained memory plan: 7 calls, 0.045 elapsed seconds.
Incremental phase snapshot reset: 8 calls, 0.080 elapsed seconds.
Incremental phase pre-compile validation: 8 calls, 0.125 elapsed seconds.
Incremental phase post-compile validation: 8 calls, 0.050 elapsed seconds.
"""
        self.assertEqual(verify_local_compiler(log, 8, 8), 0)
        self.assertEqual(verify_memory_edits(log, 8, 0, cached_probes=True)["retained"], 7)
        with self.assertRaises(ValueError):
            verify_local_compiler(log + "Local SDK compiler responses: 1\n", 8, 8)
        for phase in ("materialized classification", "verified compile reset"):
            with self.assertRaises(ValueError):
                verify_memory_edits(log + f"Incremental phase {phase}: 1 calls, 0.010 elapsed seconds.\n",
                                    8, 0, cached_probes=True)

    def test_memory_edits_require_eligible_cases_and_resets_at_boundaries(self):
        ordinary = "Fresh compile-only classification reused the verified test reference.\n"
        disk = "Fresh compile-only classification recompiled tests against the changed reference.\n"
        probe = "Mixed binary probe src/Example.cs [123]: Passed\n"
        log = (probe + ordinary * 2 + disk + ordinary + probe * 2 +
               """Roslyn attached analyzer requests: 7
Incremental phase materialized classification: 1 calls, 3 elapsed seconds.
Incremental phase in-memory classification: 6 calls, 10 elapsed seconds.
Incremental phase retained memory plan: 2 calls, 1 elapsed seconds.
Incremental phase snapshot reset: 7 calls, 2 elapsed seconds.
Incremental phase pre-compile validation: 7 calls, 0.125 elapsed seconds.
Incremental phase post-compile validation: 7 calls, 0.050 elapsed seconds.
Incremental phase verified compile reset: 4 calls, 1 elapsed seconds.
""")
        self.assertEqual(verify_memory_edits(log, 7, 1), {
            "edits": 6, "materialized": 1, "retained": 2,
            "validation_seconds": {"pre-compile validation": .125, "post-compile validation": .05}})
        for phase in ("pre-compile validation", "post-compile validation"):
            line = next(row for row in log.splitlines(True) if phase in row)
            for replacement in ("", line * 2, line.replace("7 calls", "6 calls")):
                with self.assertRaises(ValueError):
                    verify_memory_edits(log.replace(line, replacement), 7, 1)
        for bad in (log + log, "", log.replace("requests: 7", "requests: 5"),
                    log.replace("requests: 7", "requests: 7\nRoslyn attached analyzer requests: 7"),
                    log.replace("1 calls", "2 calls"), log.replace("6 calls", "5 calls"), log.replace("7 calls", "8 calls"),
                    log.replace("2 calls", "3 calls").replace("4 calls", "3 calls"),
                    log.replace("4 calls", "3 calls"), log.replace(disk, ordinary),
                    log.replace(probe, "", 1), log.replace(ordinary + probe, probe + ordinary)):
            with self.subTest(log=bad), self.assertRaises(ValueError):
                verify_memory_edits(bad, 7, 1)

    def test_requires_capture_and_complete_replay_counts(self):
        log = """Fresh snapshot used output paths captured during compilation.
Incremental phase persistent compiler client: 6 calls, 1 elapsed seconds.
Incremental phase verified block probe replay: 1 calls, 1 elapsed seconds.
Incremental phase verified compiler replay: 3 calls, 1 elapsed seconds.
Incremental phase compiler replay rejection: 2 calls, 1 elapsed seconds.
"""
        self.assertEqual(verify_snapshot_route(log), 6)
        downstream = log.replace("6 calls", "7 calls") + "Incremental phase verified downstream replay: 1 calls, 1 elapsed seconds.\n"
        self.assertEqual(verify_snapshot_route(downstream, 1), 7)
        reuse = "Incremental phase verified downstream reuse: 1 calls, 1 elapsed seconds.\n"
        self.assertEqual(verify_snapshot_route(downstream + reuse, 2, 1), 7)
        for invalid in (downstream, downstream + reuse * 2, log + reuse,
                        downstream.replace("7 calls", "8 calls") + reuse):
            with self.subTest(log=invalid), self.assertRaises(ValueError):
                verify_snapshot_route(invalid, 2, 1)
        wrong_count = downstream.replace("downstream replay: 1 calls", "downstream replay: 2 calls")
        # Cover both the configured total and the total implied by the incorrect log.
        for invalid in (wrong_count, wrong_count.replace("7 calls", "8 calls")):
            with self.subTest(log=invalid), self.assertRaisesRegex(ValueError, "Unexpected number of verified downstream"):
                verify_snapshot_route(invalid, 1)
        for invalid in (log, downstream.replace("7 calls", "6 calls")):
            with self.subTest(log=invalid), self.assertRaises(ValueError):
                verify_snapshot_route(invalid, 1)
        for invalid in (log.split("\n", 1)[1], log.replace("6 calls", "5 calls"),
                        log + "Incremental phase compiler replay fallback: 1 calls,", log + log):
            with self.subTest(log=invalid), self.assertRaises(ValueError):
                verify_snapshot_route(invalid)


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

    def test_since_selection_keeps_failed_compilations_and_changed_file_outcomes(self):
        changed = ("Edited.cs", 1, "x", "y")
        unchanged = ("Other.cs", 1, "x", "y")
        invalid = ("Other.cs", 2, "x", "y")
        fresh = {changed: {"outcome": "killed"}, unchanged: {"outcome": "survived"},
                 invalid: {"outcome": "buildFailed"}}
        self.assertEqual(since_projection(fresh, ["Edited.cs"]), {
            changed: fresh[changed],
            unchanged: {"outcome": "ignored", "reason": "Removed by since filter"},
            invalid: fresh[invalid],
        })

    def test_outcome_agreement_counts_every_shared_transition_and_missing_edit(self):
        stock = {1: {"outcome": "ignored"}, 2: {"outcome": "killed"}, 3: {"outcome": "survived"}}
        raw = {1: {"outcome": "buildFailed"}, 2: {"outcome": "killed"}, 4: {"outcome": "survived"}}
        self.assertEqual(outcome_agreement(stock, raw), {
            "reference_edits": 3, "candidate_edits": 3, "shared_edits": 2, "matching_outcomes": 1,
            "transitions": [
                {"stryker": "ignored", "rmut": "buildFailed", "count": 1},
                {"stryker": "killed", "rmut": "killed", "count": 1},
            ],
        })

    def test_raw_control_distinguishes_confirmed_crashes_from_infrastructure_errors(self):
        identity = ["Subject.cs", 10, "x", "y"]
        reported = {"identity": identity, "outcome": "timedOut"}
        raw = {"identity": identity, "outcome": "runnerError",
               "reason": "The active test run was aborted. Reason: Test host process crashed"}
        control = {"mutants": [reported], "raw_mutants": [raw]}
        self.assertFalse(any(raw_control_differential(control, control).values()))
        error = {**control, "raw_mutants": [{**raw, "reason": "The test runner failed to start."}]}
        self.assertEqual(len(raw_control_differential(control, error)["unfinished"]), 1)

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


class ShardedBenchmarkTests(unittest.TestCase):
    def test_only_complete_stable_pairs_get_a_verdict(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            for index in range(1, 7):
                directory = root / f"smart-enum-matched-incremental-pair-{index}"
                pair_dir = directory / f"pair-{index:02d}"
                pair_dir.mkdir(parents=True)
                environment = {
                    "scenario": "incremental", "workload": "smart-enum-matched-incremental",
                    "cgroup": "/test", "affinity": [0, 1], "spec": {"expected_edits": 1},
                    "source_sha256": "source", "tool_payload_sha256": {},
                    "dotnet_environment": {}, "stage_selected": True,
                    "experiment_flags": dict.fromkeys((
                        "RMUT_STAGE_SELECTED", "RMUT_WARM_SELECTED", "RMUT_MEMORY_EDITS",
                        "RMUT_CLASSIFICATION_AUDIT", "RMUT_TRUST_MESSAGE_EDITS",
                        "RMUT_TRUST_REJECTIONS", "RMUT_TRUST_PROBES", "RMUT_TRUST_PROJECT_BUILDS"), "1"),
                }
                (directory / "environment.json").write_text(json.dumps(environment))
                (directory / "edited-source.json").write_text('{"sha256":"edited"}')
                report = {"mutants": [{"identity": ["A.cs", 0, "x", "y"], "outcome": "killed"}]}
                report["raw_mutants"] = report["mutants"]
                pair = {
                    "reused_outcomes": {"rmut": 0, "stryker": 0},
                    "index": index, "warmup": index == 1, "equivalent": True,
                    "order": ["stryker", "rmut"] if index % 2 else ["rmut", "stryker"],
                    "differential": {}, "fresh_control_differential": {},
                    "outcome_agreement": {}, "complete_pair_elapsed_seconds": 200,
                }
                for tool, cost in (("stryker", 100), ("rmut", 40)):
                    pair[tool] = {**report, **dict.fromkeys(GATES, cost), "seed": report,
                                  "fresh": report, "selected_control_differential": {}}
                pair["rmut"]["request_costs"] = {"requests": {
                    "baseline request": {"elapsed_seconds": 20}, "batch request": {"elapsed_seconds": index}}}
                pair["rmut"].update(classifications_before_batches=[8] * 4, persistent_compilations=8,
                                    isolated_xunit_runs=8, classification_audit={"reused_projects": 11},
                                    selected_server={"shutdown_seconds": 0.1}, selected_raw_differential={})
                pair_file = pair_dir / "pair.json"
                pair_file.write_text(json.dumps(pair))
            summary = aggregate(root)
            self.assertTrue(summary["equivalent"])
            self.assertEqual(summary["measured_pairs"], 5)
            self.assertEqual(summary["performance"]["elapsed_seconds"]["verdict"], "pass")

            self.assertEqual(summary["outcomes_per_run"]["measured"],
                             {"reported": {"killed": 1}, "raw_rmut": {"killed": 1}})
            costs = summary["bottlenecks"]
            self.assertEqual(costs["by_median_seconds"], ["baseline request", "batch request"])
            self.assertEqual(costs["requests"]["batch request"]["median_seconds"], 4)
            self.assertEqual(costs["requests"]["baseline request"]["median_share"], 0.5)
            self.assertEqual(costs["worst_elapsed_gap_seconds"], 0)

            for change in ({"memory_profile": True}, {"stage_selected": False},
                           {"experiment_flags": {**environment["experiment_flags"], "RMUT_PARALLEL_DIGESTS": "1"}},
                           {"dotnet_runtime_overrides": {"DOTNET_PROCESSOR_COUNT": "4"}}):
                with self.subTest(change=change):
                    (directory / "environment.json").write_text(json.dumps({**environment, **change}))
                    self.assertIsNone(aggregate(root)["performance"])
            (directory / "environment.json").write_text(json.dumps(environment))
            for change in ({"persistent_compilations": 7}, {"isolated_xunit_runs": 7},
                           {"raw_mutants": []}, {"raw_mutants": report["mutants"] * 2},
                           {"raw_mutants": [{**report["mutants"][0], "outcome": "survived"}]},
                           {"selected_raw_differential": {"outcome_mismatches": [1]}}):
                with self.subTest(change=change):
                    pair_file.write_text(json.dumps({**pair, "rmut": {**pair["rmut"], **change}}))
                    self.assertIsNone(aggregate(root)["performance"])

            pair["rmut"]["fresh"] = {**report, "mutants": [{**report["mutants"][0], "outcome": "survived"}]}
            pair_file.write_text(json.dumps(pair))
            summary = aggregate(root)
            self.assertFalse(summary["equivalent"])
            self.assertIsNone(summary["performance"])
            self.assertIsNone(summary["outcomes_per_run"])
            self.assertIn("reported outcomes changed", summary["errors"][0])

            pair["rmut"]["fresh"] = report
            for index in range(1, 7):
                directory = root / f"smart-enum-matched-incremental-pair-{index}"
                environment["experiment_flags"].update(RMUT_TRIM_BASELINE_WARNINGS="1", RMUT_TRIM_SWITCHED_WARNINGS="1",
                                                       RMUT_SHARE_SWITCHED_CLIENT="1")
                (directory / "environment.json").write_text(json.dumps(environment))
                pair_file = directory / f"pair-{index:02d}" / "pair.json"
                pair.update(index=index, warmup=index == 1, order=["stryker", "rmut"][::1 if index % 2 else -1])
                report.update(shared_client_responses=0, trimmed_baseline_warnings=False, trimmed_switched_warnings=False)
                pair["rmut"].update(shared_client_responses=9, trimmed_baseline_warnings=True, trimmed_switched_warnings=True)
                pair_file.write_text(json.dumps(pair))
            summary = aggregate(root)
            self.assertTrue(summary["diagnostic_warning_trial"])
            self.assertTrue(summary["equivalent"], summary["errors"])
            for stage in ("seed", "fresh", "measured"):
                for field in ("trimmed_baseline_warnings", "trimmed_switched_warnings", "shared_client_responses"):
                    bad = json.loads(json.dumps(pair))
                    row = bad["rmut"] if stage == "measured" else bad["rmut"][stage]
                    row[field] = 8 if field == "shared_client_responses" else not row[field]
                    pair_file.write_text(json.dumps(bad))
                    self.assertIsNone(aggregate(root)["performance"])

            environment["experiment_flags"]["RMUT_VERIFY_WARNING_CONTROL"] = "1"
            pair["rmut"].update(changed_sources=["A.cs"], reused_outcomes=0)
            pair["standard"] = dict(pair["rmut"], trimmed_baseline_warnings=False,
                                    trimmed_switched_warnings=False, elapsed_seconds=50)
            for index in range(1, 7):
                directory = root / f"smart-enum-matched-incremental-pair-{index}"
                (directory / "environment.json").write_text(json.dumps(environment))
                pair_file = directory / f"pair-{index:02d}" / "pair.json"
                pair.update(index=index, warmup=index == 1, order=["stryker", "rmut"][::1 if index % 2 else -1])
                pair_file.write_text(json.dumps(pair))
            summary = aggregate(root)
            self.assertTrue(summary["equivalent"], summary["errors"])
            ratios = summary["filtered_over_standard_by_pair"]
            self.assertNotIn("1", ratios)
            self.assertEqual(ratios["6"]["elapsed_seconds"], 0.8)
            for stage in ("seed", "fresh", "measured"):
                for field in ("raw_mutants", "mutants", "trimmed_baseline_warnings", "trimmed_switched_warnings"):
                    bad = json.loads(json.dumps(pair))
                    row = bad["standard"] if stage == "measured" else bad["standard"][stage]
                    if field.endswith("mutants"):
                        row[field][0]["outcome"] = "survived"
                    else:
                        row[field] = True
                    pair_file.write_text(json.dumps(bad))
                    self.assertIsNone(aggregate(root)["performance"])
            del pair["standard"]
            pair_file.write_text(json.dumps(pair))
            self.assertIsNone(aggregate(root)["performance"])
            pair_file.unlink()
            self.assertIsNone(aggregate(root)["performance"])


if __name__ == "__main__":
    unittest.main()
