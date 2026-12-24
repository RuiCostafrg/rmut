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
BESIDE = ["--switched-baseline-tests", "beside-build"]
VARIANTS = {"wide": ([], {"RMUT_WIDE": "1"}), "narrow": ([], {}), "narrow-beside": (BESIDE, {})}
env = dict(run.ENV)
rows = []
for turn in range(6):
    names = list(VARIANTS)
    for name in names[turn % 3:] + names[:turn % 3]:
        directory = report / "variants" / f"{turn}-{name}"
        directory.mkdir(parents=True)
        workspace = directory / "source"
        shutil.copytree(report / "results/input", workspace, symlinks=True)
        command = [part.replace(source, str(workspace)).replace(str(report / "results/pair-01/rmut"), str(directory))
                   for part in sample["command"]] + VARIANTS[name][0]
        run.ENV.clear()
        run.ENV.update(env, **VARIANTS[name][1])
        profile = Path("/tmp/rmut-host-profile.log")
        profile.unlink(missing_ok=True)
        result = run.execute(command, sample["cwd"].replace(source, str(workspace)), directory / "tool.log", 300, parent)
        shutil.copy(profile, directory / "host-profile.log")
        rows.append({"turn": turn, "name": name, **result})
        print(turn, name, round(result["elapsed_seconds"], 2), round(result["cpu_seconds"], 2),
              result["peak_memory_bytes"] // 2**20, result["exit_code"], flush=True)
run.write_json(report / "variants.json", rows)
