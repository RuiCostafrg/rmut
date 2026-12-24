#!/usr/bin/env python3
"""Compare launcher overhead on the pinned full test assembly outside timed mutation pairs."""

import argparse
from datetime import datetime
import json
from pathlib import Path
import re
import subprocess
import time
import uuid
import xml.etree.ElementTree as ET

from run import ENV, ROOT, extract_source, write_json


def sample(mode, directory, assembly, sdk, *, trace):
    directory.mkdir()
    cohort = "FullyQualifiedName~FluentValidation.Tests.RegularExpressionValidatorTests."
    diag = directory / "vstest.log"
    if mode == "sdk":
        cmd = ["dotnet", "test", str(assembly), "--filter", cohort, "--logger", "trx;LogFileName=cases.trx",
               "--results-directory", str(directory)]
        env = {**ENV, "TZ": "UTC"}
        diag_option = ["--diag", str(diag)]
    else:
        cmd = ["dotnet", "exec", str(sdk / "vstest.console.dll"), str(assembly), f"--testcasefilter:{cohort}",
               "--logger:trx;LogFileName=cases.trx", f"--resultsdirectory:{directory}", "--artifactsProcessingMode-collect",
               f"--testSessionCorrelationId:{uuid.uuid4()}"]
        env = {**ENV, "TZ": "UTC", "VSTEST_DOTNET_ROOT_PATH": str(sdk.parent.parent), "VSTEST_DOTNET_ROOT_ARCHITECTURE": "X64"}
        diag_option = [f"--diag:{diag}"]
    if trace:
        cmd.extend(diag_option)
    start = time.monotonic()
    with (directory / "tool.log").open("w") as log, subprocess.Popen(
        cmd, cwd=assembly.parent, env=env, stdout=log, stderr=subprocess.STDOUT
    ) as process:
        try:
            if process.wait(timeout=60) != 0:
                raise subprocess.CalledProcessError(process.returncode, cmd)
        except subprocess.TimeoutExpired:
            process.kill()
            raise
    wall = time.monotonic() - start
    trx = ET.parse(directory / "cases.trx")
    cases = sorted((row.attrib["testId"], row.attrib["outcome"])
                   for row in trx.findall(".//{*}UnitTestResult"))
    if len(cases) != 15 or any(outcome != "Passed" for _, outcome in cases):
        raise ValueError(f"{mode} did not execute the 15 expected tests")
    timing = {"mode": mode, "wall_seconds": wall, "cases": cases}
    if trace:
        host_logs = list(directory.glob("vstest.host.*.log"))
        if len(host_logs) != 1:
            raise ValueError("Expected one fresh testhost diagnostic log")
        def first_event(path):
            line = path.read_text().splitlines()[0]
            match = re.search(r": (\d+), \d+, (\d{4}/\d{2}/\d{2}, \d{2}:\d{2}:\d{2}\.\d+)", line)
            if match is None:
                raise ValueError(f"Unrecognized VSTest trace header: {path}")
            return int(match[1]), datetime.strptime(match[2], "%Y/%m/%d, %H:%M:%S.%f")

        console_pid, console_start = first_event(diag)
        testhost_pid, host_start = first_event(host_logs[0])
        timing.update(command_pid=process.pid, console_pid=console_pid, testhost_pid=testhost_pid,
                      console_to_testhost_seconds=(host_start - console_start).total_seconds())
    return timing


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("checkout", type=Path)
    parser.add_argument("output", type=Path)
    opts = parser.parse_args()
    output = opts.output.resolve()
    output.mkdir()
    manifest = ROOT / "benchmarks/workloads.json"
    spec = json.loads(manifest.read_text())["fluentvalidation-regex-all-full"]
    workspace = output / "fixture"
    extract_source(spec, workspace, opts.checkout.resolve(), manifest)
    with (output / "build.log").open("w") as log:
        subprocess.run(["dotnet", "build", spec["test_project"], "--disable-build-servers", "--nologo"],
                       cwd=workspace, env=ENV, stdout=log, stderr=subprocess.STDOUT, timeout=300, check=True)
    assembly = (workspace / spec["test_project"]).parent / "bin/Debug/net8.0/FluentValidation.Tests.dll"
    sdk_list = subprocess.check_output(["dotnet", "--list-sdks"], cwd=workspace, env=ENV, text=True)
    [sdk_root] = re.findall(r"^10\.0\.404 \[(.+)\]$", sdk_list, re.M)
    sdk = Path(sdk_root) / "10.0.404"
    pairs = []
    for index in range(7):
        order = ["sdk", "direct"] if index % 2 == 0 else ["direct", "sdk"]
        samples = [sample(mode, output / f"{index:02d}-{mode}", assembly, sdk, trace=index == 6)
                   for mode in order]
        if samples[0]["cases"] != samples[1]["cases"]:
            raise ValueError("Launchers ran different test cases")
        pairs.append({"warmup": index == 0, "traced": index == 6, "samples": samples})
    write_json(output / "launch-pairs.json", pairs)


if __name__ == "__main__":
    main()
