#!/usr/bin/env python3
"""Compare installed tools on pinned SmartEnum without a performance gate."""
import argparse
from collections import Counter
import json
import os
from pathlib import Path
import re
import shutil
import statistics
import subprocess
from types import SimpleNamespace

from profile_switched import trace
from reports import differential, rmut_records, stryker_records
from run import ENV, ROOT, execute, extract_source, source_hash, tool_command, write_json


def observed_mutant_outcome(tool, record):
    outcome = record["outcome"]
    if outcome == "runnerError":
        # A recursive SmartEnum mutant aborts VSTest with a stack overflow.
        # Preserve that raw result and reject unrelated runner errors.
        return "Test host process crashed : Stack overflow." in (record["reason"] or "")
    if outcome == "timedOut":
        return tool == "stryker" or record["reason"] == "Tests timed out."
    return outcome in {"killed", "survived", "buildFailed", "ignored", "noCoverage"}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("checkout", "rmut", "stryker", "output"):
        parser.add_argument(f"--{name}", type=lambda value: Path(value).resolve(), required=True)
    args = parser.parse_args()
    manifest = ROOT / "benchmarks/workloads.json"
    workloads = json.loads(manifest.read_text())
    smart = {**workloads["smart-enum"], "rmut_args": ["--discovery", "stryker"]}
    optimized = workloads["switched-compiler-replay"]["rmut_args"].copy()
    optimized[optimized.index("--switched-test-assembly") + 1] = (
        "bin/Debug/net10.0/SmartEnum.UnitTests.dll"
    )
    assert not smart.get("shared_operators") and not smart.get("additional_ignored_mutators")
    args.output.mkdir()
    frozen = args.output / "input"
    extract_source(smart, frozen, args.checkout, manifest)
    expected_hash = source_hash(frozen)
    phases = {name: args.output / f"{name}-phases" for name in ("optimized", "fresh")}
    for directory in phases.values():
        directory.mkdir()

    # Read every report only after all execution completes.
    runs = {}
    for name, tool, options in (
        ("optimized", "rmut", {**smart, "rmut_args": [*smart["rmut_args"], *optimized, "--fresh-build", "incremental-private-server"]}),
        ("fresh", "rmut", smart),
        ("rmut-default", "rmut", {**smart, "rmut_args": []}),
        ("stryker-diagnostic", "stryker", smart),
        ("stryker-default", "stryker", smart),
    ):
        print(f"Running {name}", flush=True)
        directory = args.output / name
        workspace = directory / "source"
        shutil.copytree(frozen, workspace, symlinks=True)
        command, cwd, report = tool_command(tool, args, options, workspace, directory)
        config = None
        if tool == "stryker":
            report = directory / "reports" / "mutation-report.json"
            config_file = directory / "stryker-config.json"
            if name == "stryker-default":
                # Only change reporter output. Project auto-selection and execution stay at defaults.
                write_json(config_file, {"stryker-config": {"reporters": ["progress", "html", "json"]}})
                command.remove("--skip-version-check")
            config = json.loads(config_file.read_text())["stryker-config"]
            if "ignore-mutations" in config:
                raise ValueError("Unexpected Stryker operator exclusions")
        previous_environment = ENV.copy()
        try:
            if name.endswith("-default"):
                ENV.clear()
                ENV.update(os.environ)
            if name in phases:
                ENV.update(DOTNET_HOST_PATH=str(ROOT / "benchmarks/profile_switched.py"),
                           RMUT_PROFILE_DOTNET=shutil.which("dotnet"), RMUT_PROFILE_OUTPUT=str(phases[name]))
                with (directory / "tool.log").open("w") as log:
                    status = {"exit_code": trace(
                        command, phases[name], timeout=7200, sample_interval=1, check=False,
                        cwd=cwd, env=ENV, stdout=log, stderr=subprocess.STDOUT,
                    )}
            else:
                status = execute(command, cwd, directory / "tool.log", timeout=7200)
        except subprocess.TimeoutExpired:
            status = {"execution_error": "Run timed out after 7200 seconds"}
        finally:
            ENV.clear()
            ENV.update(previous_environment)
        runs[name] = SimpleNamespace(tool=tool, workspace=workspace, report=report, config=config,
                                     command=command, status=status)

    summary = {
        "revision": smart["revision"],
        "patched_input_sha256": expected_hash,
        "rmut_defaults": {"discovery": "binary", "execution": "fresh", "block-probes": "off", "fresh-build": "clean",
                          "switched-workers": 1, "switched-compiler": "standalone",
                          "switched-baseline-build": "default"},
        "stryker_5_1_0_defaults": {
            "coverage-analysis": "perTest", "disable-mix-mutants": False, "disable-bail": False,
            "concurrency": "max(1, floor(.NET processor count / 2))",
            "test-runner": "vstest", "reporters": ["progress", "html"],
            "break-on-initial-test-failure": False, "verbosity": "info",
            "configuration": None, "target-framework": None, "project": None,
        },
        "diagnostic_environment_overrides": {
            key: ENV[key] for key in ("DOTNET_CLI_USE_MSBUILD_SERVER", "MSBUILDDISABLENODEREUSE",
                                      "UseSharedCompilation", "DOTNET_CLI_TELEMETRY_OPTOUT")
        },
        "host_overrides": {
            key: os.environ[key] for key in ("VSTestConsolePath", "DOTNET_GCRegionRange",
                                        "DOTNET_gcServer", "DOTNET_ROOT", "DOTNET_ROOT_ARM64")
            if key in os.environ
        },
        "runs": {},
    }
    records = {}
    for name, run in runs.items():
        # Re-hash only the pinned input files. Stryker can create build outputs in its input tree.
        input_files = (path.relative_to(frozen) for path in frozen.rglob("*") if path.is_file())
        source_unchanged = all((run.workspace / path).is_file()
                               and (run.workspace / path).read_bytes() == (frozen / path).read_bytes()
                               for path in input_files)
        row = summary["runs"][name] = {**run.status, "command": run.command, "config": run.config,
                                       "source_unchanged": source_unchanged}
        try:
            data = json.loads(run.report.read_text())
            records[name] = (rmut_records(data, run.workspace) if run.tool == "rmut" else
                             stryker_records(data, run.workspace, smart["project"]))
            row["edits"] = len(records[name])
            row["outcomes"] = Counter(record["outcome"] for record in records[name].values())
            expected_exit = int(run.tool == "rmut" and
                                any(outcome not in {"killed", "survived"} for outcome in row["outcomes"]))
            row["infrastructure_or_unfinished"] = sum(
                not observed_mutant_outcome(run.tool, record) for record in records[name].values()
            )
            row["complete"] = (bool(records[name]) and not row["infrastructure_or_unfinished"]
                               and row.get("exit_code") == expected_exit)
        except (OSError, ValueError, KeyError) as error:
            row["report_error"] = str(error)

    reuse_compiler_server = Counter()
    accepted_server_builds = 0
    if "optimized" in records:
        log = (args.output / "optimized/tool.log").read_text()
        switched = re.findall(r"^Switched execution ([0-9A-F]{64})$", log, re.M)
        fallback = re.findall(r"^Fresh fallback ([0-9A-F]{64}): (.+)$", log, re.M)
        mutants = json.loads(runs["optimized"].report.read_text())["mutants"]
        ids = [mutant["id"] for mutant in mutants]
        switched_ids = set(switched)
        children = phases["optimized"] / "children.jsonl"
        phase_counts = Counter()
        reuse_paths = re.findall(r"^Fresh incremental build used: (.+)$", log, re.M)
        reuse_workdirs = set(reuse_paths)
        reuse_compiler_calls = Counter()
        reuse_build_traces = []
        snapshot_builds_without_restore = 0
        reuse_build_seconds = []
        clean_build_seconds = []
        clean_compiler_calls = Counter()
        phase_child_seconds = Counter()
        if children.exists():
            for line in children.read_text().splitlines():
                child = json.loads(line)
                arguments = child["arguments"]
                phase = child["verb"]
                if phase == "exec":
                    phase += f" {Path(arguments[1]).name}"
                if any(argument.startswith(("--environment:", "RMUT_MUTANT_")) for argument in arguments):
                    phase += " selected mutant"
                elif "-warnaserror:CS0436" in arguments:
                    phase += " switched preparation or block probe"
                if phase == "build" and child["cwd"] in reuse_workdirs:
                    reuse_build_traces.append(child)
                    snapshot_builds_without_restore += "--no-restore" in arguments
                    reuse_compiler_server.update(child.get("compiler_server") or {})
                if phase == "build" and child["cwd"] in reuse_workdirs and child["exit_code"] == 0:
                    calls = child.get("compiler_calls")
                    reuse_compiler_calls[str(calls) if calls is not None else "unreported"] += 1
                    if calls == 1:
                        reuse_build_seconds.append(child["finished"] - child["started"])
                phase_counts[phase] += 1
                phase_child_seconds[phase] += child["finished"] - child["started"]
        # The first build seeds the snapshot. The serial IPC loop reports
        # each attempted mutant after its SDK build and test finish.
        reuse_results = re.findall(
            r"^Fresh incremental (?:build|test) (used:|retried clean:|rejected by the compiler\.)", log, re.M)
        if len(reuse_build_traces) == len(reuse_results) + 1:
            accepted_server_builds = sum(
                result == "used:" and (build.get("compiler_server") or {}).get("processed", 0) > 0
                for build, result in zip(reuse_build_traces[1:], reuse_results)
            )

        fresh_children = phases["fresh"] / "children.jsonl"
        if fresh_children.exists():
            for line in fresh_children.read_text().splitlines():
                child = json.loads(line)
                if child["verb"] == "build" and child["exit_code"] == 0 and "-warnaserror:CS0436" not in child["arguments"]:
                    calls = child.get("compiler_calls")
                    clean_compiler_calls[str(calls) if calls is not None else "unreported"] += 1
                    if calls == 2:
                        clean_build_seconds.append(child["finished"] - child["started"])

        memory_file = phases["optimized"] / "memory.jsonl"
        with memory_file.open() as stream:
            peak_sampled_tree_pss_kib = max((json.loads(line)["pss_kib"] for line in stream), default=None)
        summary["execution"] = {
            "switched": len(switched), "fresh_fallback": len(fallback),
            "switched_comparison_operators": sum(
                mutant["id"] in switched_ids and mutant["original"] in {"<", "<=", ">", ">="}
                and ".CompareTo(" in (frozen / mutant["path"]).read_text(encoding="utf-8-sig").splitlines()[mutant["line"] - 1]
                for mutant in mutants
            ),
            "switched_block_removals": sum(
                mutant["id"] in switched_ids and mutant["replacement"] == "{}"
                and mutant["original"].startswith("{") for mutant in mutants
            ),
            "switched_statement_removals": sum(
                mutant["id"] in switched_ids and mutant["replacement"] == ";" for mutant in mutants
            ),
            "switched_null_conditions": sum(
                mutant["id"] in switched_ids
                and re.fullmatch(r"\S+\s+is\s+(?:not\s+)?null", mutant["original"]) is not None
                for mutant in mutants
            ),
            "fresh_incremental_accepted": len(reuse_paths),
            "fresh_snapshot_roslyn": reuse_compiler_server,
            "accepted_snapshot_builds_using_roslyn_server": accepted_server_builds,
            "fresh_incremental_retry_reasons": Counter(
                line for line in log.splitlines() if line.startswith("Fresh incremental ") and "retried clean:" in line
            ),
            "successful_snapshot_builds_by_csc_calls_including_seed": reuse_compiler_calls,
            "successful_clean_builds_by_csc_calls_including_baseline": clean_compiler_calls,
            "diagnostic_child_build_medians_seconds": {
                name: round(statistics.median(values), 3) if values else None
                for name, values in (("snapshot_one_csc", reuse_build_seconds), ("clean_two_csc", clean_build_seconds))
            },
            "fallback_reasons": Counter(reason for _, reason in fallback),
            "route_ids_match_report": Counter(ids) == Counter(switched + [id for id, _ in fallback]),
            "compiler_replay": "Incremental compiler replay ready." in log.splitlines(),
            "replay_rejection": next((line for line in log.splitlines() if line.startswith("Compiler replay skipped.")), None),
            "switched_unavailable": next((line for line in log.splitlines()
                                          if line.startswith("Switched preparation skipped or rejected:")), None),
            "captured_source_discovery": "Production sources read from the original build." in log.splitlines(),
            "captured_source_discovery_rejection": next((line for line in log.splitlines()
                                                        if line.startswith("Captured source discovery skipped.")), None),
            "block_probe_builds": sum(line.startswith("Block probe ") for line in log.splitlines()),
            "fresh_snapshot_builds_without_restore": snapshot_builds_without_restore,
            "fresh_snapshot_compiler_rejections": log.splitlines().count(
                "Fresh incremental build rejected by the compiler."),
            "phase_invocations": phase_counts,
            "phase_child_seconds_sum_includes_overlap": {
                phase: round(seconds, 3) for phase, seconds in phase_child_seconds.items()
            },
            "peak_sampled_process_tree_pss_kib": peak_sampled_tree_pss_kib,
        }
    comparisons = [
        ("fresh", "optimized"), ("stryker-diagnostic", "optimized"),
        ("stryker-default", "rmut-default"), ("stryker-diagnostic", "stryker-default"),
    ]
    for reference, candidate in comparisons:
        if reference in records and candidate in records:
            delta = differential(records[reference], records[candidate])
            summary[f"{reference}_vs_{candidate}"] = {
                "reference_only": delta["stryker_only"],
                "candidate_only": delta["rmut_only"],
                "outcome_mismatches": [
                    {"identity": row["identity"], "reference": row["stryker"], "candidate": row["rmut"]}
                    for row in delta["outcome_mismatches"]
                ],
                "unfinished": len(delta["unfinished"]),
            }
    write_json(args.output / "summary.json", summary)
    for name, row in summary["runs"].items():
        print(name, {key: row[key] for key in ("complete", "edits", "outcomes", "report_error", "execution_error")
                     if key in row}, flush=True)

    fresh = records.get("fresh", {})
    optimized_records = records.get("optimized", {})
    if (len(fresh) != 396 or fresh.keys() != optimized_records.keys()
            or any(row["outcome"] != optimized_records[key]["outcome"] for key, row in fresh.items())
            or not summary.get("execution", {}).get("route_ids_match_report")
            or not summary.get("execution", {}).get("switched_null_conditions")
            or not summary.get("execution", {}).get("switched_statement_removals")
            or summary.get("execution", {}).get("switched_block_removals") != 44
            or summary.get("execution", {}).get("switched_comparison_operators") != 16
            or summary.get("execution", {}).get("block_probe_builds") != 0
            or not summary.get("execution", {}).get("fresh_incremental_accepted")
            or not 0 < reuse_compiler_server["start_attempts"] < accepted_server_builds
            or not summary.get("execution", {}).get("successful_snapshot_builds_by_csc_calls_including_seed", {}).get("1")
            or not summary.get("execution", {}).get("successful_clean_builds_by_csc_calls_including_baseline", {}).get("2")
            or any(not row["source_unchanged"] or not row.get("complete") for row in summary["runs"].values())):
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
