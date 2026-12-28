"""Alternate the settings and count the slow test runs."""
import os, statistics, subprocess, sys, time
console, root = sys.argv[1:]
settings = {"stock": ("stock", {}), "rebuilt": ("rebuilt", {}), "patched": ("patched", {}),
            "variable": ("stock", {"DOTNET_ThreadPool_ForceMinWorkerThreads": "3"})}
times = {name: [] for name in settings}
def run(name):
    folder, extra = settings[name]
    started = time.monotonic()
    done = subprocess.run(["taskset", "--cpu-list", "0,1", "dotnet", console, f"{root}/{folder}/Probe.dll"],
                          env={**os.environ, **extra}, capture_output=True, text=True, timeout=120)
    elapsed = time.monotonic() - started
    assert done.returncode == 0 and "Passed: 1" in " ".join(done.stdout.split()), done.stdout + done.stderr
    return elapsed
for name in settings: run(name)
for i in range(60):
    order = list(settings)
    for name in order[i % 4:] + order[:i % 4]: times[name].append(run(name))
fast = min(min(t) for t in times.values())
for name, t in times.items():
    print(f"RESULT {name:9} median {statistics.median(t):.3f} max {max(t):.3f} slow {sum(x > fast + .45 for x in t)} of {len(t)}")
    print("TIMES", name, " ".join(f"{x:.2f}" for x in sorted(t)))
