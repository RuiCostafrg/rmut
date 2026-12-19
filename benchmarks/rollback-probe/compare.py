"""Reproduce the stock rollback and compare canonical edit identities."""
import argparse
from collections import Counter
import json
from pathlib import Path
import subprocess
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from reports import canonical_edit


def utf16(text):
    return text.encode("utf-16-le")


def compare(args):
    targets = {}
    isolated = []
    for row in json.loads(args.differential.read_text())["differences"]:
        if row["stryker"] != {"buildFailed": 1} or row["rmut"] == {"buildFailed": 1}:
            continue
        path, offset, original, replacement = row["identity"]
        file = Path(path).relative_to("src/FluentValidation")
        ref_id = row["stryker_records"][0]["id"]
        targets[tuple(row["identity"])] = ref_id
        isolated.append(dict(ReferenceId=ref_id, File=file.as_posix(),
                             Offset=offset,
                             Original=original, Replacement=replacement))
    if not targets:
        raise ValueError("No stock compiler disagreements in the differential")
    if len(set(targets.values())) != len(targets) or len(isolated) != len(targets):
        raise ValueError("Disputed edit identities and reference IDs must be unique")
    with tempfile.TemporaryDirectory() as temp:
        edits = Path(temp) / "edits.json"
        edits.write_text(json.dumps(isolated))
        with args.log.open("x") as stream:
            subprocess.run(["dotnet", str(args.probe), str(args.source), str(args.references),
                            str(edits)], stdout=stream, check=True)
    rounds = {}
    direct = {}
    for line in args.log.read_text().splitlines():
        row = json.loads(line)
        if row["kind"] == "isolated":
            ref_id = row["referenceId"]
            if ref_id in direct:
                raise ValueError(f"Duplicate isolated compilation for {ref_id}")
            direct[ref_id] = row
        if row["kind"] != "rollback":
            continue
        file = row["file"]
        source = (args.source / file).read_bytes().decode("utf-8-sig")
        data = utf16(source)
        start, end = row["start"] * 2, row["end"] * 2
        identity = canonical_edit("src/FluentValidation/" + file, source,
                                  len(data[:start].decode("utf-16-le")),
                                  data[start:end].decode("utf-16-le"), row["replacement"])
        if identity in targets:
            ref_id = targets[identity]
            if ref_id in rounds:
                raise ValueError(f"Duplicate stock rollback for {ref_id}")
            rounds[ref_id] = row["round"]
    expected = set(targets.values())
    complete = expected == rounds.keys() == direct.keys()
    summary = dict(expected=len(targets), matched=len(rounds),
                   rounds=dict(Counter(rounds.values())),
                   isolated_compiled=sum(row["success"] for row in direct.values()),
                   missing_rollback=sorted(expected - rounds.keys()),
                   missing_isolated=sorted(expected - direct.keys()))
    if args.evidence:
        summary["edits"] = [
            dict(identity=identity, reference_id=ref_id, rollback_round=rounds.get(ref_id),
                 isolated_compilation=direct.get(ref_id))
            for identity, ref_id in sorted(targets.items())
        ]
        with args.evidence.open("x") as stream:
            json.dump(summary, stream, indent=2)
            stream.write("\n")
    print(json.dumps({key: value for key, value in summary.items() if key != "edits"}, indent=2))
    return complete


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("source", "references", "probe", "differential", "log"):
        parser.add_argument("--" + name, required=True, type=Path)
    parser.add_argument("--evidence", type=Path, help="Write per-edit evidence to a new JSON file")
    sys.exit(0 if compare(parser.parse_args()) else 1)
