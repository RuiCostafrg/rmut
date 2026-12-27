"""Whole Rmut runs of the one edited file of SmartEnum, with the options that exist today, next to Stryker after the same edit."""
import json, os, re, shutil, statistics, subprocess, sys, threading, time, types
from pathlib import Path
ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "benchmarks"))
import run
from reports import rmut_records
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
REUSE = [*RECORD, "--last-build", "reuse", "--last-build-failures", "reuse"]
OFF = [*REUSE, "--original-build", "without-analyzers"]
VARIANTS = {"without analyzers": OFF, "one more thread": OFF, "one more thread, with analyzers": REUSE}
POOL = out / "pool.txt"
# These runs only log the thread pool. They are not measured.
LOGGED = {"pool log": OFF, "pool log, one more thread": OFF}
VARIANTS |= LOGGED
SETTING = "DOTNET_ThreadPool_ForceMinWorkerThreads"
def variables(name):
    return [*(["RMUT_TRIAL=threads"] if "one more thread" in name else []), *([f"RMUT_POOL={POOL}"] if name in LOGGED else [])]
def watch_setting(label, action):
    # Names the processes that got the setting, and those that did not.
    seen, done = {}, threading.Event()
    def look():
        while not done.wait(0.03):
            for p in Path("/proc").glob("[0-9]*"):
                try: command, env = (p / "cmdline").read_text().replace("\0", " "), (p / "environ").read_text().split("\0")
                except (OSError, UnicodeError): continue
                kind = next((k for k, t in (("testhost", "testhost.dll"), ("warm process", "--serve"), ("vstest", "vstest.console"), ("rmut-compiler", "rmut-compiler"), ("csc", "csc"), ("dotnet build", "dotnet build"), ("dotnet test", "dotnet test"), ("stryker", "dotnet-stryker"), ("rmut", "/rmut ")) if t in command), None)
                if kind: seen.setdefault(kind, set()).add(next((e.split("=")[1] for e in env if e.startswith(SETTING + "=")), None))
    thread = threading.Thread(target=look); thread.start()
    try: return action()
    finally:
        done.set(); thread.join(); print("WHO has the setting,", label, seen, flush=True)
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
    command = [*(["env", *variables(name)] if variables(name) else []), str(rmut), "run", "--project", spec["project"], "--test-project", spec["test_project"], "--json", str(directory / "rmut.json"), *VARIANTS[name]]
    r = run.execute(command, work, directory / "tool.log", 400, cgroup, profile=profile)
    log = (directory / "tool.log").read_text()
    report = json.loads((directory / "rmut.json").read_text())
    bad = [m["id"][:8] for m in report["mutants"] if m["outcome"] in ("runnerError", "timedOut")]
    if report.get("error") or report["baseline"]["outcome"] != "passed" or bad != ([CRASHES] if "seed" in directory.name else []): sys.exit(f"{name} failed {bad}\n{log[-4000:]}")
    if "Method copies ready" not in log: sys.exit(f"No method copies\n{log[:4000]}")
    r["phases"] = {k: float(v) for k, v in re.findall(r"^(Run record compared|In-memory build ready|Method copies ready.*?|In-memory build compiled.*?|Original baseline test): ([0-9.]+) s$", log, re.M)}
    r["outcomes"] = sorted((m["id"][:8], m["outcome"]) for m in report["mutants"] if m["outcome"] != "ignored")
    if "seed" not in directory.name:
        if "The build of the last run was reused. 1 source files changed." not in log or "build failures in unchanged files were reused" not in log or ("code analyzers off" in log) != ("with analyzers" not in name): raise ValueError(f"Not as planned\n{log[:2500]}")
        r["records"] = rmut_records(report, work)
        partial = report.get("partial") or sys.exit(f"Not a partial run\n{log[-4000:]}")
        if partial["changedFiles"] != [FILE]: sys.exit(str(partial))
    return r, log

# Every measured run starts from the same seed, made before the edit.
for i, name in enumerate(VARIANTS):
    fresh(out / "input", edit=False)
    rmut_run(name, out / f"seed-{i}")  # The shell of the cgroup launcher sets PWD, which Rmut compares.
    subprocess.run(["cp", "-a", kept, out / f"kept-{name}"], check=True)

def once(name, directory, **options):
    fresh(out / "input")
    subprocess.run(["cp", "-a", out / f"kept-{name}", kept], check=True)
    return rmut_run(name, directory, **options)

# Stryker after the same edit on this machine gives the limits. Its seed is made first, so that the measured runs can alternate.
BASE = {"project-info": {"version": "benchmark-base"}, "baseline": {"enabled": True, "provider": "Disk"},
        "since": {"enabled": False, "ignore-changes-in": ["**/bin/**", "**/obj/**", "**/TestResults/**"]}}
