#!/usr/bin/env python3
"""Run Stryker.NET 5.1.0 and Rmut on frozen inputs with per-run cgroup accounting."""

import argparse
from collections import Counter
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import signal
import statistics
import subprocess
import sys
import time
import uuid

from reports import audit_stryker_scope, differential, rmut_records, stryker_records


ROOT = Path(__file__).resolve().parents[1]
STRYKER_VERSION = "5.1.0"
TOOLS = ("stryker", "rmut")
GATES = {"elapsed_seconds": 0.50, "peak_memory_bytes": 0.80, "cpu_seconds": 0.80}
IGNORED_MUTATORS = [
    "statement", "block", "boolean", "assignment", "initializer", "unary",
    "update", "checked", "linq", "string", "stringmethod", "bitwise", "regex",
    "math", "nullcoalescing", "conditional", "collectionexpression",
]
ENV = {
    **os.environ,
    "DOTNET_CLI_USE_MSBUILD_SERVER": "0",
    "MSBUILDDISABLENODEREUSE": "1",
    "UseSharedCompilation": "false",
    "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
}


def write_json(path, data):
    path.write_text(json.dumps(data, indent=2) + "\n")


def counters(group, file):
    return dict(line.split() for line in (group / file).read_text().splitlines())


class Cgroup:
    def __init__(self, parent):
        self.path = parent / f"rmut-{uuid.uuid4().hex}"
        self.path.mkdir()

    def __enter__(self):
        try:
            for file in ("cgroup.procs", "cgroup.events", "cgroup.kill", "cpu.stat", "memory.peak"):
                if not (self.path / file).is_file():
                    raise ValueError(f"Required cgroup v2 file unavailable: {file}")
        except (OSError, ValueError):
            self.path.rmdir()
            raise
        return self

    def __exit__(self, *_):
        if self.populated():
            (self.path / "cgroup.kill").write_text("1")
            deadline = time.monotonic() + 10
            while self.populated() and time.monotonic() < deadline:
                time.sleep(0.01)
        self.path.rmdir()

    def populated(self):
        return counters(self.path, "cgroup.events")["populated"] == "1"

    def measure(self, elapsed):
        usage = counters(self.path, "cpu.stat")
        cpu = (int(usage["user_usec"]) + int(usage["system_usec"])) / 1_000_000
        return {
            "elapsed_seconds": elapsed,
            "peak_memory_bytes": int((self.path / "memory.peak").read_text()),
            "cpu_seconds": cpu,
            "average_cpu_percent": 100 * cpu / elapsed,
        }


def sample_memory(group, stream):
    started = time.time()
    current = int((group.path / "memory.current").read_text())
    peak = int((group.path / "memory.peak").read_text())
    charge = counters(group.path, "memory.stat")
    processes = []
    for pid in (group.path / "cgroup.procs").read_text().split():
        proc = Path("/proc") / pid
        try:
            command = (proc / "cmdline").read_bytes().decode(errors="replace").rstrip("\0").split("\0")
            pss = next((int(line.split()[1]) for line in (proc / "smaps_rollup").read_text().splitlines()
                        if line.startswith("Pss:")), None)
        except (FileNotFoundError, ProcessLookupError, PermissionError):
            continue
        processes.append({"pid": int(pid), "command": command, "pss_kib": pss})
    print(json.dumps({"time": started, "sample_finished": time.time(),
                      "memory_current_bytes": current, "memory_peak_bytes": peak,
                      "charge": {key: int(charge[key]) for key in ("anon", "file", "kernel", "shmem")},
                      "processes": processes}), file=stream)


def process_launcher(command, group=None):
    # The shell must present the same build environment for seeds, fresh
    # controls, and measured samples. Shells can normalize PWD on startup.
    return [
        "/bin/sh", "-c",
        'if [ -n "$1" ]; then printf "%s" "$$" > "$1/cgroup.procs" || exit 125; fi; shift; exec "$@"',
        "attach-cgroup", "" if group is None else str(group), *command,
    ]


def execute(command, cwd, log, timeout, parent=None, *, profile=False):
    if parent is None:
        with log.open("w") as stream:
            with subprocess.Popen(process_launcher(command), cwd=cwd, env=ENV, stdout=stream,
                                  stderr=subprocess.STDOUT, start_new_session=True) as process:
                try:
                    return {"exit_code": process.wait(timeout=timeout)}
                except (subprocess.TimeoutExpired, KeyboardInterrupt):
                    os.killpg(process.pid, signal.SIGKILL)
                    raise
    with Cgroup(parent) as group, log.open("w") as stream:
        # Join before exec so all child work, including startup, inherits the cgroup.
        launcher = process_launcher(command, group.path)
        start = time.monotonic()
        deadline = start + timeout
        with subprocess.Popen(launcher, cwd=cwd, env=ENV, stdout=stream,
                              stderr=subprocess.STDOUT) as process:
            try:
                if profile:
                    with log.with_name("memory.jsonl").open("w") as memory:
                        while process.poll() is None:
                            sample_memory(group, memory)
                            try:
                                process.wait(timeout=min(0.05, max(0, deadline - time.monotonic())))
                            except subprocess.TimeoutExpired:
                                if time.monotonic() >= deadline:
                                    raise
                    code = process.returncode
                else:
                    code = process.wait(timeout=timeout)
                while group.populated():
                    if time.monotonic() >= deadline:
                        raise TimeoutError("Process tree stayed alive past timeout")
                    time.sleep(0.01)
            except (subprocess.TimeoutExpired, TimeoutError, KeyboardInterrupt):
                (group.path / "cgroup.kill").write_text("1")
                process.kill()
                raise
        return {"exit_code": code, **group.measure(time.monotonic() - start)}


def preflight(parent, output):
    probe = execute(["/bin/true"], output, output / "cgroup-probe.log", 10, parent)
    if probe["exit_code"] or not probe["peak_memory_bytes"]:
        raise ValueError(f"Cgroup probe failed, see {output / 'cgroup-probe.log'}")


def extract_source(spec, workspace, checkout, manifest=None):
    if "source" in spec:
        shutil.copytree(ROOT / spec["source"], workspace, symlinks=True, ignore=shutil.ignore_patterns(
            "bin", "obj", "TestResults", "StrykerOutput", ".git",
        ))
    else:
        workspace.mkdir()
        source = checkout.resolve(strict=True)
        with subprocess.Popen(["git", "-C", source, "archive", spec["revision"]],
                              stdout=subprocess.PIPE) as archive:
            subprocess.run(["tar", "-x", "-C", workspace], stdin=archive.stdout, check=True)
            archive.stdout.close()
            if archive.wait():
                raise ValueError(f"Unable to extract pinned revision {spec['revision']}")


    if "source_patch" in spec:
        patch = manifest.resolve().parent / spec["source_patch"]
        subprocess.run(["git", "apply", str(patch)], cwd=workspace, check=True)
    if "cache_inputs" in spec:
        write_json(workspace / "cache-inputs.json", spec["cache_inputs"])

