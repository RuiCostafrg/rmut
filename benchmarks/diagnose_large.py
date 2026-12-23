"""Diagnostic only: what the warm host and replay do on a real project."""
import collections, json, re, subprocess, sys, time
from pathlib import Path
import run
name, rmut, out = sys.argv[1], sys.argv[2], Path(sys.argv[3]); out.mkdir(parents=True)
entry = json.loads((run.ROOT / "benchmarks/diagnose.json").read_text())[name]; spec = entry["spec"]
upstream = out / "upstream"
subprocess.run(["git", "init", "--quiet", str(upstream)], check=True)
subprocess.run(["git", "-C", str(upstream), "fetch", "--quiet", "--depth=1", spec["repository"], spec["revision"]], check=True)
run.ENV["RMUT_PROFILE_PHASES"] = "1"
outcomes = {}
for kind, options in entry["variants"].items():
    work = out / kind; run.extract_source(spec, work, upstream, run.ROOT / "benchmarks/workloads.json")
    report, log = out / f"{kind}.json", out / f"{kind}.log"
    started = time.monotonic()
    result = run.execute([rmut, "run", "--project", spec["project"], "--test-project", spec["test_project"], "--json", str(report), *options], work, log, 600)
    text = log.read_text(errors="replace"); warm = len(re.findall(r"^Warm execution [A-F0-9]{64}$", text, re.M))
    print("RESULT", name, kind, "exit", result["exit_code"], f"{time.monotonic() - started:.1f} s", "warm", warm, "switched", len(re.findall(r"^Switched execution ", text, re.M)))
    if report.exists():
        data = json.loads(report.read_text()); outcomes[kind] = {m["id"]: m["outcome"] for m in data["mutants"]}
        print("RESULT   baseline", data["baseline"]["outcome"], "mutants", len(data["mutants"]), dict(collections.Counter(map(str, outcomes[kind].values()))))
    mutants = [float(x) for x in re.findall(r"^Warm mutant: ([\d.]+) s$", text, re.M)]
    if mutants: print("RESULT   warm mutant seconds", [round(x, 2) for x in mutants])
    for line in text.splitlines():
        if re.search(r"unavailable|rejected|refused|retired|Retrying|fresh execution|^Usage|not supported", line) or (re.search(r"[:=] ?[\d.]+ (s|ms)$", line) and not line.startswith("Warm mutant")): print("RESULT    ", line[:400])
base = outcomes.get("best")
for kind, found in outcomes.items():
    print("RESULT", kind, "same mutants", base is not None and found.keys() == base.keys(), "different outcomes", [(k[:8], base[k], v) for k, v in found.items() if base and k in base and base[k] != v])
