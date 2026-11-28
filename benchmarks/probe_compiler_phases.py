#!/usr/bin/env python3
"""Diagnostic for the pinned fixture. Capture SDK compiler inputs and replay after MSBuild exits."""

import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess

from run import ENV, ROOT, execute, write_json


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("cgroup", type=Path, nargs="?")
    args = parser.parse_args()
    output = args.output.resolve()
    output.mkdir(parents=True)
    workspace = output / "source"
    shutil.copytree(ROOT / "fixtures/SwitchedBenchmark", workspace, ignore=shutil.ignore_patterns("bin", "obj"))
    version = subprocess.check_output(["dotnet", "--version"], cwd=workspace, env=ENV, text=True).strip()
    entries = subprocess.check_output(["dotnet", "--list-sdks"], cwd=workspace, env=ENV, text=True)
    sdk = next(line[len(version) + 2:-1] for line in entries.splitlines() if line.startswith(version + " ["))
    compiler = Path(sdk) / version / "Roslyn/bincore/csc.dll"
    phases = {}

    def phase(label, cwd, *command, expect=0):
        log = output / f"{label}.log"
        phases[label] = execute(["dotnet", *command], cwd, log, 120, args.cgroup)
        write_json(output / "phases.json", phases)
        if phases[label]["exit_code"] != expect:
            raise RuntimeError(f"{label} failed. See {log}")
        return log

    test_project = workspace / "Subject.Tests/Subject.Tests.csproj"
    baseline = ("--no-restore", "--disable-build-servers", "--nologo")
    phase("restore", workspace, "restore", str(test_project), "--disable-build-servers")
    outputs = {}
    plans = {}
    for name in ("Subject", "Subject.Tests"):
        directory = workspace / name
        project = f"{name}.csproj"
        skip_references = ("-p:BuildProjectReferences=false",) if name == "Subject.Tests" else ()
        log = phase(f"{name}-evaluate", directory, "msbuild", project, "-nologo", "-nodeReuse:false",
                    "-t:Compile", "-p:SkipCompilerExecution=true", "-p:ProvideCommandLineArgs=true",
                    "-getItem:CscCommandLineArgs", *skip_references)
        plan = json.loads(log.read_text())["Items"]["CscCommandLineArgs"]
        if not plan:
            raise RuntimeError(f"{name} did not produce compiler arguments")
        plans[name] = [item["Identity"] for item in plan]
        phase(f"{name}-compile", directory, "exec", str(compiler), "/noconfig", *plans[name])
        phase(f"{name}-finalize", directory, "build", project, *baseline, *skip_references,
              "-p:SkipCompilerExecution=true")
        outputs[name] = (directory / f"bin/Debug/net10.0/{name}.dll").read_bytes()

    phase("replay-test", test_project.parent, "test", str(test_project), "--no-restore", "--no-build")

    source = workspace / "Subject/Subject.cs"
    original = source.read_text()
    selector = "RMUT_PHASE_PROBE_MUTATION"
    replacement = f'global::System.Environment.GetEnvironmentVariable("{selector}") == "add" ? a - b : a + b'
    if original.count("=> a + b;") != 1:
        raise RuntimeError("Expected exactly one addition in the probe fixture")
    source.write_text(original.replace("=> a + b;", f"=> {replacement};"))
    phase("Subject-instrumented", source.parent, "exec", str(compiler), "/noconfig",
          *plans["Subject"], "/warnaserror+:0436")
    shutil.copyfile(source.parent / "obj/Debug/net10.0/Subject.dll",
                    test_project.parent / "bin/Debug/net10.0/Subject.dll")
    phase("instrumented-control", test_project.parent, "test", str(test_project), "--no-restore", "--no-build")
    failure = phase("instrumented-selected", test_project.parent, "test", str(test_project),
                    "--no-restore", "--no-build", "--environment", f"{selector}=add", expect=1)
    if "Expected: 7" not in failure.read_text() or "Actual:   -1" not in failure.read_text():
        raise RuntimeError("The selected replay did not fail the expected assertion")
    source.write_text(original)

    for name in outputs:
        for directory in ("bin", "obj"):
            shutil.rmtree(workspace / name / directory)
    phase("sdk-build", test_project.parent, "build", str(test_project), "--disable-build-servers", "--nologo")
    phase("sdk-test", test_project.parent, "test", str(test_project), "--no-restore", "--no-build")
    assembly_comparison = {}
    for name, replay in outputs.items():
        regular = (workspace / name / f"bin/Debug/net10.0/{name}.dll").read_bytes()
        assembly_comparison[name] = {
            "identical": replay == regular,
            "replay_sha256": hashlib.sha256(replay).hexdigest(),
            "sdk_sha256": hashlib.sha256(regular).hexdigest(),
        }
    write_json(output / "assembly-comparison.json", assembly_comparison)
    if not all(row["identical"] for row in assembly_comparison.values()):
        raise RuntimeError("Compiler replay did not reproduce the SDK assemblies")


if __name__ == "__main__":
    main()
