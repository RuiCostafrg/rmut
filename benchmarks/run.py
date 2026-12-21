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
import zipfile

from classification_audit import compare_builds
from reports import differential, rmut_records, stryker_block_filter_audit, stryker_records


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
    cpu = counters(group.path, "cpu.stat")
    processes = []
    for pid in (group.path / "cgroup.procs").read_text().split():
        proc = Path("/proc") / pid
        try:
            command = (proc / "cmdline").read_bytes().decode(errors="replace").rstrip("\0").split("\0")
            pss = next((int(line.split()[1]) for line in (proc / "smaps_rollup").read_text().splitlines()
                        if line.startswith("Pss:")), None)
        except (FileNotFoundError, ProcessLookupError, PermissionError):
            continue
        processes.append({"pid": int(pid), "command": [Path(arg).name for arg in command[:3]], "pss_kib": pss})
    print(json.dumps({"time": started, "sample_finished": time.time(),
                      "cpu_usec": int(cpu["user_usec"]) + int(cpu["system_usec"]),
                      "memory_current_bytes": current, "memory_peak_bytes": peak,
                      "charge": {key: int(charge[key]) for key in ("anon", "file", "kernel", "shmem")},
                      "processes": processes}), file=stream)


def profile_intervals(samples, total_cpu_seconds):
    # Attribute each interval to the processes observed at its start. Short
    # processes can escape sampling. Only cgroup totals determine acceptance.
    intervals = []
    previous = None
    for sample in samples:
        pids = sorted(p["pid"] for p in sample["processes"])
        if not intervals or pids != previous:
            intervals.append({"start_cpu_usec": sample["cpu_usec"], "processes": sample["processes"],
                              "sampled_peak_bytes": sample["memory_current_bytes"]})
            previous = pids
        elif sample["memory_current_bytes"] > intervals[-1]["sampled_peak_bytes"]:
            intervals[-1].update(processes=sample["processes"], sampled_peak_bytes=sample["memory_current_bytes"])
    end = round(total_cpu_seconds * 1_000_000)
    for row in reversed(intervals):
        start = row.pop("start_cpu_usec")
        row["approx_cpu_seconds"] = (end - start) / 1_000_000
        end = start
    return {"before_first_sample_cpu_seconds": end / 1_000_000, "intervals": intervals}


def execute(command, cwd, log, timeout, parent=None, *, profile=False):
    if parent is None:
        # Keep shell-derived environment (including PWD) identical to the
        # measured cgroup launcher when auditing the seed fingerprint.
        if ENV.get("RMUT_CLASSIFICATION_AUDIT") == "1":
            command = ["/bin/sh", "-c", 'exec "$@"', "attach-cgroup", *command]
        with log.open("w") as stream:
            with subprocess.Popen(command, cwd=cwd, env=ENV, stdout=stream,
                                  stderr=subprocess.STDOUT, start_new_session=True) as process:
                try:
                    return {"exit_code": process.wait(timeout=timeout)}
                except (subprocess.TimeoutExpired, KeyboardInterrupt):
                    os.killpg(process.pid, signal.SIGKILL)
                    raise
    with Cgroup(parent) as group, log.open("w") as stream:
        # Join before exec so all child work, including startup, inherits the cgroup.
        launcher = [
            "/bin/sh", "-c", 'printf "%s" "$$" > "$1/cgroup.procs" || exit 125; shift; exec "$@"',
            "attach-cgroup", str(group.path), *command,
        ]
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
        result = {"exit_code": code, **group.measure(time.monotonic() - start)}
        if profile:
            with log.with_name("memory.jsonl").open() as samples:
                write_json(log.with_name("process-intervals.json"),
                           profile_intervals(map(json.loads, samples), result["cpu_seconds"]))
        return result


def preflight(parent, output):
    probe = execute(["/bin/true"], output, output / "cgroup-probe.log", 10, parent)
    if probe["exit_code"] or not probe["peak_memory_bytes"]:
        raise ValueError(f"Cgroup probe failed, see {output / 'cgroup-probe.log'}")


def extract_source(spec, workspace, checkout, manifest):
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

    for key in ("source_patch", "production_patch"):
        if key in spec:
            patch = manifest.resolve().parent / spec[key]
            subprocess.run(["git", "apply", str(patch)], cwd=workspace, check=True)


