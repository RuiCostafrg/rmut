"""SmartEnum after a production edit: each tool gets its own seed, then the edit, then the timed run."""
import json, os, re, shutil, statistics, subprocess, sys, types
from collections import Counter
from pathlib import Path
ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "benchmarks"))
import run
stryker, rmut, parent, checkout, out = map(Path, sys.argv[1:6])
WARM, MEASURED = 1, 5
NAME, CHANGED = "smart-enum-method-copies", "src/SmartEnum/ThrowHelper.cs"
manifest = ROOT / "benchmarks/workloads.json"
spec = json.loads(manifest.read_text())[NAME]
# The baseline settings of run 48549847667. The other settings are those of the clean comparison.
BASE = {"project-info": {"version": "benchmark-base"}, "baseline": {"enabled": True, "provider": "Disk"},
        "since": {"enabled": False, "ignore-changes-in": ["**/bin/**", "**/obj/**", "**/TestResults/**"]}}
spec["stryker_config"] = spec["stryker_seed_config"] = {**spec["stryker_config"], **BASE}
spec["rmut_seed_args"] = spec["rmut_args"]
out.mkdir(parents=True)
run.extract_source(spec, out / "input", checkout, manifest)
run.preflight(parent, out)
args = types.SimpleNamespace(stryker=stryker, rmut=rmut, workload=NAME, scenario="incremental", measure=True, cgroup=parent,
                             timeout=1200, output=out, incremental_patch=ROOT / "diag/edit.patch", memory_profile=False)
KEYS = ("elapsed_seconds", "peak_memory_bytes", "cpu_seconds")
# This mutant never ends its recursion and crashes the test process, with normal builds too.
CRASHES = "7F473713"

def git(workspace, *command):
    subprocess.run(["git", "-c", "user.name=Benchmark", "-c", "user.email=benchmark@example.invalid",
                    "-c", "commit.gpgsign=false", *command], cwd=workspace, check=True)

def check(tool, result, directory):
    if tool == "rmut" and result.get("error") == "Tool exited with status 1":
        report = json.loads((directory / "rmut.json").read_text())
        errors = [m["id"][:8] for m in report["mutants"] if m["outcome"] == "runnerError"]
        if errors == [CRASHES] and not report.get("error"):
            result["known_error"] = result.pop("error")
    if "error" in result:
        sys.exit(f"{tool} failed in {directory}: {result['error']}\n" + (directory / "tool.log").read_text()[-3000:])

def defaults(workspace, directory, cgroup):
    config = directory / "c.json"
    config.write_text(json.dumps({"stryker-config": {"reporters": ["json"], "verbosity": "debug", **BASE}}))
    result = run.execute([str(stryker), "--config-file", str(config), "--skip-version-check", "--output", str(workspace.parent)],
                         (workspace / spec["test_project"]).parent, directory / "tool.log", 1200, cgroup)
    if result["exit_code"]: sys.exit("Stryker's defaults failed.\n" + (directory / "tool.log").read_text()[-3000:])
    report = json.loads((workspace.parent / "reports/mutation-report.json").read_text())
    return result, run.stryker_records(report, workspace, spec["project"])

def one(tool, directory):
    workspace = directory / "source"
    directory.mkdir()
    shutil.copytree(out / "input", workspace, symlinks=True)
    git(workspace, "init", "-q", "-b", "benchmark-base")
    if tool != "rmut":
        # Stryker compares with master. Seed against an empty parent, so that every source file counts as changed.
        git(workspace, "commit", "-q", "--allow-empty", "-m", "Empty benchmark base")
        git(workspace, "branch", "master")
    git(workspace, "add", "-f", ".")
    git(workspace, "commit", "-q", "-m", "Frozen source")
    (directory / "seed").mkdir()
    if tool == "defaults":
        seed, seeded = defaults(workspace, directory / "seed", None)
    else:
        seed, seeded = run.invoke(tool, args, spec, workspace, directory / "seed", seed=True)
        check(tool, seed, directory / "seed")
    if tool != "rmut": git(workspace, "branch", "-f", "master", "HEAD")
    subprocess.run(["git", "apply", str(args.incremental_patch)], cwd=workspace, check=True)
    if tool == "defaults":
        result, records = defaults(workspace, directory, parent)
    else:
        result, records = run.invoke(tool, args, spec, workspace, directory)
        check(tool, result, directory)
    log = (directory / "tool.log").read_text()
    if tool != "rmut" and "Found baseline report for current branch" not in log:
        sys.exit("Stryker did not load the baseline of its seed.")
    copies = len(re.findall(r"^Method copy [0-9A-F]{64}$", log, re.M))
    if tool == "rmut" and not copies: sys.exit("Rmut used no method copy.")
    print(directory.name, {k: round(result[k], 2) for k in KEYS}, "seed mutants", len(seeded), "mutants", len(records),
          dict(Counter(r["outcome"] for r in records.values())), "copies", copies, result.get("known_error"), flush=True)
    shutil.rmtree(workspace, ignore_errors=True)
    return result, records

