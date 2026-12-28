"""Compare the speed and memory of two Rmut builds. See README.md in this folder."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import contextlib
import json
import math
import os
from pathlib import Path
import re
import shutil
import signal
import statistics
import subprocess
import sys
import tempfile
import threading
import time

FIXTURE = Path(__file__).resolve().parent.parent / "fixtures/Consumer"
ACCEPTED = "performance/accepted.txt"
SIDES = ("base", "head")
ENGINE_LIMIT = 1.02
TOOL_LIMIT = 1.03
MIN_PAIRS = 5
TIMEOUT = 300
# Two-sided 95% Student t quantiles for 4 to 30 degrees of freedom.
T95 = [2.776, 2.571, 2.447, 2.365, 2.306, 2.262, 2.228, 2.201, 2.179, 2.160, 2.145, 2.131, 2.120, 2.110,
       2.101, 2.093, 2.086, 2.080, 2.074, 2.069, 2.064, 2.060, 2.056, 2.052, 2.048, 2.045, 2.042]


# Verdicts

def interval(base, head):
    """Return the mean head/base ratio of paired samples and its 95% interval."""
    logs = [math.log(new / old) for old, new in zip(base, head, strict=True)]
    if len(logs) == 1:
        return (math.exp(logs[0]),) * 3
    middle = statistics.fmean(logs)
    margin = T95[min(len(logs) - 5, len(T95) - 1)] * statistics.stdev(logs) / math.sqrt(len(logs))
    return tuple(math.exp(value) for value in (middle, middle - margin, middle + margin))


def accepted_limits(base, head):
    """Read the lines that head adds to the acceptance file: NAME LIMIT REASON."""
    limits = {}
    for line in head.splitlines():
        if not line.strip() or line.startswith("#") or line in base.splitlines():
            continue
        try:
            name, limit, reason = line.split(maxsplit=2)
            limits[name] = float(limit), reason
        except ValueError:
            raise SystemExit(f"{ACCEPTED}: expected 'NAME LIMIT REASON', found {line!r}") from None
    return limits


def judge(name, base, head, limit, accepted, mutants):
    """Judge one measurement. More mutants may cost proportionally more. Fewer mutants earn no penalty."""
    growth = max(1, mutants["head"] / mutants["base"])
    ratio, low, high = (value / growth for value in interval(base, head))
    allowed, reason = accepted.get(name, (limit, None))
    if low > allowed:
        verdict = "SLOWER"
    elif low > limit:
        verdict = f"ACCEPTED up to {allowed:g}: {reason}"
    elif high > limit:
        verdict = "ok (too noisy to rule out a slowdown)"
    else:
        verdict = "ok"
    return dict(name=name, base=statistics.median(base), head=statistics.median(head), ratio=ratio,
                low=low, high=high, limit=allowed, verdict=verdict)


def report(title, rows, mutants, accepted, report_only):
    """Print a Markdown summary and return the process exit code."""
    lines = [f"## {title}", ""]
    if mutants["base"] != mutants["head"]:
        lines += [f"**The number of mutants changed from {mutants['base']} to {mutants['head']}.** "
                  + ("The ratios compare the cost per mutant." if mutants["head"] > mutants["base"]
                     else "The ratios compare the total cost, because fixed costs now spread over fewer mutants."), ""]
    lines += ["| Measurement | Base | Head | Ratio | 95% interval | Limit | Result |",
              "| --- | ---: | ---: | ---: | ---: | ---: | --- |"]
    for row in rows:
        lines.append(f"| `{row['name']}` | {row['base']:,.6g} | {row['head']:,.6g} | {row['ratio']:.4f} | "
                     f"{row['low']:.4f} to {row['high']:.4f} | {row['limit']:g} | {row['verdict']} |")
    slower = [row for row in rows if row["verdict"] == "SLOWER"]
    lines.append("")
    if slower:
        lines += [f"{len(slower)} measurement(s) are over the limit. "
                  + ("This check only reports. " if report_only else "")
                  + f"Fix the slowdown, or accept it by adding to `{ACCEPTED}`:", "", "```text",
                  *(f"{row['name']} {math.ceil(row['high'] * 100 + 1) / 100:.2f} PR #N: why this cost is worth it"
                    for row in slower), "```"]
    unused = accepted.keys() - {row["name"] for row in rows}
    if unused:
        lines += ["", f"Accepted lines for other checks: {', '.join(sorted(unused))}."]
    text = "\n".join(lines) + "\n"
    print(text, flush=True)
    if summary := os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(summary, "a") as stream:
            stream.write(text)
    return 1 if slower and not report_only else 0


# Engine

def sources(files=24):
    """Generate C# with switchable expressions, larger bodies, strings, comments and casts."""
    result = []
    for file in range(files):
        # Buffers double when they fill up. Sizes spread evenly over one doubling keep
        # the files from all crossing that step at once when the mutant count changes.
        groups = round(14 * 2 ** (file / files))
        body = "".join(f"""
    /// <summary>Case {file}.{i}</summary>
    public static int Add{i}(int left, int right) => left + right;
    public static bool Less{i}(int left, int right) => left < right;
    public static int Mixed{i}(int a, int b) => a + b * {i} - (a >= b ? 1 : 2);
    public int Sum{i}(int[] values, string name)
    {{
        var total = 0; // running total
        for (var n = 0; n < values.Length; n++)
        {{
            if (values[n] % 2 == 0 && name != "skip {i}")
                total += (int)(values[n] / 3L);
            else
                Console.WriteLine($"{{name}}: {{values[n]}}");
        }}
        return total;
    }}
""" for i in range(groups))
        result.append({"path": f"src/File{file}.cs",
                       "content": f"using System;\nnamespace Sample;\npublic class File{file}\n{{{body}}}\n"})
    return result


