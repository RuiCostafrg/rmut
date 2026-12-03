#!/usr/bin/env python3
"""Aggregate the six isolated SmartEnum incremental benchmark jobs."""

import argparse
import json
import math
from pathlib import Path

from run import GATES, TOOLS, summarize, write_json

PAIR_COUNT = 6


def aggregate(root):
    pairs = []
    errors = []
    reference_environment = None
    reference_outcomes = None
    for index in range(1, PAIR_COUNT + 1):
        name = f"smart-enum-matched-incremental-pair-{index}"
        directory = root / name
        try:
            def read(relative_path):
                return json.loads((directory / relative_path).read_text())

            environment = read("environment.json")
            pair = read(f"pair-{index:02d}/pair.json")
            edited_hash = read("edited-source.json")["sha256"]
            order = list(TOOLS if index % 2 else reversed(TOOLS))
            if pair["index"] != index or pair["warmup"] != (index == 1) or pair["order"] != order:
                raise ValueError("unexpected index, warmup designation or execution order")
            if environment["scenario"] != "incremental" or environment["workload"] != "smart-enum-matched-incremental":
                raise ValueError("unexpected benchmark workload")
            if not environment["cgroup"] or len(environment["affinity"]) != 2:
                raise ValueError("expected cgroup data and two-CPU affinity")
            identity = {key: environment[key] for key in (
                "spec", "source_sha256", "tool_payload_sha256", "dotnet_environment",
            )}
            identity["edited_sha256"] = edited_hash
            if reference_environment is not None and identity != reference_environment:
                raise ValueError("source, tool payload or execution configuration differs")
            if not pair["equivalent"] or any(pair["differential"].values()) or any(pair["fresh_control_differential"].values()):
                raise ValueError("pair failed reported outcome or fresh-control parity")
            outcomes = {}
            for tool in TOOLS:
                result = pair[tool]
                if "error" in result or any(result["selected_control_differential"].values()):
                    raise ValueError(f"{tool} did not complete its matched workload")
                if any(type(result[metric]) not in (int, float) or not math.isfinite(result[metric])
                       or result[metric] <= 0 for metric in GATES):
                    raise ValueError(f"{tool} has incomplete cgroup metrics")
                for stage, report in (("measured", result), ("seed", result["seed"]), ("fresh", result["fresh"])):
                    rows = {tuple(row["identity"]): row["outcome"] for row in report["mutants"]}
                    if len(rows) != environment["spec"]["expected_edits"]:
                        raise ValueError(f"{tool} {stage} has an incomplete edit inventory")
                    outcomes[tool, stage] = rows
            if reference_outcomes is not None and outcomes != reference_outcomes:
                raise ValueError("reported outcomes changed across pairs")
            reference_environment = identity
            reference_outcomes = outcomes
            pairs.append(pair)
        except (OSError, ValueError, TypeError, KeyError) as error:
            errors.append(f"Pair {index}: {error}")

    measured = [pair for pair in pairs if not pair["warmup"]]
    return {
        "equivalent": not errors,
        "errors": errors,
        "warmup_pairs": len(pairs) - len(measured),
        "measured_pairs": len(measured),
        "performance": None if errors else summarize(measured),
        "outcome_agreement_by_pair": [
            {"pair": pair["index"], "warmup": pair["warmup"], **pair["outcome_agreement"]} for pair in pairs
        ],
        "complete_pair_elapsed_seconds": {
            str(pair["index"]): pair["complete_pair_elapsed_seconds"] for pair in pairs
        },
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("artifacts", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    summary = aggregate(args.artifacts)
    write_json(args.output, summary)
    print(json.dumps(summary, indent=2))
    return int(not summary["equivalent"] or any(
        metric["verdict"] != "pass" for metric in summary["performance"].values()
    ))


if __name__ == "__main__":
    raise SystemExit(main())
