"""Exercise seeded and clean installed Rmut runs against changed compilation inputs."""

import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys

from run import ENV, extract_source


def main():
    checkout, tool, output = map(lambda value: Path(value).resolve(), sys.argv[1:])
    manifest = Path(__file__).with_name("nodatime-workloads.json")
    spec = json.loads(manifest.read_text())["incremental-nodatime-tokens"]
    output.mkdir()
    original = output / "original"
    extract_source(spec, original, checkout, manifest)
    source = output / "source"
    shutil.copytree(original, source)
    patch = manifest.parent / spec["production_patch"]
    args = [
        str(tool), "run", "--project", spec["project"], "--test-project", spec["test_project"],
        "--project-framework", "net10.0", "--test-framework", "net10.0",
        "--mutate-file", spec["mutation_file"], "--execution", "switched",
        "--switched-project-build", "reuse-baseline", "--relational-operators", "boundary-and-reversal",
    ]
    verify_discovery = os.environ.get("PROJECT_COMPILER") == "seeded-nunit-host"
    if verify_discovery:
        args.extend(["--switched-project-compiler", "single-node", "--cache-validation", "overlap",
                     "--switched-assembly-launch", "nunit"])
    environment = {**ENV, "RMUT_PROFILE_PHASES": "1"}

    def run(name, workspace, cache_root):
        # Fresh controls use identical flags but never read the seed or another control's cache.
        extra = [
            "--outcome-cache", str(cache_root / "outcomes.bin"), "--cache-inputs", "cache-inputs.json",
            "--project-build-artifacts", str(cache_root / "artifacts"),
        ]
        with (output / f"{name}.log").open("w") as log:
            subprocess.run([*args, *extra, "--json", str(output / f"{name}.json")], cwd=workspace,
                           env=environment, stdout=log, stderr=subprocess.STDOUT, check=True, timeout=900)
        report = json.loads((output / f"{name}.json").read_text())
        assert report["baseline"]["outcome"] == "passed" and "error" not in report, report
        mutants = {mutant["id"]: mutant["outcome"] for mutant in report["mutants"]}
        assert len(mutants) == 5 and set(mutants.values()) == {"killed"}, mutants
        log = (output / f"{name}.log").read_text()
        assert "VSTest executed 100 tests, 0 failed." in log, log
        assert log.splitlines().count("MSBuild reused baseline build for switched project.") == 1
        reused = "MSBuild reused seed compilation artifacts for the edited baseline." in log
        if verify_discovery:
            count = log.splitlines().count("Reused edited baseline discovery and test attribution.")
            assert count == int(reused), (name, count, reused)
        original_build = log.split("Profile Original MSBuild:", 1)[1].split("Profile ", 1)[0]
        calls = re.search(r"^\s*\d+ ms\s+Csc\s+(\d+) calls?$", original_build, re.M)
        assert calls and int(calls[1]) == (1 if reused else 4), (name, calls)
        return mutants, reused

    def change(workspace, case):
        subprocess.run(["git", "apply", str(patch)], cwd=workspace, check=True)
        if case == "dependency":
            (workspace / "src/NodaTime/ArtifactBoundaryControl.cs").write_text(
                "namespace NodaTime { internal static class ArtifactBoundaryControl { internal const int Version = 1; } }\n")
        elif case == "sdk":
            sdk = workspace / "global.json"
            settings = json.loads(sdk.read_text())
            settings["sdk"].update(version="10.0.403", rollForward="disable")
            sdk.write_text(json.dumps(settings))
            assert subprocess.check_output(["dotnet", "--version"], cwd=workspace, env=environment,
                                           text=True).strip() == "10.0.403"
        elif case == "signing":
            shutil.copyfile(workspace / "NodaTime Release.snk", workspace / "Artifact Control.snk")
            props = workspace / "Directory.Build.props"
            props.write_text(props.read_text().replace("/NodaTime Release.snk", "/Artifact Control.snk"))
        elif case == "imported-targets":
            targets = workspace / "Directory.Build.targets"
            targets.write_text(targets.read_text().replace("</Project>", """
  <ItemGroup>
    <AssemblyMetadata Include="ArtifactBoundaryControl" Value="1" />
  </ItemGroup>
</Project>"""))

    _, seed_hit = run("seed", source, output)
    assert not seed_hit and (output / "artifacts/seed/entry.json").is_file()
    results = {}
    for case in ("production-only", "dependency", "sdk", "signing", "imported-targets"):
        shutil.rmtree(source)
        shutil.copytree(original, source)
        clean = output / f"clean-{case}" / "source"
        shutil.copytree(original, clean)
        for workspace in (source, clean):
            change(workspace, case)
        actual, reused = run(case, source, output)
        expected, clean_reused = run(f"{case}-fresh", clean, clean.parent)
        assert not clean_reused and actual == expected
        assert reused == (case == "production-only"), case
        results[case] = {"seed_reused": reused, "baseline_tests": 100, "mutants": actual}
        print(f"{case}: seed reused={reused}, 100 baseline tests, all five outcomes match fresh")

    (output / "controls.json").write_text(json.dumps(results, indent=2) + "\n")


if __name__ == "__main__":
    main()
