"""SmartEnum after an edit of one file: whole runs of Rmut and Stryker.NET, with the product and the measuring code of main.

Fixed before the runs: six machines, one warm-up round, five measured rounds, no round dropped. Each round has every tool
once, in alternating order. A pair is the Rmut run and the matched Stryker run of one round. Every pair must stay within
the limits, also against the Stryker runs with one more thread, and the outcomes must be the same.
"""
import json, os, re, shutil, statistics, subprocess, sys, types
from pathlib import Path
ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "benchmarks"))
import run
from reports import rmut_records
stryker, rmut, parent, checkout, out = map(Path, sys.argv[1:6])
manifest = ROOT / "benchmarks/workloads.json"
spec = json.loads(manifest.read_text())["smart-enum-method-copies"]
PATCH, ROUNDS, FILE = ROOT / "diag/edit.patch", 5, "src/SmartEnum/ThrowHelper.cs"
LIMITS = {"elapsed_seconds": .5, "cpu_seconds": .8, "peak_memory_bytes": .8}
SETTING = "DOTNET_ThreadPool_ForceMinWorkerThreads"
EXTRA = len(os.sched_getaffinity(0)) + 1
CRASHES = "7F473713"  # Ends the test process in the seed, which tests every file. It is not in the edited file.
out.mkdir(parents=True)
run.extract_source(spec, out / "input", checkout, manifest)
run.preflight(parent, out)
box = out / "box"; work = box / "source"; kept = box / "kept"
(out / "inputs.json").write_text('{"complete": true, "externalInputs": []}')
OPTIONS = [*spec["rmut_args"], "--since-last-run", str(kept), "--cache-inputs", str(out / "inputs.json"), "--last-build", "reuse",
           "--last-build-failures", "reuse", "--original-build", "without-analyzers", "--test-threads", "extra"]
print("OPTIONS", *OPTIONS, flush=True)

def fresh(edit=True):
    shutil.rmtree(box, ignore_errors=True)
    box.mkdir()
    subprocess.run(["cp", "-a", out / "input", work], check=True)
    if edit:
        subprocess.run(["git", "apply", str(PATCH)], cwd=work, check=True)
        if "$\"The {typeof(TEnum).Name} does not contain" not in (work / FILE).read_text(): sys.exit("The edit was not applied.")

def rmut_run(directory, seed=False):
    directory.mkdir()
    r = run.execute([str(rmut), "run", "--project", spec["project"], "--test-project", spec["test_project"], "--json",
                     str(directory / "rmut.json"), *OPTIONS], work, directory / "tool.log", 400, parent)
    log = (directory / "tool.log").read_text()
    if not (directory / "rmut.json").exists(): sys.exit(f"FAILED: no report\n{log[-4000:]}")
    report = json.loads((directory / "rmut.json").read_text())
    bad = [m["id"][:8] for m in report["mutants"] if m["outcome"] in ("runnerError", "timedOut")]
    if report.get("error") or report["baseline"]["outcome"] != "passed" or bad != ([CRASHES] if seed else []): sys.exit(f"FAILED {bad}\n{log[-4000:]}")
    threads = report.get("testThreads") or {}
    wanted = ["Method copies ready", f"Test thread pool minimum: {EXTRA}", "code analyzers off"]
    if not seed: wanted += ["The build of the last run was reused. 1 source files changed.", "build failures in unchanged files were reused"]
    missing = [text for text in wanted if text not in log]
    if missing or (threads.get("used"), threads.get("minimum")) != ("extra", EXTRA): sys.exit(f"FAILED: not as planned {missing} {threads}\n{log[:4000]}")
    if not seed:
        if (report.get("partial") or {}).get("changedFiles") != [FILE]: sys.exit(f"FAILED: {report.get('partial')}")
    r["records"] = {k: v["outcome"] for k, v in rmut_records(report, work).items()}
    return r

# Every measured run starts from the same seed, made before the edit.
fresh(edit=False)
seeds = {"Rmut": rmut_run(out / "seed", seed=True)["records"]}
subprocess.run(["cp", "-a", kept, out / "kept"], check=True)

BASE = {"project-info": {"version": "benchmark-base"}, "baseline": {"enabled": True, "provider": "Disk"},
        "since": {"enabled": False, "ignore-changes-in": ["**/bin/**", "**/obj/**", "**/TestResults/**"]}}
