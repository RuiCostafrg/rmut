#!/usr/bin/env python3
"""Aggregate the six isolated SmartEnum incremental benchmark jobs."""

import argparse
import json
import math
import re
from collections import Counter
from pathlib import Path
from statistics import median

from run import GATES, TOOLS, summarize, write_json

PAIR_COUNT = 6


def split_requests(log, requests):
    """Replace parent times with disjoint phases, leaving concurrent work together."""
    times = {key: value["elapsed_seconds"] for key, value in requests.items()}
    for parent, phases in (
        ("baseline request", ("baseline setup", "baseline build", "baseline snapshot",
                              "baseline tests", "baseline cache")),
        ("preparation request", ("switched compilation", "xunit control copy", "xunit control tests")),
    ):
        if parent not in times:
            continue
        children = {}
        for phase in phases:
            matches = re.findall(rf"^Incremental phase {phase}: 1 calls, (\d+\.\d+) elapsed seconds\.$", log, re.M)
            if len(matches) == 1:
                children[phase] = float(matches[0])
        residual = times[parent] - sum(children.values())
        if len(children) == len(phases) and residual >= -0.001 * len(phases):
            times.pop(parent)
            times.update(children)
            times[parent + " overhead"] = max(0, residual)
    return times


def bottlenecks(pairs):
    """Rank disjoint request times and show the savings needed on the slowest pair."""
    budgets = [p["rmut"]["elapsed_seconds"] - GATES["elapsed_seconds"] * p["stryker"]["elapsed_seconds"]
               for p in pairs]
    requests = [p["rmut"]["request_costs"]["requests"] for p in pairs]
    costs = {}
    for phase in sorted(set().union(*requests)):
        times = [r.get(phase, {}).get("elapsed_seconds", 0) for r in requests]
        costs[phase] = {
            "median_seconds": median(times),
            "median_share": median(t / p["rmut"]["elapsed_seconds"] for t, p in zip(times, pairs)),
            "max_seconds": max(times),
        }
    breakdown = {}
    if all("phase_seconds" in pair for pair in pairs):
        common = set.intersection(*(set(pair["phase_seconds"]) for pair in pairs))
        for phase in sorted(common):
            durations = [p["phase_seconds"][phase] for p in pairs]
            breakdown[phase] = {
                "median_seconds": median(durations),
                "median_share": median(d / p["rmut"]["elapsed_seconds"] for d, p in zip(durations, pairs)),
                "pairs_where_phase_could_cover_gap": sum(0 < gap <= d for gap, d in zip(budgets, durations)),
            }
    return {
        "phase_breakdown": dict(sorted(breakdown.items(), key=lambda item: -item[1]["median_seconds"])),
        "worst_elapsed_gap_seconds": max(0, max(budgets)),
        "elapsed_gap_seconds_by_pair": {str(p["index"]): max(0, b) for p, b in zip(pairs, budgets)},
        "by_median_seconds": sorted(costs, key=lambda k: -costs[k]["median_seconds"]),
        "requests": costs,
    }


