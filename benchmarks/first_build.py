"""Diagnostic: where the first build of Noda Time goes, and which switches keep its test output identical."""
import hashlib, json, re, shlex, shutil, statistics, sys
from pathlib import Path
import run

out, upstream, parent = Path(sys.argv[1]), Path(sys.argv[2]), Path(sys.argv[3]); out.mkdir(parents=True)
spec = json.loads((run.ROOT / "benchmarks/nodatime-warm.json").read_text())["nodatime-tokens"]
sdk = Path(shutil.which("dotnet")).resolve().parent / "sdk/10.0.404"
work = out / "work"
fresh = ["--disable-build-servers"]
shared = ["-nodeReuse:false", "-p:UseSharedCompilation=true", "-p:SharedCompilationId=rmutfirst"]
skip = ["-p:RunAnalyzers=false"]
variants = {"today": fresh, "no-analyzers": fresh + skip, "shared-compiler": shared, "both": shared + skip,
            "both-one-node": shared + skip + ["-maxcpucount:1"], "no-analyzers-one-node": fresh + skip + ["-maxcpucount:1"]}

def build(name, options, turn, extra=()):
    shutil.rmtree(work, ignore_errors=True)
    run.extract_source(spec, work, upstream, run.ROOT / "benchmarks/workloads.json")
    command = ["dotnet", "build", str(work / spec["test_project"]), "--framework", "net10.0", "--nologo", "--tl:off",
               "-clp:PerformanceSummary;ShowTimestamp", "-v:n", *options, *extra]
    script = shlex.join(command) + "; code=$?"
    if "-p:UseSharedCompilation=true" in options:
        script += f"; dotnet exec {sdk}/Roslyn/bincore/VBCSCompiler.dll -pipename:rmutfirst -shutdown"
    log = out / f"{name}-{turn}.log"
    result = run.execute(["bash", "-c", script + "; exit $code"], work, log, 300, parent)
    assert result["exit_code"] == 0, log.read_text()[-3000:]
    text = log.read_text()
    result["csc_ms"] = sum(int(x) for x in re.findall(r"^\s*(\d+) ms\s+Csc\s", text, re.M))
    output = (work / spec["test_project"]).parent / "bin/Debug/net10.0"
    digests = {str(p.relative_to(output)): hashlib.sha256(p.read_bytes()).hexdigest() for p in sorted(output.rglob("*")) if p.is_file()}
    return result, digests

build("warmup", fresh, 0)
rows, reference = {name: [] for name in variants}, None
names = list(variants)
for turn in range(3):
    for name in names[turn * 2:] + names[:turn * 2]:
        result, digests = build(name, variants[name], turn)
        rows[name].append(result)
        if reference is None and name == "today": reference = digests
        result["digests"] = digests
for name, found in rows.items():
    different = sorted({f for r in found for f in set(r["digests"]) | set(reference) if r["digests"].get(f) != reference.get(f)})
    m = lambda k: statistics.median(r[k] for r in found)
    print(f"RESULT {name}: {m('elapsed_seconds'):.2f} s ({', '.join('%.2f' % r['elapsed_seconds'] for r in found)}), cpu {m('cpu_seconds'):.1f} s, "
          f"peak {m('peak_memory_bytes')/2**20:.0f} MiB, csc {m('csc_ms')/1000:.1f} s, {len(reference)} files, different: {different}", flush=True)
build("analyzers", fresh, 0, ["-p:ReportAnalyzer=true", "-v:d"])
text = (out / "analyzers-0.log").read_text()
for line in text.splitlines():
    if re.search(r"Total (analyzer|generator) execution time|Target \"?CoreCompile\"? in file|Task \"Csc\"$|Done executing task \"(Csc|InheritDocTask)\"|Task \"InheritDocTask\"", line): print("RESULT  ", line.strip()[:200])
(out / "rows.json").write_text(json.dumps(rows, indent=1)); shutil.rmtree(work)
