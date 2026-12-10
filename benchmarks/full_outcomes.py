"""Run an unsharded FluentValidation Stryker reference and verify its inventory."""
import argparse
from collections import Counter
import json
from pathlib import Path
import subprocess
from types import SimpleNamespace

import run
from full_inventory import WORKLOAD, rmut_edits, stryker_edits


def reference(checkout, launcher, inventory, output, timeout):
    output.mkdir()
    manifest = run.ROOT / "benchmarks/workloads.json"
    spec = json.loads(manifest.read_text())[WORKLOAD]
    workspace = output / "source"
    run.extract_source(spec, workspace, checkout, manifest)
    # Serial discovery and rollback on the whole project, with four test hosts
    # once rollback is complete. Retain the same full-suite and coverage policy.
    spec["stryker_config"].update(concurrency=4, reporters=["json", "html"])
    command, cwd, _ = run.tool_command("stryker", SimpleNamespace(stryker=launcher), spec, workspace, output)
    evidence = {"revision": spec["revision"], "source_sha256": run.source_hash(workspace), "command": command}
    run.write_json(output / "launch.json", evidence)
    result = output / "reference-status.json"
    try:
        evidence.update(run.execute(command, cwd, output / "stryker.log", timeout))
        report = json.loads((output / "reports" / "mutation-report.json").read_text())
        expected = Counter(rmut_edits(json.loads(inventory.read_text()), workspace))
        actual = Counter(stryker_edits(report, workspace, spec))
        outcomes = Counter(m["status"] for f in report["files"].values() for m in f.get("mutants", []))
        evidence.update(expected=expected.total(), reported=actual.total(), outcomes=dict(outcomes),
                        missing=sorted((expected - actual).elements()), extra=sorted((actual - expected).elements()))
        finished = {"Killed", "Survived", "CompileError", "Ignored", "NoCoverage"}
        if evidence["exit_code"] or expected.total() != 5315 or actual != expected or outcomes.keys() - finished:
            raise ValueError("Reference report has a tool error, inventory gap, or unfinished results")
    except (OSError, ValueError, KeyError, subprocess.SubprocessError) as error:
        evidence["error"] = str(error)
        raise
    finally:
        run.write_json(result, evidence)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("checkout", "stryker", "inventory", "output"):
        parser.add_argument(f"--{name}", type=Path, required=True)
    parser.add_argument("--timeout", type=int, default=19000)
    args = parser.parse_args()
    reference(args.checkout.resolve(), args.stryker.resolve(), args.inventory.resolve(),
              args.output.resolve(), args.timeout)