spec["stryker_config"] = spec["stryker_seed_config"] = {**spec["stryker_config"], **BASE}
args = types.SimpleNamespace(stryker=stryker, rmut=rmut, workload="", scenario="incremental", measure=True, cgroup=parent, timeout=1200, output=out, incremental_patch=PATCH, memory_profile=False)
git = lambda *c: subprocess.run(["git", "-c", "user.name=Benchmark", "-c", "user.email=benchmark@example.invalid", "-c", "commit.gpgsign=false", *c], cwd=work, check=True)
def default_run(measured):
    config = box / "defaults.json"
    config.write_text(json.dumps({"stryker-config": {"reporters": ["json"], **BASE}}))
    r = run.execute([str(stryker), "--config-file", str(config), "--skip-version-check", "--output", str(box)],
                    (work / spec["test_project"]).parent, box / "tool.log", 1200, parent if measured else None)
    if r["exit_code"]: sys.exit((box / "tool.log").read_text()[-3000:])
    return r
def matched_run(seed=False):
    directory = box / "seed" if seed else box
    r, records = run.invoke("stryker", args, spec, work, directory, seed=seed)
    if "error" in r: sys.exit(r["error"])
    return r | {"records": records}
for kind in ("matched", "default"):
    fresh(out / "input", edit=False)
    git("init", "-q", "-b", "benchmark-base"); git("commit", "-q", "--allow-empty", "-m", "Empty"); git("branch", "master"); git("add", "-f", "."); git("commit", "-q", "-m", "Frozen source")
    (box / "seed").mkdir()
    matched_run(seed=True) if kind == "matched" else default_run(False)
    git("branch", "-f", "master", "HEAD")
    subprocess.run(["git", "apply", str(PATCH)], cwd=work, check=True)
    subprocess.run(["cp", "-a", box, out / f"box-{kind}"], check=True)
med = lambda rows, key: statistics.median(r[key] for r in rows)
MB = 1048576
results = {name: [] for name in VARIANTS if name not in LOGGED}
others, defaults, threaded = [], [], []
def stryker_run(kind):
    shutil.rmtree(box); subprocess.run(["cp", "-a", out / f"box-{'default' if kind == 'default' else 'matched'}", box], check=True)
    if kind == "threaded": run.ENV[SETTING] = f"{len(os.sched_getaffinity(0)) + 1:X}"
    try: return default_run(True) if kind == "default" else matched_run()
    finally: run.ENV.pop(SETTING, None)
for i in range(REPEAT + 1):
    # Each round has every tool once, in alternating order. The first round only warms up.
    for name in [*(n for n in VARIANTS if n not in LOGGED), "matched", "threaded", "default"][::1 if i % 2 == 0 else -1]:
        if name in ("matched", "threaded", "default"):
            r = stryker_run(name) if i else watch_setting(f"Stryker {name}", lambda: stryker_run(name))
            if i: {"matched": others, "threaded": threaded, "default": defaults}[name].append(r)
            continue
        if name not in results: continue
        go = lambda: once(name, out / f"{i}-{list(VARIANTS).index(name)}")
        try: r, log = go() if i else watch_setting(name, go)
        except ValueError as error:
            # The other variants still give numbers.
            print("FAILED", name, "in round", i, error, flush=True); del results[name]
            continue
        if i: results[name].append(r)
        if i == 0: print("LOG", name, *[l[:200] for l in log.splitlines() if not re.match(r"^(Warm|Method copy|Mutant)", l)][:45], sep="\n    ", flush=True)
for name, rows in results.items():
    counts = {o: [x[1] for x in rows[0]["outcomes"]].count(o) for o in {x[1] for x in rows[0]["outcomes"]}}
    print(f"RMUT {name:36} {med(rows, 'elapsed_seconds'):6.2f} s (max {max(r['elapsed_seconds'] for r in rows):.2f})", *([] if QUICK else [f"cpu {med(rows, 'cpu_seconds'):6.2f}, peak {med(rows, 'peak_memory_bytes') / MB:4.0f} MB (max {max(r['peak_memory_bytes'] for r in rows) / MB:.0f})"]), counts, "same each time", all(r["outcomes"] == rows[0]["outcomes"] for r in rows), flush=True)
for name, rows in results.items(): print("PHASES", name, {k: round(statistics.median(r["phases"].get(k, 0) for r in rows), 2) for k in rows[0]["phases"]})
# Where the time of each run went: the slowest run beside the median one, line by line.
def rounds(name, rows):
    print("ROUNDS", name, *[f"{label} {[round(value(r), 2) for r in rows]}" for label, value in (
        ("elapsed", lambda r: r["elapsed_seconds"]), ("cpu", lambda r: r["cpu_seconds"]), ("tail after exit", lambda r: r["elapsed_seconds"] - r["exited"]),
        ("steal", lambda r: r["steal"]), ("iowait", lambda r: r["iowait"]))])
