"""Compare two Release rmut-native binaries, checking all requests outside the timer."""
import collections
import json
import statistics
import subprocess
import sys
import tempfile
import time


def measure(before, after, chunk):
    paths = [
        dict(path=f"C{i}.cs", content=f"class C{i} {{\n" + "".join(
            f"public int Method{j}(int x) {{ return x + 1; }}\n" for j in range(i, i + chunk)
        ) + "}\n") for i in range(0, 1000, chunk)
    ]
    passed = dict(outcome="passed")
    replies = [dict(result=passed, deferred=False),
               dict(result=passed, paths=paths, switchedCache=False,
                    strykerDiscovery=True, announceMutants=True)] + [passed] * 1000
    data = "".join(json.dumps(reply) + "\n" for reply in replies).encode()
    runs = {before: [], after: []}
    sizes = {}
    reference = None
    for pair in range(5):
        for exe in ([before, after] if pair % 2 == 0 else [after, before]):
            with tempfile.TemporaryFile() as output:
                start = time.perf_counter()
                subprocess.run([exe], input=data, stdout=output, check=True)
                runs[exe].append(round(time.perf_counter() - start, 4))
                total = output.tell()
                output.seek(0)
                edits = 0
                requests = []
                for line in output:
                    message = json.loads(line)
                    if message["command"] in ("announce", "evaluate"):
                        edits += len(line)
                        source = paths[message["index"]]["content"]
                        if exe == after:
                            edit = message.pop("edit")
                            # This generated workload is ASCII.
                            at = edit["offset"]
                            message["mutatedSource"] = (source[:at] + edit["replacement"]
                                                        + source[at + edit["length"]:])
                        text = message.pop("mutatedSource")
                        assert text.count("x - 1") == 1 and text.replace("x - 1", "x + 1") == source
                        message["position"] = text.index("x - 1")
                    requests.append(message)
                assert message["command"] == "finish"
                outcomes = collections.Counter(m["outcome"] for m in message["report"]["mutants"])
                assert outcomes == dict(ignored=1000, survived=1000)
                if reference is None:
                    reference = requests
                assert reference == requests
                assert sizes.setdefault(exe, (total, edits)) == (total, edits)
    for exe, samples in runs.items():
        print(chunk, exe, sizes[exe], statistics.median(samples), samples, flush=True)


if __name__ == "__main__":
    for chunk in (50, 1000):
        measure(*sys.argv[1:], chunk)