def verify_coverage_queue(log, selected, uncovered):
    windows = re.findall(r"^(Filtered|Full) test window: ([0-9A-F]{64}), (\d+), (\d+), (\d+)\.$",
                         "\n".join(log), re.M)
    filtered = {mid for scope, mid, *_ in windows if scope == "Filtered"}
    full = [(mid, int(start), int(end)) for scope, mid, start, end, _ in windows if scope == "Full"]
    frequencies = {int(row[-1]) for row in windows}
    if (len(windows) != 19 or len(filtered) != 18 or filtered != {mid for _, _, mid in selected}
            or len(full) != 1 or full[0][0] != uncovered or uncovered in filtered
            or len(frequencies) != 1 or 0 in frequencies
            or any(int(end) <= int(start) for _, _, start, end, _ in windows)
            or [line for line in log if line.startswith("Coverage queue:")] != ["Coverage queue: 19."]):
        raise ValueError("Expected 18 filtered runs and one verified full-suite run in the same queue")
    _, begin, finish = full[0]
    overlap = sum(max(0, min(finish, int(end)) - max(begin, int(start)))
                  for scope, _, start, end, _ in windows if scope == "Filtered")
    active = peak = 0
    for _, delta in sorted((int(tick), delta) for _, _, start, end, _ in windows
                           for tick, delta in ((start, 1), (end, -1))):
        active += delta
        peak = max(active, peak)
    if peak != 2 or not overlap:
        raise ValueError("Expected full-suite and filtered execution to overlap within two workers")
    return {"launches": len(windows), "peak": peak, "seconds": overlap / frequencies.pop()}


def verify_xunit_host(log, selected, uncovered=None):
    if uncovered is not None:
        full = [line for line in log if line.startswith("xUnit verification matched ")]
        if (full != [f"xUnit verification matched 927 tests for {uncovered}."]
                or any(line.startswith("Retrying full xUnit verification") for line in log)):
            raise ValueError("Expected one full xUnit verification without fallback")
    launches = re.findall(r"^xUnit filtered mutant matched 15 tests for ([a-fA-F0-9]{64})\.$",
                          "\n".join(log), re.M)
    if (log.count("xUnit control matched 15 filtered tests.") != 1
            or log.count("Direct assembly test launched.") != 1
            or len(launches) != 18 or len(set(launches)) != 18
            or sorted(launches) != sorted(mutant for _, _, mutant in selected)
            or any(line.startswith("xUnit result unavailable.") for line in log)):
        raise ValueError("Expected the xUnit control and all 18 filtered mutant witnesses")
    return len(launches)


PGO_KEYS = ("DOTNET_TieredPGO", "COMPlus_TieredPGO")
HEAP_LIMIT_KEYS = tuple(
    f"{prefix}GCHeapHardLimit{heap}{suffix}"
    for prefix in ("DOTNET_", "COMPlus_")
    for heap in ("", "SOH", "LOH", "POH")
    for suffix in ("", "Percent")
)


def verify_nunit_workspaces(log, switched_ids):
    prefix = "Prepared NUnit workspace consumed "
    prepared = [line.removeprefix(prefix) for line in log if line.startswith(prefix)]
    if not prepared or sorted(prepared) != sorted(switched_ids):
        raise ValueError("Expected one prepared workspace per switched NUnit mutant")
    return len(prepared)


def verify_nunit_compiler(log, environment):
    pgo = "Private NUnit baseline build dynamic PGO disabled."
    expected = 0 if any(key in environment for key in PGO_KEYS) else 1
    if log.count(pgo) != expected or log.count("Private NUnit rebuild dynamic PGO disabled.") != expected:
        raise ValueError("Unexpected private NUnit build PGO settings")
    rebuild = [line for line in log if line.startswith("Private NUnit rebuild heap limit:")]
    expected_limits = [] if any(key in environment for key in HEAP_LIMIT_KEYS) else [
        "Private NUnit rebuild heap limit: 64 MiB per process."]
    if rebuild != expected_limits:
        raise ValueError("Unexpected private NUnit rebuild heap limit")
    markers = [line for line in log if line.startswith((
        "Private NUnit baseline build heap limit:", "NUnit baseline compiler pipe:",
        "NUnit switched compiler pipe:", "NUnit compiler stopped", "Restored original NUnit build", "Private compiler cleanup failed:",
        "Baseline: ", "NUnit framework control matched ", "MSBuild private baseline compiler stopped"))]
    if not any(key in environment for key in HEAP_LIMIT_KEYS):
        if not markers or markers.pop(0) != "Private NUnit baseline build heap limit: 128 MiB per process.":
            raise ValueError("Expected the default NUnit compiler heap limit")
    if len(markers) != 6:
        raise ValueError("Expected one private NUnit compiler lifecycle")
    pipe = re.fullmatch(r"NUnit baseline compiler pipe: (rmut-[0-9a-f]{32})", markers[0])
    if (not pipe or markers[1] != f"NUnit switched compiler pipe: {pipe[1]}"
            or markers[2] != "NUnit compiler stopped before switched control."
            or markers[3] != "Restored original NUnit build before baseline tests."
            or markers[4] != "Baseline: Passed"
            or not markers[5].startswith("NUnit framework control matched ")):
        raise ValueError("Expected a limited baseline and matching pipes stopped before NUnit control")
    return pipe[1]


def verify_attributed_compiler(log, environment, *, after_build=False):
    markers = [line for line in log if line.startswith((
        "Attributed baseline compiler pipe:", "Attributed switched compiler pipe:",
        "Attributed compiler stopped", "Private compiler cleanup failed:", "Baseline: ",
        "Switched build: ", "Coverage test phase: coverage control,",
        "Restored original attributed build", "Original baseline test:"))]
    if after_build:
        if (len(markers) != 8 or markers[3] != "Attributed compiler stopped before switched control."
                or markers[4] != "Restored original attributed build before baseline tests."
                or not markers[5].startswith("Original baseline test: ") or markers[6] != "Baseline: Passed"):
            raise ValueError("Expected the restored original baseline after compiler shutdown")
        markers = [markers[0], markers[6], markers[1], markers[2], markers[3], markers[7]]
    if len(markers) != 6:
        raise ValueError("Expected one private compiler across both attributed builds")
    limits = [line for line in log if line.startswith("Private attributed build heap limit:")]
    expected = 0 if any(key in environment for key in HEAP_LIMIT_KEYS) else 2
    if limits != ["Private attributed build heap limit: 160 MiB per process."] * expected:
        raise ValueError("Unexpected attributed compiler heap limits")
    pipe = re.fullmatch(r"Attributed baseline compiler pipe: (rmut-[0-9a-f]{32})", markers[0])
    if (not pipe or markers[1] != "Baseline: Passed"
            or markers[2] != f"Attributed switched compiler pipe: {pipe[1]}"
            or not markers[3].startswith("Switched build: ")
            or markers[4] != "Attributed compiler stopped before switched control."
            or not markers[5].startswith("Coverage test phase: coverage control,")):
        raise ValueError("Expected matching compiler pipes and shutdown before the switched control")


def verify_attributed_build(log, expected_tests):
    matches = [line for line in log if line.startswith("Reused attributed build matched ")]
    if (matches != [f"Reused attributed build matched {expected_tests} original project tests."]
            or log.count("MSBuild limited to one build node.") != 2
            or sum(line.startswith("Switched build: ") for line in log) != 1):
        raise ValueError("Expected one attributed rebuild with the original test inventory")


def verify_clean_discovery(log, scenario, *, captured=False, inventory=False):
    if inventory and (not captured or log.count(
            "Switched NUnit control verified against the original project inventory.") != 1):
        raise ValueError("Expected the switched NUnit suite to match the original project inventory")
    if (scenario != "clean"
            or log.count("Resolved clean test target alongside production discovery.") != int(not captured)
            or log.count("Captured clean project sources and targets during baseline compilation.") != int(captured)
            or log.count("Reused evaluated test target for switched project.") != 1):
        raise ValueError("Expected one clean project discovery and reuse of the evaluated test target")


