"""Capture full-project candidate inventories without mutant test execution."""
import argparse
from collections import Counter
import json
import os
from pathlib import Path
import shutil
import signal
import subprocess
import time
from types import SimpleNamespace

import run
from reports import canonical_edit, relative_path, source_offset

WORKLOAD = "fluent-validation-11.12.0"


def capture_stryker(spec, launcher, workspace, output):
    args = SimpleNamespace(stryker=launcher)
    command, cwd, _ = run.tool_command("stryker", args, spec, workspace, output)
    config_path = output / "stryker-config.json"
    config = json.loads(config_path.read_text())
    config["stryker-config"]["reporters"] = ["json", "html"]
    run.write_json(config_path, config)
    command.append("--open-report:html")
    browser = output / "xdg-open"
    browser.write_text("#!/bin/sh\nexit 0\n")
    browser.chmod(0o755)
    env = {**run.ENV, "PATH": f"{output}:{run.ENV['PATH']}", "BROWSER": "/bin/true"}
    with (output / "stryker.log").open("w") as log:
        with subprocess.Popen(command, cwd=cwd, env=env, stdout=log, stderr=subprocess.STDOUT,
                              start_new_session=True) as process:
            try:
                html = output / "reports" / "mutation-report.html"
                deadline = time.monotonic() + 300
                while time.monotonic() < deadline:
                    if html.exists():
                        content = html.read_text()
                        if content.rstrip().endswith("</html>"):
                            data = content.split("            app.report = ", 1)[1]
                            return json.JSONDecoder().raw_decode(data)[0]
                    if process.poll() is not None:
                        raise RuntimeError(f"Stryker exited {process.returncode} before writing its inventory")
                    time.sleep(0.1)
                raise TimeoutError("Stryker did not write its initial HTML report")
            finally:
                if process.poll() is None:
                    os.killpg(process.pid, signal.SIGKILL)


def stryker_edits(report, workspace, spec):
    for filename, file in report["files"].items():
        path = relative_path(filename, workspace, spec["project"])
        source = file.get("source", "")
        for mutant in file.get("mutants", []):
            start = source_offset(source, mutant["location"]["start"])
            end = source_offset(source, mutant["location"]["end"])
            yield canonical_edit(path, source, start, source[start:end], mutant["replacement"])


def rmut_edits(inventory, workspace):
    sources = {}
    for row in inventory:
        path = row["path"]
        if path not in sources:
            sources[path] = (workspace / path).read_bytes().decode("utf-8-sig").encode("utf-16-le")
        source = sources[path]
        offset = row["offset"] * 2
        before = source[:offset].decode("utf-16-le")
        text = source.decode("utf-16-le")
        if not text.startswith(row["original"], len(before)):
            raise ValueError(f"Rmut edit does not match the pinned source: {row}")
        yield canonical_edit(path, text, len(before), row["original"], row["replacement"])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("checkout", "output", "stryker", "rmut"):
        parser.add_argument(f"--{name}", type=Path, required=True)
    args = parser.parse_args()
    output = args.output.resolve()
    output.mkdir()
    manifest = run.ROOT / "benchmarks/workloads.json"
    spec = json.loads(manifest.read_text())[WORKLOAD]
    workspace = output / "source"
    run.extract_source(spec, workspace, args.checkout, manifest)
    candidate_workspace = output / "candidate-source"
    shutil.copytree(workspace, candidate_workspace)
    reference = capture_stryker(spec, args.stryker.resolve(), workspace, output)
    run.write_json(output / "stryker-inventory.json", reference)
    inventory = output / "rmut-inventory.json"
    with (output / "rmut.log").open("w") as log:
        subprocess.run(
            [args.rmut.resolve(), "run", "--project", spec["project"], "--test-project", spec["test_project"]],
            cwd=candidate_workspace, env={**run.ENV, "RMUT_DISCOVERY_INVENTORY": str(inventory)},
            stdout=log, stderr=subprocess.STDOUT, check=True, timeout=300,
        )
    candidate = json.loads(inventory.read_text())
    left = Counter(stryker_edits(reference, workspace, spec))
    right = Counter(rmut_edits(candidate, candidate_workspace))
    run.write_json(output / "differential.json", {
        "workload": WORKLOAD,
        "stryker": left.total(),
        "rmut": right.total(),
        "matched": (left & right).total(),
        "stryker_only": sorted((left - right).elements()),
        "rmut_only": sorted((right - left).elements()),
    })


if __name__ == "__main__":
    main()
