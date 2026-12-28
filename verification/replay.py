"""Drive the built Rust engine over its own protocol and check every edit and outcome."""
from concurrent.futures import ThreadPoolExecutor
import hashlib
import itertools
import json
import subprocess
import sys

ENGINE = sys.argv[1]
REPLACEMENTS = {
    "+": ["-"], "-": ["+"], "*": ["/"], "/": ["*"], "%": ["*"], "==": ["!="], "!=": ["=="],
    "<": [">", "<="], "<=": [">", "<"], ">": ["<", ">="], ">=": ["<", ">"], "&&": ["||"], "||": ["&&"],
}
# Longest first, so the scanner below takes the longest match as the C# lexer does.
OPERATORS = sorted(
    "++ -- -> && || == => != <= >= << <<= ?? ??= :: .. += -= *= /= %= &= |= ^="
    " + - * / % & | ^ ! ~ = < > ? : . , ; ( ) { }".split(), key=len, reverse=True)
# The prefix covers UTF-16 offsets, CRLF and the other C# line terminators.
PREFIX = "// \U0001F600 é\r\n// b\r/* \u2028 \u0085 */ class A { object M(object a, object b) => "
SUFFIX = "; }"
LINE = 5


def tokens(text):
    """Return the C# tokens of these test sources as (start, text), without trivia."""
    found, at = [], 0
    while at < len(text):
        if text.startswith("//", at):
            while at < len(text) and text[at] not in "\r\n\u0085\u2028\u2029":
                at += 1
        elif text.startswith("/*", at):
            end = text.find("*/", at + 2)
            at = len(text) if end < 0 else end + 2
        elif text[at].isspace():
            at += 1
        else:
            end = at
            while end < len(text) and (text[end].isalnum() or text[end] == "_"):
                end += 1
            if end == at:
                end += len(next(op for op in OPERATORS if text.startswith(op, at)))
            found.append((at, text[at:end]))
            at = end
    return found


def drive(source, baseline="passed", outcome="testFailed", deferred=False, active=None):
    """Play the .NET host. Return the evaluated sources and the final report."""
    edits = []
    announced = []
    with subprocess.Popen([ENGINE], stdin=subprocess.PIPE, stdout=subprocess.PIPE) as engine:
        for line in engine.stdout:
            request = json.loads(line)
            match request["command"]:
                case "baseline":
                    # A deferred baseline is provisionally passed until it is validated.
                    reply = {"result": {"outcome": "passed" if deferred else baseline, "details": None},
                             "deferred": deferred}
                case "validateBaseline":
                    assert deferred and not edits, source
                    reply = {"outcome": baseline, "details": None}
                case "sources":
                    reply = {"result": {"outcome": "passed", "details": None},
                             "paths": [{"path": "A.cs", "content": source, "activeContent": active}],
                             "selector": None, "switchedCache": False,
                             "announceMutants": True, "strykerDiscovery": active is not None}
                case "announce" | "evaluate":
                    edit = request["edit"]
                    original = source.encode("utf-16-le")
                    start = 2 * edit["offset"]
                    end = start + 2 * edit["length"]
                    assert 0 <= start <= end <= len(original)
                    text = original[:start].decode("utf-16-le") + edit["replacement"] + original[end:].decode("utf-16-le")
                    if request["command"] == "announce":
                        announced.append(text)
                        continue
                    edits.append(text)
                    reply = {"outcome": outcome, "details": None}
                case "log":
                    continue
                case "finish":
                    engine.stdin.close()
                    report = request["report"]
                    break
                case other:
                    raise AssertionError(f"unexpected request {other}")
            engine.stdin.write(json.dumps(reply).encode() + b"\n")
            engine.stdin.flush()
        else:
            raise AssertionError(f"no report for {source!r}")
    assert engine.returncode == 0, source
    assert announced == edits, source
    return edits, report