pairs = []
for i in range(WARM + MEASURED):
    pair = {}
    for tool in (("stryker", "rmut") if i % 2 == 0 else ("rmut", "stryker")) + ("defaults",):
        pair[tool] = one(tool, out / f"{i}-{tool}")
    s, r, d = (pair[t][1] for t in ("stryker", "rmut", "defaults"))
    first = pairs[0] if pairs else pair
    stable = all({k: v["outcome"] for k, v in pair[t][1].items()} == {k: v["outcome"] for k, v in first[t][1].items()} for t in pair)
    moves = Counter((s[k]["outcome"], (s[k].get("reason") or "")[:60] if s[k]["outcome"] == "ignored" else "", r[k]["outcome"]) for k in s.keys() & r.keys())
    ran = [k for k in s if s[k]["outcome"] not in ("ignored", "buildFailed")]
    print(f"PAIR {i}: only stryker {len(s.keys() - r.keys())}, only rmut {len(r.keys() - s.keys())}, same as the first pair {stable}")
    print("  Stryker ran", len(ran), "in", dict(Counter(k[0] for k in ran)), "different there", [(k[:2], s[k]["outcome"], r.get(k, {}).get("outcome")) for k in ran if r.get(k, {}).get("outcome") != s[k]["outcome"]])
    print("  Stryker, reason, Rmut", *[f"{n} {m}" for m, n in sorted(moves.items())], sep="\n    ", flush=True)
    pairs.append(pair)

for key in KEYS:
    for other in ("stryker", "defaults"):
        ratios = [p["rmut"][0][key] / p[other][0][key] for p in pairs[WARM:]]
        medians = {t: round(statistics.median(p[t][0][key] for p in pairs[WARM:]), 2) for t in ("rmut", other)}
        print("RESULT", key, "Rmut to", other, "median", round(statistics.median(ratios), 3), "pairs", [round(x, 3) for x in ratios], medians, "limit", run.GATES[key], flush=True)

# Untimed runs of the edited source without a seed show what each mutant does there.
fresh = {}
args.scenario, args.measure = "clean", False
for tool in ("stryker", "rmut"):
    directory = out / f"fresh-{tool}"; directory.mkdir()
    shutil.copytree(out / "input", directory / "source", symlinks=True)
    subprocess.run(["git", "init", "-q"], cwd=directory / "source", check=True)
    subprocess.run(["git", "apply", str(args.incremental_patch)], cwd=directory / "source", check=True)
    result, fresh[tool] = run.invoke(tool, args, spec, directory / "source", directory, fresh=True)
    check(tool, result, directory)
    shutil.rmtree(directory / "source", ignore_errors=True)
same = lambda a, b: sum(a[k]["outcome"] == b[k]["outcome"] for k in a.keys() & b.keys())
last = pairs[-1]["rmut"][1]
print("FRESH Stryker", len(fresh["stryker"]), "Rmut", len(fresh["rmut"]), "equal", same(fresh["stryker"], fresh["rmut"]),
      "; the timed Rmut run equals its fresh run in", same(last, fresh["rmut"]), "and Stryker's fresh run in", same(last, fresh["stryker"]))
print("WHERE Rmut's time goes in the last pair")
print(*re.findall(r"^.*: [\d.]+ s$", (out / f"{WARM + MEASURED - 1}-rmut/tool.log").read_text(), re.M), sep="\n")
print("STRYKER's log of the last pair")
print(*[l[:230] for l in (out / f"{WARM + MEASURED - 1}-stryker/tool.log").read_text().splitlines() if re.search(r"INF|changed|baseline|sessions|Testing", l)][:80], sep="\n")
