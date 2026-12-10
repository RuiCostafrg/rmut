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
    with tempfile.TemporaryDirectory() as temp:
        edits = Path(temp) / "edits.json"
        edits.write_text(json.dumps(isolated))
        with args.log.open("w") as stream:
            subprocess.run(["dotnet", str(args.probe), str(args.source), str(args.references),
                            str(edits)], stdout=stream, check=True)
    rounds = {}
    direct = {}
    for line in args.log.read_text().splitlines():
        row = json.loads(line)
        if row["kind"] == "isolated":
            direct[row["referenceId"]] = row["success"]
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
            rounds[targets[identity]] = row["round"]
    print(json.dumps(dict(expected=len(targets), matched=len(rounds),
                          rounds=dict(Counter(rounds.values())), isolated_compiled=sum(direct.values()),
                          missing=sorted(set(targets.values()) - rounds.keys())), indent=2))
    return set(targets.values()) == rounds.keys() == direct.keys()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("source", "references", "probe", "differential", "log"):
        parser.add_argument("--" + name, required=True, type=Path)
    sys.exit(0 if compare(parser.parse_args()) else 1)
