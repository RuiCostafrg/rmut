"""Measure only: which build steps ran, which ones each replay rule refuses, the logger's cost, and whether a
compiler replay of the instrumented source gives the files that a full MSBuild run gives. No replay result is used."""
import collections, hashlib, json, os, re, shlex, shutil, statistics, subprocess, sys, time
from pathlib import Path
import run

name, rmut, logger, out = sys.argv[1], sys.argv[2], sys.argv[3], Path(sys.argv[4]).resolve()
out.mkdir(parents=True)
entry = json.loads((run.ROOT / "benchmarks/diagnose.json").read_text())[name]
spec, options = entry["spec"], entry["variants"]["warm"]
upstream, work, dump = out / "upstream", out / "work", out / "dump"
subprocess.run(["git", "init", "--quiet", str(upstream)], check=True)
subprocess.run(["git", "-C", str(upstream), "fetch", "--quiet", "--depth=1", spec["repository"], spec["revision"]], check=True)
framework = ["--framework", options[options.index("--test-framework") + 1]] if "--test-framework" in options else []
production, tests = work / spec["project"], work / spec["test_project"]
source = work / spec["mutation_file"]
sdk = Path(os.path.realpath(shutil.which("dotnet"))).parent
selected = subprocess.run(["dotnet", "--version"], cwd=run.ROOT, capture_output=True, text=True, check=True).stdout.strip()


def say(*parts): print("RESULT", name, *parts, flush=True)


def extract(instrumented=None):
    shutil.rmtree(work, ignore_errors=True)
    run.extract_source(spec, work, upstream, run.ROOT / "benchmarks/diagnose.json")
    if instrumented is not None: source.write_bytes(instrumented)


def build(label, log=None):
    extra = [f"-logger:StepLogger,{logger};{out / log}"] if log else []
    started = time.monotonic()
    with (out / f"{label}.log").open("w") as stream:
        subprocess.run(["dotnet", "build", str(tests), "--disable-build-servers", "--nologo", *framework, *extra],
                       cwd=tests.parent, env=run.ENV | ({"MSBUILDLOGTASKINPUTS": "1"} if log else {}), stdout=stream, stderr=stream, check=True)
    return time.monotonic() - started


def digests(folder):
    return {str(p.relative_to(work)): hashlib.sha256(p.read_bytes()).hexdigest() for p in sorted(folder.rglob("*")) if p.is_file()}


def changed(a, b): return sorted(k for k in a.keys() | b.keys() if a.get(k) != b.get(k))


# Rmut's own instrumented source, written by a diagnostic line in this build of Rmut.
extract()
with (out / "rmut.log").open("w") as stream:
    subprocess.run([rmut, "run", "--project", spec["project"], "--test-project", spec["test_project"], *options],
                   cwd=work, env=run.ENV | {"RMUT_DIAG_DUMP": str(dump)}, stdout=stream, stderr=stream, timeout=600)
files = sorted(p for p in dump.rglob("*") if p.is_file())
assert [str(p.relative_to(dump)) for p in files] == [spec["mutation_file"]], files
instrumented = files[0].read_bytes()

# The logger's cost, after the warm-up that the Rmut run gave.
times = collections.defaultdict(list)
for turn in range(3):
    for log in ([None, "cost.jsonl"] if turn % 2 == 0 else ["cost.jsonl", None]):
        extract(); times[bool(log)].append(build(f"cost-{turn}-{bool(log)}", log))
say("build seconds without logger", [round(x, 2) for x in times[False]], "with", [round(x, 2) for x in times[True]],
    "median difference", round(statistics.median(times[True]) - statistics.median(times[False]), 2),
    "log bytes", (out / "cost.jsonl").stat().st_size)

# S0, fully built.
extract(); build("s0", "steps.jsonl")
rows = [json.loads(line) for line in (out / "steps.jsonl").open()]
tasks = {r["id"]: r | {"inputs": []} for r in rows if r["kind"] == "task"}
targets = {r["id"]: r for r in rows if r["kind"] == "target"}
for r in rows:
    if r["kind"] == "input" and r["id"] in tasks: tasks[r["id"]]["inputs"] += r["values"]
commands = [r for r in rows if r["kind"] == "command" and r["name"] == "Csc" and r["project"] == str(production)]
say("compiler runs for the production project", len(commands), "targets", len(targets), "tasks", len(tasks), "inputs", sum(len(t["inputs"]) for t in tasks.values()))

# Projects that reach the production project through references, from restore's own graph.
depends = {str(production)}
for path in work.rglob("project.assets.json"):
    data = json.loads(path.read_text()); own = Path(data["project"]["restore"]["projectPath"])
    if any(str((own.parent / lib["path"].replace("\\", "/")).resolve()) == str(production)
           for lib in data["libraries"].values() if lib["type"] == "project"): depends.add(str(own))
say("projects that use the mutated one", sorted(Path(p).name for p in depends))

in_sdk = lambda path: path is not None and path.startswith(str(sdk) + "/")
def sdk_task(task):
    where = task["assembly"] or ""
    return in_sdk(where) or where.startswith(("Microsoft.Build.Tasks.Core,", "Microsoft.Build,"))
stem = production.stem
outputs = re.compile(rf"/(bin|obj)/(.*/)?{re.escape(stem)}\.(dll|pdb)$")
def names_mutated(task):
    folder = Path(task["project"]).parent
    for value in task["inputs"]:
        for part in re.split(r"[;=]", value):
            part = part.strip().strip('"').replace("\\", "/")
            if not part or len(part) > 1000 or "\n" in part: continue
            path = os.path.normpath(folder / part)
            if path == str(source) or outputs.search(path): return path
    return None

