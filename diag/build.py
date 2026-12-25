"""Build plus baseline tests of SmartEnum after a production edit, with and without the previous build. No Rmut code runs."""
import hashlib, json, os, re, shlex, shutil, statistics, subprocess, sys, types
from pathlib import Path
ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "benchmarks"))
import run
stryker, rmut, parent, checkout, out = map(Path, sys.argv[1:6])
manifest = ROOT / "benchmarks/workloads.json"
spec = json.loads(manifest.read_text())["smart-enum-method-copies"]
PATCH, REPEAT = ROOT / "diag/edit.patch", 5
out.mkdir(parents=True)
run.extract_source(spec, out / "input", checkout, manifest)
run.preflight(parent, out)
box = out / "box"; work = box / "source"; seeded = out / "seeded"
TEST, PROJECT = work / spec["test_project"], work / spec["project"]
q = lambda *a: " ".join(shlex.quote(str(x)) for x in a)
BUILD = ["dotnet", "build", TEST, "--disable-build-servers", "--nologo"]
RUNTESTS = q("dotnet", "test", TEST, "--no-build", "--no-restore", "--logger", "trx;LogFilePrefix=rm", "--results-directory", box / "results")

def fresh(source, edit=True):
    shutil.rmtree(box, ignore_errors=True)
    box.mkdir()
    subprocess.run(["cp", "-a", source, work], check=True)
    if edit: subprocess.run(["git", "apply", str(PATCH)], cwd=work, check=True)
    if edit and "$\"The {typeof(TEnum).Name} does not contain" not in (work / "src/SmartEnum/ThrowHelper.cs").read_text(): sys.exit("The edit was not applied.")

# The seed build, which also shows the compiler's own command line.
fresh(out / "input", edit=False)
log = subprocess.run([*map(str, BUILD), "-verbosity:detailed"], capture_output=True, text=True, env=run.ENV, check=True).stdout
lines = [l.strip() for l in log.splitlines() if "/noconfig" in l and "/out:obj" in l]
command = next(l for l in lines if re.search(r"/out:obj/Debug/net10.0/Ardalis\.SmartEnum\.dll", l))
print("compiler runs in the seed build:", len(lines))
subprocess.run(["cp", "-a", work, seeded], check=True)
csc, *arguments = shlex.split(command)
if Path(csc).name == "dotnet": csc, arguments = csc + " " + arguments[1 if arguments[0] == "exec" else 0], arguments[2 if arguments[0] == "exec" else 1:]
(out / "csc.rsp").write_text("\n".join('"' + a.replace('"', '\\"') + '"' if " " in a else a for a in arguments if a != "/noconfig"))
print("compiler:", csc, "analyzers:", sum(a.startswith("/analyzer:") for a in arguments))
bins = [work / "test/SmartEnum.UnitTests/bin/Debug/net10.0", work / "src/SmartEnum/bin/Debug/net10.0"]
place = " && ".join(q("cp", PROJECT.parent / "obj/Debug/net10.0" / f"Ardalis.SmartEnum.{x}", b) for b in bins for x in ("dll", "pdb"))
noanalyzers = out / "csc-plain.rsp"
noanalyzers.write_text("\n".join(l for l in (out / "csc.rsp").read_text().splitlines() if not l.strip('"').startswith("/analyzer:")))
compile_only = lambda rsp, env="": f"cd {q(PROJECT.parent)} && {env} {csc} /noconfig @{q(rsp)} && {place}"
LEAN = "env DOTNET_EnableWriteXorExecute=0"
VARIANTS = {
    "today: full build": (False, q(*BUILD)),
    "full build, W^X off": (False, LEAN + " " + q(*BUILD)),
    "reuse, same command": (True, q(*BUILD)),
    "reuse, no restore": (True, q(*BUILD, "--no-restore")),
    "reuse, no restore, one node, no analyzers": (True, q(*BUILD, "--no-restore", "-m:1", "-p:RunAnalyzers=false")),
    "reuse, no restore, one node, no analyzers, W^X off": (True, LEAN + " " + q(*BUILD, "--no-restore", "-m:1", "-p:RunAnalyzers=false")),
    "compiler only": (True, compile_only(out / "csc.rsp")),
    "compiler only, W^X off": (True, compile_only(out / "csc.rsp", LEAN)),
    "compiler only, no analyzers, W^X off": (True, compile_only(noanalyzers, LEAN)),
}
digest = lambda p: hashlib.sha256(p.read_bytes()).hexdigest()[:12]
def once(name, number, *, profile=False, tests=True):
    reuse, build = VARIANTS[name]
    fresh(seeded if reuse else out / "input")
    before = (bins[0] / "SmartEnum.UnitTests.dll").stat().st_mtime_ns if reuse else 0
    trace = out / f"{number}"; trace.mkdir(exist_ok=True)
    r = run.execute(["bash", "-c", build + (" && cd " + q(work) + " && " + RUNTESTS if tests else "")], work, trace / "tool.log", 600, parent, profile=profile)
    text = (trace / "tool.log").read_text()
    if r["exit_code"] or (tests and not re.search(r"Passed!.*Failed: +0", text)): sys.exit(f"{name} failed\n{text[-3000:]}")
    r["dll"] = digest(bins[0] / "Ardalis.SmartEnum.dll"); r["tests_dll_built"] = (bins[0] / "SmartEnum.UnitTests.dll").stat().st_mtime_ns != before
    return r, trace

