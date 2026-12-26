"""Whole Rmut runs of the one edited file of SmartEnum, with the options that exist today, next to Stryker after the same edit."""
import json, os, re, shutil, statistics, subprocess, sys, types
from pathlib import Path
ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "benchmarks"))
import run
stryker, rmut, parent, checkout, out = map(Path, sys.argv[1:6])
QUICK = os.environ.get("QUICK")
manifest = ROOT / "benchmarks/workloads.json"
spec = json.loads(manifest.read_text())["smart-enum-method-copies"]
PATCH, REPEAT = ROOT / "diag/edit.patch", 1 if QUICK else 5
out.mkdir(parents=True)
run.extract_source(spec, out / "input", checkout, manifest)
run.preflight(parent, out)
box = out / "box"; work = box / "source"; seeded = out / "seeded"; kept = box / "kept"
FILE = "src/SmartEnum/ThrowHelper.cs"
(out / "inputs.json").write_text('{"complete": true, "externalInputs": []}')
COPIES = ["--discovery", "stryker", "--mutant-build", "method-copies", "--test-host", "warm"]
RECORD = [*COPIES, "--since-last-run", str(kept), "--cache-inputs", str(out / "inputs.json")]
VARIANTS = {"kept, analyzers off": RECORD, "kept, analyzers on": RECORD}
CRASHES = "7F473713"
def fresh(source, edit=True):
    shutil.rmtree(box, ignore_errors=True)
    box.mkdir()
    subprocess.run(["cp", "-a", source, work], check=True)
    if edit:
        subprocess.run(["git", "apply", str(PATCH)], cwd=work, check=True)
        if "$\"The {typeof(TEnum).Name} does not contain" not in (work / FILE).read_text(): sys.exit("The edit was not applied.")

def rmut_run(name, directory, *, cgroup=parent, profile=False):
    directory.mkdir(exist_ok=True)
    command = [str(rmut), "run", "--project", spec["project"], "--test-project", spec["test_project"], "--json", str(directory / "rmut.json"), *VARIANTS[name]]
    os.environ.pop("RMUT_TRIAL_ANALYZERS", None); run.ENV.pop("RMUT_TRIAL_ANALYZERS", None)
    if name.endswith("on"): run.ENV["RMUT_TRIAL_ANALYZERS"] = "1"
    r = run.execute(command, work, directory / "tool.log", 400, cgroup, profile=profile)
    log = (directory / "tool.log").read_text()
    report = json.loads((directory / "rmut.json").read_text())
    bad = [m["id"][:8] for m in report["mutants"] if m["outcome"] in ("runnerError", "timedOut")]
    if report.get("error") or report["baseline"]["outcome"] != "passed" or bad != ([CRASHES] if "seed" in directory.name else []): sys.exit(f"{name} failed {bad}\n{log[-4000:]}")
    if "Method copies ready" not in log: sys.exit(f"No method copies\n{log[:4000]}")
    r["phases"] = {k: float(v) for k, v in re.findall(r"^(Trial, \w+|In-memory build ready|Method copies ready.*?|In-memory build compiled.*?|Original baseline test): ([0-9.]+) s$", log, re.M)}
    r["outcomes"] = sorted((m["id"][:8], m["outcome"]) for m in report["mutants"] if m["outcome"] != "ignored")
    if "kept" in name and "seed" not in directory.name:
        partial = report.get("partial") or sys.exit(f"Not a partial run\n{log[-4000:]}")
        if partial["changedFiles"] != [FILE]: sys.exit(str(partial))
    return r, log

# Each run that keeps its build starts from the same seed, made before the edit.
for i, name in enumerate(VARIANTS):
    if "kept" not in name: continue
    fresh(out / "input", edit=False)
    rmut_run(name, out / f"seed-{i}")  # The shell of the cgroup launcher sets PWD, which Rmut compares.
    subprocess.run(["cp", "-a", kept, out / f"kept-{i}"], check=True)

def once(name, directory, **options):
    fresh(out / "input")
    i = list(VARIANTS).index(name)
    if "kept" in name: subprocess.run(["cp", "-a", out / f"kept-{i}", kept], check=True)
    return rmut_run(name, directory, **options)

med = lambda rows, key: statistics.median(r[key] for r in rows)
MB = 1048576
results = {name: [] for name in VARIANTS}
for i in range(REPEAT + (not QUICK)):
    for name in list(VARIANTS) if i % 2 == 0 else list(VARIANTS)[::-1]:
        r, log = once(name, out / f"{i}-{list(VARIANTS).index(name)}")
        if i or QUICK: results[name].append(r)
        if i == 0: print("LOG", name, *[l[:200] for l in log.splitlines() if not re.match(r"^(Warm|Method copy|Mutant)", l)][:45], sep="\n    ", flush=True)
