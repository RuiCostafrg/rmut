"""Paired SmartEnum measurement: matched Stryker against Rmut, plus Stryker's defaults and one memory profile."""
import json, os, re, shutil, statistics, sys, types
from pathlib import Path
ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "benchmarks"))
import run
stryker, rmut, parent, checkout, out = map(Path, sys.argv[1:6])
name = os.environ.get("WORKLOAD", "smart-enum-in-memory-warm")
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
                ("In-memory build [0-9A-F]", "In-memory build not", "Method copy [0-9A-F]", "Method copy not used", "No method copy", "Warm execution [0-9A-F]", "Warm execution refused",
                 "Warm process retired", "Warm kill repeated", "Warm final control failed", "Warm first tests killed")}
        for line in re.findall(r"^(?:In-memory build (?:ready|compiled).*|Method copies .*|Warm final control: .*)$", log, re.M): print("   ", line)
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


VARIANTS = {"base": {}, "one-node": {"RMUT_X_ARGS": "-maxcpucount:1"}, "workstation": {"RMUT_X_ENV": "DOTNET_gcServer=0"},
            "one-node-workstation": {"RMUT_X_ARGS": "-maxcpucount:1", "RMUT_X_ENV": "DOTNET_gcServer=0"},
            "one-node-workstation-nopgo": {"RMUT_X_ARGS": "-maxcpucount:1", "RMUT_X_ENV": "DOTNET_gcServer=0;DOTNET_TieredPGO=0"},
            "one-node-nonconcurrent": {"RMUT_X_ARGS": "-maxcpucount:1", "RMUT_X_ENV": "DOTNET_gcServer=0;DOTNET_gcConcurrent=0;DOTNET_TieredPGO=0"}}
def phases(directory):
    rows = [json.loads(l) for l in (out / directory / "memory.jsonl").open()]
    start, order, found, last = rows[0]["time"], ["original", "compiler", "tests"], {}, 0
    for r in rows:
        commands = " ".join(" ".join(p["command"]) for p in r["processes"])
        now = 2 if "--serve" in commands else 1 if "rmut-compiler" in commands else 0
        last = max(last, now)
        f = found.setdefault(order[last], [r["time"] - start, 0, 0, None])
        f[1] = r["time"] - start
        if r["memory_current_bytes"] >> 20 > f[2]:
            f[2] = r["memory_current_bytes"] >> 20
            f[3] = [round(r["time"] - start, 1), {k: v >> 20 for k, v in r["charge"].items()},
                    sorted(((p["pss_kib"] or 0) // 1024, " ".join(p["command"])[-60:]) for p in r["processes"])[::-1][:4]]
    for name, f in found.items(): print("   ", name, "from", round(f[0], 1), "to", round(f[1], 1), "s, peak MiB", f[2], f[3], flush=True)
one("rmut", out / "warmup")
for repeat in range(2):
    for label, settings in VARIANTS.items():
        run.ENV.update(settings)
        args.memory_profile = repeat == 1
        directory = f"{label}-{repeat}"
        one("rmut", out / directory)
        if repeat == 1: phases(directory)
        for key in settings: run.ENV.pop(key)
