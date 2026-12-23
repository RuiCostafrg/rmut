"""Diagnostic: run the original baseline test command many times and keep slow and fast traces."""
import json, os, pathlib, re, shutil, statistics, subprocess, sys, time, uuid

out = pathlib.Path(sys.argv[1]); out.mkdir(parents=True)
root = pathlib.Path(__file__).resolve().parents[1]
work = out / "work"; shutil.copytree(root / "fixtures/Conformance", work)
env = {**os.environ, "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1", "MSBUILDDISABLENODEREUSE": "1"}
tests = work / "Subject.Tests"
subprocess.run(["dotnet", "build", str(tests), "-nodeReuse:false", "-p:UseSharedCompilation=false"], env=env, check=True)
dotnet = pathlib.Path(shutil.which("dotnet")).resolve()
console = dotnet.parent / "sdk/10.0.404/vstest.console.dll"
env.update(VSTEST_DOTNET_ROOT_PATH=str(dotnet.parent), VSTEST_DOTNET_ROOT_ARCHITECTURE="X64")
cpus = sorted(os.sched_getaffinity(0))[:2]
os.sched_setaffinity(0, cpus)

def run(minimum):
    results = tests / "TestResults" / uuid.uuid4().hex
    command = [str(dotnet), "exec", str(console), str(tests / "bin/Debug/net10.0/Subject.Tests.dll"),
        "--logger:trx;LogFilePrefix=rm", f"--resultsdirectory:{results}", "--framework:.NETCoreApp,Version=v10.0",
        "--logger:Console;Verbosity=minimal", "--nologo", "--artifactsProcessingMode-collect",
        f"--testSessionCorrelationId:{os.getpid()}_{uuid.uuid4()}"]
    if minimum:
        command.append(f"--environment:DOTNET_ThreadPool_ForceMinWorkerThreads={minimum:X}")
    before = os.times(); start = time.monotonic()
    done = subprocess.run(command, cwd=tests, env=env, capture_output=True, text=True, timeout=60)
    elapsed = time.monotonic() - start; after = os.times()
    assert done.returncode == 0 and "Passed!" in done.stdout, done.stdout + done.stderr
    return elapsed, after.children_user + after.children_system - before.children_user - before.children_system

# 2 is the default on two CPUs, so it shows what passing the setting costs. 10 is what VSTest gives its console process.
arms = (0, 2, 3, 4, 10)
rows = {arm: [] for arm in arms}
for turn in range(50):
    for arm in arms[turn % len(arms):] + arms[:turn % len(arms)]:
        rows[arm].append(run(arm))
for arm, found in rows.items():
    times = sorted(r[0] for r in found)
    slow = sum(t > times[0] + 0.5 for t in times)
    print(f"RESULT min={arm or 'unset'} n={len(times)} slow={slow} fastest={times[0]:.3f} median={statistics.median(times):.3f} max={times[-1]:.3f} cpu={statistics.median(r[1] for r in found):.3f}", flush=True)
(out / "report.json").write_text(json.dumps(rows))
shutil.rmtree(work)
