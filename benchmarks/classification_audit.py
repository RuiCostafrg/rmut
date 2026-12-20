"""Compare independent builds offline. Never supply a result to either tool."""
import hashlib
import re


def inventory(log):
    digest = r"([A-F0-9]{64})"
    inputs = {}
    shapes = {}
    results = {}
    probes = {}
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
        elif line.startswith(("Classification evidence ", "Probe evidence ")):
            target = probes if line.startswith("Probe ") else results
            match = re.fullmatch(rf"(?:Classification|Probe) evidence {digest} {digest} "
                                 r"(compiled|CS\d+(?:,CS\d+)*) (\d+\.\d+)", line)
            if not match or (match[1], match[2]) in target:
                raise ValueError("Missing or repeated isolated build result")
            target[match[1], match[2]] = (match[3], float(match[4]))
    files = {path: (content, shapes.get(index)) for index, (path, content) in inputs.items()}
    if not files or len(files) != len(inputs) or any(path not in files for path, _ in results.keys() | probes.keys()):
        raise ValueError("Ambiguous source inventory")
    return files, results, probes


def compare_builds(seed_log, edited_log, changed_path, fresh_log=None):
    before, seed, seed_probes = inventory(seed_log)
    after, current, probes = inventory(edited_log)
    changed = hashlib.sha256(changed_path.encode()).hexdigest().upper()
    if (before.keys() != after.keys() or {p for p in before if before[p] != after[p]} != {changed}
            or not before[changed][1] or before[changed][1] != after[changed][1]):
        raise ValueError("Expected only a case change in exception message text")
    hits = [line for line in edited_log.splitlines() if line.startswith("Reused compilation ")]
    projects = [line for line in edited_log.splitlines() if line.startswith("Reused project ")]
    errors = [line for line in edited_log.splitlines() if line.startswith("Reused rejection ")]
    reused_probes = [line for line in edited_log.splitlines() if line.startswith("Reused strict ")]
    if fresh_log is not None:
        fresh_files, fresh, fresh_probes = inventory(fresh_log)
        if fresh_files != after or not hits:
            raise ValueError("Missing unchanged compilation hits or different fresh inputs")
        if reused_probes:
            expected = {f"Reused strict {path} {digest} {status}"
                        for (path, digest), (status, _) in probes.items()}
            if (len(reused_probes) != len(expected) or set(reused_probes) != expected
                    or probes.keys() != fresh_probes.keys()
                    or any(fresh_probes[key][0] != status for key, (status, _) in probes.items())):
                raise ValueError("Reused strict probes differ from independent builds")
        if projects:
            expected = {"Verified project " + line.removeprefix("Reused project ") for line in projects}
            for control in (seed_log, fresh_log):
                verified = [line for line in control.splitlines() if line.startswith("Verified project ")]
                if len(verified) != len(projects) or set(verified) != expected:
                    raise ValueError("Missing independent downstream build evidence")
        for line in hits + projects:
            key = tuple(line.split()[2:])
            if (len(key) != 2 or key[0] == changed or key in current
                    or seed.get(key, (None,))[0] != "compiled" or fresh.get(key, (None,))[0] != "compiled"):
                raise ValueError("Reused compilation lacks independent successful builds")
            current[key] = ("compiled", 0)
        for line in errors:
            parts = line.split()
            key = tuple(parts[2:4])
            if (len(parts) != 5 or key[0] == changed or key in current
                    or not re.fullmatch(r"CS\d+(?:,CS\d+)*", parts[4])
                    or seed.get(key, (None,))[0] != parts[4] or fresh.get(key, (None,))[0] != parts[4]):
                raise ValueError("Reused rejection differs from independent builds")
            current[key] = (parts[4], 0)
    elif hits or projects or errors or reused_probes:
        raise ValueError("Unexpected compilation reuse")
    eligible = {key: value for key, value in current.items() if key[0] != changed}
    if not eligible or not eligible.keys() <= seed.keys():
        raise ValueError("Missing isolated seed compilation")
    for key, (status, _) in eligible.items():
        if seed[key][0] != status:
            raise ValueError(f"Changed compiler result for {key}")
    if edited_log.splitlines().count("Classification seed fingerprint reconstructed.") != 1:
        raise ValueError("Missing or repeated reconstructed seed fingerprint")
    if (not probes or probes.keys() != seed_probes.keys()
            or any(key[0] == changed or seed_probes[key][0] != status
                   for key, (status, _) in probes.items())):
        raise ValueError("Changed probe inputs or compiler diagnostics")
    def seconds(rows, rejected):
        return round(sum(ms for status, ms in rows.values() if (status != "compiled") == rejected) / 1000, 4)

    return {"reused_probes": len(reused_probes), "reused_projects": len(projects),
            "reused_compilations": len(hits), "reused_rejections": len(errors),
            "compiled_edit_seconds": seconds(eligible, False),
            "rejected_edit_seconds": seconds(eligible, True),
            "compiled_probe_seconds": seconds(probes, False),
            "rejected_probe_seconds": seconds(probes, True),
            "unchanged_probes": len(probes),
            "rejected_probes": sum(status != "compiled" for status, _ in probes.values()),
            "probe_seconds": round(sum(ms for _, ms in probes.values()) / 1000, 4),
            "unchanged_edits": len(eligible),
            "rejected": sum(status != "compiled" for status, _ in eligible.values()),
            "selected_edits": len(current) - len(eligible),
            "unchanged_request_seconds": round(sum(ms for _, ms in eligible.values()) / 1000, 4)}