def drive(command, paths, switched, discovery_only=False):
    """Play the .NET host for one engine run. Return the mutant count (None after discovery only) and stderr."""
    passed = {"outcome": "passed", "details": None}
    # Engines ignore fields they do not know, so one reply can serve old and new ones.
    baseline = {**passed, "result": passed, "deferred": False}
    listing = {"result": passed, "paths": paths, "switchedCache": False}
    if switched:
        listing["selector"] = "RMUT_MUTANT_performance"
    replies = {name: json.dumps(value).encode() + b"\n" for name, value in dict(
        baseline=baseline, sources=listing, prepare=True, evaluateSwitched=passed, evaluate=passed).items()}
    used, final = set(), None
    with tempfile.TemporaryFile() as errors, subprocess.Popen(
            command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=errors) as engine:
        for line in engine.stdout:
            # The tag comes first, so large requests need no JSON parsing here.
            name = re.match(rb'\{"command":"(\w+)"', line)[1].decode()
            if name == "log":
                continue
            if name == "finish":
                final = json.loads(line)["report"]
                break
            if discovery_only and name.startswith("evaluate"):
                break  # Closing its input stops the engine with an error, after valgrind has the counts.
            if name not in replies:
                raise SystemExit(f"{command[-1]} sent {name!r}. Teach performance/check.py to answer it.")
            used.add(name)
            engine.stdin.write(replies[name])
            engine.stdin.flush()
        engine.stdin.close()
        engine.wait()
        errors.seek(0)
        log = errors.read().decode()
    if discovery_only and final is None:
        return None, log
    if engine.returncode or not final or final.get("error") or not final["mutants"]:
        raise SystemExit(f"{command[-1]} did not finish its work (code {engine.returncode}): "
                         f"{(final or {}).get('error')}\n{log[-2000:]}")
    if switched and "evaluateSwitched" not in used:
        raise SystemExit(f"{command[-1]} did not use switched mode.")
    return len(final["mutants"]), log


def instructions(engine, paths, output, **mode):
    drive(["valgrind", "--tool=cachegrind", "--cache-sim=no", f"--cachegrind-out-file={output}", engine],
          paths, **mode)
    return int(re.search(r"^summary: (\d+)", output.read_text(), re.M)[1])


def peak_heap(engine, paths, **mode):
    _, log = drive(["valgrind", "--tool=dhat", "--dhat-out-file=/dev/null", engine], paths, **mode)
    return int(re.search(r"At t-gmax:\s+([\d,]+) bytes", log)[1].replace(",", ""))


