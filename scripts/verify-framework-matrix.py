import json
import re
import sys
from pathlib import Path
from xml.etree import ElementTree as ET


def only(paths):
    path, = paths
    return path


def verify_trx(directory, framework, target):
    run = ET.parse(only(directory.glob("*.trx"))).getroot()
    counters = run.find("./{*}ResultSummary/{*}Counters")
    for counter in ("total", "executed", "passed"):
        assert counters.attrib[counter] == "2", counters.attrib
    expected = {"AddsTwoNumbers", "RecognizesPositiveNumbers"}
    for section, item, attribute in (
        ("TestDefinitions", "UnitTest", "name"),
        ("Results", "UnitTestResult", "testName"),
    ):
        entries = run.findall(f"./{{*}}{section}/{{*}}{item}")
        assert sorted(entry.attrib[attribute].rsplit(".", 1)[-1] for entry in entries) == sorted(expected)
    definitions = run.findall("./{*}TestDefinitions/{*}UnitTest")
    results = run.findall("./{*}Results/{*}UnitTestResult")
    assert {entry.attrib["id"] for entry in definitions} == {entry.attrib["testId"] for entry in results}
    adapter = {
        "MSTEST": "executor://mstestadapter/v2",
        "XUNIT": "executor://xunit/VsTestRunner3/netcore/",
        "NUNIT": "executor://nunit3testexecutor/",
    }[framework]
    for entry in definitions:
        method = entry.find("./{*}TestMethod").attrib
        assert method["className"] == "FrameworkMatrix.CalculatorTests", method
        assert method["adapterTypeName"] == adapter, method
        assert Path(method["codeBase"]).parts[-2:] == (target, "Calculator.Tests.dll"), method
    assert all(entry.attrib["outcome"] == "Passed"
               for entry in run.findall("./{*}Results/{*}UnitTestResult"))


def verify_mutants(report_path):
    report = json.loads(report_path.read_text())
    assert report["baseline"]["outcome"] == "passed", report
    assert report.get("error") is None, report
    expected = [
        ("9C5452B25AA114BEC38E35C311BE5AD820436AFE6E792E75C6AD18F8C338D087", 5, "+", "-", "killed"),
        ("CA0F16340162158B51EA19BD1FFE88F4F0CDF4D0CA163B6807C2B7286E5BEDF4", 7, ">", ">=", "survived"),
    ]
    assert sorted(
        (mutant["id"], mutant["line"], mutant["original"], mutant["replacement"], mutant["outcome"])
        for mutant in report["mutants"]
    ) == expected, report
    assert all(mutant["path"] == "Calculator/Calculator.cs" for mutant in report["mutants"])
    return [row[0] for row in expected]


def verify_runner(log_path, expected_ids, runner):
    log = log_path.read_text()
    assert log.splitlines().count("Incremental switched build ready.") == 1, log
    assert log.splitlines().count("Direct VSTest console ready.") == (runner == "direct"), log
    assert sorted(re.findall(r"^Switched execution ([0-9A-F]{64})$", log, re.MULTILINE)) == expected_ids, log


def verify_coverage(directory):
    # VSTest can also copy the collector report into the TRX attachment directory.
    reports = {path.read_bytes() for path in directory.rglob("coverage.cobertura.xml")}
    report = ET.fromstring(only(reports))
    production_class = only(entry for entry in report.findall(".//class")
                            if entry.attrib["name"] == "FrameworkMatrix.Calculator")
    assert Path(production_class.attrib["filename"]).name == "Calculator.cs"
    lines = {int(line.attrib["number"]): int(line.attrib["hits"])
             for line in production_class.findall("./lines/line")}
    assert lines[5] > 0 and lines[7] > 0 and lines[9] == 0, lines


def main():
    directory, framework, target, sdk, runner = sys.argv[1:]
    artifacts = Path(directory)
    for mode in ("off", "on"):
        verify_trx(artifacts / mode, framework, target)
        ids = verify_mutants(artifacts / f"{mode}.json")
        verify_runner(artifacts / f"{mode}.log", ids, runner)
    assert not list((artifacts / "off").rglob("coverage.cobertura.xml"))
    verify_coverage(artifacts / "on")

    switched_runner = "direct VSTest console" if runner == "direct" else "dotnet test DLL (SDK override)"
    print(f"{framework} {target}, SDK {sdk}: VSTest project baseline and incremental {switched_runner}.")
    print("Both modes executed the two expected tests and yielded one killed and one surviving mutant.")
    print("Coverlet on: Calculator.cs lines 5 and 7 covered, line 9 uncovered. Coverlet off: no report.")


if __name__ == "__main__":
    main()
