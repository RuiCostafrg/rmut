#!/usr/bin/env python3
"""Compare Rmut with Stryker.NET on one group of conformance workloads, one after the other."""
import argparse
import json
from pathlib import Path
import subprocess
import sys
import time
import traceback

ROOT = Path(__file__).resolve().parents[1]
SCENARIOS = ("unchanged", "test-only", "production")
# Workloads that share a machine. `direct` needs an audited SDK, which the workflow installs.
GROUPS = {
    "fresh": ("shared-operators", "switched-assembly", "relational-gap", "no-coverage-gap", "operator-exclusion-gap"),
    "replay": ("incremental-operators", "incremental-switched-assembly", "incremental-switched-replay",
               "incremental-switched-separate-restore"),
    "workers": ("incremental-switched-standalone-replay", "incremental-switched-replay-before-test",
                "incremental-switched-two-workers", "incremental-switched-captured-attribution"),
    "direct": ("incremental-switched-direct-baseline", "incremental-switched-direct-tests",
               "incremental-switched-cache-overlap", "incremental-switched-integrated-baseline"),
}


def check_fresh(pair, workload, status):
    for tool in ("stryker", "rmut"):
        assert pair[tool].get("exit_code") == 0 and "error" not in pair[tool], pair[tool]
    diff = pair["differential"]
    assert not diff["rmut_only"] and not diff["unfinished"], diff

    if workload in ("shared-operators", "switched-assembly"):
        assert status == 0 and pair["equivalent"], diff
        assert sorted(row["outcome"] for row in pair["rmut"]["mutants"]) == [
            "killed", "killed", "killed", "killed", "survived",
        ], pair["rmut"]["mutants"]
    elif workload == "relational-gap":
        assert status == 0 and pair["equivalent"], diff
        assert sorted((row["identity"][2], row["identity"][3], row["outcome"])
                      for row in pair["rmut"]["mutants"]) == [
            ("+", "-", "killed"), (">", "<", "survived"), (">", ">=", "survived"),
        ], pair["rmut"]["mutants"]
    else:
        assert status == 1 and not pair["equivalent"], diff
        assert not diff["stryker_only"] and len(diff["outcome_mismatches"]) == 1, diff
        mismatch = diff["outcome_mismatches"][0]
        expected = ("noCoverage", "survived") if workload == "no-coverage-gap" else ("ignored", "killed")
        assert (mismatch["stryker"]["outcome"], mismatch["rmut"]["outcome"]) == expected, diff


def check_incremental(pair, scenario, status):
    stryker, rmut = pair["stryker"], pair["rmut"]
    for tool in (stryker, rmut):
        assert tool.get("exit_code") == 0 and "error" not in tool, tool
        assert not tool["fresh_differential"]["unfinished"], tool["fresh_differential"]

    def outcomes(sample):
        return {tuple(row["identity"]): row["outcome"] for row in sample["mutants"]}

    assert outcomes(stryker["seed"]) == outcomes(rmut["seed"])
    assert outcomes(stryker["fresh"]) == outcomes(rmut["fresh"])
    assert not any(rmut["fresh_differential"].values())
    assert stryker["baseline_loaded"] and stryker["reused_outcomes"] == 0
    assert stryker["git_changed_files"] == (0 if scenario == "unchanged" else 1), stryker

    diff = rmut["seed_differential"]
    if scenario == "test-only":
        [changed] = diff["outcome_mismatches"]
        assert (changed["stryker"]["outcome"], changed["rmut"]["outcome"]) == ("survived", "killed"), diff
        assert not diff["stryker_only"] and not diff["rmut_only"], diff
    elif scenario == "production":
        assert len(diff["stryker_only"]) == len(diff["rmut_only"]) == 1, diff
    else:
        assert not any(diff.values()), diff

    diff = pair["differential"]
    assert not diff["stryker_only"] and not diff["rmut_only"] and not diff["unfinished"], diff
    for row in diff["outcome_mismatches"]:
        assert row["stryker"]["outcome"] == "ignored" and row["stryker"]["reason"] in {
            "Mutant not changed compared to target commit", "Removed by since filter",
        }, diff
    if scenario in ("unchanged", "test-only"):
        assert len(diff["outcome_mismatches"]) == len(rmut["mutants"]), diff
    if scenario == "production":
        assert not any(diff.values()), diff
    assert status == (1 if diff["outcome_mismatches"] else 0), diff


def compare(workload, scenario, output, stryker, rmut):
    command = [sys.executable, "-B", str(ROOT / "benchmarks/run.py"), "compare", workload,
               "--stryker", str(stryker), "--rmut", str(rmut), "--output", str(output)]
    if scenario is None:
        command += ["--timeout", "300"]
    else:
        command += ["--timeout", "600", "--scenario", "incremental"]
        if scenario != "unchanged":
            command += ["--incremental-patch", str(ROOT / f"benchmarks/incremental/{scenario}.patch")]
    # Bound the full seed, comparison, and fresh-control sequence.
    status = subprocess.run(command, cwd=ROOT, timeout=20 * 60).returncode
    pair = json.loads((output / "pair-01/pair.json").read_text())
    if scenario is None:
        check_fresh(pair, workload, status)
    else:
        check_incremental(pair, scenario, status)


def run_group(group, scenario, output, stryker, rmut):
    """Run every workload of the group, also after a failure, and return the names of those that failed."""
    failed = []
    for workload in GROUPS[group]:
        name = workload if scenario is None else f"{workload}-{scenario}"
        print(f"::group::{name}", flush=True)
        start = time.monotonic()
        try:
            compare(workload, scenario, output / name, stryker, rmut)
            verdict = "passed"
        except Exception:
            traceback.print_exc()
            failed.append(name)
            verdict = "FAILED"
        sys.stderr.flush()
        print("::endgroup::")
        print(f"{name}: {verdict} in {time.monotonic() - start:.0f} s", flush=True)
    return failed


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("group", choices=GROUPS)
    parser.add_argument("--scenario", choices=SCENARIOS)
    parser.add_argument("--stryker", type=Path, required=True)
    parser.add_argument("--rmut", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    if (args.group == "fresh") != (args.scenario is None):
        parser.error("every group except fresh needs --scenario")
    failed = run_group(args.group, args.scenario, args.output, args.stryker, args.rmut)
    if failed:
        print(f"::error::Conformance failed: {', '.join(failed)}")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
