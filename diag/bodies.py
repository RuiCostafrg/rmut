"""Feasibility of one shared assembly with a copy of each mutated method: compile and test phases, each in its own group."""
import collections, json, re, statistics, subprocess, sys
from pathlib import Path
ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "benchmarks"))
import run
S, parent = Path(sys.argv[1]), Path(sys.argv[2])
work, tests = S / "smart", S / "smart/test/SmartEnum.UnitTests"
expected = {m["id"]: m for m in json.loads((S / "mutants.json").read_text())}
target = tests / "bin/Debug/net10.0/Ardalis.SmartEnum.dll"
original = {p: p.read_bytes() for p in (target, target.with_suffix(".pdb"))}
def phase(name, command):
    r = run.execute(command, S, S / f"{name}.log", 900, parent)
    print(name, "exit", r["exit_code"], "wall s", round(r["elapsed_seconds"], 1), "cpu s", round(r["cpu_seconds"], 1),
          "peak MiB", r["peak_memory_bytes"] >> 20, flush=True)
    return (S / f"{name}.log").read_text()
for label, settings in (("warmup", {}), ("plain", {}), ("nopgo", {"DOTNET_TieredPGO": "0"}), ("nopgo2", {"DOTNET_TieredPGO": "0"}), ("plain2", {})):
    run.ENV.update(settings)
    for p, content in original.items():
        p.write_bytes(content)
    log = phase(f"{label}-compile", ["dotnet", str(S / "bodies/bodies.dll"), str(S / "args.rsp"), str(work / "src/SmartEnum"), str(work), str(S / "mutants.json"), str(S / "dll")])
    if label == "warmup":
        print(log[-3500:])
    for p in original:
        p.write_bytes((S / "dll" / p.name).read_bytes())
    ids = (S / "dll/ids.txt").read_text().split()
    log = phase(f"{label}-test", ["dotnet", str(ROOT / "src/Rmut.TestHost/bin/Release/net8.0/rmut-testhost.dll"), str(tests / "bin/Debug/net10.0/SmartEnum.UnitTests.dll"), "RMUT_M", *ids, "--stop"])
    seen, times = collections.Counter(), []
    for ms, name, body in re.findall(r"^\+(\d+) ms (\w+) (\{.*)", log, re.M):
        result = json.loads(body); times.append(int(ms))
        if name == "baseline":
            print("  baseline", result["outcome"], result["passed"]); continue
        got = {"passed": "survived", "failed": "killed"}.get(result["outcome"], result["outcome"]); real = expected[name]["outcome"]
        seen[real, got] += 1
        if got != real:
            print("  DIFFERENT", expected[name]["path"], expected[name]["line"], real, got, str(result)[:200])
    print("  outcomes (real, shared)", dict(seen), "median ms", statistics.median(times), log.strip().splitlines()[-1][:200], flush=True)
    for key in settings:
        run.ENV.pop(key)
