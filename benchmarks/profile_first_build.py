"""Diagnostic: what is resident at the memory peak when the private compiler builds the original projects.

Usage: profile_first_build.py CHECKOUT RMUT CGROUP_PARENT OUTPUT. No timing result comes from this script."""
import hashlib, json, os, shlex, shutil, statistics, sys
from pathlib import Path
import run

checkout, rmut, parent, output = Path(sys.argv[1]), sys.argv[2], Path(sys.argv[3]), Path(sys.argv[4]).resolve()
output.mkdir(parents=True)
spec = json.loads((run.ROOT / "benchmarks/nodatime-first-build-b.json").read_text())["nodatime-tokens"]
sdk = Path(shutil.which("dotnet")).resolve().parent / "sdk/10.0.404"
work = output / "work"


def fresh():
    shutil.rmtree(work, ignore_errors=True)
    run.extract_source(spec, work, checkout, run.ROOT / "benchmarks/nodatime-first-build-b.json")


def label(command):
    text = " ".join(command)
    for name in ("VBCSCompiler", "testhost", "rmut-native", "vstest.console", "csc"):
        if name in text: return name
    if "/rmut" in text and "dotnet build" not in text: return "rmut"
    return "dotnet " + next((a for a in command[1:] if not a.startswith("-") and not a.endswith(("dotnet.dll", "MSBuild.dll"))), "?")[:30]


def report(name, log):
    samples = [json.loads(line) for line in log.with_name("memory.jsonl").read_text().splitlines()]
    start = samples[0]["time"]; top = sorted(samples, key=lambda s: -s["memory_current_bytes"])[:1]
    print(f"RESULT {name}: kernel peak {samples[-1]['memory_peak_bytes']/2**20:.0f} MiB")
    for s in top + [s for i, s in enumerate(samples) if i % max(1, len(samples) // 30) == 0]:
        print(f"RESULT   {s['time']-start:5.1f} s {s['memory_current_bytes']/2**20:4.0f} MiB anon {s['charge']['anon']/2**20:4.0f} file {s['charge']['file']/2**20:3.0f} kernel {s['charge']['kernel']/2**20:3.0f} |",
              ", ".join(f"{label(p['command'])} {(p['pss_kib'] or 0)/1024:.0f}" for p in sorted(s["processes"], key=lambda p: -(p["pss_kib"] or 0)) if (p["pss_kib"] or 0) > 5000))


# The first build alone. Environment settings reach the compiler server because MSBuild starts it.
server = ["-nodeReuse:false", "-p:UseSharedCompilation=true", "-p:SharedCompilationId=rmutprofile", "-p:RunAnalyzers=false", "-maxcpucount:1"]
targets = output / "stop.targets"
stop = f"dotnet exec {sdk}/Roslyn/bincore/VBCSCompiler.dll -pipename:rmutprofile -shutdown"
# Stops the server after the compile of a project with many source files. MSBuild starts a new one for the next project.
targets.write_text(f"""<Project><Target Name="RmutStopCompiler" AfterTargets="CoreCompile" Condition="'$(RmutStopAbove)' != ''">
  <ItemGroup><RmutSource Include="@(Compile)" /></ItemGroup>
  <PropertyGroup><RmutSources>@(RmutSource-&gt;Count())</RmutSources></PropertyGroup>
  <Message Importance="high" Text="RMUT $(MSBuildProjectName) $(RmutSources)" />
  <Exec Command="{stop}" Condition="$(RmutSources) &gt; $(RmutStopAbove)" />
</Target></Project>""")
hook = [f"-p:CustomAfterMicrosoftCommonTargets={targets}"]
variants = {"b": [], "hook-only": [*hook, "-p:RmutStopAbove=1000000"], "stop-after-large": [*hook, "-p:RmutStopAbove=100"],
            "stop-after-each": [*hook, "-p:RmutStopAbove=0"], "standalone": None}
rows, reference = {name: [] for name in variants}, None
for turn in range(4):
    for name in list(variants)[turn:] + list(variants)[:turn]:
        fresh(); folder = output / f"{name}-{turn}"; folder.mkdir()
        options = server + variants[name] if variants[name] is not None else ["--disable-build-servers", "-p:RunAnalyzers=false", "-maxcpucount:1"]
        command = shlex.join(["dotnet", "build", str(work / spec["test_project"]), "--framework", "net10.0", "--nologo", *options])
        script = command + "; code=$?" + (f"; {stop}" if variants[name] is not None else "") + "; exit $code"
        result = run.execute(["bash", "-c", script], work, folder / "tool.log", 300, parent, profile=turn == 3)
        assert result["exit_code"] == 0, (folder / "tool.log").read_text()[-2000:]
        files = (work / spec["test_project"]).parent / "bin"
        digests = {str(p.relative_to(files)): hashlib.sha256(p.read_bytes()).hexdigest() for p in files.rglob("*") if p.is_file()}
        reference = reference or digests
        assert digests == reference, f"{name} changed the test output"
        if turn < 3: rows[name].append(result)
        else: report(name, folder / "tool.log")
        if turn == 3: print("RESULT", name, [l.strip() for l in (folder / "tool.log").read_text().splitlines() if "RMUT " in l])
print("RESULT all variants wrote the same", len(reference), "test output files")
for name, found in rows.items():
    print(f"RESULT {name}: MiB", [round(r["peak_memory_bytes"] / 2**20) for r in found], "seconds", [round(r["elapsed_seconds"], 1) for r in found], "cpu", [round(r["cpu_seconds"], 1) for r in found])
shutil.rmtree(work)
