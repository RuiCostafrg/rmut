"""Runs one share of a project's files with normal builds, or the whole project with method copies."""
import json, os, re, subprocess, sys, time
from pathlib import Path
rmut, checkout, name, shard, out = sys.argv[1], Path(sys.argv[2]), sys.argv[3], sys.argv[4], Path(sys.argv[5])
SPEC = {"fluent": ("src/FluentValidation/FluentValidation.csproj", "src/FluentValidation.Tests/FluentValidation.Tests.csproj", []),
        "noda": ("src/NodaTime.TzdbCompiler/NodaTime.TzdbCompiler.csproj", "src/NodaTime.TzdbCompiler.Test/NodaTime.TzdbCompiler.Test.csproj", ["--test-framework", "net10.0"])}
project, tests, extra = SPEC[name]
out.mkdir(parents=True, exist_ok=True)
def rmut_run(label, *args):
    started = time.time()
    with (out / f"{label}.log").open("w") as log:
        process = subprocess.Popen([rmut, "run", "--project", project, "--test-project", tests, "--discovery", "stryker", *extra, *args,
                                    "--json", str(out / f"{label}.json")], cwd=checkout, stdout=log, stderr=subprocess.STDOUT)
        while label.startswith("copies") and process.poll() is None:
            try: process.wait(20)
            except subprocess.TimeoutExpired: pass
            refused = re.findall(r"^(?:Method copies (?:un|not).*|In-memory build unavailable.*)$" if label == "copies" else r"^In-memory build unavailable.*$", (out / f"{label}.log").read_text(errors="replace"), re.M)
            if refused:
                process.terminate()
                sys.exit("Without copies there is nothing to compare. " + refused[0])
        code = process.wait()
    text = (out / f"{label}.log").read_text()
    print(label, "exit", code, round(time.time() - started), "s")
    for line in re.findall(r"^(?:In-memory build (?:un|ready|compiled|stopped|inter).*|Method copies .*|Warm final.*|Warm exec\w+ una.*|Starting over.*)$", text, re.M): print("  ", line[:300])
    if (out / f"{label}.json").exists():
        report = json.loads((out / f"{label}.json").read_text())
        outcomes = {}
        for m in report["mutants"]: outcomes[m["outcome"]] = outcomes.get(m["outcome"], 0) + 1
        print("  ", report["baseline"]["outcome"], (report["baseline"].get("details") or "")[:1500] if report["baseline"]["outcome"] != "passed" else "", str(report.get("error"))[:600], outcomes, flush=True)
    else: print(text[-2000:])
if shard == "pairs":
    # The merged version and the new one take turns, so that both see the same machine.
    new, runs = rmut, []
    for pair in range(3):
        for which in ("main", "new") if pair % 2 == 0 else ("new", "main"):
            rmut = new if which == "new" else sys.argv[6]
            started = time.time()
            rmut_run(f"copies-{which}-{pair}", "--mutant-build", "method-copies", "--test-host", "warm")
            seconds = time.time() - started
            text = (out / f"copies-{which}-{pair}.log").read_text()
            count = lambda start: len(re.findall("^" + start, text, re.M))
            report = json.loads((out / f"copies-{which}-{pair}.json").read_text())
            runs.append({m["id"]: m["outcome"] for m in report["mutants"]})
            print("PAIR", pair, which, f"{seconds:.1f} s", "copies", count(r"Method copy \w{64}$"), "repeats", count("Warm kill repeated"), "controls", count("Warm control:"),
                  "final", count("Warm final control:"), "retired", count("Warm process retired"), "mutants", len(runs[-1]), "same outcomes", runs[-1] == runs[0], flush=True)
    if any(run != runs[0] for run in runs): sys.exit("The outcomes differ.")
elif shard == "copies":
    rmut_run("copies", "--mutant-build", "method-copies", "--test-host", "warm")
    text = (out / "copies.log").read_text()
    reasons = {}
    for reason in re.findall(r"^No method copy for \w+\. ([^.:\n]*)", text, re.M): reasons[reason] = reasons.get(reason, 0) + 1
    if not re.search(r"^Method copies ready", text, re.M): sys.exit("No method copies were made, so this run compares nothing.")
    print("copies used", len(re.findall(r"^Method copy \w{64}$", text, re.M)), "not used", len(re.findall("^Method copy not used", text, re.M)), reasons)
elif shard == "warm-without-copies":
    rmut_run("warm", "--mutate-file", "src/FluentValidation/Validators/ScalePrecisionValidator.cs", "--mutant-build", "in-memory", "--test-host", "warm")
    print(*re.findall(r"^.*2F4A09B959.*$", (out / "warm.log").read_text(), re.M), sep="\n")
else:
    copies = shard.startswith("c")
    share, shares = map(int, shard.lstrip("c").split("of"))
    files = sorted((p for p in (checkout / project).parent.rglob("*.cs") if not {"obj", "bin", "Resources"} & set(p.parts)), key=lambda p: (-p.stat().st_size, str(p)))
    # Back and forth, so that every share gets about as much.
    mine = [f for i, f in enumerate(files) if (i % (2 * shares) if i % (2 * shares) < shares else 2 * shares - 1 - i % (2 * shares)) == share]
    for f in mine:
        rmut_run(("copies-" if copies else "normal-") + f.name, "--mutate-file", str(f.relative_to(checkout)),
                 *(["--mutant-build", "method-copies", "--test-host", "warm"] if copies else []))