for name, rows in results.items():
    counts = {o: [x[1] for x in rows[0]["outcomes"]].count(o) for o in {x[1] for x in rows[0]["outcomes"]}}
    print(f"RMUT {name:36} {med(rows, 'elapsed_seconds'):6.2f} s (max {max(r['elapsed_seconds'] for r in rows):.2f})", *([] if QUICK else [f"cpu {med(rows, 'cpu_seconds'):6.2f}, peak {med(rows, 'peak_memory_bytes') / MB:4.0f} MB (max {max(r['peak_memory_bytes'] for r in rows) / MB:.0f})"]), counts, "same each time", all(r["outcomes"] == rows[0]["outcomes"] for r in rows), flush=True)
for name, rows in results.items(): print("PHASES", name, {k: round(statistics.median(r["phases"].get(k, 0) for r in rows), 2) for k in rows[0]["phases"]})
print("SAME OUTCOMES in all variants:", len({str(rows[0]["outcomes"]) for rows in results.values()}) == 1)
if QUICK: sys.exit()
for i, name in enumerate(VARIANTS):
    directory = out / f"p-{i}"
    once(name, directory, profile=True)
    rows = [json.loads(l) for l in (directory / "memory.jsonl").open()]
    print("PEAKS", name)
    # The highest sample of each two seconds shows every stage.
    slots = {}
    for r in rows:
        slot = int(r["time"] - rows[0]["time"]) // 2
        if r["memory_current_bytes"] > slots.get(slot, r | {"memory_current_bytes": 0})["memory_current_bytes"]: slots[slot] = r
    for slot, r in slots.items():
        held = sorted(((p["pss_kib"] or 0) >> 10, " ".join(p["command"])[-45:]) for p in r["processes"])[::-1][:3]
        print(f"   {slot * 2:3} s {r['memory_current_bytes'] >> 20:4} MB", *held, flush=True)

# Stryker after the same edit on this machine gives the limits.
BASE = {"project-info": {"version": "benchmark-base"}, "baseline": {"enabled": True, "provider": "Disk"},
        "since": {"enabled": False, "ignore-changes-in": ["**/bin/**", "**/obj/**", "**/TestResults/**"]}}
spec["stryker_config"] = spec["stryker_seed_config"] = {**spec["stryker_config"], **BASE}
args = types.SimpleNamespace(stryker=stryker, rmut=rmut, workload="", scenario="incremental", measure=True, cgroup=parent, timeout=1200, output=out, incremental_patch=PATCH, memory_profile=False)
fresh(out / "input", edit=False)
git = lambda *c: subprocess.run(["git", "-c", "user.name=Benchmark", "-c", "user.email=benchmark@example.invalid", "-c", "commit.gpgsign=false", *c], cwd=work, check=True)
git("init", "-q", "-b", "benchmark-base"); git("commit", "-q", "--allow-empty", "-m", "Empty"); git("branch", "master"); git("add", "-f", "."); git("commit", "-q", "-m", "Frozen source")
(box / "seed").mkdir()
seed, _ = run.invoke("stryker", args, spec, work, box / "seed", seed=True)
if "error" in seed: sys.exit(seed["error"])
git("branch", "-f", "master", "HEAD")
subprocess.run(["git", "apply", str(PATCH)], cwd=work, check=True)
subprocess.run(["cp", "-a", box, out / "box-seeded"], check=True)
rows = []
for i in range(6):
    shutil.rmtree(box); subprocess.run(["cp", "-a", out / "box-seeded", box], check=True)
    r, records = run.invoke("stryker", args, spec, work, box)
    if "error" in r: sys.exit(r["error"])
    if i: rows.append(r)
print("STRYKER after the edit:", {k: round(med(rows, k), 2) for k in ("elapsed_seconds", "cpu_seconds")}, f"{med(rows, 'peak_memory_bytes') / MB:.0f} MB")
for name, mine in results.items():
    # The slowest Rmut run against the fastest Stryker run is stricter than any pair.
    print(f"RATIO {name:36}", *[f"{key.split('_')[0]} {med(mine, key) / med(rows, key):.3f} (worst {max(r[key] for r in mine) / min(r[key] for r in rows):.3f}, limit {limit})" for key, limit in (("elapsed_seconds", .5), ("cpu_seconds", .8), ("peak_memory_bytes", .8))])