def verify_edited_discovery(log, restored):
    if log.count("Reused edited baseline discovery and test attribution.") != int(restored):
        raise ValueError("Expected discovery reuse only for the validated edited baseline")


def attributed_overlap_seconds(log):
    matches = [float(match[1]) for line in log
               if (match := re.fullmatch(r"Outcome cache project preparation overlap: ([0-9.]+) s", line))]
    if len(matches) != 1 or matches[0] <= 0:
        raise ValueError("Expected cache hashing during the attributed build")
    return matches[0]


def project_overlap_seconds(log, hits):
    matches = [float(match[1]) for line in log
               if (match := re.fullmatch(r"Outcome cache project preparation overlap: ([0-9.]+) s", line))]
    if hits or len(matches) != 1 or matches[0] <= 0:
        raise ValueError("Expected project preparation to overlap validation on a cache miss")
    if log.count("Reused evaluated test target for switched project.") != 1:
        raise ValueError("Expected one reused evaluated project target")
    return matches[0]


def tool_command(tool, args, spec, workspace, directory, *, seed=False, fresh=False):
    run_dir = directory if fresh else workspace.parent
    if tool == "rmut":
        report = directory / "rmut.json"
        command = [str(args.rmut), "run", "--project", spec["project"],
                   "--test-project", spec["test_project"], "--json", str(report)]
        options = spec.get("rmut_seed_args" if seed else "rmut_args", [])
        if spec.get("test_changes") and not fresh:
            options = [*options, "--since-filter", "test-changes"]
        if fresh:
            pairs = zip(options[::2], options[1::2], strict=True)
            excluded = {"--outcome-cache", "--cache-inputs", "--cache-attribution", "--cache-validation"}
            if spec.get("verify_outcome_reuse") or "mutation_file" in spec:
                excluded.update(("--execution", "--switched-test-assembly", "--switched-compiler", "--switched-restore", "--switched-replay-process", "--switched-workers", "--switched-tests-isolated", "--switched-baseline", "--coverage", "--switched-project-build", "--switched-project-compiler", "--project-build-artifacts", "--switched-assembly-launch"))
            options = [arg for key, value in pairs if key not in excluded for arg in (key, value)]
        command.extend(
            arg.replace("{workspace}", str(workspace)).replace("{run_dir}", str(run_dir))
            for arg in options
        )
        return command, workspace, report

    config = {
        "project": Path(spec["project"]).name,
        "reporters": ["json"],
        "configuration": "Debug",
        "concurrency": 1,
        "coverage-analysis": "off",
        "disable-mix-mutants": True,
        "disable-bail": True,
        "break-on-initial-test-failure": True,
        "test-runner": "vstest",
    }
    if spec.get("shared_operators"):
        config["ignore-mutations"] = [*IGNORED_MUTATORS, *spec.get("additional_ignored_mutators", [])]
    if getattr(args, "stryker_defaults", False):
        for key in ("coverage-analysis", "disable-mix-mutants", "disable-bail"):
            del config[key]
    config.update(spec.get("stryker_seed_config" if seed else "stryker_config", {}))
    if fresh:
        config.pop("since", None)
        config.pop("baseline", None)
    config_file = directory / "stryker-config.json"
    write_json(config_file, {"stryker-config": config})
    return (
        [str(args.stryker), "--config-file", str(config_file), "--skip-version-check", "--output", str(run_dir)],
        (workspace / spec["test_project"]).parent,
        None,
    )


def verified_test_changes(data):
    # Compare the public report as emitted. Validate coverage and block witnesses
    # separately against the unfiltered evidence from the exact same execution.
    filtered = [m for m in data["mutants"] if "rawOutcome" in m or "rawDetails" in m]
    if len(filtered) != 1:
        raise ValueError("Expected one raw outcome for the test-only edit")
    row = filtered[0]
    if (row["outcome"] != "ignored" or row.get("details") != "Removed by since filter"
            or row.get("rawOutcome") != "noCoverage"
            or row.get("rawDetails") != "Full suite passed without reaching the selected edit."):
        raise ValueError("Invalid test-only coverage evidence")
    raw = dict(row, outcome=row["rawOutcome"], details=row["rawDetails"])
    return dict(data, mutants=[raw if m is row else m for m in data["mutants"]])


def verify_block_witnesses(mutants):
    executed = {m["id"] for m in mutants if m["outcome"] in {"killed", "survived", "noCoverage"}}
    for mutant in mutants:
        if mutant["outcome"] == "ignored":
            prefix, separator, witness = (mutant.get("details") or "").partition(": ")
            if prefix != "Enclosed executable mutant" or not separator or witness not in executed:
                raise ValueError("An ignored block has no executable witness")


def verify_uncovered(log, mutants, hits, expected_tests):
    ids = [m["id"] for m in mutants if m["outcome"] == "noCoverage"]
    evidence = [line for line in log if line.startswith("Verified uncovered ")]
    if len(ids) != 1:
        raise ValueError("Expected exactly one uncovered edit")
    expected = [] if ids[0] in hits else [f"Verified uncovered {ids[0]} with {expected_tests} passing tests."]
    if evidence != expected:
        raise ValueError("Missing or inconsistent full-suite coverage evidence")
    return ids[0]


def verify_uncovered_against_fresh(diff):
    # Fresh builds have no probes. Preserve the raw difference and require the
    # identical source edit to pass all tests in its independent fresh build.
    mismatches = diff["outcome_mismatches"]
    if (diff["stryker_only"] or diff["rmut_only"] or diff["unfinished"] or len(mismatches) != 1
            or mismatches[0]["stryker"]["outcome"] != "survived"
            or mismatches[0]["rmut"]["outcome"] != "noCoverage"):
        raise ValueError("Expected only the verified uncovered edit to survive fresh execution")


def require_validator_inventory(tool, records, spec, *, allow_no_coverage, allow_since_skip=False, fresh=False):
    counts = Counter(row["outcome"] for row in records.values())
    verified = tool == "rmut" and not fresh and spec.get("require_attributed_build_tests")
    if not verified and counts == {"killed": 18, "survived": 1, "ignored": 3}:
        return
    if verified or (tool == "stryker" and allow_no_coverage):
        survivor = (spec["mutation_file"], 1848, "\r\n\t\t_regexFunc = x => CreateRegex(expression(x), options);\r\n\t", "")
        outcome = records.get(survivor, {})
        if counts == {"killed": 18, "noCoverage": 1, "ignored": 3} and outcome.get("outcome") == "noCoverage":
            return
        if allow_since_skip and counts == {"killed": 18, "ignored": 4} and outcome == {
            "outcome": "ignored", "reason": "Removed by since filter",
        }:
            return
    raise ValueError(f"{tool} did not match the verified 22-edit validator inventory: {dict(counts)}")


