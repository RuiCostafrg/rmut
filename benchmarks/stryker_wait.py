"""Diagnostic: does the test process that Stryker.NET starts stall the way VSTest's does?"""
import argparse, collections, json, os, pathlib, re, shutil, subprocess, sys, time
import run

out = pathlib.Path(sys.argv[1]); out.mkdir(parents=True)
args = argparse.Namespace(stryker=pathlib.Path(sys.argv[2]), stryker_defaults=False)
spec = json.loads((run.ROOT / "benchmarks/workloads.json").read_text())["switched-operators"]
os.sched_setaffinity(0, sorted(os.sched_getaffinity(0))[:2])
rows = []
for turn in range(8):
    work = out / str(turn) / "source"
    shutil.copytree(run.ROOT / spec["source"], work, ignore=shutil.ignore_patterns("bin", "obj"))
    command, cwd, _ = run.tool_command("stryker", args, spec, work, work.parent)
    trace = work.parent / "strace.txt"
    start = time.monotonic()
    done = subprocess.run(["strace", "-f", "--seccomp-bpf", "-ttt", "-s", "400", "-o", str(trace), "-e", "trace=execve,sendto", *command],
                          cwd=cwd, env=run.ENV, capture_output=True, text=True, timeout=180)
    elapsed = time.monotonic() - start
    assert done.returncode == 0, done.stdout + done.stderr
    # xUnit reports both ends of its discovery from the test process, so their distance contains the stall.
    begun, gaps, kinds = None, [], collections.Counter()
    for line in sorted(trace.read_text(errors="replace").splitlines(), key=lambda l: float(l.split()[1])):
        at = float(line.split()[1])
        for kind in re.findall(r'MessageType\\":\\"([\w.]+)', line): kinds[kind] += 1
        if "sendto(" in line and "Discovering:" in line: begun = at
        elif "sendto(" in line and "Discovered:" in line and begun: gaps.append(round(at - begun, 3)); begun = None
    rows.append((round(elapsed, 2), gaps))
    print("RESULT stryker", f"{elapsed:.2f}", "discovery gaps", gaps, flush=True)
    if turn == 0: print("RESULT messages", dict(kinds))
    if turn: trace.unlink()
    shutil.rmtree(work)
print("RESULT total test process discoveries", sum(len(g) for _, g in rows), "stalled", sum(x > .5 for _, g in rows for x in g),
      "first of each run stalled", sum(bool(g) and g[0] > .5 for _, g in rows), "of", len(rows))
(out / "report.json").write_text(json.dumps(rows))
