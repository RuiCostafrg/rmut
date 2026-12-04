#!/usr/bin/env python3
"""Measure a reused VSTest controller with source and precollected-case execution."""

import argparse
from concurrent.futures import ThreadPoolExecutor
import json
from pathlib import Path
import re
import shutil
import subprocess
import sys

RUNS_PER_LANE = 9

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "benchmarks"))
from run import ENV, execute, extract_source, preflight, write_json  # noqa: E402


def drive(output, helper, console, baseline, mutant, mode, trace):
    env = {**ENV, "VSTEST_DOTNET_ROOT_PATH": str(console.parent.parent.parent),
           "VSTEST_DOTNET_ROOT_ARCHITECTURE": "X64"}
    with ThreadPoolExecutor(max_workers=2) as workers:
        def lane(index):
            evidence = output / f"worker-{index}"
            evidence.mkdir()
            with (evidence / "controller.log").open("w") as log:
                subprocess.run(
                    ["dotnet", str(helper), str(console), mode, str(baseline), str(output / f"lane-{index}"),
                     str(evidence), str(mutant), "trace" if trace else "untraced", str(RUNS_PER_LANE)],
                    cwd=baseline, env=env, stdout=log, stderr=subprocess.STDOUT, timeout=120, check=True,
                )
        list(workers.map(lane, range(2)))


def launch_cases(output, mode, traced):
    expected = None
    pids = set()
    for worker in sorted(output.glob("worker-*")):
        runs = [json.loads((worker / f"{index}.json").read_text()) for index in range(RUNS_PER_LANE)]
        cases = [run["actual"] for run in runs]
        if expected is not None and cases != expected:
            raise ValueError("Worker results differ")
        expected = cases
        for run in runs:
            if run["pid"] in pids:
                raise ValueError("Workers reused a testhost")
            pids.add(run["pid"])
        if traced:
            command = "StartWithTests" if mode == "case" else "StartWithSources"
            for run in runs:
                matches = []
                for log in worker.glob("*.log"):
                    lines = log.read_text(errors="replace").splitlines()
                    if lines and re.search(rf": {run['pid']}, \d+,", lines[0]) and "testhost.dll" in lines[0]:
                        matches.append("\n".join(lines))
                if len(matches) != 1 or f"(TestExecution.{command})" not in matches[0]:
                    raise ValueError("Testhost trace did not match the selected execution API")
                repeated_discovery = "TestDiscoveryManager: Discovering tests from sources" in matches[0]
                if repeated_discovery != (mode == "source"):
                    raise ValueError("Testhost trace did not confirm the expected discovery behavior")
    return expected


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("checkout", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("cgroup", type=Path)
    args = parser.parse_args()
    output = args.output.resolve()
    output.mkdir()
    manifest = ROOT / "benchmarks/workloads.json"
    spec = json.loads(manifest.read_text())["fluentvalidation-regex-all-full"]
    source = output / "fixture"
    extract_source(spec, source, args.checkout.resolve(), manifest)
    preflight(args.cgroup, output)
    sdk_list = subprocess.check_output(["dotnet", "--list-sdks"], cwd=source, env=ENV, text=True)
    [sdk_root] = re.findall(r"^10\.0\.404 \[(.+)\]$", sdk_list, re.M)
    sdk = Path(sdk_root) / "10.0.404"
    console = sdk / "vstest.console.dll"
    helper = output / "helper"
    with (output / "build.log").open("w") as log:
        def build(*arguments):
            subprocess.run(["dotnet", "build", *map(str, arguments), "--disable-build-servers", "--nologo"],
                           cwd=source, env=ENV, stdout=log, stderr=subprocess.STDOUT, timeout=300, check=True)

        build(Path(__file__).with_name("Controller.csproj"), f"-p:ProbeSdk={sdk}", "-o", helper)
        tests = (source / spec["test_project"]).parent / "RegularExpressionValidatorTests.cs"
        original = tests.read_bytes()
        anchor = b"\t\tCultureScope.SetDefaultCulture();"
        probe = b'''
        if (System.Environment.GetEnvironmentVariable("RMUT_PRECOLLECTION_TOKEN") is { } token)
            System.IO.File.AppendAllText(System.Environment.GetEnvironmentVariable("RMUT_PRECOLLECTION_MARKER")!,
                token + "|" + System.Environment.ProcessId + "|" + System.AppContext.BaseDirectory + System.Environment.NewLine);
'''
        assert original.count(anchor) == 1
        tests.write_bytes(original.replace(anchor, anchor + probe))
        build(spec["test_project"])
        built = (source / spec["test_project"]).parent / "bin/Debug/net8.0"
        baseline = output / "baseline"
        shutil.copytree(built, baseline)
        validator = source / spec["mutation_file"]
        original = validator.read_bytes()
        assert original.count(b"if (value == null)") == 1
        validator.write_bytes(original.replace(b"if (value == null)", b"if (value != null)"))
        build(spec["test_project"])
        mutant = output / "mutated"
        shutil.copytree(built, mutant)
    assembly = "FluentValidation.Tests.dll"
    if (baseline / assembly).read_bytes() != (mutant / assembly).read_bytes():
        raise ValueError("The test assembly changed between versions")
    pairs = []
    reference = None
    for index in range(7):
        order = ["source", "case"] if index % 2 == 0 else ["case", "source"]
        traced = index == 6
        samples = {}
        for mode in order:
            sample = output / f"pair-{index:02d}-{mode}"
            sample.mkdir()
            profile = "trace" if traced else "untraced"
            result = execute([sys.executable, str(Path(__file__).resolve()), "--drive", str(sample),
                              str(helper / "Controller.dll"), str(console), str(baseline), str(mutant), mode, profile],
                             output, sample / "launch.log", 150, None if traced else args.cgroup)
            if result["exit_code"] != 0:
                raise ValueError(f"{mode} controller failed, see {sample / 'launch.log'}")
            cases = launch_cases(sample, mode, traced)
            if reference is not None and cases != reference:
                raise ValueError("Precollected cases changed executable identities or outcomes")
            reference = cases
            for lane in sample.glob("lane-*"):
                shutil.rmtree(lane)
            samples[mode] = result
        pairs.append({"warmup": index == 0, "traced": traced, "order": order, **samples})
        write_json(output / "pairs.json", pairs)


if __name__ == "__main__":
    if len(sys.argv) > 1 and sys.argv[1] == "--drive":
        drive(*[Path(value) for value in sys.argv[2:7]], sys.argv[7], sys.argv[8] == "trace")
    else:
        main()