rounds("Stryker matched", others); rounds("Stryker, one more thread", threaded); rounds("Stryker default", defaults)
for name, rows in results.items():
    rounds(name, rows)
    ranked = sorted(rows, key=lambda r: r["elapsed_seconds"]); middle, slow = ranked[len(ranked) // 2], ranked[-1]
    print("LEFT", name, slow["left"])
    # Every full run of the tests: the baseline, each mutant after the first ones, and the final control.
    for r in rows:
        at = lambda start: next(t for t, text in r["lines"] if text.startswith(start))
        warm = [t for t, text in r["lines"] if text.startswith(("Warm execution", "Warm final control"))]
        print("STAGES", name, "baseline", round(at("Baseline") - at("The build of the last"), 2), "warm start", round(warm[0] - at("In-memory build compiled"), 2),
              "warm runs", [round(b - a, 2) for a, b in zip(warm, warm[1:])])
    for (a, text), (b, other) in zip(middle["lines"], slow["lines"]):
        print(f"LINE {a:7.3f} {b:7.3f} {b - a:+7.3f} {text[:80]}", "" if text[:12] == other[:12] else f"BUT {other[:60]}")
print("SAME OUTCOMES in all variants:", len({str(rows[0]["outcomes"]) for rows in results.values()}) == 1)
for name in LOGGED:
    for i in range(4):
        POOL.unlink(missing_ok=True)
        r, _ = once(name, out / f"log-{i}-{list(VARIANTS).index(name)}")
        logged, runs = [l.split(" ", 1) for l in POOL.read_text().splitlines()], []
        for ms, text in logged:
            if text.startswith("run"): runs.append((int(ms), text, []))
            elif runs: runs[-1][2].append(f"{int(ms) - runs[-1][0]}ms {text}")
        ended = [(start, text, notes, next(int(n.split("ms")[0]) for n in notes if n.endswith(" end"))) for start, text, notes in runs]
        print("POOL", name, "round", i, f"{r['elapsed_seconds']:.2f} s, runs in ms", [ms for *_, ms in ended], ended[0][2][-1], flush=True)
        for _, text, notes, ms in ended[1:]:
            if ms > 550: print("POOL    slow:", text, notes[:26])
        if i == 0: print("POOL    last:", ended[-1][1], ended[-1][2][:26])
for i, name in enumerate(results):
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

print("STRYKER after the edit:", {k: round(med(others, k), 2) for k in ("elapsed_seconds", "cpu_seconds")}, f"{med(others, 'peak_memory_bytes') / MB:.0f} MB")
KEYS = (("elapsed_seconds", .5), ("cpu_seconds", .8), ("peak_memory_bytes", .8))
for name, mine in results.items():
    pairs = {key: sorted(m[key] / o[key] for m, o in zip(mine, others, strict=True)) for key, _ in KEYS}
    print(f"RATIO {name:24}", *[f"{key.split('_')[0]} {statistics.median(pairs[key]):.3f} (worst pair {pairs[key][-1]:.3f}, limit {limit})" for key, limit in KEYS], "ALL PAIRS PASS", all(pairs[key][-1] <= limit for key, limit in KEYS))
for name, mine in results.items():
    print(f"RATIO {name} against Stryker with one more thread", *[f"{key.split('_')[0]} {statistics.median(m[key] / o[key] for m, o in zip(mine, threaded, strict=True)):.3f} (worst pair {max(m[key] / o[key] for m, o in zip(mine, threaded, strict=True)):.3f}, limit {limit})" for key, limit in KEYS])
print("STRYKER same outcomes with one more thread:", all({k: v["outcome"] for k, v in r["records"].items()} == {k: v["outcome"] for k, v in others[0]["records"].items()} for r in [*others, *threaded]))
print("STRYKER, its default settings:", {k: round(med(defaults, k), 2) for k in ("elapsed_seconds", "cpu_seconds")}, f"{med(defaults, 'peak_memory_bytes') / MB:.0f} MB")
for name, mine in results.items():
    print(f"DEFAULTS {name:24}", *[f"{key.split('_')[0]} {statistics.median(m[key] / o[key] for m, o in zip(mine, defaults, strict=True)):.3f}" for key, _ in KEYS])
    theirs, own = others[0]["records"], mine[0]["records"]
    failures = lambda rows: {k for k, v in rows.items() if v["outcome"] == "buildFailed"}
    tested = lambda rows: {k: v["outcome"] for k, v in rows.items() if k[0] == FILE and v["outcome"] in ("killed", "survived")}
    print("PARITY", name, f"build failures {len(failures(own))} and {len(failures(theirs))} of Stryker, same mutants", failures(own) == failures(theirs), "only Rmut", sorted(failures(own) - failures(theirs)),
          "only Stryker", [(k, own.get(k, {}).get("outcome")) for k in sorted(failures(theirs) - failures(own))], "| edited file same", tested(own) == tested(theirs), len(tested(own)))
if len(results) + len(LOGGED) < len(VARIANTS): sys.exit("A variant failed.")
