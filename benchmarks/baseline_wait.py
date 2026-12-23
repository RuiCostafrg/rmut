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
CALLS = "execve,exit_group,connect,listen,accept4,recvfrom,sendto,recvmsg,sendmsg,poll,ppoll,epoll_wait,kill,shutdown,close"

def run(mode, index):
    results = tests / "TestResults" / uuid.uuid4().hex
    command = [str(dotnet), "exec", str(console), str(tests / "bin/Debug/net10.0/Subject.Tests.dll"),
        "--logger:trx;LogFilePrefix=rm", f"--resultsdirectory:{results}", "--framework:.NETCoreApp,Version=v10.0",
        "--logger:Console;Verbosity=minimal", "--nologo", "--artifactsProcessingMode-collect",
        f"--testSessionCorrelationId:{os.getpid()}_{uuid.uuid4()}"]
    trace = out / mode / f"{index:03}"; trace.mkdir(parents=True)
    if mode == "diag":
        command.append(f"--diag:{trace / 'log.txt'};tracelevel=verbose")
    if mode == "strace":
        command = ["strace", "-f", "--seccomp-bpf", "-ttt", "-T", "-s", "300", "-o", str(trace / "strace.txt"), "-e", "trace=" + CALLS, *command]
    before = os.times(); start = time.monotonic()
    done = subprocess.run(command, cwd=tests, env=env, capture_output=True, text=True, timeout=60)
    elapsed = time.monotonic() - start; after = os.times()
    assert done.returncode == 0 and "Passed!" in done.stdout, done.stdout + done.stderr
    return elapsed, after.children_user + after.children_system - before.children_user - before.children_system

report = {}
for mode, count in (("plain", 80), ("diag", 50), ("strace", 50)):
    rows = [(*run(mode, i), i) for i in range(count)]
    times = sorted(r[0] for r in rows); middle = statistics.median(times)
    slow = [r for r in rows if r[0] > times[0] + 0.5]
    report[mode] = rows
    print(f"{mode}: n={count} min={times[0]:.3f} median={middle:.3f} max={times[-1]:.3f} slow={len(slow)}")
    print("  elapsed", " ".join(f"{r[0]:.2f}" for r in rows))
    fast = [r for r in rows if r not in slow]
    print(f"  cpu fast={statistics.median(r[1] for r in fast):.3f}" + (f" slow={statistics.median(r[1] for r in slow):.3f}" if slow else ""), flush=True)
    ordered = sorted(rows); keep = {r[2]: name for name, r in [("fast1", ordered[0]), ("fast2", ordered[1]), ("slow2", ordered[-2]), ("slow1", ordered[-1])]}
    for r in rows:
        folder = out / mode / f"{r[2]:03}"
        if mode != "plain" and r[2] in keep: folder.rename(out / mode / keep[r[2]])
        else: shutil.rmtree(folder)
(out / "report.json").write_text(json.dumps(report))
shutil.rmtree(work)