def run_tool(tool, args, spec, run_dir):
    workspace = run_dir / "source"
    run_dir.mkdir()
    result = {}
    records = {}
    try:
        shutil.copytree(args.output / "input", workspace, symlinks=True)
        if args.scenario == "incremental":
            subprocess.run(["git", "init", "-q", "-b", "benchmark-base"], cwd=workspace,
                           check=True)
            commit = ["git", "-c", "user.name=Benchmark", "-c", "user.email=benchmark@example.invalid",
                      "-c", "commit.gpgsign=false", "commit", "-q"]
            disk_baseline = tool == "stryker" and spec.get("verify_outcome_reuse")
            if disk_baseline:
                # Stryker 5.1.0 also enables Git filtering with Disk baseline and defaults to master.
                # Seed against an empty parent so every frozen source file is eligible.
                subprocess.run([*commit, "--allow-empty", "-m", "Empty benchmark base"], cwd=workspace, check=True)
                subprocess.run(["git", "branch", "master"], cwd=workspace, check=True)
            subprocess.run(["git", "add", "-f", "."], cwd=workspace, check=True)
            subprocess.run([*commit, "-m", "Frozen source"], cwd=workspace, check=True)
            seed_dir = run_dir / "seed"
            seed_dir.mkdir()
            seed = invoke(tool, args, spec, workspace, seed_dir, seed=True)
            result["seed"] = seed[0]
            if seed[0].get("error") or not seed[1] or differential(seed[1], seed[1])["unfinished"]:
                raise ValueError("Incremental seed did not produce a completed mutation report")
            if tool == "rmut" and spec.get("verify_coverage_attribution") and not (run_dir / "outcomes.bin").is_file():
                raise ValueError("Rmut did not save its independent outcome seed")
            if disk_baseline:
                subprocess.run(["git", "branch", "-f", "master", "HEAD"], cwd=workspace, check=True)
            if args.incremental_patch is not None:
                subprocess.run(["git", "apply", str(args.incremental_patch)], cwd=workspace, check=True)
        sample, records = invoke(tool, args, spec, workspace, run_dir)
        result.update(sample)
        incremental = args.scenario == "incremental"
        scoped_switched = tool == "rmut" and spec.get("require_switched") and "mutation_file" in spec
        if incremental or scoped_switched or spec.get("verify_fresh_control") or (tool == "rmut" and spec.get("verify_all_operators")):
            fresh_dir = run_dir / "fresh"
            fresh_dir.mkdir()
            # Recreate the source to exclude build outputs from either incremental stage.
            fresh_workspace = fresh_dir / "source"
            shutil.copytree(args.output / "input", fresh_workspace, symlinks=True)
            if args.incremental_patch is not None:
                subprocess.run(["git", "apply", str(args.incremental_patch)], cwd=fresh_workspace, check=True)
            fresh_sample, fresh_records = invoke(tool, args, spec, fresh_workspace, fresh_dir, fresh=True)
            result["fresh"] = fresh_sample
            result["fresh_differential"] = differential(fresh_records, records)
            if fresh_sample.get("error"):
                raise ValueError("Fresh control did not produce a completed mutation report")
            if tool == "rmut" and spec.get("require_attributed_build_tests"):
                if spec.get("test_changes"):
                    raw = {tuple(row["identity"]): {"outcome": row["outcome"], "reason": row["reason"]}
                           for row in sample["raw_mutants"]}
                    result["raw_fresh_differential"] = differential(fresh_records, raw)
                    verify_uncovered_against_fresh(result["raw_fresh_differential"])
                    if any(differential(seed[1], raw).values()):
                        raise ValueError("Test-only edit changed raw mutation outcomes")
                else:
                    verify_uncovered_against_fresh(result["fresh_differential"])
                result["verified_fresh_survivor"] = True
            elif (tool == "rmut" or spec.get("verify_fresh_control")) and any(result["fresh_differential"].values()):
                raise ValueError(f"{tool} outcomes differ from fresh execution")
        if incremental:
            result["seed_differential"] = differential(seed[1], records)
            if tool == "rmut" and spec.get("verify_outcome_reuse"):
                if sample["mutant_ids"] != fresh_sample["mutant_ids"]:
                    raise ValueError("Rmut changed mutant IDs between cached and fresh execution")
                expected = 0 if args.incremental_patch is not None else sum(
                    row["outcome"] != "ignored" for row in records.values()
                )
                if seed[0]["reused_outcomes"] != 0 or sample["reused_outcomes"] != expected:
                    raise ValueError(f"Expected {expected} Rmut cache hits after an independent seed")
            if args.measure:
                if (any(result["fresh_differential"].values()) and not result.get("verified_fresh_survivor")) or (not spec.get("verify_all_operators") and any(
                    row["outcome"] not in {"killed", "survived"} for row in records.values()
                )) or sample["reused_outcomes"] != 0:
                    raise ValueError("Production benchmark requires fresh parity and execution of every mutant")
                if tool == "stryker" and (sample.get("git_changed_files") != 1 or any(
                    row["reason"] != "Mutant changed compared to target commit" for row in records.values()
                    if row["outcome"] not in {"ignored", "noCoverage"}
                )):
                    raise ValueError("Stryker did not execute every mutant because of the production edit")
            if tool == "stryker" and spec.get("verify_outcome_reuse"):
                if seed[0]["reused_outcomes"] or not sample["baseline_loaded"]:
                    raise ValueError("Stryker did not load an independently seeded baseline")
    except (OSError, ValueError, KeyError, IndexError, TypeError, subprocess.SubprocessError) as error:
        result["error"] = str(error)
    write_json(run_dir / "result.json", result)
    return result, records


