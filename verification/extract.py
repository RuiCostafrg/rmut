"""Print the Verus harness with the Rust engine's own source inserted under its contracts."""
from pathlib import Path
import re
import sys


def unique(source, pattern):
    matches = re.findall(pattern, source, re.MULTILINE | re.DOTALL)
    if len(matches) != 1:
        sys.exit(f"Expected exactly one match for {pattern!r}, found {len(matches)}")
    return matches[0]


engine = Path("src/Rmut.Native/src")
main = (engine / "main.rs").read_text()
discovery = (engine / "discovery.rs").read_text()
signature, body = unique(discovery, r"^(fn tokens_merge\([^\n]*\)) -> bool (\{.*?^\})")
parts = {
    "OUTCOME": "#[derive(Clone, Copy)]\n" + unique(main, r"^enum Outcome \{.*?^\}"),
    "MERGE_SIGNATURE": signature,
    "MERGE_BODY": body,
    "VERDICT": unique(main, r"^            result\.outcome = (match result\.outcome \{.*?^            \});"),
    "BASELINE": unique(main, r"^    if (!matches!\(report\.baseline\.outcome, [^\n]*\)) \{\n        return Ok\(report\);"),
    "DEFERRED": unique(main, r"^        if (!matches!\(report\.baseline\.outcome, [^\n]*\)) \{\n            return Ok\(report\);"),
}
template = Path("verification/gate.rs.in").read_text()
print(re.sub(r"@([A-Z_]+)@", lambda m: parts[m[1]], template))
