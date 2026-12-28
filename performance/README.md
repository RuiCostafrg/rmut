# Performance regression checks

The `Performance` workflow builds a change and the commit it is based on in the same job, then compares them. Nothing is compared with stored times. It answers "did this change make Rmut slower?". The comparison with Stryker.NET is in [benchmarks](../benchmarks/README.md).

| Job | What it measures | Fails when |
| --- | --- | --- |
| `engine` | Instructions executed (Cachegrind) and peak heap bytes (DHAT) of the Rust engine on generated C#. Covers discovery alone and a whole run, in fresh and switched mode. | the head needs over 2% more |
| `tool` | CPU time, elapsed time and peak memory of the installed tool and everything it starts, on `fixtures/Consumer`. | the whole 95% interval of the paired ratios is over 3% more |
| `tool-macos` | The same as `tool` for both modes, on macOS. | the same limit is exceeded |

The `engine` and `tool` jobs run on Linux for every pull request and are required before a merge. Hosted macOS runners are scarce, so `tool-macos` runs only after a merge to main or when you start the workflow by hand. A failure there does not block anything: look at it, then fix the change or revert it.

macOS has no cgroups. CPU time there leaves out processes that outlive the one that started them, and memory is the peak of the largest single process instead of all processes together.

Instruction counts barely change between runs, so one run per side is enough. They do not show slower memory access or time spent in the kernel. The `tool` jobs cover those, but only see large changes. They alternate base and head on new copies of the fixture for five minutes per mode.

If a change finds more mutants, the limits apply to the cost per mutant. If it finds fewer, they apply to the total cost. The summary says when the number changed.

## When the check fails

Open the job summary. For instructions, the log also lists the functions that changed. The `engine-profiles` artifact holds the full profiles.

If the cost is intended, add the line that the summary suggests to [accepted.txt](accepted.txt) and replace the reason with your own:

```text
engine.fresh.instructions 1.08 PR #123: checks every edit twice
```

The line raises the limit for that measurement to 1.08 in the change that adds it, and later changes get the normal limit again. The summary shows the reason. Keep old lines as history.

If a change adds a request to the engine protocol, the `engine` job stops and asks you to teach `check.py` the reply.

## Compare two commits

Run the workflow by hand with any two commits. Use the same commit twice to see the noise.

```sh
gh workflow run performance.yml -f base=c253a92 -f head=265b804
```
