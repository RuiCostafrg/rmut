"""Diagnostic only: samples memory by process in every benchmark cgroup."""
import json, sys, time
from pathlib import Path
parent, out = Path(sys.argv[1]), open(sys.argv[2], "w")
KEEP = {"anon", "file", "shmem", "file_mapped", "kernel", "slab", "inactive_file", "active_file"}
while True:
    for group in parent.glob("rmut-*"):
        try:
            row = {"t": time.monotonic(), "g": group.name[-6:], "cur": int((group / "memory.current").read_text()),
                   "peak": int((group / "memory.peak").read_text()), "procs": []}
            row["stat"] = {k: int(v) for k, v in (l.split() for l in (group / "memory.stat").read_text().splitlines()) if k in KEEP}
            for pid in (group / "cgroup.procs").read_text().split():
                try:
                    command = Path(f"/proc/{pid}/cmdline").read_bytes().replace(b"\0", b" ").decode(errors="replace")[:260]
                    status = dict(l.split(":", 1) for l in Path(f"/proc/{pid}/status").read_text().splitlines())
                    row["procs"].append([pid, command, status["RssAnon"].split()[0], status["RssFile"].split()[0]])
                except (OSError, KeyError):
                    pass
            out.write(json.dumps(row) + "\n"); out.flush()
        except (OSError, ValueError):
            pass
    time.sleep(0.03)
