"""Check production line coverage from the Coverlet Cobertura reports."""

import sys
import xml.etree.ElementTree as ET
from pathlib import Path


def coverage(report_root, suite, assembly, parts):
    reports = list((report_root / suite).glob("*/coverage.cobertura.xml"))
    if len(reports) != parts:
        raise SystemExit(f"Expected {parts} {suite} coverage report(s), found {len(reports)}")

    # Each part ran other tests, so a line counts as covered when any part reached it.
    parts = [covered_lines(report, assembly) for report in reports]
    if any(part.keys() != parts[0].keys() for part in parts):
        raise SystemExit(f"The {suite} coverage reports do not describe the same lines")
    return sum(any(part[line] for part in parts) for line in parts[0]), len(parts[0])


def covered_lines(report, assembly):
    lines = {}
    for package in ET.parse(report).findall("./packages/package"):
        if package.get("name") != assembly:
            continue
        for cls in package.findall("./classes/class"):
            for line in cls.findall("./lines/line"):
                key = (cls.attrib["filename"], line.attrib["number"])
                lines[key] = lines.get(key, False) or int(line.attrib["hits"]) > 0
    if not lines:
        raise SystemExit(f"No instrumented lines found for {assembly}")
    return lines


def main(report_root):
    failed = False
    for suite, assembly, floor, parts in (("engine", "Rmut.Engine", 95, 1), ("cli", "Rmut.Cli", 55, 4)):
        covered, total = coverage(report_root, suite, assembly, parts)
        passed = 100 * covered >= floor * total
        print(f"{assembly}: {covered}/{total} lines ({covered / total:.1%}), "
              f"minimum {floor}% — {'pass' if passed else 'fail'}")
        failed |= not passed
    return int(failed)


if __name__ == "__main__":
    sys.exit(main(Path(sys.argv[1])))
