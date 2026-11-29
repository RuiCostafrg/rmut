"""Reject frozen generated source as a mutation-equivalent SDK input."""
import json
from pathlib import Path
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
GENERATOR = "Zomp.SyncMethodGenerator"
METHOD_FILE = "Subject.Counter.ReadAsync.g.cs"


def run_tests(workspace, output, case, expected, *properties):
    log = output / f"{case}.log"
    trx = output / f"{case}.trx"
    with log.open("w") as stream:
        process = subprocess.run(
            ["dotnet", "test", "Subject.Tests", "--nologo",
             "--results-directory", str(output), "--logger", f"trx;LogFileName={trx.name}", *properties],
            cwd=workspace, stdout=stream, stderr=subprocess.STDOUT,
        )
    results = ET.parse(trx).findall(".//{*}UnitTestResult")
    tests = {result.attrib["testName"]: result.attrib["outcome"] for result in results}
    if len(results) != 1 or set(tests.values()) != {expected} or process.returncode != int(expected == "Failed"):
        raise RuntimeError(f"Unexpected test result for {case}. See {log}")
    return tests


def main(output):
    output.mkdir()
    live = output / "live"
    frozen = output / "frozen"
    shutil.copytree(ROOT / "fixtures/GeneratedRollback", live, ignore=shutil.ignore_patterns("bin", "obj"))
    shutil.copytree(live, frozen)
    emit = ("-p:EmitCompilerGeneratedFiles=true", "-p:CompilerGeneratedFilesOutputPath=obj/Generated")
    runs = {"live_baseline": run_tests(live, output, "live-baseline", "Passed", *emit)}

    generated = live / "Subject/obj/Generated" / GENERATOR
    files = sorted(generated.rglob("*.cs"))
    if not any(path.name == METHOD_FILE for path in files):
        raise RuntimeError("The SDK did not emit the generated sync method.")
    copies = frozen / "Subject/Frozen"
    shutil.copytree(generated, copies)
    project = frozen / "Subject/Subject.csproj"
    xml = project.read_text()
    project.write_text(xml.replace("</Project>", """  <ItemGroup>
    <Compile Update="Frozen/**/*.cs" AutoGen="true" />
  </ItemGroup>
  <Target Name="UseFrozenZompOutput" BeforeTargets="CoreCompile">
    <ItemGroup>
      <Analyzer Remove="@(Analyzer->WithMetadataValue('Filename', 'Zomp.SyncMethodGenerator'))" />
    </ItemGroup>
  </Target>
</Project>"""))
    runs["frozen_baseline"] = run_tests(frozen, output, "frozen-baseline", "Passed")

    for workspace in (live, frozen):
        source = workspace / "Subject/Counter.cs"
        original = source.read_text()
        if original.count("return items.Count;") != 1:
            raise RuntimeError(f"Unexpected fixture source in {workspace}")
        source.write_text(original.replace("return items.Count;", "return 0;"))

    runs["live_mutant"] = run_tests(live, output, "live-mutant", "Failed", *emit)
    runs["frozen_mutant"] = run_tests(frozen, output, "frozen-mutant", "Passed")
    if len({tuple(tests) for tests in runs.values()}) != 1:
        raise RuntimeError("Test inventories differ between runs.")
    (output / "outcomes.json").write_text(json.dumps(runs, indent=2) + "\n")


if __name__ == "__main__":
    main(Path(sys.argv[1]).resolve())