def invoke(tool, args, spec, workspace, directory, *, seed=False, fresh=False):
    command, cwd, report = tool_command(tool, args, spec, workspace, directory, seed=seed, fresh=fresh)
    result = {"command": command, "cwd": str(cwd)}
    records = {}
    try:
        profile = getattr(args, "memory_profile", False)
        result.update(execute(command, cwd, directory / "tool.log", args.timeout,
                              args.cgroup if profile or (args.measure and not seed and not fresh) else None,
                              profile=profile))
        if tool == "stryker":
            report = (directory if fresh else workspace.parent) / "reports" / "mutation-report.json"
            if not report.is_file():
                raise ValueError("Stryker did not write a JSON report")
            if seed:
                report = report.rename(directory / "mutation-report.json")
            data = json.loads(report.read_text())
            exclusions = ()
            excluded_compile_errors = set()
            if "mutation_file" in spec:
                audit = audit_stryker_scope(data, workspace, spec)
                write_json(directory / "scope-audit.json", audit)
                excluded_compile_errors = {(row["path"], row["id"]) for row in audit
                                           if row["scope"] == "excluded operator" and row["status"] == "CompileError"}
                exclusions = ("Removed by mutate filter", "Removed by mutation type filter")
                if any(row["scope"] == "included" and row["status"] == "Ignored" and
                       row["reason"] in exclusions for row in audit):
                    raise ValueError("Stryker excluded an unaccounted mutation inside the scoped file")
            records = stryker_records(data, workspace, spec["project"], configured_exclusions=exclusions,
                                     excluded_compile_errors=excluded_compile_errors)
            log = (directory / "tool.log").read_text()
            if "mutation_file" in spec:
                workers = 2 if spec.get("verify_filtered_overlap") else 1
                if f"max of {workers} parallel testsessions" not in log:
                    raise ValueError(f"Stryker did not confirm the matched {workers}-worker budget")
            if args.scenario == "incremental":
                result["baseline_loaded"] = "Found baseline report for current branch" in log
                if spec.get("require_two_worker_batches") and "max of 2 parallel testsessions" not in log:
                    raise ValueError("Stryker did not confirm the two-worker budget")
                changes = re.findall(r"\b(\d+) files changed\b", log)
                if len(changes) == 1:
                    result["git_changed_files"] = int(changes[0])
                result["reused_outcomes"] = sum(
                    row["outcome"] in ("killed", "survived") and row["reason"] == "Result based on previous run"
                    for row in records.values()
                )
        else:
            data = json.loads(report.read_text())
            records = rmut_records(data, workspace)
            if spec.get("test_changes") and not seed and not fresh:
                data = verified_test_changes(data)
                evidence = rmut_records(data, workspace)
                require_validator_inventory(tool, evidence, spec, allow_no_coverage=True)
                result["raw_mutants"] = [{"identity": list(key), **value} for key, value in evidence.items()]
            hits = []
            if args.scenario == "incremental":
                hits = re.findall(r"^Reused outcome ([a-fA-F0-9]{64})$",
                                  (directory / "tool.log").read_text(), re.M)
                ids = {mutant["id"] for mutant in data["mutants"]}
                if len(ids) != len(data["mutants"]) or len(set(hits)) != len(hits) or set(hits) - ids:
                    raise ValueError("Invalid Rmut mutant or cache-hit identities")
                result["mutant_ids"] = sorted(ids)
                result["reused_outcomes"] = len(hits)
                timing = re.findall(r"^Outcome cache (validation|attribution|fingerprint|precheck|save): ([0-9.]+) s$",
                                    (directory / "tool.log").read_text(), re.M)
                result["cache_seconds"] = {phase: float(seconds) for phase, seconds in timing}
            if spec.get("require_captured_attribution") and not fresh:
                result["captured_attribution"] = (
                    "Captured cache attribution used." in (directory / "tool.log").read_text().splitlines()
                )
                if not result["captured_attribution"]:
                    raise ValueError("Rmut did not validate the captured cache attribution")
            baseline_times = re.findall(r"^Original baseline test: ([0-9.]+) s$",
                                        (directory / "tool.log").read_text(), re.M)
            if baseline_times:
                result["original_baseline_seconds"] = float(baseline_times[-1])
            if spec.get("require_direct_baseline") and not fresh:
                log = (directory / "tool.log").read_text().splitlines()
                result["direct_baseline"] = "Guarded direct baseline used." in log
                if not result["direct_baseline"]:
                    raise ValueError("Rmut did not use the guarded direct original baseline; see tool.log")
            log = (directory / "tool.log").read_text().splitlines()
            overlap = [float(match[1]) for line in log
                       if (match := re.fullmatch(r"Outcome cache replay preparation overlap: ([0-9.]+) s", line))]
            if overlap:
                result["cache_replay_overlap_seconds"] = overlap[-1]
            if spec.get("require_project_overlap") and not fresh:
                result["project_overlap_seconds"] = project_overlap_seconds(log, hits)
            if spec.get("verify_cache_overlap") and not fresh:
                if hits and overlap:
                    raise ValueError("Rmut deferred validation despite reusing outcomes")
                if not hits and not overlap:
                    raise ValueError("Rmut did not record deferred cache validation; see tool.log")
            phases = [match.groups() for line in log if (match := re.fullmatch(
                r"(Original baseline restore|Original baseline build|Switched compiler invocation): ([0-9.]+) s", line))]
            if phases:
                result["build_phase_seconds"] = {phase: float(seconds) for phase, seconds in phases}
            switched_times = [match.groups() for line in log
                              if (match := re.fullmatch(r"Switched (control|mutant) test: ([0-9.]+) s", line))]
            if switched_times:
                result["switched_test_seconds"] = {
                    phase: [float(seconds) for stage, seconds in switched_times if stage == phase]
                    for phase in ("control", "mutant")
                }
            if spec.get("require_direct_switched_tests") and not fresh:
                controls = log.count("Guarded direct switched control used.")
                mutants = log.count("Guarded direct switched mutant used.")
                expected = len(data["mutants"]) - len(hits)
                if (controls, mutants) != (int(expected > 0), expected):
                    raise ValueError("Rmut did not use the guarded direct launcher for every switched test")
            if spec.get("require_two_worker_batches") and not fresh:
                batches = (directory / "tool.log").read_text().splitlines().count("Switched batch: 2.")
                result["two_worker_batches"] = batches
                expected = 0 if hits and len(hits) == len(data["mutants"]) else len(data["mutants"]) // 2
                if batches != expected:
                    raise ValueError("Rmut did not dispatch the expected two-worker batches")
            if spec.get("require_replay_before_baseline") and not fresh:
                log = (directory / "tool.log").read_text().splitlines()
                if "Baseline: Passed" not in log:
                    raise ValueError(f"Rmut original baseline did not pass ({data['baseline']['outcome']}); see tool.log")
                baseline = log.index("Baseline: Passed")
                replay_marker = "Shared compiler replay completed before baseline tests."
                replay_before = replay_marker in log and log.index(replay_marker) < baseline
                result["replay_before_baseline"] = replay_before
                if any(line.startswith(("Reused outcome ", "Switched execution ")) for line in log[:baseline]):
                    raise ValueError("Rmut reported mutation outcomes before validating the original baseline")
                if hits and len(hits) == len(data["mutants"]):
                    if replay_marker in log:
                        raise ValueError("Rmut replayed compilation despite reusing all outcomes")
                elif not replay_before:
                    raise ValueError("Rmut did not use shared replay before baseline testing")
            if spec.get("require_standalone_replay") and not fresh:
                result["compiler_stopped_before_baseline"] = (
                    "Private compiler stopped before baseline tests." in (directory / "tool.log").read_text().splitlines()
                )
                if not result["compiler_stopped_before_baseline"]:
                    raise ValueError("Rmut kept the private compiler during the baseline test")
            if spec.get("require_separate_restore") and not fresh:
                result["separate_restore"] = "Separate baseline restore used." in (directory / "tool.log").read_text().splitlines()
                if not result["separate_restore"]:
                    raise ValueError("Rmut did not use a separate baseline restore")
            if spec.get("require_captured_discovery") and not fresh:
                result["captured_discovery"] = "Captured source discovery used." in (directory / "tool.log").read_text().splitlines()
                if not result["captured_discovery"]:
                    raise ValueError("Rmut did not use captured source discovery")
            if spec.get("require_compiler_replay") and not fresh:
                log = (directory / "tool.log").read_text().splitlines()
                if any(line.startswith("Private compiler cleanup failed:") for line in log):
                    raise ValueError("Rmut could not stop its private compiler")
                result["compiler_replay"] = "Switched compiler replay used." in log
                if not result["compiler_replay"] and len(hits) != len(data["mutants"]):
                    raise ValueError("Rmut did not use the guarded compiler replay")
            if spec.get("require_attributed_build_tests") and not fresh:
                # Ignored blocks have executable witnesses, never their own cache hits.
                executable = {m["id"] for m in data["mutants"] if m["outcome"] != "ignored"}
                if set(hits) != executable or any(line.startswith("Switched build: ") for line in log):
                    verify_attributed_build(log, spec["require_attributed_build_tests"])
                    result["attributed_build_reused"] = True
                    if spec.get("verify_attributed_compiler"):
                        after_build = spec.get("baseline_after_build", False)
                        verify_attributed_compiler(log, ENV, after_build=after_build)
                        if after_build and args.scenario == "incremental" and not hits:
                            result["attributed_overlap_seconds"] = attributed_overlap_seconds(log)
                        result["attributed_compiler_shared"] = True
            if spec.get("verify_coverage_attribution") and not fresh:
                if spec.get("require_attributed_build_tests"):
                    result["uncovered_id"] = verify_uncovered(log, data["mutants"], hits,
                                                             spec["require_attributed_build_tests"])
                selected = re.findall(r"^Selected (\d+) of (\d+) tests for ([A-Fa-f0-9]{64})$", "\n".join(log), re.M)
                result["attributed_test_selection"] = [
                    {"selected": int(count), "baseline": int(total), "mutant_id": mutant_id}
                    for count, total, mutant_id in selected
                ]
                test_counts = re.findall(r"^Test cases executed: (\d+) \((full|attributed)\)\.$", "\n".join(log), re.M)
                result["test_cases_executed"] = {
                    scope: sum(int(count) for count, phase in test_counts if phase == scope)
                    for scope in ("full", "attributed")
                }
                result["coverage_cohort_bounded"] = [
                    {"mutant_id": mutant_id, "tests": int(count)}
                    for mutant_id, count in re.findall(
                        r"^Coverage cohort bounded ([A-Fa-f0-9]{64}) to (\d+) tests\.$", "\n".join(log), re.M)
                ]
                result["coverage_cohort_hits"] = [
                    {"mutant_id": mutant_id, "tests": int(count)}
                    for mutant_id, count in re.findall(
                        r"^Coverage cohort hit ([A-Fa-f0-9]{64}) \((\d+) test cases\)\.$", "\n".join(log), re.M)
                ]
                phases = re.findall(r"^Coverage test phase: (.+), ([0-9.]+) s\.$", "\n".join(log), re.M)
                result["coverage_test_phases"] = {
                    phase: {"launches": sum(name == phase for name, _ in phases),
                            "seconds": sum(float(seconds) for name, seconds in phases if name == phase)}
                    for phase in sorted({name for name, _ in phases})
                }
                if selected and result["coverage_test_phases"].get("filtered control", {}).get("launches") != 1:
                    raise ValueError("Expected one shared filtered control")
                if spec.get("verify_direct_assembly_launch"):
                    result["direct_assembly_launches"] = log.count("Direct assembly test launched.")
                    if spec.get("verify_xunit_host"):
                        result["xunit_launches"] = verify_xunit_host(
                            log, selected, result["uncovered_id"] if spec.get("baseline_after_build") and not hits else None)
                    elif not hits and result["direct_assembly_launches"] != (
                        result["coverage_test_phases"].get("filtered mutant", {}).get("launches", 0) + 1
                    ):
                        raise ValueError("Expected the direct launcher for each filtered mutant attempt and the shared control")
                if spec.get("verify_filtered_overlap") and not hits and spec.get("verify_xunit_host"):
                    result["coverage_queue_overlap"] = verify_coverage_queue(log, selected, result["uncovered_id"])
                elif spec.get("verify_filtered_overlap") and not hits:
                    windows = re.findall(r"^Filtered test window: ([0-9A-Fa-f]{64}), (\d+), (\d+), (\d+)\.$",
                                         "\n".join(log), re.M)
                    events = sorted((int(tick), delta) for _, start, end, _ in windows
                                    for tick, delta in ((start, 1), (end, -1)))
                    active = peak = overlap_ticks = 0
                    previous = events[0][0] if events else 0
                    for tick, delta in events:
                        if active == 2:
                            overlap_ticks += tick - previous
                        active += delta
                        peak = max(active, peak)
                        previous = tick
                    frequencies = {int(frequency) for _, _, _, frequency in windows}
                    if (len(windows) != 18 or len({row[0] for row in windows}) != 18
                        or len(frequencies) != 1 or peak != 2 or not overlap_ticks
                        or log.count("Switched batch: 2.") != 9):
                        raise ValueError("Expected nine overlapping pairs of filtered mutant runs")
                    result["filtered_test_overlap"] = {
                        "launches": len(windows), "peak": peak, "seconds": overlap_ticks / frequencies.pop()
                    }
                if not hits and not selected:
                    raise ValueError("Coverage attribution did not select tests for any mutant")
            if spec.get("verify_all_operators"):
                verify_block_witnesses(data["mutants"])
                if not fresh:
                    log = (directory / "tool.log").read_text().splitlines()
                    result["switched_mutants"] = sum(line.startswith("Switched execution ") for line in log)
                    if not hits and (result["switched_mutants"] != 19 or log.count("Switched build ready.") != 1):
                        raise ValueError("Expected a shared switched build for eligible all-operator edits")
            if spec.get("require_switched") and not fresh:
                switched_ids = re.findall(r"^Switched execution ([a-fA-F0-9]{64})$",
                                          (directory / "tool.log").read_text(), re.M)
                expected_ids = [mutant["id"] for mutant in data["mutants"]]
                result["switched_mutants"] = len(switched_ids)
                reused_ids = hits if args.scenario == "incremental" else []
                if sorted([*switched_ids, *reused_ids]) != sorted(expected_ids):
                    raise ValueError("Rmut did not use switched execution for every mutant")
                if "mutation_file" in spec and log.count("Switched build ready.") != int(bool(switched_ids)):
                    raise ValueError("Expected one shared mutant build for scoped switched execution")
                if spec.get("require_msbuild_project_switch") and log.count(
                    "MSBuild switched project control passed."
                ) != int(bool(switched_ids)):
                    raise ValueError("Expected the MSBuild switched project route")
                if spec.get("require_reused_project_build") and log.count(
                    "MSBuild reused baseline build for switched project."
                ) != int(bool(switched_ids)):
                    raise ValueError("Expected the incremental MSBuild switched project route")
                if spec.get("require_clean_discovery"):
                    verify_clean_discovery(log, args.scenario,
                                           captured=spec.get("require_baseline_discovery", False),
                                           inventory=spec.get("require_baseline_inventory", False))
                    result["clean_target_reused"] = True
                if expected_tests := spec.get("require_nunit_host_tests"):
                    accepted = log.count("NUnit framework mutant matched the complete project suite.")
                    controls = log.count(f"NUnit framework control matched {expected_tests} project tests.")
                    if controls != 1 or accepted != len(switched_ids) or not accepted:
                        raise ValueError("Expected complete NUnit framework controls and isolated mutants")
                    result["nunit_framework_mutants"] = accepted
                if spec.get("require_direct_project_mutants"):
                    accepted = log.count("Direct project mutant matched the complete switched control suite.")
                    result["direct_project_mutants"] = accepted
                    if accepted != len(switched_ids):
                        raise ValueError("Expected complete direct test results for every switched mutant")
                if spec.get("require_single_build_node"):
                    builds = log.count("MSBuild limited to one build node.")
                    result["single_node_builds"] = builds
                    if builds != 1 + int(bool(switched_ids)):
                        raise ValueError("Expected one build node for each original and switched build")
                if spec.get("require_nunit_compiler_reuse"):
                    result["nunit_compiler_pipe"] = verify_nunit_compiler(log, ENV)
                    result["prepared_nunit_workspaces"] = verify_nunit_workspaces(log, switched_ids)
                elif spec.get("require_private_project_compiler") and (
                    log.count("MSBuild private baseline compiler stopped before tests.") != 1
                    or any(line.startswith("Private compiler cleanup failed:") for line in log)
                ):
                    raise ValueError("Expected the private baseline compiler to stop before tests")
            if spec.get("verify_seed_project_artifacts"):
                restored = "MSBuild reused seed compilation artifacts for the edited baseline." in log
                result["seed_artifacts_restored"] = restored
                if spec.get("require_edited_discovery"):
                    verify_edited_discovery(log, restored)
                if restored != (not seed and not fresh):
                    raise ValueError("Unexpected seed artifact reuse route")
        stock_incremental = tool == "stryker" and args.scenario == "incremental" and not seed and not fresh
        if records and not stock_incremental and not any(row["outcome"] != "ignored" for row in records.values()):
            raise ValueError("Mutation report contained only exclusions")
        if not records:
            raise ValueError("Mutation report contained no mutants or exclusions")
        result["report"] = str(report)
        result["mutants"] = [
            {"identity": list(key), **record} for key, record in sorted(records.items())
        ]
        if mutation_file := spec.get("mutation_file"):
            if tool == "rmut" and any(key[0] != mutation_file for key in records):
                raise ValueError("Rmut reported mutants outside the scoped file")
            records = {key: row for key, row in records.items() if key[0] == mutation_file}
            if not records:
                raise ValueError("No comparable mutants in the scoped file")
        if spec.get("verify_all_operators"):
            since_skips = stock_incremental and not args.measure and len(records) == 22 and all(
                row["outcome"] == "ignored" and row["reason"] in {
                    "Removed by since filter", "Mutant not changed compared to target commit",
                    "Removed by block already covered filter",
                } for row in records.values()
            )
            if not since_skips:
                require_validator_inventory(tool, records, spec, allow_no_coverage=args.stryker_defaults,
                                            allow_since_skip=(stock_incremental and not args.measure) or
                                            (tool == "rmut" and "raw_mutants" in result), fresh=fresh)
        # Stock Stryker can skip unchanged mutants after loading a baseline.
        if spec.get("require_terminal_outcomes") and (not stock_incremental or args.measure) and any(
            row["outcome"] not in {"killed", "survived"} for row in records.values()
        ):
            raise ValueError("Scoped workload requires a killed or survived outcome for every comparable mutant")
        if result["exit_code"]:
            result["error"] = f"Tool exited with status {result['exit_code']}"
    except (OSError, ValueError, KeyError, IndexError, TypeError, TimeoutError,
            subprocess.SubprocessError) as error:
        result["error"] = str(error)
    return result, records


