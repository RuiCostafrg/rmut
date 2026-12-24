"""Paired SmartEnum measurement: matched Stryker against Rmut, plus Stryker's defaults and one memory profile."""
import json, re, shutil, statistics, sys, types
from pathlib import Path
ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "benchmarks"))
import run
stryker, rmut, parent, checkout, out = map(Path, sys.argv[1:6])
WARM, MEASURED = 1, 5
name = "smart-enum-in-memory-warm"
manifest = ROOT / "benchmarks/workloads.json"
spec = json.loads(manifest.read_text())[name]
expected = {t: {json.dumps(i): o for i, o in rows} for t, rows in json.loads((ROOT / "diag/expected.json").read_text()).items()}
out.mkdir(parents=True)
run.extract_source(spec, out / "input", checkout, manifest)
run.preflight(parent, out)
args = types.SimpleNamespace(stryker=stryker, rmut=rmut, workload=name, scenario="clean", measure=True, cgroup=parent,
                             timeout=900, output=out, incremental_patch=None, memory_profile=False)
KEYS = ("elapsed_seconds", "peak_memory_bytes", "cpu_seconds")

def one(tool, directory):
    result, records = run.run_tool(tool, args, spec, directory)
    got = {json.dumps(list(k)): r["outcome"] for k, r in records.items()}
    changed = [(k[:120], expected[tool].get(k), got.get(k)) for k in sorted(set(got) | set(expected[tool]))
               if expected[tool].get(k) != got.get(k)]
    note = ""
    if tool == "rmut":
        log = (directory / "tool.log").read_text()
        note = {p: len(re.findall("^" + p, log, re.M)) for p in
                ("In-memory build [0-9A-F]", "In-memory build not", "Warm execution [0-9A-F]", "Warm execution refused",
                 "Warm process retired", "Warm kill repeated", "Warm final control failed", "Warm first tests killed")}
    print(directory.name, {k: result.get(k) for k in KEYS}, "mutants", len(got), "different", changed, note, result.get("error"), flush=True)
    shutil.rmtree(directory / "source", ignore_errors=True)
    return result, not changed and "error" not in result

def defaults(directory):
    directory.mkdir()
    shutil.copytree(out / "input", directory / "source")
    config = directory / "c.json"
    config.write_text(json.dumps({"stryker-config": {"reporters": ["progress", "json"]}}))
    r = run.execute([str(stryker), "--config-file", str(config), "--skip-version-check", "--output", str(directory)],
                    (directory / "source" / spec["test_project"]).parent, directory / "tool.log", 900, parent)
    print(directory.name, {k: r.get(k) for k in KEYS}, "exit", r["exit_code"], flush=True)
    shutil.rmtree(directory / "source", ignore_errors=True)
    return r

import collections
GEN0 = {"DOTNET_GCgen0size": "0x1000000"}
VARIANTS = {"base": {}, "gen0": GEN0, "nonconcurrent": {"DOTNET_gcConcurrent": "0"}, "nopgo": {"DOTNET_TieredPGO": "0"},
            "compiler-conserve": {"RMUT_COMPILER_ENV": "DOTNET_GCConserveMemory=9"},
            "compiler-limit": {"RMUT_COMPILER_ENV": "DOTNET_GCHeapHardLimit=0x8000000"},
            "together": {**GEN0, "DOTNET_gcConcurrent": "0", "DOTNET_TieredPGO": "0"}}
def variant(label, settings, directory, profile=False):
    run.ENV.update(settings, RMUT_T=str(out / (directory + ".t")))
    args.memory_profile = profile
    try:
        one("rmut", out / directory)
    finally:
        for key in [*settings, "RMUT_T"]:
            run.ENV.pop(key)
        args.memory_profile = False
    sums, cpus, last = collections.defaultdict(list), collections.Counter(), {}
    for file in sorted(out.glob(directory + ".t.*")):
        for line in file.read_text().splitlines():
            name, ms, cpu, *rest = line.split()
            sums[name].append(float(ms)); cpus[name] += float(cpu); last[name.split(".")[0]] = rest
    for name, ms in sorted(sums.items()):
        ms.sort()
        print("  ", name, "n", len(ms), "wall s", round(sum(ms) / 1000, 1), "cpu s", round(cpus[name] / 1000, 1), "median ms", ms[len(ms) // 2], "p90", ms[len(ms) * 9 // 10])
    print("   last heap, committed, working set MiB, gen0, gen2 collections", last, flush=True)
def phases(directory):
    rows = [json.loads(l) for l in (out / directory / "memory.jsonl").open()]
    seen, found = False, {}
    for r in rows:
        held = [(" ".join(p["command"]), (p["pss_kib"] or 0) / 1024) for p in r["processes"]]
        of = lambda word: sum(pss for command, pss in held if word in command)
        compiler, seen = of("rmut-compiler"), seen or of("rmut-compiler") > 0
        build = any(w in c for c, _ in held for w in ("disable-build-servers", "csc.dll", "parentprocessid"))
        phase = "original" if not seen else "normal build" if build else "mutants"
        now = r["memory_current_bytes"] / 2**20
        row = [round(x) for x in (now, compiler, of("--test-host warm"), of("--serve"), now - of("--serve"))]
        found[phase] = [max(a, b) for a, b in zip(found.get(phase, row), row)]
    print("   MiB peaks: all, compiler, rmut, test process, all without test process", found, flush=True)
one("stryker", out / "warmup-stryker")
variant("base", {}, "warmup-rmut")
one("stryker", out / "stryker")
for label, settings in VARIANTS.items():
    variant(label, settings, label)
for label, settings in VARIANTS.items():
    variant(label, settings, label + "-profile", True)
    phases(label + "-profile")
