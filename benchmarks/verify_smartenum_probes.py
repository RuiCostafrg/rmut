#!/usr/bin/env python3
"""Measure installed SmartEnum runs with optional and required block probes."""
import argparse
from collections import Counter
import json
from pathlib import Path
import re
import shutil
import subprocess

from reports import rmut_records
from run import ENV, ROOT, execute, extract_source, preflight, source_hash, write_json
from verify_smartenum_runtime import observed_mutant_outcome


PROBE_LINE = re.compile(r"^Block probe (.+) \[([A-F0-9 ]+)\]: (\w+)$", re.M)


def server_activity(tool_log, roslyn_log):
    pipe = re.search(r"^Block probe compiler pipe: (rmut-[a-f0-9]+)$", tool_log, re.M)
    if not pipe:
        return {}
    pipe = pipe[1]
    requests = Counter()
    compiler_clients = set()
    for line in roslyn_log.open(errors="replace"):
        if "Attempting to create process" in line and f"-pipename:{pipe}" in line:
            requests["start_attempts"] += 1
        client = re.search(r"\bID=(MSBuild|csc) (\d+) ", line)
        if not client:
            continue
        if f"Named pipe '{pipe}' connected" in line:
            compiler_clients.add(client.groups())
        if client.groups() not in compiler_clients:
            continue
        if ((client[1] == "MSBuild" and "server - server processed compilation" in line)
                or (client[1] == "csc" and "Server compilation completed: Completed" in line)):
            requests["processed"] += 1
            requests[client[1]] += 1
    return dict(requests)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("checkout", "rmut", "reference-rmut", "output", "cgroup"):
        parser.add_argument(f"--{name}", type=lambda value: Path(value).resolve(), required=True)
    args = parser.parse_args()
    args.output.mkdir()
    preflight(args.cgroup, args.output)
    manifest = ROOT / "benchmarks/workloads.json"
    workloads = json.loads(manifest.read_text())
    spec = workloads["smart-enum"]
    frozen = args.output / "input"
    extract_source(spec, frozen, args.checkout, manifest)
    frozen_hash = source_hash(frozen)

    runtime = workloads["switched-compiler-replay"]["rmut_args"].copy()
    runtime[runtime.index("--switched-test-assembly") + 1] = "bin/Debug/net10.0/SmartEnum.UnitTests.dll"
    summary = {"revision": spec["revision"], "patched_input_sha256": frozen_hash, "runs": {}}
    outcomes = {}
    groups = {}
    for mode in ("compile", "compile-private-server", "reference-off", "off"):
        directory = args.output / mode
        workspace = directory / "source"
        shutil.copytree(frozen, workspace, symlinks=True)
        assert source_hash(workspace) == frozen_hash
        report = directory / "rmut.json"
        log = directory / "tool.log"
        roslyn = directory / "roslyn.log"
        reference = mode == "reference-off"
        executable = args.reference_rmut if reference else args.rmut
        probe_mode = "off" if reference else mode
        command = [str(executable), "run", "--project", spec["project"], "--test-project", spec["test_project"],
                   "--json", str(report), "--discovery", "stryker", "--block-probes", probe_mode,
                   "--fresh-build", "incremental-private-server", *runtime]
        print(f"Running {mode}", flush=True)
        if probe_mode == "off":
            ENV.pop("RoslynCommandLineLogFile", None)
        else:
            ENV["RoslynCommandLineLogFile"] = str(roslyn)
        row = summary["runs"][mode] = {"command": command}
        try:
            row.update(execute(command, workspace, log, timeout=7200, parent=args.cgroup))
            records = rmut_records(json.loads(report.read_text()), workspace)
            outcomes[mode] = {identity: row["outcome"] for identity, row in records.items()}
            row["switched"] = len(re.findall(r"^Switched execution [A-F0-9]{64}$", log.read_text(), re.M))
            row["source_unchanged"] = source_hash(workspace) == frozen_hash
            row["outcomes"] = Counter(outcomes[mode].values())
            row["complete"] = (len(records) == 396 and all(
                observed_mutant_outcome("rmut", record) for record in records.values()
            ) and row["exit_code"] == int(any(outcome not in {"killed", "survived"}
                                              for outcome in outcomes[mode].values())))
            tool_log = log.read_text()
            groups[mode] = PROBE_LINE.findall(tool_log)
            row["probe_groups"] = len(groups[mode])
            row["probe_statuses"] = Counter(outcome for _, _, outcome in groups[mode])
            row["probe_edit_ids"] = len({id for _, ids, _ in groups[mode] for id in ids.split()})
            if mode == "compile-private-server":
                row["probe_compiler_server"] = server_activity(tool_log, roslyn)
        except (OSError, ValueError, KeyError, subprocess.TimeoutExpired, TimeoutError) as error:
            row["error"] = str(error)

    matched = (all(summary["runs"][mode].get("complete") and summary["runs"][mode]["source_unchanged"]
                   for mode in ("compile", "compile-private-server", "reference-off", "off"))
               and outcomes["compile"] == outcomes["compile-private-server"] == outcomes["reference-off"] == outcomes["off"])
    probe_match = (groups.get("compile") == groups.get("compile-private-server")
                   and summary["runs"]["compile"].get("probe_edit_ids") == 100
                   and all(outcome in {"Passed", "BuildFailed"} for _, _, outcome in groups["compile"])
                   and groups.get("reference-off") == groups.get("off") == [])
    activity = summary["runs"]["compile-private-server"].get("probe_compiler_server", {})
    avoided = summary["runs"]["off"].get("switched", 0) - summary["runs"]["reference-off"].get("switched", 0)
    summary.update(outcomes_match=matched, probe_groups_match=probe_match, probes_off_fallbacks_avoided=avoided)
    write_json(args.output / "summary.json", summary)
    return int(not (matched and probe_match and avoided > 0 and 0 < activity.get("start_attempts", 0) < activity.get("processed", 0)))


if __name__ == "__main__":
    raise SystemExit(main())