results = {name: [] for name in VARIANTS}
buildonly = {name: [] for name in VARIANTS}
for i in range(REPEAT + 1):
    names = list(VARIANTS) if i % 2 == 0 else list(VARIANTS)[::-1]
    for name in names:
        r, _ = once(name, "t")
        if i: results[name].append(r)
        if 0 < i <= 2: buildonly[name].append(once(name, "t", tests=False)[0])
med = lambda rows, key: statistics.median(r[key] for r in rows)
print("BUILD PLUS BASELINE, median of", REPEAT)
for name, rows in results.items():
    print(f"RESULT {name:52} {med(rows, 'elapsed_seconds'):6.2f} s (max {max(r['elapsed_seconds'] for r in rows):.2f}), cpu {med(rows, 'cpu_seconds'):6.2f}, peak {med(rows, 'peak_memory_bytes') / 1048576:4.0f} MB (max {max(r['peak_memory_bytes'] for r in rows) / 1048576:.0f}); build alone {med(buildonly[name], 'elapsed_seconds'):5.2f} s, {med(buildonly[name], 'peak_memory_bytes') / 1048576:4.0f} MB; dll {sorted({r['dll'] for r in rows})} test project compiled {rows[0]['tests_dll_built']}", flush=True)
for name in VARIANTS:
    _, trace = once(name, "p", profile=True)
    rows = [json.loads(l) for l in (trace / "memory.jsonl").open()]
    top = max(rows, key=lambda r: r["memory_current_bytes"])
    held = sorted(((p["pss_kib"] or 0) >> 10, " ".join(p["command"])[:60] + " ... " + " ".join(p["command"])[-40:]) for p in top["processes"])[::-1][:4]
    print("PEAK", name, f"{top['memory_current_bytes'] >> 20} MB at {top['time'] - rows[0]['time']:.1f} s", {k: v >> 20 for k, v in top["charge"].items()}, *held, sep="\n   ", flush=True)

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
for i in range(4):
    shutil.rmtree(box); subprocess.run(["cp", "-a", out / "box-seeded", box], check=True)
    r, records = run.invoke("stryker", args, spec, work, box)
    if "error" in r: sys.exit(r["error"])
    if i: rows.append(r)
print("STRYKER after the edit:", {k: round(med(rows, k), 2) for k in ("elapsed_seconds", "cpu_seconds")}, f"{med(rows, 'peak_memory_bytes') / 1048576:.0f} MB")
print(f"LIMITS for Rmut: {med(rows, 'elapsed_seconds') * .5:.2f} s, cpu {med(rows, 'cpu_seconds') * .8:.2f}, {med(rows, 'peak_memory_bytes') * .8 / 1048576:.0f} MB")
