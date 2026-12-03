"""Compare the whole Stryker reference with one or more Rmut batch artifacts."""
import argparse
from collections import Counter, defaultdict
import json
from pathlib import Path
import tempfile

from full_inventory import WORKLOAD, stryker_edits
from reports import STATUS, rmut_records
import run


def compare(args):
    control = json.loads((args.reference / "reference-status.json").read_text())
    if (control.get("exit_code") != 0 or control.get("reported") != 5315
            or control.get("missing") or control.get("extra")):
        raise ValueError("A completed whole-project Stryker reference is required")
    report = json.loads((args.reference / "reports" / "mutation-report.json").read_text())
    manifest = run.ROOT / "benchmarks/workloads.json"
    spec = json.loads(manifest.read_text())[WORKLOAD]
    command = control["command"]
    reference_root = Path(command[command.index("--config-file") + 1]).parent / "source"
    identities = stryker_edits(report, reference_root, spec)
    reference = defaultdict(Counter)
    details = defaultdict(list)
    mutants = (m for file in report["files"].values() for m in file.get("mutants", []))
    for identity, mutant in zip(identities, mutants, strict=True):
        status = mutant["status"]
        reference[identity][STATUS.get(status, status)] += 1
        details[identity].append({"id": mutant["id"], "status": status, "reason": mutant.get("statusReason")})
    observed = defaultdict(Counter)
    observed_details = {}
    metadata = None
    batch_indices = set()
    with tempfile.TemporaryDirectory() as temp:
        workspace = Path(temp) / "source"
        run.extract_source(spec, workspace, args.checkout, manifest)
        if run.source_hash(workspace) != control["source_sha256"]:
            raise ValueError("Reference source fingerprint differs from the pinned input")
        for batch in args.batch:
            signature = json.loads((batch / "batch.json").read_text())
            index = signature.pop("index")
            if index in batch_indices or signature["source_sha256"] != control["source_sha256"]:
                raise ValueError(f"Duplicate or incompatible batch: {batch}")
            if metadata is not None and signature != metadata:
                raise ValueError(f"Batch provenance differs: {batch}")
            metadata = signature
            batch_indices.add(index)
            report_path = batch / "rmut.json"
            if report_path.exists():
                raw = json.loads(report_path.read_text())
            else:
                data = (batch / "outcomes.jsonl").read_bytes()
                rows = data[:data.rfind(b"\n") + 1].splitlines()
                raw = {"baseline": {"outcome": "passed"}, "mutants": [json.loads(row) for row in rows]}
            for identity, entry in rmut_records(raw, workspace).items():
                if identity[0] not in signature["plan"][index]:
                    raise ValueError(f"Batch {index} contains an edit outside its file list")
                observed[identity][entry["outcome"]] += 1
                observed_details[identity] = {"batch": index, "reason": entry["reason"]}
    finished = {"killed", "survived", "buildFailed", "ignored", "noCoverage"}
    differences = [
        {"identity": list(key), "stryker": dict(reference[key]), "rmut": dict(observed[key]),
         "stryker_records": details[key], "rmut_record": observed_details.get(key)}
        for key in sorted(reference.keys() | observed.keys()) if reference[key] != observed[key]
    ]
    unfinished = [
        {"tool": tool, "identity": list(key), "outcomes": dict(counts)}
        for tool, records in (("stryker", reference), ("rmut", observed))
        for key, counts in sorted(records.items()) if counts.keys() - finished
    ]
    run.write_json(args.output, {
        "reference_records": sum(row.total() for row in reference.values()),
        "rmut_records": sum(row.total() for row in observed.values()),
        "batches": sorted(batch_indices), "differences": differences, "unfinished": unfinished,
        "equivalent": not differences and not unfinished,
    })
    return not differences and not unfinished


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("checkout", "output", "reference"):
        parser.add_argument(f"--{name}", type=Path, required=True)
    parser.add_argument("--batch", type=Path, required=True, action="append")
    raise SystemExit(0 if compare(parser.parse_args()) else 1)
