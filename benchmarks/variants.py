"""Diagnostic: Rmut alone, with different runtime settings, taking turns on one machine."""
import json
import shutil
import sys
from pathlib import Path

import run

report, parent = map(Path, sys.argv[1:])
[pair] = report.glob("results/pair-01/pair.json")
sample = json.loads(pair.read_text())["rmut"]
source = str(report / "results/pair-01/rmut/source")
PGO = "DOTNET_TieredPGO=0"
KEEP = {"RMUT_LARGE": "150"}
VARIANTS = {
    "base": {},
    "pgo": {"RMUT_BUILD_ENV": PGO},
    "keep": KEEP,
    "both": {**KEEP, "RMUT_BUILD_ENV": PGO},
    "both-gen0": {**KEEP, "RMUT_BUILD_ENV": PGO + ";DOTNET_GCgen0size=0x4000000"},
    "both-nonconcurrent": {**KEEP, "RMUT_BUILD_ENV": PGO + ";DOTNET_gcConcurrent=0"},
}
env = dict(run.ENV)
rows = []
for turn in range(3):
    names = list(VARIANTS)
    for name in names[turn:] + names[:turn]:
        directory = report / "variants" / f"{turn}-{name}"
        directory.mkdir(parents=True)
        workspace = directory / "source"
        shutil.copytree(report / "results/input", workspace, symlinks=True)
        command = [part.replace(source, str(workspace)).replace(str(report / "results/pair-01/rmut"), str(directory))
                   for part in sample["command"]]
        run.ENV.clear()
        run.ENV.update(env, **VARIANTS[name])
        result = run.execute(command, sample["cwd"].replace(source, str(workspace)), directory / "tool.log", 300, parent)
        rows.append({"turn": turn, "name": name, **result})
        print(turn, name, round(result["elapsed_seconds"], 2), round(result["cpu_seconds"], 2),
              result["peak_memory_bytes"] // 2**20, result["exit_code"], flush=True)
run.write_json(report / "variants.json", rows)
