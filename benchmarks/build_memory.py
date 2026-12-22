"""Diagnostic only: can MSBuild and the compiler run one after the other, and what does each step cost?"""
import json, shutil, statistics, subprocess, sys, uuid
from pathlib import Path
import run
parent, out = Path(sys.argv[1]), Path(sys.argv[2]); out.mkdir(parents=True)
version = subprocess.check_output(["dotnet", "--version"], text=True).strip()
sdk = next(Path(l.split(" [")[1][:-1]) / version for l in subprocess.check_output(["dotnet", "--list-sdks"], text=True).splitlines() if l.startswith(version + " ["))
server = sdk / "Roslyn/bincore/VBCSCompiler.dll"
run.ENV.update({"MSBUILDUSESERVER": "0", "MSBUILDDISABLENODEREUSE": "1"})
T, P = "Subject.Tests/Subject.Tests.csproj", "Subject/Subject.csproj"
COMMON = "--nologo --no-restore -nodeReuse:false"
def shared(pipe): return f"-p:UseSharedCompilation=true -p:SharedCompilationId={pipe}"
def stop(pipe): return f'; code=$?; dotnet exec "{server}" -pipename:{pipe} -shutdown; exit $code'
ARGS = "-t:Compile -p:SkipCompilerExecution=true -p:ProvideCommandLineArgs=true -p:BuildProjectReferences=false"
def prepare(work, name):
    if name != "finish": return
    subprocess.run(f"dotnet build {T} {COMMON} -p:UseSharedCompilation=false", shell=True, cwd=work, check=True, stdout=subprocess.DEVNULL, env=run.ENV)
    for folder in work.glob("*/bin"): shutil.rmtree(folder)
STEPS = {"together": lambda p: f"dotnet build {T} {COMMON} {shared(p)}" + stop(p),
         "arguments-tests": lambda p: f"dotnet build {T} {COMMON} {ARGS}",
         "arguments-production": lambda p: f"dotnet build {P} {COMMON} {ARGS}",
         "finish": lambda p: f"dotnet build {T} {COMMON} {shared(p)} -v:n"}
rows = {k: [] for k in STEPS}
for rep in range(6):
    order = list(STEPS); order = order[rep % 4:] + order[:rep % 4]
    for name in order:
        work, log = out / f"{name}-{rep}", out / f"{name}-{rep}.log"
        shutil.copytree(run.ROOT / "fixtures/Conformance", work)
        subprocess.run(["dotnet", "restore", T], cwd=work, check=True, stdout=subprocess.DEVNULL, env=run.ENV)
        prepare(work, name)
        r = run.execute(["/bin/sh", "-c", STEPS[name](uuid.uuid4().hex)], work, log, 120, parent)
        text = log.read_text()
        built = len(list(work.glob("*/bin/Debug/*/Subject*.dll")))
        if rep == 0 or r["exit_code"]: print("RESULT check", name, "exit", r["exit_code"], "dlls", built, "skipped", text.count('Skipping target "CoreCompile"'), "errors", [l[:200] for l in text.splitlines() if "error" in l and "0 Error" not in l][:2])
        if not r["exit_code"]: rows[name].append(r)
for name, rs in rows.items():
    print("RESULT", name, len(rs), *(f"{statistics.median(r[k] for r in rs) / d:.2f} ({min(r[k] for r in rs) / d:.2f}-{max(r[k] for r in rs) / d:.2f})"
          for k, d in (("peak_memory_bytes", 1e6), ("elapsed_seconds", 1), ("cpu_seconds", 1)) if rs))