spec["stryker_config"] = spec["stryker_seed_config"] = {**spec["stryker_config"], **BASE}
args = types.SimpleNamespace(stryker=stryker, rmut=rmut, workload="", scenario="incremental", measure=True, cgroup=parent, timeout=1200, output=out, incremental_patch=PATCH, memory_profile=False)
git = lambda *c: subprocess.run(["git", "-c", "user.name=Benchmark", "-c", "user.email=benchmark@example.invalid", "-c", "commit.gpgsign=false", *c], cwd=work, check=True)
def default_run(measured=True):
    config = box / "defaults.json"
    config.write_text(json.dumps({"stryker-config": {"reporters": ["json"], **BASE}}))
    r = run.execute([str(stryker), "--config-file", str(config), "--skip-version-check", "--output", str(box)],
                    (work / spec["test_project"]).parent, box / "tool.log", 1200, parent if measured else None)
    if r["exit_code"]: sys.exit((box / "tool.log").read_text()[-3000:])
    return r
def matched_run(seed=False):
    r, records = run.invoke("stryker", args, spec, work, box / "seed" if seed else box, seed=seed)
    if "error" in r: sys.exit(r["error"])
    return r | {"records": {k: v["outcome"] for k, v in records.items()}}
for kind in ("matched", "default"):
    fresh(edit=False)
    git("init", "-q", "-b", "benchmark-base"); git("commit", "-q", "--allow-empty", "-m", "Empty"); git("branch", "master"); git("add", "-f", "."); git("commit", "-q", "-m", "Frozen source")
    (box / "seed").mkdir()
    if kind == "matched": seeds["Stryker"] = matched_run(seed=True)["records"]
    else: default_run(False)
    git("branch", "-f", "master", "HEAD")
    subprocess.run(["git", "apply", str(PATCH)], cwd=work, check=True)
    subprocess.run(["cp", "-a", box, out / f"box-{kind}"], check=True)
def stryker_run(kind):
    shutil.rmtree(box); subprocess.run(["cp", "-a", out / f"box-{'default' if kind == 'default' else 'matched'}", box], check=True)
    if kind == "threaded": run.ENV[SETTING] = f"{EXTRA:X}"
    try: return default_run() if kind == "default" else matched_run()
    finally: run.ENV.pop(SETTING, None)
def rmut_round(i):
    fresh()
    subprocess.run(["cp", "-a", out / "kept", kept], check=True)
    return rmut_run(out / f"round-{i}")

NAMES = {"matched": "Stryker matched", "threaded": "Stryker matched, one more thread", "default": "Stryker defaults"}
rows = {name: [] for name in ("rmut", *NAMES)}
tested = lambda records: {k: v for k, v in records.items() if k[0] == FILE and v in ("killed", "survived")}
failures = lambda records: {k for k, v in records.items() if v == "buildFailed"}
same = True
for i in range(ROUNDS + 1):
    result = {name: rmut_round(i) if name == "rmut" else stryker_run(name) for name in [*rows][::1 if i % 2 == 0 else -1]}
    mine = result["rmut"]["records"]
    equal = bool(tested(mine)) and tested(mine) == tested(result["matched"]["records"]) and result["matched"]["records"] == result["threaded"]["records"]
    if rows["rmut"]: equal = equal and mine == rows["rmut"][0]["records"]
    same = same and equal
    # Printed at once, so that a machine that is lost later has still reported this pair.
    for name in rows: print("WARM-UP" if i == 0 else f"ROUND {i}", f"{name:9}", *[f"{result[name][key]:.2f} s" if "seconds" in key else f"{result[name][key] / 1048576:.0f} MB" for key in LIMITS], flush=True)
    print("OUTCOMES same", equal, f"({len(tested(mine))} tested mutants of the edited file)", flush=True)
    if i:
        for name in rows: rows[name].append(result[name])

ok = same
for name, label in NAMES.items():
    pairs = {key: [m[key] / o[key] for m, o in zip(rows["rmut"], rows[name], strict=True)] for key in LIMITS}
    good = all(max(pairs[key]) <= limit for key, limit in LIMITS.items())
    if name != "default": ok = ok and good
    print(f"RATIO to {label:32}", *[f"{key.split('_')[0]} {statistics.median(pairs[key]):.3f} worst {max(pairs[key]):.3f} |" for key in LIMITS],
          "only for information" if name == "default" else f"ALL {ROUNDS} PAIRS PASS {good}", flush=True)
mine, theirs = rows["rmut"][0]["records"], rows["matched"][0]["records"]
print("BUILD FAILURES", f"Rmut {len(failures(mine))}, Stryker {len(failures(theirs))}")
for k in sorted(failures(mine) ^ failures(theirs)): print("   differs:", k[0], k[1], repr(k[2][:60]), "Rmut", mine.get(k), "Stryker", theirs.get(k), "| in the seed", {tool: v.get(k) for tool, v in seeds.items()})
for k in [k for k, v in seeds["Rmut"].items() if v in ("runnerError", "timedOut")]:
    print("CRASH in the seed:", k, {tool: v.get(k) for tool, v in seeds.items()}, "after the edit", mine.get(k), theirs.get(k))
print("VERDICT", "PASS" if ok else "FAIL", flush=True)
if not ok: sys.exit(1)
