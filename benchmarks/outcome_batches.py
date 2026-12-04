"""Run one resumable Rmut batch against the full upstream test project."""
import argparse
from collections import Counter
import json
from pathlib import Path
import subprocess

from full_inventory import WORKLOAD, rmut_edits
from reports import rmut_records
import run


def batch_plan(inventory, size):
    plan = [[] for _ in range(size)]
    totals = [0] * size
    counts = Counter(row["path"] for row in inventory)
    for path, count in sorted(counts.items(), key=lambda row: (-row[1], row[0])):
        selected = min(range(size), key=totals.__getitem__)
        plan[selected].append(path)
        totals[selected] += count
    return plan


def run_batch(args):
    inventory = json.loads(args.inventory.read_text())
    if len(inventory) != 5315:
        raise ValueError("Full-project inventory must contain all 5315 records")
    if not 0 <= args.index < args.batches <= len({row["path"] for row in inventory}):
        raise ValueError("Invalid batch index or count")
    manifest = run.ROOT / "benchmarks/workloads.json"
    spec = json.loads(manifest.read_text())[WORKLOAD]
    args.output.mkdir()
    workspace = args.output / "source"
    run.extract_source(spec, workspace, args.checkout, manifest)
    plan = batch_plan(inventory, args.batches)
    selected = plan[args.index]
    files = args.output / "files.json"
    run.write_json(files, selected)
    signature = {
        "workload": WORKLOAD, "source_sha256": run.source_hash(workspace),
        "index": args.index, "plan": plan, "tool_revision": args.tool_revision,
        "mutation_build_warning_policy": "stryker-5.1",
        "dotnet": subprocess.check_output(["dotnet", "--info"], cwd=workspace, env=run.ENV, text=True),
    }
    checkpoint = args.output / "outcomes.jsonl"
    if args.resume is not None:
        previous = json.loads((args.resume / "batch.json").read_text())
        if previous != signature:
            raise ValueError("Cannot reuse a checkpoint from different inputs")
        journal = args.resume / checkpoint.name
        if journal.exists():
            data = journal.read_bytes()
            # A process killed during a write may leave one uncommitted line.
            rows = data[:data.rfind(b"\n") + 1].splitlines()
            checkpoint.write_bytes(b"".join(
                row + b"\n" for row in rows
                if json.loads(row)["outcome"] not in {"runnerError", "timedOut"}
            ))
    run.write_json(args.output / "batch.json", signature)
    report = args.output / "rmut.json"
    command = [args.rmut, "run", "--project", spec["project"], "--test-project", spec["test_project"],
               "--json", report]
    env = {**run.ENV, "RMUT_OUTCOME_FILES": str(files), "RMUT_OUTCOME_CHECKPOINT": str(checkpoint),
           "RMUT_BENCHMARK_STRYKER_WARNING_POLICY": "1"}
    result = {}
    try:
        # Keep the output directory available even if the timeout interrupts Rmut.
        result.update(run.execute(command, workspace, args.output / "rmut.log", args.timeout, env=env))
        raw = json.loads(report.read_text())
        actual = Counter(rmut_records(raw, workspace).keys())
        expected = Counter(rmut_edits((row for row in inventory if row["path"] in selected), workspace))
        result.update(expected=expected.total(), reported=actual.total(),
                      missing=sorted((expected - actual).elements()), extra=sorted((actual - expected).elements()))
        unfinished = [row["id"] for row in raw["mutants"] if row["outcome"] in {"runnerError", "timedOut"}]
        result["unfinished"] = unfinished
        if expected != actual or unfinished:
            raise ValueError("Batch report differs from the verified inventory or has unfinished edits")
    except (OSError, ValueError, KeyError) as error:
        result["error"] = str(error)
        raise
    finally:
        run.write_json(args.output / "status.json", result)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("checkout", "output", "rmut", "inventory"):
        parser.add_argument(f"--{name}", type=lambda path: Path(path).resolve(), required=True)
    parser.add_argument("--resume", type=Path)
    parser.add_argument("--tool-revision", required=True)
    parser.add_argument("--batches", type=int, default=12)
    parser.add_argument("--index", type=int, required=True)
    parser.add_argument("--timeout", type=int, default=12500)
    run_batch(parser.parse_args())
