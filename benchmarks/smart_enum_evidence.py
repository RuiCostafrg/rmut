"""Summarize SmartEnum's raw differential and conservative block candidates."""

import json
from pathlib import Path
import re
import sys

from reports import canonical_edit, located_mutants, utf16_length


def collect(pair_dir):
    pair = json.loads((pair_dir / "pair.json").read_text())
    raw = json.loads((pair_dir / "rmut/rmut.json").read_text())["mutants"]
    reference = json.loads((pair_dir / "stryker/reports/mutation-report.json").read_text())
    log = (pair_dir / "rmut/tool.log").read_text()

    compiled, uncertain = set(), set()
    for kind, ids, outcome in re.findall(
        r"^(Block probe|Mixed block probe) .*? \[([^\]]+)\]: (\w+)$", log, re.M
    ):
        if kind == "Block probe" and outcome == "Passed":
            compiled.update(ids.split())
        if kind == "Mixed block probe" and outcome != "Passed":
            uncertain.update(ids.split())

    exclusions = re.findall(r"^Mixed group exclusions \[([^\]]+)\]$", log, re.M)
    if exclusions:
        uncertain = set(" ".join(exclusions).split())

    sources, upstream = {}, {}
    for filename, file in reference["files"].items():
        if not file["mutants"]:
            continue
        path = filename.split("/source/", 1)[-1]
        source = sources[path] = file["source"]
        for start, end, mutant in located_mutants(source, file["mutants"]):
            key = canonical_edit(path, source, start, source[start:end], mutant["replacement"])
            upstream[key] = {"id": mutant["id"], "operator": mutant["mutatorName"],
                             "location": mutant["location"]}

    candidate = {}
    evidence = {}
    for block in raw:
        path, start = block["path"], block["offset"]
        if block["id"] not in compiled or block["id"] in uncertain:
            continue
        end = start + utf16_length(block["original"])
        witness = next((child for child in raw
                        if child["id"] != block["id"] and child["path"] == path
                        and child["id"] not in uncertain
                        and child.get("rawOutcome", child["outcome"]) in {"killed", "survived"}
                        and start <= child["offset"]
                        and child["offset"] + utf16_length(child["original"]) <= end), None)
        if witness:
            candidate[block["id"]] = witness["id"]
    for mutant in raw:
        path = mutant["path"]
        source = sources[path]
        start = len(source.encode("utf-16-le")[:2 * mutant["offset"]].decode("utf-16-le"))
        key = canonical_edit(path, source, start, mutant["original"], mutant["replacement"])
        evidence[key] = {"id": mutant["id"], "offset": mutant["offset"],
                         "reported_outcome": mutant["outcome"],
                         "compiled_block_probe": mutant["id"] in compiled,
                         "rejected_mixed_group": mutant["id"] in uncertain,
                         "nested_witness": candidate.get(mutant["id"])}
    differences = [
        {**row, "upstream_edit": upstream[tuple(row["identity"])],
         "rmut_edit": evidence[tuple(row["identity"])]}
        for row in pair["differential"]["outcome_mismatches"]
    ]
    reported_ignores = {m["id"] for m in raw if m["outcome"] == "ignored" and m.get("rawOutcome")}
    stryker_outcomes = {tuple(row["identity"]): row["outcome"] for row in pair["stryker"]["mutants"]}
    remaining = [
        {"identity": list(key), "upstream_edit": upstream[key], "rmut_edit": edit,
         "stryker_outcome": stryker_outcomes[key]}
        for key, edit in sorted(evidence.items())
        if key in stryker_outcomes and edit["reported_outcome"] != stryker_outcomes[key]
    ]
    return {"raw_mutants": len(raw), "diagnostic_block_candidates": candidate,
            "outcome_differences": differences, "remaining_outcome_differences": remaining,
            "reported_ignores": sorted(reported_ignores),
            "reported_unfinished": [edit["id"] for edit in evidence.values()
                                    if edit["reported_outcome"] in {"runnerError", "hostCrashed"}]}


if __name__ == "__main__":
    print(json.dumps(collect(Path(sys.argv[1])), indent=2))