def check_edits(case):
    """Each edit must change exactly the reported operator token and nothing else."""
    left, operator, right = case
    source = PREFIX + left + operator + right + SUFFIX
    before = tokens(source)
    parts = [text for _, text in tokens(left) + [(0, operator)] + tokens(right)]
    start = len(tokens(PREFIX))
    if [text for _, text in before][start:start + len(parts)] != parts:
        return None  # The operands and operator already merge in the original text.
    edits, report = drive(source)
    if "error" in report:
        assert not edits, source
        return None  # The parser rejects this combination and the engine says so.
    expected = [(at, text, new) for at, text in before if binary(before, at)
                for new in REPLACEMENTS.get(text, [])]
    assert len(edits) == len(report["mutants"]) == len(expected), (source, report)
    for edit, mutant, (at, text, new) in zip(edits, report["mutants"], expected):
        want = [new if start == at else token for start, token in before]
        got = [token for _, token in tokens(edit)]
        assert got == want, f"{source!r} became {edit!r}"
        offset = len(source[:at].encode("utf-16-le")) // 2
        identity = f"{offset}:{text}:{new}:A.cs".encode()
        assert mutant["id"] == hashlib.sha256(identity).hexdigest().upper(), mutant
        assert (mutant["original"], mutant["replacement"], mutant["line"]) == (text, new, LINE), mutant
    return len(edits)


def binary(found, at):
    """In these sources an operator is binary exactly when an operand ends before it."""
    index = next(i for i, (start, _) in enumerate(found) if start == at)
    previous = index - 1
    while found[previous][1] in ("!", "++", "--"):
        previous -= 1
    return found[previous][1] in ("a", "b", ")")


def main():
    lefts = ["a", "a!", "a++", "a--", "(a)", "a/* c */"]
    rights = ["b", "+b", "-b", "!b", "~b", "*b", "&b", "++b", "--b", "(b)", "/* c */b", "// c\nb"]
    cases = list(itertools.product(lefts, REPLACEMENTS, rights))
    with ThreadPoolExecutor(4) as pool:
        results = list(pool.map(check_edits, cases))
    checked = [case for case, result in zip(cases, results) if result]
    # The rest merge in the original text or are reported as unsupported. A lower
    # count means the engine stopped handling something it used to.
    assert len(checked) == 882, len(checked)
    assert {operator for _, operator, _ in checked} == set(REPLACEMENTS)
    for case in [("a!", "!=", "b"), ("a", "-", "+b"), ("a", "+", "-b"), ("a", "*", "/* c */b")]:
        assert case in checked, f"{case} was not exercised"

    # The inactive prefix occupies more UTF-16 units when masked to preserve UTF-8 positions.
    hidden = "#if FALSE\r\n😀é\r\n#endif\r\n"
    body = "{ /* 😀 */ return 42; }"
    code = "class C { int M() " + body + " int N(int x) => x+-1; }"
    source = hidden + code
    edits, report = drive(source, active=" " * len(hidden.encode()) + code)
    assert edits == [source.replace("+-", "- -"), source.replace("+-", "+ +"),
                     source.replace(body, "{ return default; }")]
    assert next(m for m in report["mutants"] if m["original"] == body)["replacement"] == "{}"

    source = PREFIX + "a + b" + SUFFIX
    verdicts = {"passed": "survived", "testFailed": "killed", "buildFailed": "buildFailed",
                "timedOut": "timedOut", "runnerError": "runnerError"}
    for outcome, verdict in verdicts.items():
        _, report = drive(source, outcome=outcome)
        assert [mutant["outcome"] for mutant in report["mutants"]] == [verdict], report
        if outcome != "passed":
            for deferred in (False, True):
                edits, report = drive(source, baseline=outcome, deferred=deferred)
                assert not edits and not report["mutants"], report
                assert report["baseline"]["outcome"] == outcome, report
    print(f"{len(checked)} of {len(cases)} operator contexts and {len(verdicts)} outcomes passed")


main()
