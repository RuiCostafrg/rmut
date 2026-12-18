"""Compare independent builds offline. Never supply a result to either tool."""
import hashlib
import re


def inventory(log):
    digest = r"([A-F0-9]{64})"
    inputs = {}
    shapes = {}
    results = {}
    for line in log.splitlines():
        if line.startswith("Classification input "):
            match = re.fullmatch(rf"Classification input (\d+) {digest} {digest}", line)
            if not match or match[1] in inputs:
                raise ValueError("Invalid or repeated source input")
            inputs[match[1]] = (match[2], match[3])
        elif line.startswith("Exception message shape "):
            match = re.fullmatch(rf"Exception message shape (\d+) {digest}", line)
            if not match or match[1] not in inputs or match[1] in shapes:
                raise ValueError("Invalid or repeated message shape")
            shapes[match[1]] = match[2]
        elif line.startswith("Classification evidence "):
            match = re.fullmatch(rf"Classification evidence {digest} {digest} "
                                 r"(compiled|CS\d+(?:,CS\d+)*) (\d+\.\d+)", line)
            if not match or (match[1], match[2]) in results:
                raise ValueError("Missing or repeated isolated build result")
            results[match[1], match[2]] = (match[3], float(match[4]))
    files = {path: (content, shapes.get(index)) for index, (path, content) in inputs.items()}
    if not files or len(files) != len(inputs) or any(path not in files for path, _ in results):
        raise ValueError("Ambiguous source inventory")
    return files, results


def compare_builds(seed_log, edited_log, changed_path):
    before, seed = inventory(seed_log)
    after, current = inventory(edited_log)
    changed = hashlib.sha256(changed_path.encode()).hexdigest().upper()
    if (before.keys() != after.keys() or {p for p in before if before[p] != after[p]} != {changed}
            or not before[changed][1] or before[changed][1] != after[changed][1]):
        raise ValueError("Expected only a case change in exception message text")
    eligible = {key: value for key, value in current.items() if key[0] != changed}
    if not eligible or not eligible.keys() <= seed.keys():
        raise ValueError("Missing isolated seed compilation")
    for key, (status, _) in eligible.items():
        if seed[key][0] != status:
            raise ValueError(f"Changed compiler result for {key}")
    return {"unchanged_edits": len(eligible),
            "rejected": sum(status != "compiled" for status, _ in eligible.values()),
            "selected_edits": len(current) - len(eligible),
            "unchanged_request_seconds": round(sum(ms for _, ms in eligible.values()) / 1000, 4)}