def summarize(pairs):
    summary = {}
    for metric, limit in GATES.items():
        by_tool = {tool: [pair[tool][metric] for pair in pairs] for tool in TOOLS}
        ratios = [rmut / stryker for stryker, rmut in zip(*by_tool.values(), strict=True)]
        observations = {
            tool: {"median": statistics.median(values), "min": min(values), "max": max(values)}
            for tool, values in by_tool.items()
        }
        median_ratio = observations["rmut"]["median"] / observations["stryker"]["median"]
        evidence = [median_ratio, *ratios]
        summary[metric] = {
            "observations": observations,
            "ratio_of_medians": median_ratio,
            "median_paired_ratio": statistics.median(ratios),
            "ratio_range": [min(ratios), max(ratios)],
            "gate": limit,
            "verdict": "inconclusive" if min(evidence) <= limit < max(evidence)
            else "pass" if max(evidence) <= limit else "fail",
        }
    return summary


def source_hash(root):
    entries = []
    for file in sorted(root.rglob("*")):
        if file.is_symlink():
            kind, value = "link", os.readlink(file)
        elif file.is_file():
            kind = "file"
            with file.open("rb") as stream:
                value = hashlib.file_digest(stream, "sha256").hexdigest()
        else:
            continue
        entries.append((file.relative_to(root).as_posix(), kind, value))
    return hashlib.sha256(json.dumps(entries).encode()).hexdigest()