def verify_standard(pair, outcomes):
    control = pair["standard"]
    if ("error" in control or control["changed_sources"] != pair["rmut"]["changed_sources"]
            or control["reused_outcomes"] != 0 or any(control["selected_raw_differential"].values())
            or any(control["selected_control_differential"].values())):
        raise ValueError("invalid standard analyzer control")
    for metric in GATES:
        value = control[metric]
        if type(value) not in (int, float) or not math.isfinite(value) or value <= 0:
            raise ValueError(f"invalid standard analyzer {metric}")
    for stage in ("seed", "measured", "fresh"):
        report = control if stage == "measured" else control[stage]
        if (report["trimmed_baseline_warnings"] is not False or report["trimmed_switched_warnings"] is not False
                or report["shared_client_responses"] != (pair["rmut"] if stage == "measured"
                                                         else pair["rmut"][stage])["shared_client_responses"]):
            raise ValueError(f"{stage} standard analyzer route changed")
        for field, key in (("raw_mutants", "raw"), ("mutants", "rmut")):
            rows = {tuple(row["identity"]): row["outcome"] for row in report[field]}
            if len(rows) != len(report[field]) or rows != outcomes[key, stage]:
                raise ValueError(f"{stage} standard analyzer {field} changed")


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
            if environment.get("memory_profile"):
                raise ValueError("profiled pairs cannot establish performance")
            identity["flags"] = environment.get("experiment_flags", {})
            identity["runtime"] = environment.get("dotnet_runtime_overrides", {})
            identity["staged"] = environment.get("stage_selected", False)
            if identity["staged"] != (identity["flags"].get("RMUT_STAGE_SELECTED") == "1"):
                raise ValueError("inconsistent staging configuration")
            trial = identity["flags"].get("RMUT_TRIM_BASELINE_WARNINGS") == "1"
            if trial != (identity["flags"].get("RMUT_TRIM_SWITCHED_WARNINGS") == "1") or (trial and not identity["staged"]):
                raise ValueError("inconsistent diagnostic warning trial")
            if identity["staged"]:
                sample = pair["rmut"]
                if (any(identity["flags"].get("RMUT_" + flag) != "1" for flag in (
                        "WARM_SELECTED", "MEMORY_EDITS", "CLASSIFICATION_AUDIT", "TRUST_MESSAGE_EDITS",
                        "TRUST_REJECTIONS", "TRUST_PROBES", "TRUST_PROJECT_BUILDS"))
                        or sample["classifications_before_batches"] != [8] * 4
                        or sample["persistent_compilations"] != 8 or sample["isolated_xunit_runs"] != 8
                        or sample["classification_audit"]["reused_projects"] != 11
                        or sample["selected_server"]["shutdown_seconds"] < 0
                        or any(sample["selected_raw_differential"].values())
                        or pair["reused_outcomes"] != {"rmut": 0, "stryker": 0}):
                    raise ValueError("incomplete staged compilation or control evidence")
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
                    if len(report["mutants"]) != len(rows) or len(rows) != environment["spec"]["expected_edits"]:
                        raise ValueError(f"{tool} {stage} has an incomplete edit inventory")
                    outcomes[tool, stage] = rows
                    if identity["staged"] and tool == "rmut":
                        shared = identity["flags"].get("RMUT_SHARE_SWITCHED_CLIENT") == "1"
                        if report.get("shared_client_responses", None if shared else 0) != (9 if shared and stage == "measured" else 0):
                            raise ValueError(f"{stage} has unexpected shared compiler client evidence")
                        for field in ("trimmed_baseline_warnings", "trimmed_switched_warnings"):
                            if report.get(field, None if trial else False) is not (trial and stage == "measured"):
                                raise ValueError(f"{stage} has unexpected warning analyzer evidence")
                        raw = report["raw_mutants"]
                        raw_rows = {tuple(row["identity"]): row["outcome"] for row in raw}
                        if len(raw) != len(rows) or raw_rows.keys() != rows.keys():
                            raise ValueError(f"{stage} has an incomplete raw inventory")
                        outcomes["raw", stage] = raw_rows
            for stage in ("seed", "measured", "fresh"):
                if outcomes["rmut", stage] != outcomes["stryker", stage]:
                    raise ValueError(f"{stage} reported outcomes changed between tools")
            if identity["flags"].get("RMUT_VERIFY_WARNING_CONTROL") == "1":
                if not trial:
                    raise ValueError("warning control requires a filtered trial")
                verify_standard(pair, outcomes)
            if reference_outcomes is not None and outcomes != reference_outcomes:
                raise ValueError("reported outcomes changed across pairs")
            reference_environment = identity
            reference_outcomes = outcomes
            log = directory / f"pair-{index:02d}/rmut/tool.log"
            if log.is_file() and "request_costs" in pair["rmut"]:
                pair["phase_seconds"] = split_requests(log.read_text(errors="replace"),
                                                       pair["rmut"]["request_costs"]["requests"])
            pairs.append(pair)
        except (OSError, ValueError, TypeError, KeyError, AttributeError) as error:
            errors.append(f"Pair {index}: {error}")

    measured = [pair for pair in pairs if not pair["warmup"]]
    return {
        "equivalent": not errors,
        "diagnostic_warning_trial": bool(reference_environment and
                                         reference_environment["flags"].get("RMUT_TRIM_BASELINE_WARNINGS") == "1"),
        "experiment_flags": reference_environment["flags"] if reference_environment else None,
        "errors": errors,
        "warmup_pairs": len(pairs) - len(measured),
        "measured_pairs": len(measured),
        # Inventories are identical across accepted pairs. Count each edit
        # once and expose unfinished controls alongside the projected report.
        "outcomes_per_run": None if errors else {
            stage: {
                "reported": dict(Counter(reference_outcomes["rmut", stage].values())),
                "raw_rmut": dict(Counter(reference_outcomes["raw", stage].values()))
                            if ("raw", stage) in reference_outcomes else None,
            }
            for stage in ("seed", "measured", "fresh")
        },
        "performance": None if errors else summarize(measured),
        "filtered_over_standard_by_pair": {
            str(p["index"]): {metric: p["rmut"][metric] / p["standard"][metric] for metric in GATES}
            for p in measured
        } if not errors and reference_environment["flags"].get("RMUT_VERIFY_WARNING_CONTROL") == "1" else None,
        "bottlenecks": bottlenecks(measured) if not errors and all(
            "request_costs" in p["rmut"] for p in measured) else None,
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
