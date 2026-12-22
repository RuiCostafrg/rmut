"""Diagnostic only: peak memory of one build plus private compiler under several runtime settings."""
import json, os, shutil, statistics, subprocess, sys, uuid
from pathlib import Path
import run
parent, out = Path(sys.argv[1]), Path(sys.argv[2]); out.mkdir(parents=True)
version = subprocess.check_output(["dotnet", "--version"], text=True).strip()
sdk = next(Path(l.split(" [")[1][:-1]) / version for l in subprocess.check_output(["dotnet", "--list-sdks"], text=True).splitlines() if l.startswith(version + " ["))
server = sdk / "Roslyn/bincore/VBCSCompiler.dll"
print((server.with_name("VBCSCompiler.runtimeconfig.json")).read_text())
CONFIGS = {"default": "", "no-analyzers": "-p:RunAnalyzers=false", "msbuild-only": "-p:SkipCompilerExecution=true -p:ProvideCommandLineArgs=true -t:Compile",
  "one-node": "-maxcpucount:1", "no-analyzers-one-node": "-p:RunAnalyzers=false -maxcpucount:1", "no-incremental-checks": "-p:RunAnalyzers=false -p:GenerateDocumentationFile=false -p:DebugType=none"}
import hashlib
hashes = {}
base = dict(run.ENV); rows = {k: [] for k in CONFIGS}
run.ENV.update({"MSBUILDUSESERVER": "0", "MSBUILDDISABLENODEREUSE": "1"}); base = dict(run.ENV)
source = out / "source"; shutil.copytree(run.ROOT / "fixtures/Conformance", source)
subprocess.run(["dotnet", "restore", "Subject.Tests/Subject.Tests.csproj"], cwd=source, check=True, env=base)
for rep in range(5):
    order = list(CONFIGS.items()); order = order[rep:] + order[:rep]
    for name, extra in order:
        work = out / f"{name}-{rep}"; shutil.copytree(source, work)
        subprocess.run(["dotnet", "restore", "Subject.Tests/Subject.Tests.csproj"], cwd=work, check=True, env=base, stdout=subprocess.DEVNULL)
        pipe = uuid.uuid4().hex
        script = (f'dotnet build Subject.Tests/Subject.Tests.csproj --nologo --no-restore -nodeReuse:false -p:UseSharedCompilation=true '
                  f'-p:SharedCompilationId={pipe} {extra}; code=$?; dotnet exec "{server}" -pipename:{pipe} -shutdown; exit $code')
        run.ENV.clear(); run.ENV.update(base);
        r = run.execute(["/bin/sh", "-c", script], work, out / f"{name}-{rep}.log", 120, parent)
        if r["exit_code"]: print(name, (out / f"{name}-{rep}.log").read_text()[-500:])
        rows[name].append(r)
        hashes.setdefault(name, set()).update(f'{f.name}:{hashlib.sha256(f.read_bytes()).hexdigest()[:12]}' for f in work.glob('*/bin/Debug/*/Subject*.dll'))
for name, h in hashes.items(): print("RESULT hashes", name, sorted(h))
for name, rs in rows.items():
    print("RESULT", name, *(f"{statistics.median(r[k] for r in rs) / d:.2f} ({min(r[k] for r in rs) / d:.2f}-{max(r[k] for r in rs) / d:.2f})"
          for k, d in (("peak_memory_bytes", 1e6), ("elapsed_seconds", 1), ("cpu_seconds", 1))))