groups = {"strict": collections.Counter(), "refined": collections.Counter()}
def refuse(rule, reason, task, note=""):
    groups[rule][(reason, task["name"], Path(task["project"]).name, targets.get(task["target"], {}).get("name"), Path(task["file"]).name, str(note).replace(str(work), ""))] += 1
for task in tasks.values():
    custom = not in_sdk(targets.get(task["target"], {}).get("file") or task["file"])
    runs_code = task["name"] == "Exec" or not (task["assembly"] or "").endswith(".dll") and not sdk_task(task)
    package = not sdk_task(task) and not runs_code
    hit = names_mutated(task) if custom or package else None
    for rule in groups:
        if runs_code: refuse(rule, "runs commands or inline code", task, task["assembly"])
        if hit: refuse(rule, "is given the mutated source or assembly", task, hit)
    if package:
        refuse("strict", "task from a package", task, task["assembly"])
        if task["project"] in depends: refuse("refined", "task from a package", task, task["assembly"])

imports = sorted({r["file"] for r in rows if r["kind"] == "import" and not in_sdk(r["file"])} | {t["project"] for t in tasks.values() if (t["project"] or "").endswith("proj") and not in_sdk(t["project"])})
functions = re.compile(r"System\.IO\.(File|Directory)\]::(?!Combine)\w+|System\.Environment\]::\w+|System\.DateTime(Offset)?\]::\w+|\[MSBuild\]::GetRegistry\w+|\$\(registry:[^)]*", re.I)
found = [(p.replace(str(work), ""), m.group(0)) for p in imports if Path(p).is_file() for m in functions.finditer(Path(p).read_text(errors="replace"))]
say("imported files outside the SDK", len(imports), "with a function that reads files, the environment, the registry or the clock:", found)
custom_targets = sorted({(t["name"], t["file"].replace(str(work), "")) for t in targets.values() if t["file"] and not in_sdk(t["file"])})
say("targets that ran and are defined outside the SDK", custom_targets)
say("task assemblies", sorted({str(t["assembly"]) for t in tasks.values()}))
for rule, refused in groups.items():
    say(rule, "ACCEPTS" if not refused and not found else "REFUSES", "tasks refused", sum(refused.values()))
    for key, count in sorted(refused.items(), key=str): say("  ", rule, count, *map(str, key))

s0 = digests(work); saved = out / "saved"; shutil.copytree(work, saved, symlinks=True)
assert len(commands) == 1, commands
arguments = shlex.split(commands[0]["line"])
say("compiler command starts with", arguments[:3], "deterministic", "/deterministic+" in arguments)
at = next(i for i, a in enumerate(arguments) if a.endswith(("csc.dll", "/csc")))
compiler = arguments[:at + 1]; compiler = compiler if len(compiler) > 1 or compiler[0].endswith("/csc") else ["dotnet", *compiler]


def replay(label, content=None):
    shutil.rmtree(work); shutil.copytree(saved, work, symlinks=True)
    if content is not None: source.write_bytes(content)
    before = digests(work); started = time.monotonic()
    with (out / f"{label}.log").open("w") as stream:
        subprocess.run([*compiler, *arguments[at + 1:]], cwd=production.parent, env=run.ENV, stdout=stream, stderr=stream, check=True)
    after = digests(work)
    say(label, "seconds", round(time.monotonic() - started, 2), "files changed by the compiler", changed(before, after))
    return after


get = lambda key: next((a.split(":", 1)[1].strip('"') for a in arguments if a.startswith(key + ":")), None)
products = [str((production.parent / p).resolve().relative_to(work)) for p in map(get, ("/out", "/pdb", "/refout")) if p]
symbols = str(Path(products[0]).with_suffix(".pdb"))
if symbols in s0 and symbols not in products: products.append(symbols)
say("symbols are", "a separate file" if symbols in s0 else "inside the assembly")
r0 = replay("replay-S0")
say("replay of S0 differs from MSBuild in", [p for p in products if r0.get(p) != s0.get(p)], "of", products)
copies = [p for p in s0 if Path(p).name == f"{stem}.dll" and "/ref" not in p]
say("copies of the production assembly that differ from the compiler's file", [p for p in copies if s0[p] != s0[products[0]]], "of", copies)

r1 = replay("replay-S1", instrumented)
extract(instrumented); build("s1", "steps-s1.jsonl"); s1 = digests(work)
bin_only = lambda d: {k: v for k, v in d.items() if (work / k).is_relative_to(tests.parent / "bin")}
say("test output files", len(bin_only(s1)), "that differ between full builds of S0 and S1:", changed(bin_only(s0), bin_only(s1)))
say("files outside the test output that differ", [p for p in changed(s0, s1) if p not in bin_only(s1)])
say("replay of S1 differs from the full build of S1 in", [p for p in products if r1.get(p) != s1.get(p)], "of", products)
say("test output copies of the replayed files equal the full build of S1:", all(s1[c] == r1[p] for p in products if "/ref" not in p for c in bin_only(s1) if Path(c).name == Path(p).name))
steps = lambda f: collections.Counter((r["kind"], r["name"], r.get("project"), r.get("file")) for r in map(json.loads, (out / f).open()) if r["kind"] in ("task", "target"))
a, b = steps("steps.jsonl"), steps("steps-s1.jsonl")
say("steps that ran for only one of S0 and S1", [str(x) for x in ((a - b) + (b - a))])
extract(); build("s0-again"); say("test output files that differ between two full builds of S0:", changed(bin_only(s0), bin_only(digests(work))))
for folder in (work, saved, upstream): shutil.rmtree(folder)
