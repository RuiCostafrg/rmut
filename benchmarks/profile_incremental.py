#!/usr/bin/env python3
"""Compare child processes on the same production edit without timing gates."""

import argparse
import json
from pathlib import Path
import shutil
import subprocess
from types import SimpleNamespace

from reports import differential
from run import ENV, ROOT, extract_source, invoke, write_json


def profile(label, executable, output, spec, patch, *, seed=False):
    directory = output / label
    workspace = directory / "source"
    shutil.copytree(output / "input", workspace)
    subprocess.run(["git", "init", "-q"], cwd=workspace, check=True)
    args = SimpleNamespace(rmut=executable, scenario="incremental", timeout=600, measure=False)
    ENV["RMUT_PROFILE_OUTPUT"] = str(directory)
    seed_result = None
    if seed:
        seed_dir = directory / "seed"
        seed_dir.mkdir()
        seed_result, _ = invoke("rmut", args, spec, workspace, seed_dir, seed=True)
        if seed_result.get("error") or seed_result.get("reused_outcomes") != 0:
            raise ValueError(f"{label} did not complete an independent seed: {seed_result}")
        (directory / "children.jsonl").rename(seed_dir / "children.jsonl")

    subprocess.run(["git", "apply", str(patch)], cwd=workspace, check=True)
    sample, records = invoke("rmut", args, spec, workspace, directory)
    write_json(directory / "result.json", {"seed": seed_result, "sample": sample})
    if sample.get("error") or sample.get("reused_outcomes") != 0:
        raise ValueError(f"{label} did not execute all mutants: {sample}")
    return records


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("parent", type=Path)
    parser.add_argument("candidate", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--workload", default="incremental-switched-assembly")
    opts = parser.parse_args()
    output = opts.output.resolve()
    output.mkdir(parents=True)
    workloads = json.loads((ROOT / "benchmarks/workloads.json").read_text())
    spec = workloads[opts.workload]
    parent_spec = (workloads["incremental-switched-replay"] if spec.get("require_separate_restore")
                   else {**spec, "require_captured_discovery": False, "require_separate_restore": False})
    patch = ROOT / "benchmarks/incremental/production.patch"
    extract_source(spec, output / "input", None)

    ENV.update(DOTNET_HOST_PATH=str(ROOT / "benchmarks/profile_switched.py"),
               RMUT_PROFILE_DOTNET=shutil.which("dotnet"))
    clean = {**spec, "rmut_args": spec["rmut_args"][:4], "require_compiler_replay": False,
             "require_captured_discovery": False, "require_separate_restore": False}
    fresh = {**clean, "rmut_args": [], "require_switched": False}
    reference = profile("fresh", opts.candidate.resolve(), output, fresh, patch)
    samples = {
        "clean-switched": profile("clean-switched", opts.candidate.resolve(), output, clean, patch),
        "parent-incremental": profile("parent-incremental", opts.parent.resolve(), output, parent_spec, patch, seed=True),
        "candidate-incremental": profile("candidate-incremental", opts.candidate.resolve(), output, spec, patch, seed=True),
    }
    results = {label: differential(reference, outcome) for label, outcome in samples.items()}
    write_json(output / "differential.json", results)
    if any(any(diff.values()) for diff in results.values()):
        raise ValueError("Profiled runs diverged from fresh execution")


if __name__ == "__main__":
    main()
