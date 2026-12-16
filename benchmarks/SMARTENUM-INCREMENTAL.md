# SmartEnum incremental performance investigation

The installed Rmut package still exceeds all three limits. Each row is a
single profiled comparison against Stryker.NET 5.1.0 on the same runner.
Ratios divide Rmut by Stryker. The runs used different runners, so differences
between rows do not establish the effect of an optimization. Profiling is
disabled for release measurements.

| Installed package | Elapsed ratio | CPU seconds ratio | Peak memory ratio | Observed builds | Standalone MSBuild queries |
| --- | ---: | ---: | ---: | ---: | ---: |
| [Private compiler memory experiment](https://github.com/RuiCostafrg/rmut/actions/runs/49886156807) | 2.350 | 2.625 | 1.731 | 3 | 3 |
| [Reuse the pre-test baseline](https://github.com/RuiCostafrg/rmut/actions/runs/49905525866) | 2.274 | 2.599 | 1.871 | 2 | 3 |
| [Also capture evaluated project paths and sources](https://github.com/RuiCostafrg/rmut/actions/runs/49906570276) | 2.285 | 2.574 | 1.677 | 2 | 0 |
| Required maximum | 0.500 | 0.800 | 0.800 | | |

On `b715dcd` the process trees used 73.31 versus 32.08 seconds elapsed,
119.95 versus 46.61 CPU seconds, and 691,388,416 versus 412,172,288 bytes
peak memory. For that pair Rmut would need to save 57.27 seconds, 82.66 CPU
seconds and about 362 MB. The 271 compiler requests consumed 41.02 elapsed
seconds and 260 snapshot resets consumed 5.70 seconds. Eliminating both costs
entirely would still leave roughly 26.59 seconds against a 16.04 second budget.
Compiler work, builds and test startup all need attention.

## What matched

All 396 reported identities and statuses matched. Eight edits in the changed
file `src/SmartEnum/ThrowHelper.cs` matched both fresh controls, with three
killed and five surviving. Each isolated xUnit run matched the 118-test
inventory. The prior cache was invalidated and no test outcomes were reused.

For the other 388 edits, 368 were reported ignored and 20 reported build
failures. Rmut recorded 330 unexecuted and 38 failed raw compilations among
the ignored edits. Of the 20 reported failures, 18 were raw build failures
and two were classified by compatibility probes. The raw Rmut records matched
the [earlier Rmut comparison](https://github.com/RuiCostafrg/rmut/actions/runs/49774678175).
This does not establish raw equivalence to Stryker for excluded edits.

## Reproduce

Dispatch `smartenum-matched.yml` on the experimental branch with
`workload=smart-enum-matched-incremental`, `compact_build=true`,
`reuse_classification_seed=true` and `memory_profile=true`. Inspect
`pair-01/pair.json` for the process-tree counters and differentials,
`rmut/tool.log` for the compiler phases and `rmut/memory.jsonl` for sampled
processes. Count distinct PIDs per command. Short-lived processes can fall
between samples. The profile includes one comparison and cannot replace the
warmup and five measured pairs.

The separate [Roslyn diagnostic](roslyn-probe/README.md) matched the SDK
on [241 compiler cases](https://github.com/RuiCostafrg/rmut/actions/runs/49907700540).
Its edit loop took 7.58 seconds with method predictions versus 22.00 seconds
with full emission. It excludes process startup, controls, block probes,
downstream test compilation and test execution. Those measurements cannot
be substituted into the installed-tool comparison.
