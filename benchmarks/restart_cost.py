"""Diagnostic: what stopping the private compiler server after a project frees, and what it costs the next compile."""
import json
import os
import subprocess
import sys
import time
import uuid
from pathlib import Path

work = Path(sys.argv[1])
work.mkdir()
dotnet = Path(subprocess.check_output(["dotnet", "--list-sdks"], text=True).splitlines()[-1].split("[")[1].rstrip("]\n"))
sdk = dotnet / subprocess.check_output(["dotnet", "--version"], text=True).strip()
roslyn = sdk / "Roslyn/bincore"
[pack] = sorted((dotnet.parent / "packs/Microsoft.NETCore.App.Ref").glob("10.*/ref/net10.0"))[-1:]
references = [f"/reference:{path}" for path in pack.glob("*.dll")]


def source(name, index):
    methods = "\n".join(f"""
    /// <summary>Counts the items that match rule {m}.</summary>
    public static int Rule{m}(IEnumerable<string> items, int limit)
    {{
        var groups = items.Where(item => item.Length > limit + {m}).GroupBy(item => item[0]).ToDictionary(g => g.Key, g => g.Count());
        var total = 0;
        foreach (var (key, count) in groups)
            total += key switch {{ 'a' => count * {m + 1}, 'b' when count > {m} => count - {m}, _ => count }};
        return total > limit ? total : string.Join(",", groups.Select(pair => $"{{pair.Key}}={{pair.Value}}")).Length;
    }}""" for m in range(8))
    return f"using System;\nusing System.Collections.Generic;\nusing System.Linq;\nnamespace {name};\npublic static class Type{index}\n{{{methods}\n}}\n"


def project(name, files):
    directory = work / f"{name}-{uuid.uuid4().hex[:6]}"
    directory.mkdir()
    paths = []
    for index in range(files):
        paths.append(directory / f"Type{index}.cs")
        paths[-1].write_text(source(name, index))
    size = sum(path.stat().st_size for path in paths)
    response = directory / "args.rsp"
    response.write_text("\n".join(["/noconfig", "/nostdlib+", "/target:library", "/debug:portable", f"/out:{directory / 'out.dll'}",
                                    *references, *map(str, paths)]))
    return response, size


def compile(pipe, response):
    started = time.monotonic()
    subprocess.run(["dotnet", "exec", roslyn / "csc.dll", f"/shared:{pipe}", f"@{response}"], check=True, stdout=subprocess.DEVNULL)
    return time.monotonic() - started


def server(pipe):
    for proc in Path("/proc").glob("[0-9]*"):
        try:
            if pipe in (proc / "cmdline").read_text() and "shutdown" not in (proc / "cmdline").read_text():
                rollup = (proc / "smaps_rollup").read_text()
                return next(int(line.split()[1]) for line in rollup.splitlines() if line.startswith("Pss:")) / 1024
        except OSError:
            continue
    return None


def stop(pipe):
    started = time.monotonic()
    subprocess.run(["dotnet", "exec", roslyn / "VBCSCompiler.dll", f"-pipename:{pipe}", "-shutdown"], check=True)
    return time.monotonic() - started


rows = []
for turn in range(3):
    for files in (25, 50, 100, 150, 200, 400):
        first, size = project("Production", files)
        for restart in (True, False) if turn % 2 else (False, True):
            following, _ = project("Following", 40)
            pipe = f"rmut-{uuid.uuid4().hex}"
            compile(pipe, first)
            kept = server(pipe)
            stopping = stop(pipe) if restart else 0
            after = compile(pipe, following)
            rows.append({"files": files, "bytes": size, "restart": restart, "after_first_mib": kept, "after_second_mib": server(pipe),
                         "stop_seconds": stopping, "following_seconds": after})
            print(json.dumps(rows[-1]), flush=True)
            stop(pipe)
(work.parent / "restart-cost.json").write_text(json.dumps(rows, indent=1))
