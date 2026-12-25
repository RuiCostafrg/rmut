"""Paired SmartEnum measurement: matched Stryker against Rmut, plus Stryker's defaults and one memory profile."""
import json, os, re, shutil, statistics, sys, types
from pathlib import Path
ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "benchmarks"))
import run
stryker, rmut, parent, checkout, out = map(Path, sys.argv[1:6])
WARM, MEASURED = 1, 5
name = os.environ.get("WORKLOAD", "smart-enum-in-memory-warm")
manifest = ROOT / "benchmarks/workloads.json"
spec = json.loads(manifest.read_text())[name]
expected = {t: {json.dumps(i): o for i, o in rows} for t, rows in json.loads((ROOT / "diag/expected.json").read_text()).items()}
out.mkdir(parents=True)
run.extract_source(spec, out / "input", checkout, manifest)
run.preflight(parent, out)
args = types.SimpleNamespace(stryker=stryker, rmut=rmut, workload=name, scenario="clean", measure=True, cgroup=parent,
                             timeout=900, output=out, incremental_patch=None, memory_profile=False)
# This mutant (SmartEnum.cs:377, == to !=) never ends its recursion and crashes the test process, with normal builds too.
# Rmut reports it as a runner error and exits with status 1.
CRASHES = "7F473713"
KEYS = ("elapsed_seconds", "peak_memory_bytes", "cpu_seconds")

copies = []

def one(tool, directory):
    result, records = run.run_tool(tool, args, spec, directory)
    got = {json.dumps(list(k)): r["outcome"] for k, r in records.items()}
    changed = [(k[:120], expected[tool].get(k), got.get(k)) for k in sorted(set(got) | set(expected[tool]))
               if expected[tool].get(k) != got.get(k)]
    note = ""
    if tool == "rmut":
        log = (directory / "tool.log").read_text()
        note = {p: len(re.findall("^" + p, log, re.M)) for p in
                ("In-memory build [0-9A-F]", "In-memory build not", "Method copy [0-9A-F]", "Method copy not used", "No method copy", "Warm execution [0-9A-F]", "Warm execution refused",
                 "Warm process retired", "Warm kill repeated", "Warm final control failed", "Warm first tests killed")}
        for line in re.findall(r"^(?:In-memory build (?:ready|compiled).*|Method copies .*|Warm final control: .*)$", log, re.M): print("   ", line)
        report = json.loads((directory / "rmut.json").read_text()) if (directory / "rmut.json").exists() else {"mutants": []}
        errors = [m["id"][:8] for m in report["mutants"] if m["outcome"] == "runnerError"]
        if errors == [CRASHES] and result.get("error") == "Tool exited with status 1" and not report.get("error"):
            result["known_error"] = result.pop("error")
        else:
            print("    runner errors", errors, report.get("error"))
        copies.append(note["Method copy [0-9A-F]"])
    print(directory.name, {k: result.get(k) for k in KEYS}, "mutants", len(got), "different", changed, note, result.get("error"), result.get("known_error"), flush=True)
    shutil.rmtree(directory / "source", ignore_errors=True)
    return result, not changed and "error" not in result

def defaults(directory):
    directory.mkdir()
    shutil.copytree(out / "input", directory / "source")
    config = directory / "c.json"
    config.write_text(json.dumps({"stryker-config": {"reporters": ["progress", "json"]}}))
    r = run.execute([str(stryker), "--config-file", str(config), "--skip-version-check", "--output", str(directory)],
                    (directory / "source" / spec["test_project"]).parent, directory / "tool.log", 900, parent)
    print(directory.name, {k: r.get(k) for k in KEYS}, "exit", r["exit_code"], flush=True)
    shutil.rmtree(directory / "source", ignore_errors=True)
    return r

pairs, same = [], True
for i in range(WARM + MEASURED):
    pair = {}
    for tool in (("stryker", "rmut") if i % 2 == 0 else ("rmut", "stryker")):
        pair[tool], ok = one(tool, out / f"{i}-{tool}")
        same &= ok
    pair["defaults"] = defaults(out / f"{i}-defaults")
    if i >= WARM:
        pairs.append(pair)
rows = {}
for key in KEYS:
    ratios = [p["rmut"][key] / p["stryker"][key] for p in pairs]
    rows[key] = {"medians": {t: statistics.median(p[t][key] for p in pairs) for t in ("stryker", "rmut", "defaults")},
                 "ratios": [round(r, 3) for r in ratios], "median_ratio": round(statistics.median(ratios), 3),
                 "worst": round(max(ratios), 3), "limit": run.GATES[key], "all_within": max(ratios) <= run.GATES[key],
                 "ratios_to_defaults": [round(p["rmut"][key] / p["defaults"][key], 3) for p in pairs]}
copies_used = min(copies) if "method-copies" in name else None
summary = {"outcomes_equal": same, "targets_met": all(rows[key]["all_within"] for key in KEYS), "copies_used": copies_used, **rows}
print("SUMMARY", json.dumps(summary, indent=1), flush=True)
(out / "summary.json").write_text(json.dumps(summary, indent=1))

# Where the peak is: sampled separately, because sampling costs time.
args.memory_profile, args.measure = True, False
for tool in ("rmut", "stryker"):
    same &= one(tool, out / f"profile-{tool}")[1]
    rows = [json.loads(l) for l in (out / f"profile-{tool}" / "memory.jsonl").open()]
    start = rows[0]["time"]
    # The largest use in each two seconds, with the processes that held it.
    best = {}
    for r in rows:
        slot = int((r["time"] - start) // 2)
        if slot not in best or r["memory_current_bytes"] > best[slot]["memory_current_bytes"]:
            best[slot] = r
    print("PROFILE", tool)
    for slot, r in best.items():
        held = sorted(((p["pss_kib"] or 0) // 1024, " ".join(p["command"])[-70:]) for p in r["processes"])[::-1][:5]
        print(slot * 2, r["memory_current_bytes"] >> 20, {k: v >> 20 for k, v in r["charge"].items()}, held)
# A missed target is a result, not a failure of the measurement.
sys.exit("An outcome differs, or a tool failed." if not same else "A run used no method copy." if copies_used == 0 else 0)