def package_hash(launcher, package, version):
    folder = launcher.parent / ".store" / package / version / package / version
    archive = folder / f"{package}.{version}.nupkg"
    with archive.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=["compare", "measure"])
    parser.add_argument("workload")
    parser.add_argument("--manifest", type=Path, default=ROOT / "benchmarks/workloads.json")
    parser.add_argument("--stryker", type=Path, required=True)
    parser.add_argument("--rmut", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--cgroup", type=Path)
    parser.add_argument("--memory-profile", action="store_true")
    parser.add_argument("--checkout", type=Path)
    parser.add_argument("--scenario", choices=["clean", "incremental"], default="clean")
    parser.add_argument("--incremental-patch", type=Path)
    parser.add_argument("--stryker-defaults", action="store_true",
                        help="Use Stryker's default coverage, bail and mutant mixing")
    parser.add_argument("--baseline-after-build", action="store_true")
    parser.add_argument("--test-changes", action="store_true")
    parser.add_argument("--attributed-compiler", action="store_true")
    parser.add_argument("--xunit-host", action="store_true")
    parser.add_argument("--worker-budget", type=int, choices=[1, 2], default=1,
                        help="Set both tools to two workers on the full attributed validator workload")
    parser.add_argument("--pairs", type=int, default=5)
    parser.add_argument("--warmups", type=int, default=1)
    parser.add_argument("--timeout", type=int, default=900)
    args = parser.parse_args()
    args.measure = args.mode == "measure"
    if args.memory_profile and (args.measure or args.cgroup is None):
        parser.error("--memory-profile requires compare with --cgroup")
    if args.measure and (args.cgroup is None or args.pairs < 5 or args.warmups < 1):
        parser.error("measure requires --cgroup, at least five pairs and at least one warmup pair")
    if args.timeout <= 0:
        parser.error("--timeout must be positive")
    args.stryker = args.stryker.resolve(strict=True)
    args.rmut = args.rmut.resolve(strict=True)
    if args.stryker.name != "dotnet-stryker" or args.rmut.name != "rmut":
        parser.error("Pass the installed dotnet-stryker and rmut launchers")
    args.output = args.output.resolve()
    if args.cgroup is not None:
        args.cgroup = args.cgroup.resolve(strict=True)
    spec = json.loads(args.manifest.read_text())[args.workload]
    if args.baseline_after_build and not args.attributed_compiler:
        parser.error("--baseline-after-build requires --attributed-compiler")
    if args.test_changes:
        if args.measure or args.scenario != "incremental" or not spec.get("require_attributed_build_tests"):
            parser.error("--test-changes requires an incremental attributed comparison")
        spec["test_changes"] = True
    if args.attributed_compiler and not args.xunit_host:
        parser.error("--attributed-compiler requires --xunit-host")
    if args.xunit_host and args.worker_budget != 2:
        parser.error("--xunit-host requires the two-worker full workload")
    if args.worker_budget == 2:
        if not spec.get("verify_direct_assembly_launch"):
            parser.error("--worker-budget 2 requires the full attributed RegexValidator workload")
        if args.attributed_compiler:
            ENV["RMUT_LIMIT_ATTRIBUTED_BUILD_HEAP"] = "1"
        for key in ("rmut_args", "rmut_seed_args"):
            if key in spec:
                options = spec[key]
                options[options.index("--switched-workers") + 1] = "2"
                options.extend(["--switched-tests-isolated", "true"])
                if args.xunit_host:
                    options[options.index("--switched-assembly-launch") + 1] = "xunit"
                    spec["verify_xunit_host"] = True
                    if args.attributed_compiler:
                        options[options.index("--switched-project-compiler") + 1] = "single-node-private"
                        spec["verify_attributed_compiler"] = True
                        if args.baseline_after_build:
                            spec["baseline_after_build"] = True
                            options.extend(["--switched-baseline", "after-build"])
                            if args.scenario == "incremental":
                                options.extend(["--cache-validation", "overlap"])
        for key in ("stryker_config", "stryker_seed_config"):
            if key in spec:
                spec[key]["concurrency"] = 2
        spec["verify_filtered_overlap"] = True
    if any((parent / ".git").exists() for parent in args.output.parents):
        parser.error("--output must be outside Git checkouts so the workload has its own project root")
    if args.measure and spec.get("comparison_only"):
        parser.error(f"Workload is limited to compare mode: {spec['comparison_only']}")
    if "source" in spec and args.output.is_relative_to((ROOT / spec["source"]).resolve()):
        parser.error("--output must be outside the fixture source")
    if "source" not in spec and args.checkout is None:
        parser.error(f"Provide --checkout containing the frozen revision {spec['revision']}")
    if args.scenario == "incremental" and args.incremental_patch is None and "incremental_patch" in spec:
        args.incremental_patch = args.manifest.resolve().parent / spec["incremental_patch"]
    if args.incremental_patch is not None:
        if args.scenario != "incremental":
            parser.error("--incremental-patch requires --scenario incremental")
        args.incremental_patch = args.incremental_patch.resolve(strict=True)
    if spec.get("verify_outcome_reuse") and args.scenario != "incremental":
        parser.error("This workload requires --scenario incremental")
    if args.scenario == "incremental":
        production_patch = (args.manifest.resolve().parent / spec["production_patch"]
                            if "production_patch" in spec else ROOT / "benchmarks/incremental/production.patch")
        if args.measure and (args.workload not in {"incremental-operators", "incremental-switched-assembly", "incremental-switched-replay", "incremental-switched-separate-restore", "incremental-switched-standalone-replay", "incremental-switched-replay-before-test", "incremental-switched-two-workers", "incremental-switched-captured-attribution", "incremental-switched-direct-baseline", "incremental-switched-direct-tests", "incremental-switched-cache-overlap", "incremental-fluentvalidation-regex", "incremental-fluentvalidation-regex-all-scoped", "incremental-fluentvalidation-regex-all-full", "incremental-nodatime-tokens"} or
                             args.incremental_patch != production_patch or not spec.get("verify_outcome_reuse")):
            parser.error("incremental measurement requires the verified production-edit workload")
        if not all(spec.get(key) for key in (
            "stryker_seed_config", "stryker_config", "rmut_seed_args", "rmut_args",
        )):
            parser.error("incremental comparison requires seed and measured configuration for both tools")

    args.output.mkdir(parents=True)
    list_command = ["dotnet", "tool", "list", "--tool-path"]
    version = subprocess.check_output([*list_command, args.stryker.parent],
                                      env=ENV, text=True, timeout=30)
    if not re.search(r"^dotnet-stryker\s+5\.1\.0\s+dotnet-stryker\s*$", version, re.M):
        raise ValueError(f"Install dotnet-stryker {STRYKER_VERSION} with --tool-path")
    rmut_version = subprocess.check_output([*list_command, args.rmut.parent],
                                           env=ENV, text=True, timeout=30)
    candidate_version = re.search(r"^rmut\s+(\S+)\s+rmut\s*$", rmut_version, re.I | re.M)
    if not candidate_version:
        raise ValueError("Install Rmut with --tool-path")
    extract_source(spec, args.output / "input", args.checkout, args.manifest)
    write_json(args.output / "environment.json", {
        "workload": args.workload, "spec": spec, "scenario": args.scenario,
        "stryker_defaults": args.stryker_defaults,
        "source_sha256": source_hash(args.output / "input"),
        "incremental_patch_sha256": hashlib.sha256(args.incremental_patch.read_bytes()).hexdigest()
        if args.incremental_patch is not None else None,
        "stryker_tool": version.strip(), "rmut_tool": rmut_version.strip(),
        "dotnet": subprocess.check_output(["dotnet", "--info"], env=ENV, text=True, timeout=30),
        "host": list(os.uname()), "affinity": sorted(os.sched_getaffinity(0)),
        "load_average": os.getloadavg(), "cache": "shared NuGet cache, fresh source per run",
        "dotnet_environment": {key: ENV[key] for key in (
            "DOTNET_CLI_USE_MSBUILD_SERVER", "MSBUILDDISABLENODEREUSE", "UseSharedCompilation",
        )},
        "dotnet_runtime_overrides": {key: ENV[key] for key in (
            "DOTNET_ROOT", "DOTNET_GCRegionRange", "RMUT_LIMIT_ATTRIBUTED_BUILD_HEAP", *PGO_KEYS, *HEAP_LIMIT_KEYS,
            "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT", "DOTNET_ROLL_FORWARD",
        ) if key in ENV},
        "cgroup": str(args.cgroup) if args.measure or args.memory_profile else None,
        "memory_profile": args.memory_profile,
        "package_sha256": {
            "stryker": package_hash(args.stryker, "dotnet-stryker", STRYKER_VERSION),
            "rmut": package_hash(args.rmut, "rmut", candidate_version[1]),
        },
    })

    if args.measure or args.memory_profile:
        try:
            preflight(args.cgroup, args.output)
        except (OSError, ValueError) as error:
            write_json(args.output / "summary.json", {
                "equivalent": None, "warmup_pairs": 0, "measured_pairs": 0,
                "performance": None, "error": str(error),
            })
            raise

    all_pairs = []
    reference = None
    warmups = args.warmups if args.measure else 0
    repeats = args.pairs if args.measure else 1
    for index in range(warmups + repeats):
        pair_dir = args.output / f"pair-{index + 1:02d}"
        pair_dir.mkdir()
        order = TOOLS if index % 2 == 0 else tuple(reversed(TOOLS))
        samples, records = {}, {}
        for tool in order:
            samples[tool], records[tool] = run_tool(tool, args, spec, pair_dir / tool)
        diff = differential(records["stryker"], records["rmut"])
        stable = reference is None or all(
            {key: row["outcome"] for key, row in records[tool].items()} == reference[tool]
            for tool in TOOLS
        )
        coverage_gap = []
        if spec.get("verify_all_operators") and args.stryker_defaults and not spec.get("require_attributed_build_tests"):
            coverage_gap = [row for row in diff["outcome_mismatches"]
                            if row["stryker"]["outcome"] == "noCoverage" and row["rmut"]["outcome"] == "survived"]
        equivalent_edits = not any(value for key, value in diff.items() if key != "outcome_mismatches")
        same = stable and equivalent_edits and diff["outcome_mismatches"] == coverage_gap and all(
            "error" not in row for row in samples.values()
        )
        pair = {"warmup": index < warmups, "order": order, "equivalent": same,
                "stable": stable, "differential": diff, **samples}
        if coverage_gap:
            pair["coverage_survivor_difference"] = coverage_gap
        if "mutation_file" in spec:
            raw = {
                tool: {tuple(row["identity"]): {"outcome": row["outcome"], "reason": row["reason"]}
                       for row in samples[tool].get("mutants", [])}
                for tool in TOOLS
            }
            pair["unscoped_differential"] = differential(raw["stryker"], raw["rmut"])
        write_json(pair_dir / "pair.json", pair)
        all_pairs.append(pair)
        if not same:
            break
        reference = {tool: {key: row["outcome"] for key, row in records[tool].items()} for tool in TOOLS}

    equivalent = all(pair["equivalent"] for pair in all_pairs)
    summary = {
        "equivalent": equivalent,
        "warmup_pairs": sum(pair["warmup"] for pair in all_pairs),
        "measured_pairs": sum(not pair["warmup"] for pair in all_pairs) if args.measure else 0,
        "performance": None,
    }
    if args.measure and equivalent:
        measured = [pair for pair in all_pairs if not pair["warmup"]]
        summary["performance"] = summarize(measured)
    write_json(args.output / "summary.json", summary)
    print(json.dumps(summary, indent=2))
    passed = equivalent and (
        not args.measure or args.scenario == "incremental" or "mutation_file" in spec or all(row["verdict"] == "pass" for row in summary["performance"].values())
    )
    return 0 if passed else 1


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError, KeyError, subprocess.SubprocessError) as error:
        print(f"Benchmark failed: {error}", file=sys.stderr)
        sys.exit(2)