def check_engine(options, accepted):
    engines = {side: str(getattr(options, side).resolve()) for side in SIDES}
    paths = sources()
    modes = {"fresh": dict(switched=False), "switched": dict(switched=True)}
    mutants = {side: drive([engines[side]], paths, switched=False)[0] for side in SIDES}
    scenarios = {f"{prefix}{mode}": dict(settings, discovery_only=bool(prefix))
                 for prefix in ("discovery-", "") for mode, settings in modes.items()}
    options.output.mkdir(parents=True, exist_ok=True)
    # Counts do not depend on load, so these runs can share the machine.
    with ThreadPoolExecutor(os.cpu_count()) as pool:
        jobs = {}
        for name, mode in scenarios.items():
            for side in SIDES:
                output = options.output / f"{name}.{side}.cachegrind"
                jobs[name, "instructions", side] = pool.submit(
                    instructions, engines[side], paths, output, **mode)
                jobs[name, "heap", side] = pool.submit(peak_heap, engines[side], paths, **mode)
        counts = {key: job.result() for key, job in jobs.items()}
    rows = [judge(f"engine.{name}.{metric}", [counts[name, metric, "base"]], [counts[name, metric, "head"]],
                  options.limit or ENGINE_LIMIT, accepted, mutants)
            for name in scenarios for metric in ("instructions", "heap")]
    status = report("Engine: instructions and peak heap bytes", rows, mutants, accepted, options.report_only)
    for row in rows:
        if row["verdict"] == "SLOWER" and row["name"].endswith("instructions"):
            name = row["name"].split(".")[1]
            print(f"Where the instructions of {name} changed (first column, head minus base):", flush=True)
            difference = subprocess.run(
                ["cg_annotate", "--diff", "--auto=no", "--show-percs=no", r"--mod-funcname=s/::h[0-9a-f]{16}//",
                 *(options.output / f"{name}.{side}.cachegrind" for side in SIDES)],
                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
            print("\n".join(difference.stdout.splitlines()[:60]), flush=True)
    return status


# Installed tool

def stat(group, name):
    return dict(line.split() for line in (group / name).read_text().splitlines())


def measure_in_cgroup(command, cgroup, **options):
    """Run the command in its own cgroup. Return its exit code and the usage of everything it started."""
    group = Path(tempfile.mkdtemp(dir=cgroup, prefix="run-"))
    try:
        started = time.monotonic()
        result = subprocess.run(command, timeout=TIMEOUT, **options,
                                preexec_fn=lambda: (group / "cgroup.procs").write_text("0"))
        elapsed = time.monotonic() - started
        return result.returncode, dict(cpu=int(stat(group, "cpu.stat")["usage_usec"]) / 1e6, elapsed=elapsed,
                                       memory=int((group / "memory.peak").read_text()) / 2**20)
    finally:
        # Stop anything the run left behind, so it cannot serve or slow the next one.
        (group / "cgroup.kill").write_text("1")
        while stat(group, "cgroup.events")["populated"] != "0":
            time.sleep(0.01)
        group.rmdir()


def measure_in_session(command, **options):
    """Do the same on macOS, which has no cgroups. README.md says what this leaves out."""
    def stop():
        with contextlib.suppress(ProcessLookupError, PermissionError):
            os.killpg(process.pid, signal.SIGKILL)

    started = time.monotonic()
    # Its own session keeps the runner's processes safe from the signals to this one.
    process = subprocess.Popen(command, start_new_session=True, **options)
    timer = threading.Timer(TIMEOUT, stop)
    timer.start()
    try:
        _, status, usage = os.wait4(process.pid, 0)
        elapsed = time.monotonic() - started
    finally:
        timer.cancel()
        stop()
    process.returncode = os.waitstatus_to_exitcode(status)
    # macOS counts ru_maxrss in bytes, Linux in KiB.
    unit = 2**20 if sys.platform == "darwin" else 2**10
    return process.returncode, dict(cpu=usage.ru_utime + usage.ru_stime, elapsed=elapsed, memory=usage.ru_maxrss / unit)


def run_tool(tool, mode, cgroup, work):
    """Run the tool on a new copy of the fixture."""
    work = Path(tempfile.mkdtemp(dir=work))
    shutil.copytree(FIXTURE, work / "consumer", ignore=shutil.ignore_patterns("bin", "obj"))
    try:
        with open(work / "log", "w+") as log:
            command = [tool, "run", "--project", "Calculator/Calculator.csproj",
                       "--test-project", "Calculator.Tests/Calculator.Tests.csproj",
                       "--execution", mode, "--json", work / "report.json"]
            options = dict(cwd=work / "consumer", stdin=subprocess.DEVNULL, stdout=log, stderr=log)
            code, usage = (measure_in_cgroup(command, cgroup, **options) if cgroup
                           else measure_in_session(command, **options))
            log.seek(0)
            text = log.read()
        if code:
            raise SystemExit(f"{tool} exited with code {code}:\n{text[-4000:]}")
        mutants = json.loads((work / "report.json").read_text())["mutants"]
        outcomes = [mutant["outcome"] for mutant in mutants]
        if not outcomes or not {"killed", "survived"}.issuperset(outcomes):
            raise SystemExit(f"{tool} did not finish its work, outcomes {outcomes}:\n{text[-4000:]}")
        if mode == "switched" and "Switched execution " not in text:
            raise SystemExit(f"{tool} did not use switched mode:\n{text[-4000:]}")
        return usage, len(outcomes)
    finally:
        shutil.rmtree(work)


def check_tool(options, accepted):
    tools = {side: str(getattr(options, side).resolve()) for side in SIDES}
    samples = {side: [] for side in SIDES}
    # Fetching advisories would add network time to every restore.
    os.environ.update(NuGetAudit="false", DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1")
    with tempfile.TemporaryDirectory() as work:
        mutants = {side: run_tool(tools[side], options.mode, options.cgroup, work)[1] for side in SIDES}
        deadline = time.monotonic() + options.seconds
        while len(samples["base"]) < MIN_PAIRS or time.monotonic() < deadline:
            for side in SIDES if len(samples["base"]) % 2 else reversed(SIDES):
                usage, count = run_tool(tools[side], options.mode, options.cgroup, work)
                if count != mutants[side]:
                    raise SystemExit(f"{tools[side]} found {count} mutants after finding {mutants[side]}.")
                samples[side].append(usage)
            print(f"pair {len(samples['base'])}: " + ", ".join(
                f"{metric} {samples['base'][-1][metric]:.2f} -> {samples['head'][-1][metric]:.2f}"
                for metric in ("cpu", "elapsed", "memory")), flush=True)
    rows = [judge(f"tool.{options.mode}.{metric}", *([usage[metric] for usage in samples[side]] for side in SIDES),
                  options.limit or TOOL_LIMIT, accepted, mutants) for metric in ("cpu", "elapsed", "memory")]
    return report(f"Installed tool, {options.mode} mode: CPU seconds, elapsed seconds and peak MiB "
                  f"({len(samples['base'])} pairs)", rows, mutants, accepted, options.report_only)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    engine = commands.add_parser("engine", help="compare two rmut-native binaries under valgrind")
    engine.add_argument("--output", type=Path, required=True, help="folder for the instruction profiles")
    tool = commands.add_parser("tool", help="compare two installed rmut tools on the consumer fixture")
    tool.add_argument("--mode", choices=("fresh", "switched"), required=True)
    tool.add_argument("--cgroup", type=Path, required=sys.platform != "darwin",
                      help="writable cgroup v2 folder with cpu and memory, not used on macOS")
    tool.add_argument("--seconds", type=float, default=300, help="keep adding pairs for this long")
    for command in (engine, tool):
        command.add_argument("--base", type=Path, required=True)
        command.add_argument("--head", type=Path, required=True)
        command.add_argument("--base-accepted", type=Path, help=f"{ACCEPTED} of the base commit")
        command.add_argument("--head-accepted", type=Path, help=f"{ACCEPTED} of the head commit")
        command.add_argument("--limit", type=float, help="replace the default limit")
        command.add_argument("--report-only", action="store_true", help="never fail because of a slowdown")
    options = parser.parse_args()
    # Older commits do not have the file.
    before, after = (path.read_text() if path and path.exists() else ""
                     for path in (options.base_accepted, options.head_accepted))
    check = check_engine if options.command == "engine" else check_tool
    return check(options, accepted_limits(before, after))


if __name__ == "__main__":
    sys.exit(main())
