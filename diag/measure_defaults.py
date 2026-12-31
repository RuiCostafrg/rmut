"""Paired SmartEnum measurement: Stryker.NET's default settings against Rmut with coverage, in alternating order."""
import collections, json, shutil, statistics, sys
from pathlib import Path
ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "benchmarks"))
import run
stryker, rmut, parent, checkout, out = map(Path, sys.argv[1:6])
WARM, MEASURED = 1, 5
manifest = ROOT / "benchmarks/workloads.json"
spec = json.loads(manifest.read_text())["smart-enum-method-copies"]
out.mkdir(parents=True)
run.extract_source(spec, out / "input", checkout, manifest)
run.preflight(parent, out)
KEYS = ("elapsed_seconds", "peak_memory_bytes", "cpu_seconds")
OPTIONS = {"rmut": ["--coverage", "all"], "rmut-no-analyzers": ["--coverage", "all", "--original-build", "without-analyzers"]}
expected = {}

def one(tool, directory):
    directory.mkdir()
    shutil.copytree(out / "input", directory / "source")
    source = directory / "source"
    if tool == "stryker":
        config = directory / "c.json"
        # Everything else is the default, except one worker, which the two processor cores of the measurement give anyway.
        config.write_text(json.dumps({"stryker-config": {"reporters": ["json"], "concurrency": 1}}))
        command, where = [str(stryker), "--config-file", str(config), "--skip-version-check", "--output", str(directory)], (source / spec["test_project"]).parent
    else:
        command = [str(rmut), "run", "--project", str(source / spec["project"]), "--test-project", str(source / spec["test_project"]),
                   "--json", str(directory / "rmut.json"), *spec["rmut_args"], *OPTIONS[tool]]
        where = source
    result = run.execute(command, where, directory / "tool.log", 900, parent)
    if tool == "stryker":
        report = json.loads(next(directory.glob("reports/*.json")).read_text())
        counts = collections.Counter(m["status"] for f in report["files"].values() for m in f["mutants"])
    else:
        report = json.loads((directory / "rmut.json").read_text())
        assert report["baseline"]["outcome"] == "passed" and not report.get("error"), report.get("error")
        counts = collections.Counter(m["outcome"] for m in report["mutants"])
        log = (directory / "tool.log").read_text()
        assert "Coverage ready." in log and "Starting over" not in log
    # A run counts only when it found the same as every other run of the same tool.
    assert expected.setdefault(tool.split("-")[0], counts) == counts, (tool, counts, expected)
    print(directory.name, {k: result.get(k) for k in KEYS}, dict(counts), "exit", result.get("exit_code"), flush=True)
    shutil.rmtree(source, ignore_errors=True)
    return result

order = ["stryker", "rmut", "rmut-no-analyzers"]
rounds = []
for i in range(WARM + MEASURED):
    results = {tool: one(tool, out / f"{i}-{tool}") for tool in (order if i % 2 == 0 else order[::-1])}
    if i >= WARM:
        rounds.append(results)
summary = {}
for tool in OPTIONS:
    for key in KEYS:
        ratios = [r[tool][key] / r["stryker"][key] for r in rounds]
        summary[f"{tool} {key}"] = {"median": statistics.median(r[tool][key] for r in rounds), "stryker_median": statistics.median(r["stryker"][key] for r in rounds),
                                    "ratios": [round(x, 3) for x in ratios], "median_ratio": round(statistics.median(ratios), 3), "worst": round(max(ratios), 3)}
print("SUMMARY", json.dumps(summary, indent=1), flush=True)
(out / "summary.json").write_text(json.dumps(summary, indent=1))
