"""Diagnostic only: today's restore plus shared build against capture, compile, finish in turn."""
import hashlib, json, shutil, statistics, subprocess, sys, uuid
from pathlib import Path
import run
parent, out = Path(sys.argv[1]), Path(sys.argv[2]); out.mkdir(parents=True)
version = subprocess.check_output(["dotnet", "--version"], text=True).strip()
sdk = next(Path(l.split(" [")[1][:-1]) / version for l in subprocess.check_output(["dotnet", "--list-sdks"], text=True).splitlines() if l.startswith(version + " ["))
core = sdk / "Roslyn/bincore"; here = run.ROOT / "benchmarks/split"
run.ENV.update({"MSBUILDUSESERVER": "0", "MSBUILDDISABLENODEREUSE": "1"})
T = "Subject.Tests/Subject.Tests.csproj"
H = f"-p:CustomAfterMicrosoftCommonTargets={here}/plan.targets -p:ProvideCommandLineArgs=true"
def today(pipe, plan):
    s = f"-nodeReuse:false {H} -p:UseSharedCompilation=true -p:SharedCompilationId={pipe}"
    return f'set -e; dotnet restore {T} {s}; dotnet build {T} --nologo --no-restore {s}; dotnet exec "{core}/VBCSCompiler.dll" -pipename:{pipe} -shutdown'
def split(pipe, plan): return f'sh "{here}/split.sh" "{here}" "{plan}" "{core}" {pipe}'
def fast(pipe, plan): return f'sh "{here}/fast.sh" "{here}" "{plan}" "{core}" {pipe}'
def nopgo(pipe, plan): return "export DOTNET_TieredPGO=0; " + fast(pipe, plan)
KINDS = {"today": today, "split": split, "fast": fast, "fast-nopgo": nopgo}
def phases(file):
    # Largest charge while each set of processes was alive.
    best = {}
    for line in file.read_text().splitlines():
        r = json.loads(line); names = []
        for p in r["processes"]:
            c = " ".join(p["command"])
            names.append(next((n for k, n in (("VBCSCompiler", "server"), ("csc.dll", "client"), ("dotnet restore", "restore"), ("RmutPlan=", "capture"), ("RmutCheck=", "finish"), ("dotnet build", "build")) if k in c), "sh"))
        key = "+".join(sorted(set(names) - {"sh"})); m = r["memory_current_bytes"] // 10**6
        best[key] = max(best.get(key, 0), m)
    return best
rows, seen = {k: [] for k in KINDS}, {k: [] for k in KINDS}
work = out / "work"; names = list(KINDS)
for rep in range(-1, 6):
    order = names[rep % 4:] + names[:rep % 4]
    for name in order:
        shutil.copytree(run.ROOT / "fixtures/Conformance", work); plan, log = out / f"plan-{name}-{rep}", out / f"{name}-{rep}.log"
        profiled = rep == 5
        r = run.execute(["/bin/sh", "-c", KINDS[name](uuid.uuid4().hex, plan)], work, log, 120, parent, profile=profiled)
        mb, sec = r["peak_memory_bytes"] / 1e6, r["elapsed_seconds"]
        if rep == -1: print("RESULT unmeasured first", name, "position", order.index(name), f"{mb:.1f} MB {sec:.2f} s")
        elif profiled: print("RESULT phases", name, phases(log.with_name("memory.jsonl")))
        if r["exit_code"]: print("RESULT failed", name, log.read_text()[-600:].replace("\n", " "))
        seen[name].append({str(f.relative_to(work)): hashlib.sha256(f.read_bytes()).hexdigest() for f in work.glob("*/bin/**/*") if f.is_file()})
        if name != "today": r["recompiled"] = sum(f.stat().st_size for f in plan.glob("*.recompiled")); r["checks"] = len(list(plan.glob("*.recompiled")))
        if rep >= 0 and not profiled: rows[name].append(r)
        shutil.move(work, out / f"done-{name}-{rep}")
reference = seen["today"][0]
print("RESULT identical outputs", all(s == reference for v in seen.values() for s in v), "files", len(reference), "builds", sum(map(len, seen.values())))
print("RESULT recompiled", {k: [(r["recompiled"], r["checks"]) for r in v] for k, v in rows.items() if k != "today"})
for name, rs in rows.items():
    print("RESULT", name, len(rs), *(f"{statistics.median(r[k] for r in rs) / d:.2f} ({min(r[k] for r in rs) / d:.2f}-{max(r[k] for r in rs) / d:.2f})"
          for k, d in (("peak_memory_bytes", 1e6), ("elapsed_seconds", 1), ("cpu_seconds", 1))))