def tool_command(tool, args, spec, workspace, directory, *, seed=False, fresh=False):
    run_dir = workspace.parent
    if tool == "rmut":
        report = directory / "rmut.json"
        command = [str(args.rmut), "run", "--project", spec["project"],
                   "--test-project", spec["test_project"], "--json", str(report)]
        command.extend(
            arg.replace("{workspace}", str(workspace)).replace("{run_dir}", str(run_dir))
            for arg in spec.get("rmut_fresh_args" if fresh else "rmut_seed_args" if seed else "rmut_args", [])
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
    config.update(spec.get("stryker_seed_config" if seed else "stryker_config", {}))
    if fresh:
        config.pop("baseline", None)
        config.pop("since", None)
    config_file = directory / "stryker-config.json"
    write_json(config_file, {"stryker-config": config})
    return (
        [str(args.stryker), "--config-file", str(config_file), "--skip-version-check", "--output", str(run_dir)],
        (workspace / spec["test_project"]).parent,
        None,
    )


def run_tool(tool, args, spec, run_dir):
    workspace = run_dir / "source"
    run_dir.mkdir()
    result = {}
    records = {}
    try:
        shutil.copytree(args.output / "input", workspace, symlinks=True)
        incremental = args.scenario == "incremental"
        authored = args.output / ("edited-input" if incremental else "input")
        if incremental:
            subprocess.run(["git", "init", "-q", "-b", "benchmark-base"], cwd=workspace, check=True)
            commit = ["git", "-c", "user.name=Benchmark", "-c", "user.email=benchmark@example.invalid",
                      "-c", "commit.gpgsign=false", "commit", "-q"]
            if tool == "stryker":
                # Disk baseline enables Git filtering. Seed with every authored file in the diff.
                subprocess.run([*commit, "--allow-empty", "-m", "Empty benchmark base"], cwd=workspace, check=True)
                subprocess.run(["git", "branch", "master"], cwd=workspace, check=True)
            subprocess.run(["git", "add", "-f", "."], cwd=workspace, check=True)
            subprocess.run([*commit, "-m", "Frozen source"], cwd=workspace, check=True)
            if tool == "rmut":
                write_json(run_dir / "cache-inputs.json", spec["cache_inputs"])
            seed_dir = run_dir / "seed"
            seed_dir.mkdir()
            seed_result, seed_records = invoke(tool, args, spec, workspace, seed_dir, seed=True)
            result["seed"] = seed_result
            if seed_result.get("error") or not seed_records or differential(seed_records, seed_records)["unfinished"]:
                raise ValueError("Incremental seed did not produce a completed mutation report")
            if tool == "stryker":
                if seed_result["baseline_loaded"] or seed_result["reused_outcomes"]:
                    raise ValueError("Stryker seed unexpectedly reused a baseline")
                subprocess.run(["git", "branch", "-f", "master", "HEAD"], cwd=workspace, check=True)
            elif (seed_result["cache_state"] != "empty" or seed_result["reused_outcomes"]
                    or not (run_dir / "outcomes.bin").is_file()):
                raise ValueError("Rmut seed did not create an independent verified cache")
            patch = args.manifest.resolve().parent / spec["incremental_patch"]
            subprocess.run(["git", "apply", str(patch)], cwd=workspace, check=True)
            changed = subprocess.check_output(
                ["git", "diff", "--name-only", "-z", "HEAD"], cwd=workspace, text=True).split("\0")[:-1]
            if len(changed) != 1 or not changed[0].endswith(".cs"):
                raise ValueError("The production edit must change one tracked C# source file")
            result["changed_sources"] = changed
            if tool == "rmut":
                write_json(run_dir / "changed-sources.json", changed)
        sample, records = invoke(tool, args, spec, workspace, run_dir)
        result.update(sample)
        if sample.get("error"):
            # Route verification can fail after reading the raw report.
            # Do not replace its cause with a missing field in a later check.
            raise ValueError(sample["error"])
        if spec.get("reported_outcomes") and not matches_authored_inputs(workspace, authored):
            raise ValueError("Workload altered authored inputs.")
        if spec.get("reported_outcomes"):
            result["source_unchanged"] = True
        if incremental:
            control_dir = run_dir / "fresh"
            control_dir.mkdir()
            control_workspace = control_dir / "source"
            shutil.copytree(authored, control_workspace, symlinks=True)
            control, control_records = invoke(tool, args, spec, control_workspace, control_dir, fresh=True)
            result["fresh"] = control
            result["fresh_differential"] = differential(control_records, records)
            expected = since_projection(control_records, result["changed_sources"])
            result["selected_control_differential"] = differential(expected, records)
            if control.get("error") or differential(control_records, control_records)["unfinished"] or any(
                result["selected_control_differential"].values()
            ):
                raise ValueError(f"{tool} outcomes differ from its fresh control after changed-source selection")
            if not matches_authored_inputs(control_workspace, authored):
                raise ValueError("Fresh control altered authored inputs.")
            if tool == "stryker":
                if not sample["baseline_loaded"] or sample["git_changed_files"] != 1 or sample["reused_outcomes"]:
                    raise ValueError("Stryker did not load the independent baseline with one changed file")
                if control["baseline_loaded"] or control["reused_outcomes"]:
                    raise ValueError("Stryker fresh control unexpectedly reused a baseline")
            else:
                if ENV.get("RMUT_CLASSIFICATION_AUDIT") == "1":
                    trusted = ENV.get("RMUT_TRUST_MESSAGE_EDITS") == "1"
                    audit = compare_builds((seed_dir / "tool.log").read_text(),
                                           (run_dir / "tool.log").read_text(), changed[0],
                                           (control_dir / "tool.log").read_text() if trusted else None)
                    if audit["reused_probes"] != (19 if ENV.get("RMUT_TRUST_PROBES") == "1" else 0):
                        raise ValueError("Unexpected strict probe reuse count")
                    if audit["reused_rejections"] != (56 if ENV.get("RMUT_TRUST_REJECTIONS") == "1" else 0):
                        raise ValueError("Unexpected rejected compilation reuse count")
                    if audit["reused_projects"] != (11 if ENV.get("RMUT_TRUST_PROJECT_BUILDS") == "1" else 0):
                        raise ValueError("Unexpected project build reuse count")
                    if audit["reused_compilations"] != (166 if trusted else 0):
                        raise ValueError("Unexpected compilation reuse count")
                    result["classification_audit"] = audit
                    if (audit["unchanged_probes"], audit["rejected_probes"]) != (19, 9):
                        raise ValueError("Unexpected strict probe inventory")
                    if (audit["unchanged_edits"], audit["rejected"], audit["selected_edits"]) != (233, 56, 8):
                        raise ValueError("Unexpected isolated classification inventory")
                if sample["mutant_ids"] != control["mutant_ids"]:
                    raise ValueError("Rmut changed mutant IDs between incremental and fresh controls")
                result["fresh_raw_differential"] = raw_control_differential(control, sample)
                result["selected_raw_differential"] = raw_control_differential(
                    control, sample, selected_paths=result["changed_sources"])
                if any(result["selected_raw_differential"].values()):
                    raise ValueError("Rmut raw outcomes differ from its fresh control on changed sources")
                raw = raw_records(sample)
                result["not_run_outside_changed_sources"] = sum(row["outcome"] == "notRun" for row in raw.values())
                if (not result["not_run_outside_changed_sources"] or any(
                    row["outcome"] not in {"notRun", "buildFailed"}
                    for key, row in raw.items() if key[0] not in result["changed_sources"]
                )):
                    raise ValueError("Rmut did not limit mutant tests to the changed source file")
                if sample["cache_state"] != "invalidated" or sample["reused_outcomes"]:
                    raise ValueError("Rmut did not invalidate its cache after the production edit")
                if control["cache_state"] is not None or control["reused_outcomes"]:
                    raise ValueError("Rmut fresh control unexpectedly used an outcome cache")
    except (OSError, ValueError, KeyError, IndexError, TypeError, subprocess.SubprocessError) as error:
        result["error"] = str(error)
    write_json(run_dir / "result.json", result)
    return result, records


def matches_authored_inputs(workspace, authored):
    return all((workspace / path.relative_to(authored)).is_file()
               and (workspace / path.relative_to(authored)).read_bytes() == path.read_bytes()
               for path in authored.rglob("*") if path.is_file())


def raw_records(result):
    return {tuple(row["identity"]): {key: value for key, value in row.items() if key != "identity"}
            for row in result["raw_mutants"]}


def outcome_agreement(reference, candidate):
    shared = reference.keys() & candidate.keys()
    transitions = Counter((reference[key]["outcome"], candidate[key]["outcome"]) for key in shared)
    return {
        "reference_edits": len(reference),
        "candidate_edits": len(candidate),
        "shared_edits": len(shared),
        "matching_outcomes": sum(count for (stock, rmut), count in transitions.items() if stock == rmut),
        "transitions": [{"stryker": stock, "rmut": rmut, "count": count}
                        for (stock, rmut), count in sorted(transitions.items())],
    }


def since_projection(records, changed_sources):
    return {key: row if key[0] in changed_sources or row["outcome"] == "buildFailed"
            else {"outcome": "ignored", "reason": "Removed by since filter"}
            for key, row in records.items()}


def raw_control_differential(control, sample, selected_paths=None):
    raw = differential(*(
        {key: value for key, value in raw_records(result).items()
         if selected_paths is None or key[0] in selected_paths}
        for result in (control, sample)
    ))
    for label, result in (("stryker", control), ("rmut", sample)):
        reported = {tuple(row["identity"]): row["outcome"] for row in result["mutants"]}
        crashes = {tuple(row["identity"]) for row in result["raw_mutants"]
                   if row["outcome"] == "runnerError"
                   and reported.get(tuple(row["identity"])) == "timedOut"
                   and "The active test run was aborted. Reason: Test host process crashed" in (row["reason"] or "")}
        raw["unfinished"] = [row for row in raw["unfinished"]
                             if row["tool"] != label or tuple(row["identity"]) not in crashes]
    return raw


def switched_count(log, mutants, minimum):
    switches = re.findall(r"^Switched execution ([A-F0-9]{64})$", log, re.M)
    if len(set(switches)) != len(switches) or not set(switches) <= {m["id"] for m in mutants}:
        raise ValueError("Duplicate or unknown switched mutant")
    if len(switches) < minimum:
        raise ValueError(f"Expected at least {minimum} switched mutants, observed {len(switches)}")
    return len(switches)


def verify_compiler_audit(log, expected):
    counts = re.findall(r"^SDK emission comparisons: (\d+) in (\d+\.\d+) seconds\.$", log, re.M)
    if len(counts) != 1 or expected <= 0 or int(counts[0][0]) != expected or float(counts[0][1]) <= 0:
        raise ValueError("Expected one SDK emission comparison per production compile")
    return {"count": expected, "elapsed_seconds": float(counts[0][1])}


def verify_local_compiler(log, expected, emissions=0, rejections=0):
    rejected = re.findall(r"^Incremental production rejections: (\d+)$", log, re.M)
    if rejected != ([str(rejections)] if rejections else []):
        raise ValueError("Unexpected incremental production rejection count")
    emitted = re.findall(r"^Incremental production emissions: (\d+)$", log, re.M)
    if emitted != ([str(emissions)] if emissions else []):
        raise ValueError("Unexpected incremental production emission count")
    expected -= emissions + rejections
    counts = re.findall(r"^Local SDK compiler responses: (\d+)$", log, re.M)
    transfers = re.findall(r"^Transferred baseline compiler pipe: rmut-[0-9a-f]{32}$", log, re.M)
    if expected < 0 or counts != ([str(expected)] if expected else []) or len(transfers) != 1 or "Fresh compiler pipe:" in log:
        raise ValueError("Expected all isolated compiler requests in the local SDK host")
    return expected


def verify_warm_compiler(log):
    transferred = re.findall(r"^Transferred baseline compiler pipe: (rmut-[0-9a-f]{32})$", log, re.M)
    fresh = re.findall(r"^Fresh compiler pipe: (.+)$", log, re.M)
    if len(transferred) != 1 or fresh != transferred:
        raise ValueError("Expected the baseline compiler pipe for every fresh classification")
    return transferred[0]


def verify_selected_server(log, calls, profile=None, *, staged=False):
    pipe = verify_warm_compiler(log)
    if (calls != 8 or "Incremental phase pre-control compiler shutdown:" in log
            or "Incremental production emissions:" in log
            or log.splitlines().count("Fresh compile-only classification reused the verified test reference.") != calls):
        raise ValueError("Expected eight isolated SDK builds with unchanged references")
    for phase, count in (("snapshot reset", calls), ("verified compile reset", calls - 1),
                         ("pre-compile validation", calls), ("post-compile validation", calls)):
        if re.findall(rf"^Incremental phase {phase}: (\d+) calls,", log, re.M) != [str(count)]:
            raise ValueError(f"Unexpected {phase} count")
    result = {"pipe": pipe, "request_seconds": compiler_client_seconds(log, calls)}
    marker = "Released selected compiler before mutant tests."
    timings = re.findall(r"^Incremental phase selected compiler shutdown: 1 calls, (\d+\.\d+) elapsed seconds\.$", log, re.M)
    if len(timings) != int(staged) or log.splitlines().count(marker) != int(staged):
        raise ValueError("Missing or unexpected selected compiler shutdown")
    if staged:
        before, _, after = log.partition(marker)
        if "Switched batch completed" in before or "Fresh compile-only classification" in after:
            raise ValueError("Expected the compiler to stop between classification and testing")
        result["shutdown_seconds"] = float(timings[0])
    if profile is not None:
        build, client, mutants = set(), set(), set()
        for row in profile["intervals"]:
            commands = [p["command"] for p in row["processes"]]
            servers = {p["pid"] for p in row["processes"]
                       if p["command"] == ["VBCSCompiler", "-pipename:" + pipe]}
            if any(cmd[:2] == ["dotnet", "build"] for cmd in commands):
                build.update(servers)
            if ["dotnet", "exec", "Rmut.Cli.dll"] in commands:
                client.update(servers)
            if staged and client:
                hosts = {p["pid"] for p in row["processes"] if p["command"] == ["dotnet", "exec", "--depsfile"]}
                if hosts and (servers or ["dotnet", "exec", "Rmut.Cli.dll"] in commands):
                    raise ValueError("Compiler overlapped a staged mutant test")
                mutants.update(hosts)
        if staged:
            if len(mutants) != calls:
                raise ValueError("Incomplete staged testhost samples")
            result["sampled_mutant_hosts"] = len(mutants)
        if len(build) != 1 or client != build:
            raise ValueError("Missing or restarted private build server during classification")
        result["sampled_server_pid"] = next(iter(build))
    return result


def verify_xunit_baseline(log, expected, seed, fresh):
    inventory = log.splitlines().count("Recorded xUnit project inventory from baseline TRX.")
    runs = re.findall(r"^Fresh xUnit baseline matched (\d+) seed project tests\.$", log, re.M)
    if inventory != int(seed) or runs != ([] if seed or fresh else [str(expected)]):
        raise ValueError("Expected project TRX on seed and one full xUnit baseline only on the measured run")
    return int(runs[0]) if runs else 0


def verify_direct_xunit_control(log):
    marker = "Switched xUnit control verified against original project inputs."
    calls = re.findall(r"^Incremental phase xunit control tests: (\d+) calls,", log, re.M)
    if (log.splitlines().count(marker) != 1 or calls != ["1"]
            or "Incremental phase switched control:" in log):
        raise ValueError("Expected one direct xUnit control without a VSTest retry")
    return True


def verify_compiler_shutdown(log, profile=None, *, direct_xunit=False):
    timing = re.findall(r"^Incremental phase pre-control compiler shutdown: (\d+) calls, "
                        r"(\d+\.\d+) elapsed seconds\.$", log, re.M)
    marker = "Private build compiler stopped before switched control."
    if (len(timing) != 1 or timing[0][0] != "1" or log.splitlines().count(marker) != 1
            or log.find(marker) > log.find("Isolated xUnit control matched ")):
        raise ValueError("Expected one compiler shutdown before switched control")
    result = {"seconds": float(timing[0][1])}
    if profile is not None:
        # The baseline uses --runtimeconfig first. The switched control uses
        # --depsfile first and precedes the compiler client and mutants.
        controls = []
        for row in profile["intervals"]:
            commands = [p["command"] for p in row["processes"]]
            console = (["dotnet", "exec", "vstest.console.dll"] in commands
                       and not any(cmd[:2] == ["dotnet", "test"] for cmd in commands))
            if direct_xunit and console:
                raise ValueError("Unexpected switched VSTest retry")
            if direct_xunit and ["dotnet", "exec", "Rmut.Cli.dll"] in commands:
                break
            if (["dotnet", "exec", "--depsfile"] in commands if direct_xunit else console):
                if any(cmd[:1] == ["VBCSCompiler"] or "VBCSCompiler.dll" in cmd for cmd in commands):
                    raise ValueError("Build compiler overlapped switched control")
                controls.append(row)
        if not controls:
            raise ValueError("Missing switched control samples")
        result["sampled_control_peak_bytes"] = max(row["sampled_peak_bytes"] for row in controls)
        result["approx_control_cpu_seconds"] = sum(row["approx_cpu_seconds"] for row in controls)
    return result


def verify_prefix_rejection(log):
    lines = log.splitlines()
    if (lines.count("Changed input prefix rejected cached outcomes before dependency hashing.") != 1
            or [line for line in lines if line.startswith("Outcome cache:")] != ["Outcome cache: invalidated."]
            or "Outcome cache hit." in lines):
        raise ValueError("Expected early invalidation without outcome reuse")
    return True


def verify_baseline_mode(log, mode):
    if (re.findall(r"^Baseline build mode: (.+)$", log, re.M) != [mode]
            or (mode == "Default" and "Incremental phase separate restore:" in log)):
        raise ValueError("Rmut did not use the requested baseline build mode")
    return True


def verify_switched_replay(log, scoped, *, trimmed=False):
    lines = log.splitlines()
    marker = "Switched compilation replayed the full baseline production plan."
    trial = "Switched compilation omitted the verified pinned warning analyzer."
    if (lines.count(marker) != int(scoped and not trimmed)
            or lines.count(trial) != int(scoped and trimmed) or (scoped and (
            lines.count("Incremental compiler replay ready.") != 1 or
            lines.count("Incremental switched build ready.") != 1 or
            "Compiler replay skipped." in log))):
        raise ValueError("Expected the captured production compiler plan for the incremental switched build")
    return scoped


def verify_shared_client(log, expected):
    counts = re.findall(r"^Shared switched and selected SDK client responses: (.*)$", log, re.M)
    if counts != (["9"] if expected else []):
        raise ValueError("Expected one shared client for switched replay and eight selected compilations")
    return 9 if expected else 0


def verify_warning_plans(log, expected):
    marker = "Verified pinned warning analyzer omission in both private baseline projects."
    if log.splitlines().count(marker) != int(expected):
        raise ValueError("Unexpected baseline analyzer configuration")
    return expected


def verify_private_heaps(log, scoped, env, *, replay=False):
    overrides = any(prefix + "GCHeapHardLimit" + heap + unit in env
                    for prefix in ("DOTNET_", "COMPlus_")
                    for heap in ("", "SOH", "LOH", "POH") for unit in ("", "Percent"))
    expected = ([("baseline", "128"), ("switched", "64")]
                if scoped and env.get("RMUT_MEMORY_EDITS") == "1" and not overrides else [])
    if replay:
        expected = expected[:1]
    requests = re.findall(r"^Private (\w+) build requested (\d+) MiB managed heap per process\.$", log, re.M)
    if requests != expected:
        raise ValueError(f"Unexpected private build heap requests {requests}")
    return {phase: int(size) for phase, size in requests}


def verify_build_pgo(log, scoped, env, *, replay=False):
    expected = (1 if replay else 2) if (scoped and env.get("RMUT_MEMORY_EDITS") == "1"
                     and "DOTNET_TieredPGO" not in env and "COMPlus_TieredPGO" not in env) else 0
    counts = re.findall(r"^Private incremental builds requesting TieredPGO=0: (\d+)$", log, re.M)
    if counts != ([str(expected)] if expected else []):
        raise ValueError("Unexpected private build TieredPGO settings")
    return expected


def selected_batch_positions(log, expected_edits, *, staged=False):
    # The pinned SmartEnum selection needs one isolated compile per edit.
    # Strict block probes are separate from these ordinary classifications.
    classified = 0
    positions = []
    for line in log.splitlines():
        if line.startswith("Fresh compile-only classification "):
            classified += 1
        elif line == "Switched batch completed with 2 workers.":
            positions.append(classified)
    expected = [expected_edits] * (expected_edits // 2) if staged else list(range(2, expected_edits + 1, 2))
    if positions != expected:
        raise ValueError("Selected batches did not precede unrelated classifications")
    return positions


def verify_xunit_inventory(log, expected_tests, expected_edits):
    controls = re.findall(r"^Isolated xUnit control matched (\d+) project tests\.$", log, re.M)
    executed = re.findall(r"^Switched execution ([0-9A-F]{64})$", log, re.M)
    isolated = re.findall(r"^Isolated xUnit execution ([0-9A-F]{64})$", log, re.M)
    if (controls != [str(expected_tests)] or len(isolated) != expected_edits or len(set(isolated)) != len(isolated)
            or sorted(executed) != sorted(isolated)):
        raise ValueError("Expected one matching xUnit control and a full suite for every switched edit")
    batches = log.splitlines().count("Switched batch completed with 2 workers.")
    requests = re.findall(r"^Incremental phase batch request: (\d+) calls,", log, re.M)
    if batches != expected_edits // 2 or requests != [str((expected_edits + 1) // 2)]:
        raise ValueError("Selected xUnit edits did not fill the two-worker batches")
    return len(isolated)


def verify_baseline_seed(log, scoped):
    reuse = re.findall(r"^Incremental phase baseline seed reuse: (\d+) calls,", log, re.M)
    if reuse != (["1"] if scoped else []) or (scoped and "Incremental phase snapshot seed:" in log):
        raise ValueError("Expected exactly one reuse of the pre-test baseline instead of another seed build")
    if scoped and log.splitlines().count("Production sources read from the original build.") != 1:
        raise ValueError("Expected one validated source inventory from the baseline build")
    return scoped


def baseline_tasks(log):
    tasks = {}
    for name, count, milliseconds in re.findall(
            r"^Baseline task (\w+): (\d+) calls, (\d+) ms\.$", log, re.M):
        if name in tasks or not int(count):
            raise ValueError(f"Invalid baseline task count for {name}")
        tasks[name] = {"calls": int(count), "elapsed_ms": int(milliseconds)}
    if tasks.get("Csc", {}).get("calls") != 2 or tasks.get("RestoreTask", {}).get("calls") != 1:
        raise ValueError("Missing baseline compiler or restore profile")
    return dict(sorted(tasks.items(), key=lambda item: -item[1]["elapsed_ms"]))


def verify_dependency_passes(log, expected):
    counts = re.findall(r"^Parallel dependency fingerprints: (.*)$", log, re.M)
    if counts != (["2"] if expected else []):
        raise ValueError("Expected both the initial and final parallel dependency checks")
    if not expected:
        return None
    final = re.findall(r"^Incremental phase final cache validation: 1 calls, (\d+\.\d+) elapsed seconds\.$", log, re.M)
    if len(final) != 1 or float(final[0]) <= 0:
        raise ValueError("Missing or repeated final cache validation")
    return {"passes": 2, "final_seconds": float(final[0])}


def verify_concurrent_audit(log, expected):
    windows = {}
    for name in ("concurrent tests and audit", "accepted concurrent audit"):
        rows = re.findall(rf"^Incremental phase {name}: (\d+) calls, (\d+\.\d+) elapsed seconds\.$", log, re.M)
        if [calls for calls, _ in rows] != (["1"] if expected else []):
            raise ValueError(f"Unexpected or missing phase {name}")
        if expected:
            windows[name] = float(rows[0][1])
    if not expected:
        return None
    if not windows["concurrent tests and audit"] or log.splitlines().count("Classification seed fingerprint reconstructed.") != 1:
        raise ValueError("Missing validation of concurrent cache load")
    return {"combined_seconds": windows["concurrent tests and audit"],
            "post_test_validation_seconds": windows["accepted concurrent audit"]}


def request_costs(log, elapsed):
    # These are serial protocol requests. A batch includes its concurrent
    # workers once. Never add nested reset/replay timers to the wall total.
    rows = {}
    for name, calls, seconds in re.findall(
            r"^Incremental phase ((?:baseline|discovery|preparation|batch|fresh) request|block probe|final cache validation): "
            r"(\d+) calls, (\d+\.\d+) elapsed seconds\.$", log, re.M):
        if name in rows or not int(calls):
            raise ValueError(f"Invalid request count for {name}")
        rows[name] = {"calls": int(calls), "elapsed_seconds": float(seconds),
                      "mean_ms": round(float(seconds) * 1000 / int(calls), 3)}
    if not rows:
        return None
    other = elapsed - sum(row["elapsed_seconds"] for row in rows.values())
    if other < -0.001 * len(rows):
        raise ValueError("Request timers exceed measured wall time")
    return {"by_elapsed": sorted(rows, key=lambda key: -rows[key]["elapsed_seconds"]),
            "requests": rows, "other_seconds": round(max(0, other), 4)}


def emission_costs(log, expected, downstream=0, body_rejections=0):
    metrics = {}
    for phase, calls, total, p50, p95 in re.findall(
            r"^Roslyn (inputs|generators|analyzers|emission|downstream client|empty body rejection): (\d+) calls, (\d+\.\d+) ms total, "
            r"(\d+\.\d+) ms p50, (\d+\.\d+) ms p95\.$", log, re.M):
        count = {"downstream client": downstream, "empty body rejection": body_rejections,
                 "emission": expected - body_rejections}.get(phase, expected)
        if not count or phase in metrics or int(calls) != count or not float(p50) <= float(p95) <= float(total):
            raise ValueError(f"Inconsistent Roslyn timings for {phase}")
        metrics[phase] = {"calls": int(calls), "total_ms": float(total), "p50_ms": float(p50), "p95_ms": float(p95)}
    if len(metrics) != 4 + bool(downstream) + bool(body_rejections):
        raise ValueError("Missing Roslyn phase timings")
    return metrics


def compiler_costs(log, emitted, rejected, downstream):
    expected = {key: count for key, count in (("emitted", emitted), ("rejected", rejected),
                                               ("downstream", downstream)) if count}
    rows = {}
    for route, calls, cpu, jit, allocated in re.findall(
            r"^Compiler cost (\w+): (\d+) calls, CPU (\d+\.\d+) ms, JIT (\d+\.\d+) ms, allocated (\d+) bytes\.$",
            log, re.M):
        if route in rows or expected.get(route) != int(calls):
            raise ValueError(f"Inconsistent compiler costs for {route}")
        rows[route] = {"calls": int(calls), "cpu_ms": float(cpu), "jit_ms": float(jit),
                       "allocated_bytes": int(allocated), "cpu_ms_per_call": round(float(cpu) / int(calls), 3)}
    if rows.keys() != expected.keys():
        raise ValueError("Incomplete compiler costs")
    return rows


def reference_savings(log, emitted, materialized):
    rows = re.findall(r"^Compiler repeated references: (\d+), (\d+) raw bytes omitted\.$", log, re.M)
    # Pinned workload. Each successful non-materialized edit must match
    # the baseline, and only the first sends the actual reference image.
    expected = emitted - materialized - 1
    if len(rows) != 1 or expected <= 0 or int(rows[0][0]) != expected:
        raise ValueError("Unexpected number of repeated production references")
    size, remainder = divmod(int(rows[0][1]), expected)
    if not size or remainder:
        raise ValueError("Inconsistent repeated reference sizes")
    return {"repeated": expected, "reference_bytes": size, "raw_bytes_saved": size * expected}


def compiler_windows(log, calls):
    checkpoints = re.findall(
        r"^Compiler checkpoint (\d+): CPU (\d+\.\d+) ms, JIT (\d+\.\d+) ms, "
        r"(\d+) methods, (\d+) IL bytes, GC (\d+\.\d+) ms\.$", log, re.M)
    if [int(row[0]) for row in checkpoints] != sorted({1, *range(32, calls, 32), calls}):
        raise ValueError("Missing or repeated compiler checkpoint")
    windows = []
    previous = (0, 0, 0, 0, 0, 0)
    for count, cpu, jit, methods, il, pause in checkpoints:
        current = int(count), float(cpu), float(jit), int(methods), int(il), float(pause)
        n, cpu_ms, jit_ms, compiled, size, gc_ms = [a - b for a, b in zip(current, previous)]
        if min(cpu_ms, jit_ms, compiled, size, gc_ms) < 0:
            raise ValueError("Compiler counters decreased")
        windows.append({"through_call": current[0], "calls": n, "cpu_ms_per_call": round(cpu_ms / n, 3),
                        "jit_ms": round(jit_ms, 2), "compiled_methods": compiled, "il_bytes": size,
                        "gc_pause_ms": round(gc_ms, 2)})
        previous = current
    return windows


def compiler_gc(log, calls, *, compact):
    rows = re.findall(r"^Compiler GC: (\d+) responses, (\d+\.\d+) ms paused, "
                      r"(\d+) bytes max observed committed, (\d+) bytes available\.$", log, re.M)
    if len(rows) != 1 or int(rows[0][0]) != calls:
        raise ValueError("Missing or incomplete compiler GC samples")
    _, paused, committed, available = rows[0]
    if not int(committed) or not int(available) or (compact and int(available) != 96 * 1024 * 1024):
        raise ValueError("Unexpected compiler GC memory budget")
    return {"responses": calls, "pause_ms": float(paused), "max_observed_committed_bytes": int(committed),
            "available_bytes": int(available)}


def compiler_counters(log):
    rows = re.findall(
        r"^Compiler client through last edit: PGO (disabled|inherited), JIT (\d+\.\d+) ms, "
        r"allocated (\d+) bytes, collections (\d+)/(\d+)/(\d+)\.$", log, re.M)
    if len(rows) != 1 or not int(rows[0][2]):
        raise ValueError("Missing or invalid compiler runtime counters")
    pgo, jit, allocated, *collections = rows[0]
    return {"tiered_pgo": pgo, "jit_ms": float(jit), "allocated_bytes": int(allocated),
            "collections_by_generation": list(map(int, collections))}


def verify_downstream_analyzers(log, expected):
    counts = re.findall(r"^Downstream requests omitting verified warning-only SonarAnalyzer\.CSharp: (\d+)$", log, re.M)
    if counts != ([str(expected)] if expected else []):
        raise ValueError("Unexpected number of downstream warning-only analyzer omissions")
    return expected


def verify_memory_edits(log, production, downstream, body_rejections=0, cached_probes=False):
    def calls(phase):
        counts = re.findall(rf"^Incremental phase {phase}: (\d+) calls,", log, re.M)
        if not counts and not downstream and cached_probes and phase in ("materialized classification", "verified compile reset"):
            return 0
        if len(counts) != 1 or not int(counts[0]):
            raise ValueError(f"Expected a single {phase} count")
        return int(counts[0])

    # Strict probes can resume after the last normal classification. Derive
    # boundaries from observed work rather than assuming a single probe batch.
    phases = []
    for line in log.splitlines():
        if re.match(r"^(Block probe|Mixed block probe|Isolated pattern probe|Mixed binary probe) .*\]:", line):
            if not cached_probes:
                phases.append("probe")
        elif line.startswith("Fresh compile-only classification "):
            phases.append("disk" if "changed reference" in line else "ordinary")
    expected = sum(a == b and a != "disk" for a, b in zip(phases, phases[1:]))
    edits = calls("in-memory classification")
    attached = re.findall(r"^Roslyn attached analyzer requests: (\d+)$", log, re.M)
    if attached != [str(production - body_rejections)]:
        raise ValueError("Expected attached analyzers for every full emission")
    materialized = calls("materialized classification")
    if materialized != downstream:
        raise ValueError("Expected materialized production outputs for every downstream check")
    retained = calls("retained memory plan")
    if (len(phases) != production or phases.count("disk") != downstream
            or edits != production - downstream or retained != expected
            or calls("snapshot reset") != production
            or calls("verified compile reset") + retained + 1 != production):
        raise ValueError("Incomplete in-memory production classifications or workspace checks")
    validation = {}
    for phase in ("pre-compile validation", "post-compile validation"):
        rows = re.findall(rf"^Incremental phase {phase}: (\d+) calls, (\d+\.\d+) elapsed seconds\.$", log, re.M)
        if len(rows) != 1 or calls(phase) != production:
            raise ValueError(f"Incomplete {phase} timings")
        validation[phase] = float(rows[0][1])
    return {"edits": edits, "materialized": materialized, "retained": retained,
            "validation_seconds": validation}


def verify_snapshot_route(log, expected_downstream=0, expected_reuse=0):
    if log.splitlines().count("Fresh snapshot used output paths captured during compilation.") != 1:
        raise ValueError("Expected output paths from a single snapshot build")
    clients = re.findall(r"^Incremental phase persistent compiler client: ([0-9]+) calls,", log, re.M)
    downstream = re.findall(r"^Incremental phase verified downstream replay: ([0-9]+) calls,", log, re.M)
    reuse = re.findall(r"^Incremental phase verified downstream reuse: ([0-9]+) calls,", log, re.M)
    if reuse != ([str(expected_reuse)] if expected_reuse else []):
        raise ValueError("Unexpected number of verified downstream reference matches")
    expected_downstream -= expected_reuse
    if downstream != ([str(expected_downstream)] if expected_downstream else []):
        raise ValueError("Unexpected number of verified downstream compiler replays")
    classified = re.findall(
        r"^Incremental phase (?:verified block probe replay|verified compiler replay|compiler replay rejection): ([0-9]+) calls,",
        log, re.M)
    if (len(clients) != 1 or not classified or int(clients[0]) == 0
            or int(clients[0]) != sum(map(int, classified)) + expected_downstream
            or "Incremental phase compiler replay fallback:" in log):
        raise ValueError("Expected every isolated compiler replay to use the persistent client without fallback")
    return int(clients[0])


def invoke(tool, args, spec, workspace, directory, *, seed=False, fresh=False):
    command, cwd, report = tool_command(tool, args, spec, workspace, directory, seed=seed, fresh=fresh)
    result = {"command": command, "cwd": str(cwd)}
    records = {}
    try:
        result.update(execute(command, cwd, directory / "tool.log", args.timeout,
                              args.cgroup if not seed and not fresh else None,
                              profile=getattr(args, "memory_profile", False) and not seed and not fresh))
        log = (directory / "tool.log").read_text()
        if tool == "stryker":
            report = workspace.parent / "reports" / "mutation-report.json"
            if not report.is_file():
                raise ValueError("Stryker did not write a JSON report")
            if seed:
                report = report.rename(directory / "mutation-report.json")
            data = json.loads(report.read_text())
            records = stryker_records(data, workspace, spec["project"])
            if args.scenario == "incremental":
                result["baseline_loaded"] = "Found baseline report for current branch benchmark-base" in log
                if "max of 2 parallel testsessions" not in log:
                    raise ValueError("Stryker did not confirm the two-worker budget")
                changes = re.findall(r"\b(\d+) files changed\b", log)
                result["git_changed_files"] = int(changes[-1]) if changes else None
                result["reused_outcomes"] = sum(row["reason"] == "Result based on previous run"
                                                for row in records.values())
            if args.workload == "smart-enum":
                result["block_filter"] = stryker_block_filter_audit(data)
        else:
            data = json.loads(report.read_text())
            if baseline_mode := spec.get("require_baseline_build"):
                result["baseline_build"] = verify_baseline_mode(log, baseline_mode)
            reported = spec.get("reported_outcomes", False)
            records = rmut_records(data, workspace, raw=not reported)
            if reported:
                raw = rmut_records(data, workspace)
                result["raw_mutants"] = [{"identity": list(key), **value} for key, value in sorted(raw.items())]
                if args.scenario == "incremental":
                    if (seed or fresh) and "Switched batch completed with 2 workers." not in log:
                        raise ValueError("Rmut did not confirm the two-worker budget")
                    state = re.search(r"^Outcome cache: (empty|matched|invalidated|unreadable)\.$", log, re.M)
                    result["mutant_ids"] = sorted(mutant["id"] for mutant in data["mutants"])
                    result["cache_state"] = state[1] if state else None
                    result["reused_outcomes"] = log.splitlines().count("Outcome cache hit.")
                scoped = args.scenario == "incremental" and not seed and not fresh
                if ENV.get("RMUT_BASELINE_CLASSIFICATION") == "1":
                    result["baseline_seed"] = verify_baseline_seed(log, scoped)
                reused = 166 if scoped and ENV.get("RMUT_TRUST_MESSAGE_EDITS") == "1" else 0
                result["shared_client_responses"] = verify_shared_client(
                    log, scoped and ENV.get("RMUT_SHARE_SWITCHED_CLIENT") == "1")
                result["trimmed_baseline_warnings"] = verify_warning_plans(
                    log, scoped and ENV.get("RMUT_TRIM_BASELINE_WARNINGS") == "1")
                result["parallel_digests"] = verify_dependency_passes(log, scoped and ENV.get("RMUT_PARALLEL_DIGESTS") == "1")
                result["concurrent_audit"] = verify_concurrent_audit(log, scoped and ENV.get("RMUT_OVERLAP_AUDIT") == "1")
                cached_probes = scoped and ENV.get("RMUT_TRUST_PROBES") == "1"
                if log.count("Reused strict ") != (19 if cached_probes else 0):
                    raise ValueError("Incomplete or unexpected strict probe reuse")
                reused_errors = 56 if scoped and ENV.get("RMUT_TRUST_REJECTIONS") == "1" else 0
                if log.count("Reused rejection ") != reused_errors:
                    raise ValueError("Incomplete or unexpected rejection reuse")
                if log.count("Reused compilation ") != reused:
                    raise ValueError("Incomplete or unexpected compilation reuse")
                projects = 11 if scoped and ENV.get("RMUT_TRUST_PROJECT_BUILDS") == "1" else 0
                if log.count("Reused project ") != projects:
                    raise ValueError("Incomplete or unexpected downstream build reuse")
                if projects:
                    if spec["expected_downstream_replays"] != projects or not cached_probes:
                        raise ValueError("Expected complete downstream reuse with strict probes")
                    reused += projects
                    spec = dict(spec, expected_downstream_replays=0, expected_local_reference_matches=0)
                replay = False
                if ENV.get("RMUT_MEMORY_EDITS") == "1":
                    trimmed = scoped and ENV.get("RMUT_TRIM_SWITCHED_WARNINGS") == "1"
                    replay = verify_switched_replay(log, scoped, trimmed=trimmed)
                    result["trimmed_switched_warnings"] = trimmed
                    result["switched_production_replay"] = replay
                if ENV.get("RMUT_COMPACT_INCREMENTAL_BUILD") == "1":
                    marker = "Private incremental build requested GCConserveMemory=9."
                    if log.splitlines().count(marker) != int(scoped):
                        raise ValueError("Expected compact private builds only for incremental classification")
                    result["compact_build"] = scoped
                    result["private_heap_mib"] = verify_private_heaps(log, scoped, ENV, replay=replay)
                    result["builds_without_tiered_pgo"] = verify_build_pgo(log, scoped, ENV, replay=replay)
                if spec.get("verify_warning_analyzer"):
                    marker = "Compile-only replay omitted verified warning-only SonarAnalyzer.CSharp."
                    if log.splitlines().count(marker) != int(scoped):
                        raise ValueError("Expected warning-only analyzer omission only for incremental classification")
                    result["omitted_warning_analyzer"] = scoped
                minimum = 0 if scoped else spec.get("minimum_full_run_switches", 1)
                result["switched_mutants"] = switched_count(log, data["mutants"], minimum)
                result["fresh_fallback_reasons"] = dict(Counter(re.findall(
                    r"^Fresh fallback [A-F0-9]{64}: (.+)$", log, re.M)))
                result["required_classification_builds"] = sum(
                    bool(re.match(r"^(Block probe |Mixed block probe |Isolated pattern probe |Mixed binary probe |Default return retry )", line))
                    and "[" in line for line in log.splitlines()
                )
                if ENV.get("RMUT_MEMORY_EDITS") == "1" and spec.get("require_xunit_inventory"):
                    result["direct_baseline_tests"] = verify_xunit_baseline(
                        log, spec["require_xunit_inventory"], seed, fresh)
                if scoped and spec.get("require_xunit_inventory"):
                    result["isolated_xunit_runs"] = verify_xunit_inventory(log, spec["require_xunit_inventory"], spec["expected_xunit_runs"])
                if scoped and spec.get("require_captured_snapshot"):
                    result["request_costs"] = request_costs(log, result["elapsed_seconds"])
                    if ENV.get("RMUT_PROFILE_BUILD") == "1":
                        result["baseline_tasks"] = baseline_tasks(log)
                    result["persistent_compilations"] = verify_snapshot_route(
                        log, spec.get("expected_downstream_replays", 0),
                        spec.get("expected_local_reference_matches", 0) if ENV.get("RMUT_LOCAL_COMPILER") == "1" else 0)
                if scoped and spec.get("require_warm_compiler"):
                    if ENV.get("RMUT_WARM_SELECTED") == "1":
                        profile = (json.loads((directory / "process-intervals.json").read_text())
                                   if getattr(args, "memory_profile", False) else None)
                        staged = ENV.get("RMUT_STAGE_SELECTED") == "1"
                        result["selected_server"] = verify_selected_server(
                            log, result["persistent_compilations"], profile, staged=staged)
                        result["prefix_rejection"] = verify_prefix_rejection(log)
                        result["direct_xunit_control"] = verify_direct_xunit_control(log)
                        result["classifications_before_batches"] = selected_batch_positions(log, spec["expected_xunit_runs"], staged=staged)
                    elif ENV.get("RMUT_LOCAL_COMPILER") == "1":
                        emissions = spec["expected_incremental_emissions"] - reused if ENV.get("RMUT_INCREMENTAL_EMIT") == "1" else 0
                        rejections = spec["expected_incremental_rejections"] - reused_errors if emissions else 0
                        if cached_probes:
                            emissions -= 10
                            rejections -= 9
                        result["local_compilations"] = verify_local_compiler(
                            log, result["persistent_compilations"], emissions, rejections)
                        body_rejections = 36 if ENV.get("RMUT_EMPTY_BODY_REJECTION") == "1" else 0
                        if emissions:
                            result["roslyn_costs"] = emission_costs(
                                log, emissions + rejections, result["persistent_compilations"] - emissions - rejections, body_rejections)
                        result["incremental_rejections"] = rejections
                        result["incremental_emissions"] = emissions
                        if ENV.get("RMUT_MEMORY_EDITS") == "1":
                            profile = (json.loads((directory / "process-intervals.json").read_text())
                                       if getattr(args, "memory_profile", False) else None)
                            result["downstream_analyzer_omissions"] = verify_downstream_analyzers(
                                log, spec["expected_downstream_replays"] - spec["expected_local_reference_matches"])
                            result["prefix_rejection"] = verify_prefix_rejection(log)
                            result["direct_xunit_control"] = verify_direct_xunit_control(log)
                            result["compiler_shutdown"] = verify_compiler_shutdown(log, profile, direct_xunit=True)
                            result["classifications_before_batches"] = selected_batch_positions(
                                log, spec["expected_xunit_runs"])
                            result["compiler_costs"] = compiler_costs(
                                log, emissions, rejections, result["persistent_compilations"] - emissions - rejections)
                            result["compiler_through_last_edit"] = compiler_counters(log)
                            result["reference_savings"] = reference_savings(
                                log, emissions, spec["expected_downstream_replays"])
                            result["compiler_windows"] = compiler_windows(log, result["persistent_compilations"])
                            result["compiler_gc"] = compiler_gc(log, result["persistent_compilations"],
                                                                compact=bool(result.get("private_heap_mib")))
                            result["compiler_client_seconds"] = compiler_client_seconds(
                                log, result["persistent_compilations"])
                            result["memory_edits"] = verify_memory_edits(
                                log, spec["expected_production_compiles"] - reused - reused_errors - (19 if cached_probes else 0),
                                spec["expected_downstream_replays"], body_rejections, cached_probes)
                        if ENV.get("RMUT_COMPILER_AUDIT") == "1":
                            result["compiler_audit"] = verify_compiler_audit(log, spec["expected_production_compiles"])
                    else:
                        result["baseline_compiler_pipe"] = verify_warm_compiler(log)
                if not result["required_classification_builds"]:
                    raise ValueError("The installed tool did not use switching and required classification.")
            if spec.get("require_switched") and not seed:
                log = (directory / "tool.log").read_text()
                switched_ids = re.findall(r"^Switched execution ([a-fA-F0-9]{64})$", log, re.M)
                if spec.get("require_incremental"):
                    result["incremental_build"] = "Incremental switched build ready." in log.splitlines()
                    if not result["incremental_build"]:
                        raise ValueError("Rmut did not use the incremental switched build")
                if spec.get("require_direct_vstest"):
                    result["direct_vstest"] = "Direct VSTest console ready." in log.splitlines()
                    if not result["direct_vstest"]:
                        raise ValueError("Rmut did not use the direct VSTest console")
                if expected_batches := spec.get("require_parallel_batches"):
                    result["parallel_batches"] = log.splitlines().count("Switched batch completed with 2 workers.")
                    if result["parallel_batches"] != expected_batches:
                        raise ValueError("Rmut did not complete the expected two-worker batches")
                if spec.get("require_parallel_control"):
                    result["parallel_control"] = "Switched control completed with a speculative mutant." in log.splitlines()
                    if not result["parallel_control"]:
                        raise ValueError("Rmut did not complete the switched control alongside a mutant")
                if spec.get("require_compiler_replay"):
                    result["compiler_replay"] = "Incremental compiler replay ready." in log.splitlines()
                    if not result["compiler_replay"]:
                        raise ValueError("Rmut did not use the captured compiler arguments")
                if spec.get("require_captured_discovery"):
                    result["captured_discovery"] = "Production sources read from the original build." in log.splitlines()
                    if not result["captured_discovery"]:
                        raise ValueError("Rmut did not use production sources captured by the original build")
                expected_ids = [mutant["id"] for mutant in data["mutants"]]
                result["switched_mutants"] = len(switched_ids)
                if sorted(switched_ids) != sorted(expected_ids):
                    raise ValueError("Rmut did not use switched execution for every mutant")
        if records and not any(row["outcome"] != "ignored" for row in records.values()):
            raise ValueError("Mutation report contained only exclusions")
        if not records:
            raise ValueError("Mutation report contained no mutants or exclusions")
        result["report"] = str(report)
        result["mutants"] = [
            {"identity": list(key), **record} for key, record in sorted(records.items())
        ]
        expected_count = spec.get("expected_edits")
        if expected_count is not None and len(records) != expected_count:
            raise ValueError(f"Expected {expected_count} edits, observed {len(records)}")
        expected_exit = int(tool == "rmut" and spec.get("reported_outcomes", False)
                            and any(row["outcome"] not in {"killed", "survived"} for row in records.values()))
        if result["exit_code"] != expected_exit:
            result["error"] = f"Tool exited with status {result['exit_code']}; expected {expected_exit}"
    except (OSError, ValueError, KeyError, IndexError, TypeError, TimeoutError,
            subprocess.SubprocessError) as error:
        result["error"] = str(error)
    return result, records


def compiler_client_seconds(log, expected):
    rows = re.findall(r"^Incremental phase persistent compiler client: (\d+) calls, "
                      r"(\d+\.\d+) elapsed seconds\.$", log, re.M)
    if len(rows) != 1 or int(rows[0][0]) != expected:
        raise ValueError("Missing or inconsistent persistent compiler timing")
    return float(rows[0][1])


def compiler_budget(pair):
    """Estimate the remaining gap if all serial compiler calls cost zero."""
    candidate = pair["rmut"]
    # Client time nests inside fresh requests and probes. CPU counters
    # already include background GC/JIT through the last client response.
    rows = candidate["compiler_costs"]
    client = candidate["persistent_compilations"]
    if sum(row["calls"] for row in rows.values()) != client:
        raise ValueError("Compiler route counts disagree with client calls")
    costs = {"elapsed_seconds": candidate["compiler_client_seconds"],
             "cpu_seconds": sum(row["cpu_ms"] for row in rows.values()) / 1000}
    result = {}
    for metric, cost in costs.items():
        total = candidate[metric]
        limit = pair["stryker"][metric] * GATES[metric]
        if not 0 <= cost <= total or total <= 0:
            raise ValueError(f"Invalid compiler cost for {metric}")
        result[metric] = {
            "budget": limit, "compiler": cost, "compiler_fraction": cost / total,
            "savings_needed": max(0, total - limit),
            "savings_needed_outside_compiler": max(0, total - cost - limit),
        }
    if audit := candidate.get("classification_audit"):
        # The request timers include all nested compiler and workspace costs.
        # Keep this projection separate from the compiler-only estimate above.
        wall = result["elapsed_seconds"]
        remaining = candidate["elapsed_seconds"]
        scenarios = {}
        for label, key, phase in (("edits", "unchanged_request_seconds", "fresh request"),
                                  ("edits_and_probes", "probe_seconds", "block probe")):
            seconds = audit[key]
            if not 0 <= seconds <= candidate["request_costs"]["requests"][phase]["elapsed_seconds"] + 0.001:
                raise ValueError(f"Audit timing exceeds {phase} duration")
            remaining -= seconds
            scenarios[label] = {"remaining_seconds": remaining,
                                "additional_savings_needed": max(0, remaining - wall["budget"])}
        wall["zero_cost_scenarios"] = scenarios
    # Peak memory is simultaneous and cannot be decomposed by subtraction.
    result["peak_memory_bytes"] = {
        "savings_needed": max(0, candidate["peak_memory_bytes"] -
                              int(pair["stryker"]["peak_memory_bytes"] * GATES["peak_memory_bytes"]))}
    return result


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


def package_payload_hash(launcher, package, version):
    archive = launcher.parent / ".store" / package / version / package / version / f"{package}.{version}.nupkg"
    with zipfile.ZipFile(archive) as contents:
        files = [(name, hashlib.sha256(contents.read(name)).hexdigest())
                 for name in sorted(contents.namelist()) if name.startswith("tools/") and not name.endswith("/")]
    if not files:
        raise ValueError(f"No tool payload in {archive.name}")
    return hashlib.sha256(json.dumps(files).encode()).hexdigest()


WARNING_FLAGS = ("RMUT_TRIM_BASELINE_WARNINGS", "RMUT_TRIM_SWITCHED_WARNINGS")


def run_warning_control(args, spec, pair_dir):
    # A different environment invalidates the seed fingerprint. Start with an
    # independent checkout and cache, using the same installed launcher.
    original = {key: ENV[key] for key in WARNING_FLAGS}
    try:
        ENV.update(dict.fromkeys(WARNING_FLAGS, "0"))
        result, _ = run_tool("rmut", args, spec, pair_dir / "standard")
        return result
    finally:
        ENV.update(original)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=["compare", "measure"])
    parser.add_argument("workload")
    parser.add_argument("--manifest", type=Path, default=ROOT / "benchmarks/workloads.json")
    parser.add_argument("--stryker", type=Path, required=True)
    parser.add_argument("--rmut", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--cgroup", type=Path)
    parser.add_argument("--checkout", type=Path)
    parser.add_argument("--scenario", choices=["clean", "incremental"], default="clean")
    parser.add_argument("--pair-index", type=int, choices=range(1, 7))
    parser.add_argument("--pairs", type=int, default=5)
    parser.add_argument("--warmups", type=int, default=1)
    parser.add_argument("--memory-profile", action="store_true")
    parser.add_argument("--timeout", type=int, default=900)
    args = parser.parse_args()
    args.measure = args.mode == "measure"
    verify_warnings = ENV.get("RMUT_VERIFY_WARNING_CONTROL") == "1"
    if verify_warnings and (args.pair_index is None or args.workload != "smart-enum-matched-incremental"
                            or any(ENV.get(key) != "1" for key in WARNING_FLAGS)):
        parser.error("Warning control requires a matched incremental pair with both warning filters")
    if ENV.get("RMUT_COMPILER_AUDIT") == "1" and (
            args.measure or args.pair_index is not None or args.scenario != "incremental"
            or args.workload != "smart-enum-matched-incremental" or ENV.get("RMUT_LOCAL_COMPILER") != "1"):
        parser.error("Compiler auditing requires a standalone SmartEnum incremental local host comparison")
    if ENV.get("RMUT_WARM_SELECTED") == "1":
        if (ENV.get("RMUT_TRUST_PROJECT_BUILDS") != "1" or ENV.get("RMUT_MEMORY_EDITS") != "1"
                or ENV.get("RMUT_LOCAL_COMPILER") == "1" or ENV.get("RMUT_INCREMENTAL_EMIT") == "1"
                or args.measure or args.scenario != "incremental"
                or (args.pair_index is not None and ENV.get("RMUT_STAGE_SELECTED") != "1")
                or args.workload != "smart-enum-matched-incremental"):
            parser.error("Warm selected builds require incremental project reuse and staging for repeated pairs")
    elif ENV.get("RMUT_MEMORY_EDITS") == "1" and ENV.get("RMUT_INCREMENTAL_EMIT") != "1":
        parser.error("In-memory edits require incremental emission")
    if ENV.get("RMUT_INCREMENTAL_EMIT") == "1" and (
            ENV.get("RMUT_COMPILER_AUDIT") == "1" or args.scenario != "incremental"
            or args.workload != "smart-enum-matched-incremental" or ENV.get("RMUT_LOCAL_COMPILER") != "1"):
        parser.error("Incremental emission needs the SmartEnum local host without simultaneous auditing")
    if args.memory_profile and (args.measure or args.pair_index is not None or args.cgroup is None):
        parser.error("Memory sampling requires a standalone comparison with cgroup accounting")
    if args.measure and (args.cgroup is None or args.pairs < 5 or args.warmups < 1):
        parser.error("measure requires --cgroup, at least five pairs and at least one warmup pair")
    if args.pair_index is not None and (args.measure or args.scenario != "incremental" or args.cgroup is None):
        parser.error("--pair-index requires incremental compare mode with cgroup measurement")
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
    if any((parent / ".git").exists() for parent in args.output.parents):
        parser.error("--output must be outside Git checkouts so the workload has its own project root")
    if args.measure and spec.get("comparison_only"):
        parser.error(f"Workload is limited to compare mode: {spec['comparison_only']}")
    if "source" in spec and args.output.is_relative_to((ROOT / spec["source"]).resolve()):
        parser.error("--output must be outside the fixture source")
    if "source" not in spec and args.checkout is None:
        parser.error(f"Provide --checkout containing the frozen revision {spec['revision']}")
    if args.scenario == "incremental":
        if not all(spec.get(key) for key in (
            "stryker_seed_config", "stryker_config", "rmut_seed_args", "rmut_args",
            "rmut_fresh_args", "cache_inputs", "incremental_patch",
        )):
            parser.error("incremental comparison requires seed and measured configuration for both tools")

    if args.scenario == "clean" and spec.get("incremental_patch"):
        parser.error("This workload requires --scenario incremental")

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
        "source_sha256": source_hash(args.output / "input"),
        "stryker_tool": version.strip(), "rmut_tool": rmut_version.strip(),
        "dotnet": subprocess.check_output(["dotnet", "--info"], env=ENV, text=True, timeout=30),
        "host": list(os.uname()), "affinity": sorted(os.sched_getaffinity(0)),
        "load_average": os.getloadavg(), "cache": "shared NuGet cache, fresh source per run",
        "dotnet_environment": {key: ENV[key] for key in (
            "DOTNET_CLI_USE_MSBUILD_SERVER", "MSBUILDDISABLENODEREUSE", "UseSharedCompilation",
        )},
        "dotnet_runtime_overrides": {key: ENV[key] for key in (
            "DOTNET_ROOT", "DOTNET_GCRegionRange", "DOTNET_GCHeapHardLimit",
            "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT", "DOTNET_ROLL_FORWARD",
        ) if key in ENV},
        "memory_profile": args.memory_profile,
        "experiment_flags": {key: value for key, value in ENV.items() if key.startswith("RMUT_")
                             and value in ("0", "1")},
        "compiler_audit": ENV.get("RMUT_COMPILER_AUDIT") == "1",
        "incremental_emit": ENV.get("RMUT_INCREMENTAL_EMIT") == "1",
        "parallel_digests": ENV.get("RMUT_PARALLEL_DIGESTS") == "1",
        "stage_selected": ENV.get("RMUT_STAGE_SELECTED") == "1",
        "warm_selected": ENV.get("RMUT_WARM_SELECTED") == "1",
        "memory_edits": ENV.get("RMUT_MEMORY_EDITS") == "1" and ENV.get("RMUT_WARM_SELECTED") != "1",
        "cgroup": str(args.cgroup) if args.cgroup is not None else None,
        "tool_payload_sha256": {
            "stryker": package_payload_hash(args.stryker, "dotnet-stryker", STRYKER_VERSION),
            "rmut": package_payload_hash(args.rmut, "rmut", candidate_version[1]),
        },
        "package_sha256": {
            "stryker": package_hash(args.stryker, "dotnet-stryker", STRYKER_VERSION),
            "rmut": package_hash(args.rmut, "rmut", candidate_version[1]),
        },
    })

    if args.scenario == "incremental":
        edited = args.output / "edited-input"
        shutil.copytree(args.output / "input", edited, symlinks=True)
        patch = args.manifest.resolve().parent / spec["incremental_patch"]
        subprocess.run(["git", "apply", str(patch)], cwd=edited, check=True)
        write_json(args.output / "edited-source.json", {"sha256": source_hash(edited)})

    if args.cgroup is not None:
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
    indices = range(warmups + repeats) if args.pair_index is None else [args.pair_index - 1]
    for index in indices:
        pair_started = time.monotonic()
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
        same = stable and not any(diff.values()) and all("error" not in row for row in samples.values())
        pair = {"index": index + 1, "warmup": index < warmups or args.pair_index == 1,
                "complete_pair_elapsed_seconds": time.monotonic() - pair_started, "order": order, "equivalent": same,
                "stable": stable, "differential": diff, **samples}
        if spec.get("reported_outcomes") and "raw_mutants" in samples["rmut"]:
            raw = raw_records(samples["rmut"])
            pair["raw_differential"] = differential(records["stryker"], raw)
            pair["outcome_agreement"] = {
                "raw": outcome_agreement(records["stryker"], raw),
                "reported": outcome_agreement(records["stryker"], records["rmut"]),
            }
        if args.scenario == "incremental":
            pair["reused_outcomes"] = {tool: samples[tool].get("reused_outcomes") for tool in TOOLS}
            if all("fresh" in samples[tool] and "mutants" in samples[tool]["fresh"] for tool in TOOLS):
                fresh_reports = [{tuple(row["identity"]): row for row in samples[tool]["fresh"]["mutants"]}
                                 for tool in TOOLS]
                pair["fresh_control_differential"] = differential(*fresh_reports)
                pair["equivalent"] = same = (same and not any(pair["fresh_control_differential"].values())
                    and samples["stryker"]["changed_sources"] == samples["rmut"]["changed_sources"])
        if same and args.cgroup is not None and "compiler_client_seconds" in samples["rmut"]:
            pair["compiler_budget"] = compiler_budget(pair)
        if same and verify_warnings:
            pair["standard"] = run_warning_control(args, spec, pair_dir)
            if "error" in pair["standard"]:
                pair["equivalent"] = same = False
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
    if spec.get("reported_outcomes"):
        summary["outcome_agreement_by_pair"] = [
            {"pair": pair["index"], "warmup": pair["warmup"], **pair["outcome_agreement"]}
            for pair in all_pairs if "outcome_agreement" in pair
        ]
    if args.measure and equivalent:
        measured = [pair for pair in all_pairs if not pair["warmup"]]
        summary["performance"] = summarize(measured)
    write_json(args.output / "summary.json", summary)
    print(json.dumps(summary, indent=2))
    passed = equivalent and (
        not args.measure or all(row["verdict"] == "pass" for row in summary["performance"].values())
    )
    return 0 if passed else 1


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError, KeyError, subprocess.SubprocessError) as error:
        print(f"Benchmark failed: {error}", file=sys.stderr)
        sys.exit(2)
