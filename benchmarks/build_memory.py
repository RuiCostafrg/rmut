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
rows, seen = {"today": [], "split": []}, {"today": [], "split": []}
work = out / "work"
for rep in range(8):
    for name in (("today", "split") if rep % 2 else ("split", "today")):
        shutil.copytree(run.ROOT / "fixtures/Conformance", work); plan, log = out / f"plan-{rep}", out / f"{name}-{rep}.log"
        r = run.execute(["/bin/sh", "-c", (today if name == "today" else split)(uuid.uuid4().hex, plan)], work, log, 120, parent)
        seen[name].append({str(f.relative_to(work)): hashlib.sha256(f.read_bytes()).hexdigest() for f in work.glob("*/bin/**/*") if f.is_file()})
        if name == "split": r["recompiled"] = sum(f.stat().st_size for f in plan.glob("*.recompiled")); r["plans"] = len(list(plan.glob("*.rsp")))
        if r["exit_code"]: print("RESULT failed", name, log.read_text()[-600:].replace("\n", " "))
        rows[name].append(r); shutil.move(work, out / f"done-{name}-{rep}")
print("RESULT identical outputs", all(s == seen["today"][0] for v in seen.values() for s in v), "files", len(seen["today"][0]))
print("RESULT differing", sorted({k for v in seen.values() for s in v for k in {**s, **seen["today"][0]} if s.get(k) != seen["today"][0].get(k)}))
print("RESULT split recompiled bytes", [r["recompiled"] for r in rows["split"]], "plans", [r["plans"] for r in rows["split"]])
for name, rs in rows.items():
    print("RESULT", name, len(rs), *(f"{statistics.median(r[k] for r in rs) / d:.2f} ({min(r[k] for r in rs) / d:.2f}-{max(r[k] for r in rs) / d:.2f})"
          for k, d in (("peak_memory_bytes", 1e6), ("elapsed_seconds", 1), ("cpu_seconds", 1))))
