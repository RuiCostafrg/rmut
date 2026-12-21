# SmartEnum incremental performance investigation

The first three installed Rmut trials exceeded all three limits. Each row is a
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

## Disposable SDK host

The [profiled host trial](https://github.com/RuiCostafrg/rmut/actions/runs/49917561510)
on `277a1d2` had elapsed, CPU and peak memory ratios of 2.677, 3.381 and
1.229. That version could reuse stale compiler metadata when different
production references shared a timestamp.

The [unprofiled rerun](https://github.com/RuiCostafrg/rmut/actions/runs/49918707068)
on `62392bf` guarded replacement timestamps. It took 90.24 versus 31.36
seconds, 162.40 versus 49.29 CPU seconds and 453,877,760 versus 391,467,008
bytes peak memory. All three ratios (2.878, 3.295, 1.159) failed. These
single pairs ran on different machines. They cannot isolate the cost of the
timestamp guard. Set `local_compiler=true` and `compact_build=true` for the
second configuration.

The corrected run spent 55.58 seconds on 271 compiler requests. The 11
downstream checks accounted for 10.71 seconds including their production
compilations. These timings overlap. A separate SDK replay found nine
distinct changed reference assemblies across those 11 checks. The local
host experiment now requires nine downstream compilations and two exact
reference matches in the same snapshot. Each production edit still compiles
independently. The [installed run on b052f15](https://github.com/RuiCostafrg/rmut/actions/runs/49941870388)
confirmed both matches, nine downstream compilations and 269 compiler requests.
The unprofiled pair took 47.13 versus 18.61 seconds, 80.87 versus 24.56 CPU
seconds and 541,261,824 versus 457,908,224 bytes peak memory. All ratios
failed (2.533, 3.293, 1.182). Compiler requests took 31.29 seconds against
a total elapsed budget of 9.31 seconds. The different runner and single
pair preclude attributing the timing difference to those two matches.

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

## Installed compiler comparison

Dispatch the incremental workflow with `compiler_audit=true` and
`compact_build=true` for one diagnostic pair. This enables the local SDK
host. Each production request runs through the SDK and then through an
incremental Roslyn compilation in the same disposable process. The latter
replaces changed source trees, reruns generators and analyzers with captured
configuration, and emits the assembly to a discard stream and the reference
to memory. It checks distinct error IDs and successful reference bytes.
The SDK provides the actual build outputs and diagnostics. The comparison
does not check diagnostic locations, PDBs or implementation assembly bytes.

The harness requires 260 comparisons (241 isolated edits and repairs plus
19 compatibility probes). The nine downstream compilations use the normal
SDK host. A failed comparison disables the client and disqualifies the run.
The recorded comparison time includes initialization and reference checks
and overlaps the compiler-client phase. Running both compilers changes the
process memory and timing, so this mode is excluded from release measurements.

## Incremental emission trial

Use `incremental_emit=true` with `compact_build=true` on the incremental
workload. This is separate from the audit. It opts into full Roslyn emission
for production compile-only requests in a disposable Linux SDK 10.0.404
client. Strict probes and ordinary requests have separate compilation state.
Every request rereads the source files and replaces changed trees, including
the previous edit when the next edit affects another file.

The trial only accepts the captured library options and SDK reference and
analyzer paths. It keeps generators, suppressors and analyzers that can
produce errors. Warning-only SDK analyzer classes can be omitted from this
compile-only check. A configuration that can promote their warnings retains
the relevant analyzers. The command-line SDK handles unsupported options, generated trees
and failures without a complete set of source-located C# errors. For failed
emissions with only source errors, the trial returns every diagnostic to
the normal source-location and missing-return checks. Neither these implementation assemblies nor their discarded
debug symbols are used to execute tests. The existing downstream checks
still apply to changed references.

The expected 269 client requests comprise 195 incremental successes (185
individual compilations and ten probes), 65 source rejections (56 individual
edits and nine rejected probes) and nine conventional downstream builds.
Two more downstream references must match previously verified bytes. A
missing or unexpected count disqualifies the benchmark.

## In-memory source edits

Use `memory_edits=true` with `compact_build=true` to enable incremental
emission and send isolated edits to the compiler client as source text.
Each request replaces one tree in the unedited compilation. The client
emits to memory and returns the reference bytes or source diagnostics.
The parent validates each successful reference against the baseline. An
unsupported edit or unexpected reference requires a disk retry with the edit
applied. The SDK must never compile the unchanged disk file as a fallback.

Of 260 production requests, 249 should use this route. The eleven repairs
that can change closure metadata still use the disk workspace. The first
probe and first ordinary edit initialize separate plans. Returning from each
repair and resuming strict mode for the last two mixed binary probes both
require verification. That leaves 235 consecutive read-only requests,
24 verified disk resets and one initial workspace copy.
Every request still checks the original input fingerprint, restore graph
and package files. These counts apply to the pinned SmartEnum edit only.

## Compiler costs and method batching

The [hosted compiler probe](https://github.com/RuiCostafrg/rmut/actions/runs/50001345183)
checked 241 edits individually against the SDK, including 56 rejected edits
and 11 successful compilations with changed reference bytes. All three
strategies matched the error ID sets and successful SHA-256 reference digests.

| Strategy | Elapsed seconds | CPU seconds | Process peak bytes |
| --- | ---: | ---: | ---: |
| Full emission | 18.98 | 52.28 | 223,297,536 |
| Individual method diagnostics | 5.16 | 9.64 | 201,498,624 |
| Batched method diagnostics | 3.76 | 9.83 | 200,638,464 |

Full emission spent 9.98 seconds emitting assemblies and 8.17 running
analyzers. The probe reports total time, median and p95 latency and allocated
bytes per phase. It groups at most one edit per method into each of 14
compilations, maps diagnostics back to edited bodies, and releases the
compilation after checking eligibility. There were 212 predictions and 29
isolated emissions. Those emissions and their analyzers still took 2.68
seconds. Cross-method analyzer dependencies and emit-only errors can
invalidate a prediction. Only the diagnostic probe uses predictions.

These are one-run, single-process measurements after initialization. They
exclude builds, tests and downstream checks. Use the paired installed-tool
measurements for the performance gates.

## Shared compiler arguments

The [dual compiler audit](https://github.com/RuiCostafrg/rmut/actions/runs/49996535016)
matched 260 production requests. The [installed in-memory trial](https://github.com/RuiCostafrg/rmut/actions/runs/50001836934)
also matched the 396 reported outcomes, but all 249 in-memory requests fell
back. Of 363.03 seconds, fresh requests used 288.95, block probes 56.22,
baseline 9.91, switched preparation 5.01 and switched batches 2.30.
The 265.42 seconds spent on 230 classification builds are included in fresh
requests. The benchmark rejects this run.

Replaying shared MSBuild arguments reproduced the issue. The shared build
included `/noconfig`, which the original probe's standalone invocation omitted.
The parser already works without a default response file. The emission
allowlist accepts this exact switch and still rejects response files.

## Corrected in-memory comparison

[Run 50046749558](https://github.com/RuiCostafrg/rmut/actions/runs/50046749558)
on `3e1454c` completed all 249 in-memory requests without fallback. It
retained 235 plans, verified 24 resets and performed one full workspace copy.
The 269 client responses comprised 195 successful emissions, 65 compiler
rejections and nine downstream compilations. All 396 reported outcomes
matched Stryker. The eight selected edits matched both fresh controls
(three killed and five survived). The other edits produced 368 ignored and
20 build-failed outcomes. All raw Rmut outcomes matched the earlier
independent Rmut comparison.

| One installed comparison | Rmut | Stryker.NET | Ratio | Required maximum |
| --- | ---: | ---: | ---: | ---: |
| Elapsed seconds | 85.189 | 32.004 | 2.662 | 0.500 |
| Process-tree CPU seconds | 154.904 | 48.781 | 3.176 | 0.800 |
| Peak process-tree bytes | 438,501,376 | 404,426,752 | 1.084 | 0.800 |

Every metric exceeded the gate. This was a single pair. Compiler requests
accounted for 56.17 seconds, including 47.32 seconds on in-memory edits.
Baseline and switched preparation together used 19.60 seconds, already
above the 16.00 second elapsed budget. The five test batches took 4.02 seconds.

Replaying the Rust protocol with the same 396 inputs showed that pairing
an unselected edit with a selected one split eight test executions into
groups of 1, 2, 2, 2 and 1. Respecting selection boundaries produced four
pairs with identical IDs. The harness now verifies those four pairs and the
118-test inventory. Baseline timings include a nested restore within the build.
Roslyn timings cover input updates, generators, analyzers and emission within
each incremental compiler request. Neither set should be added to the parent
request timings.

## Selection-aware scheduling

[Run 50057331101](https://github.com/RuiCostafrg/rmut/actions/runs/50057331101)
on `719a4c2` confirmed four full two-worker batches, eight isolated xUnit
suites of 118 tests each and all 396 reported outcomes. The selected raw
results matched the independent fresh controls. The 260 incremental requests
and nine downstream builds completed without a compiler fallback.

| Single pair | Rmut | Stryker.NET | Ratio | Gate |
| --- | ---: | ---: | ---: | ---: |
| Elapsed seconds | 62.329 | 23.248 | 2.681 | 0.500 |
| CPU seconds | 112.093 | 34.097 | 3.288 | 0.800 |
| Peak bytes | 526,516,224 | 458,358,784 | 1.149 | 0.800 |

The runner differed from the previous trial. All three metrics missed the
target. The batch count improved, but the two runs cannot establish a speedup.

| Compiler phase | Total seconds | p50 ms | p95 ms |
| --- | ---: | ---: | ---: |
| Input updates | 0.226 | 0.69 | 1.69 |
| Generators | 1.149 | 2.38 | 5.37 |
| Analyzers | 17.026 | 63.33 | 119.89 |
| Assembly emission | 18.654 | 68.41 | 120.77 |

Compiler requests used 43.16 seconds, including the four phases above.
Baseline setup, build, snapshot, tests and cache took 9.05 seconds overall.
Switched preparation used another 4.24 seconds and test batches used 2.52.
Even eliminating all compiler requests would leave 19.17 seconds against
an 11.62 second budget.

## Attached analyzer experiment

The in-memory experiment uses the SDK 10.0.404 analyzer driver to consume
events from the compilation that emits the implementation and reference
assemblies. It waits for the driver to finish and reads its diagnostics
before accepting an edit. Each request owns a separate analyzer manager
and event queue. Disk requests and the SDK audit keep separate analyzer
and emission passes. The host still retries through a restored workspace
when a request fails or the compiler process exits unexpectedly.

This uses internal Roslyn APIs only in the opt-in disposable compiler
process. The harness requires an attached driver for every in-memory edit.
For these requests the emission timer includes concurrent analyzer work.
The analyzer timer measures setup and remaining wait, so compare the sum
of the two timers with earlier runs. A lower analyzer timer alone cannot
establish a performance improvement.

### Attached analyzer measurement

[Installed diagnostic pair on 14d288f](https://github.com/RuiCostafrg/rmut/actions/runs/50065878610)
matched all 396 reported edits. The eight selected edits matched the
fresh control and Stryker with three kills and five survivors. Each ran
118 tests. The entire raw Rmut result matched the earlier incremental
Rmut control. This comparison does not establish raw Stryker parity for
unselected edits.

| Process-tree measurement | Rmut | Stryker.NET | Ratio | Target |
| --- | ---: | ---: | ---: | ---: |
| Elapsed seconds | 48.545 | 20.692 | 2.346 | 0.50 |
| CPU seconds | 85.480 | 31.274 | 2.733 | 0.80 |
| Peak bytes | 429314048 | 375324672 | 1.144 | 0.80 |

This single pair missed all three targets. The 269 compiler requests
took 30.334 seconds inside the classification and probe timers. Of those,
249 in-memory requests took 24.662 seconds. The 11 remaining production
edits included nine downstream compilations and two verified reference
matches. Even eliminating the entire compiler request time would leave
18.211 seconds against a 10.346 second budget on this run.

### Reusing the production plan for changed references

The next memory-edits trial submits all 260 edits through the immutable
production plans. The 11 repairs needing downstream checks still cross a
verified workspace reset boundary. They emit both assemblies to disk and
expose the edited source before downstream validation. The benchmark
checks these counts separately and records total, median and p95 time
inside the downstream client requests. This timer excludes production
emission and is nested in the existing replay timer.

[Installed diagnostic pair on 6444a3e](https://github.com/RuiCostafrg/rmut/actions/runs/50075176023)
matched 396 reported edits and the prior raw Rmut results. The eight
selected edits again matched the fresh and Stryker controls with three
kills and five survivors. Each ran 118 tests. All 260 production
requests used the attached analyzer driver, including 11 materialized
edits. Nine downstream requests consumed 8.052 seconds (741 ms p50,
2019 ms p95) within 43.600 seconds of compiler requests. Production
emission including concurrent analyzer work consumed 31.966 seconds.

| Process-tree measurement | Rmut | Stryker.NET | Ratio | Target |
| --- | ---: | ---: | ---: | ---: |
| Elapsed seconds | 72.050 | 32.059 | 2.247 | 0.50 |
| CPU seconds | 129.562 | 50.303 | 2.576 | 0.80 |
| Peak bytes | 443461632 | 410382336 | 1.081 | 0.80 |

All three targets were missed. Different runners and a single pair per
revision prevent attributing changes in the ratios to compiler reuse.

### Disposable compiler runtime trial

The memory-edits experiment disables tiered profile-guided optimization
in the local compiler child when neither runtime environment variable is
set. This leaves MSBuild, tests and Stryker unchanged. The final edit
response carries cumulative JIT time, managed bytes allocated and
generation 0/1/2 collection counts for that compiler process. These
include startup and earlier downstream requests. Allocations measure
churn and can exceed peak live memory. JIT time can overlap compilation.
The benchmark still uses process-tree metrics for all three gates.

Local Linux ARM64 compiler-only check on SDK 10.0.404 with two logical
processors, using the same client binary from 6444a3e and varying only
`DOTNET_TieredPGO`. Two alternating pairs on every fourth edit took
20.22/16.40 and 21.14/17.45 seconds (enabled/disabled). A full pass
with the setting disabled followed by one enabled matched all 241 SDK
diagnostic-code sets, exit codes and successful reference SHA-256 values.

| Full compiler replay | Elapsed seconds | Child CPU seconds | Child max RSS KiB |
| --- | ---: | ---: | ---: |
| Disabled | 43.76 | 76.02 | 216656 |
| Enabled | 50.89 | 101.72 | 245796 |

This single full pair excludes baseline builds, downstream compilation
and test execution. It cannot establish an installed-tool improvement.

[Installed pair on 8729d6c](https://github.com/RuiCostafrg/rmut/actions/runs/50087502506)
matched all 396 reported edits and the prior raw Rmut results. The eight
selected edits matched the fresh controls and Stryker with three kills and
five survivors. Each ran 118 tests. No cached outcomes were reused.

| Process-tree measurement | Rmut | Stryker.NET | Ratio | Target |
| --- | ---: | ---: | ---: | ---: |
| Elapsed seconds | 35.992 | 19.877 | 1.811 | 0.50 |
| CPU seconds | 62.747 | 28.934 | 2.169 | 0.80 |
| Peak bytes | 432586752 | 368824320 | 1.173 | 0.80 |

This diagnostic missed every gate. Of 18.266 seconds in the compiler
client, production emission including analyzer work took 13.074 seconds
and downstream requests took 3.334 seconds. The client reported 10.792
seconds of cumulative JIT time, 2.79 GB allocated and 189/93/23 garbage
collections. Baseline and switched preparation alone took 11.713 seconds
against a total budget of 9.938 seconds.

Delaying tier promotion in a separate local 241-edit ARM64 replay reduced
JIT time from 12.78 to 1.99 seconds but increased elapsed time from 46.17
to 77.30 seconds and CPU from 72.99 to 143.01 seconds. Both matched the
SDK diagnostics and reference hashes. The trial retains normal promotion.

### Selected suites before unrelated classifications

An [earlier memory trace](https://github.com/RuiCostafrg/rmut/actions/runs/49917561510)
showed two test hosts overlapping a mature compiler at the sampled peak.
The memory-edits trial now schedules selected files first after the block
probes. It preserves isolated checks, the two-worker limit and original
file indices. Rust restores discovery order before compatibility filtering.
A protocol replay with 396 edits and simulated passing compiler responses
moved the first batch from after 204 classifications to after two with an
identical report. The installed harness requires the four two-worker
batches after 2, 4, 6 and 8 ordinary classifications respectively. A
profiled run is diagnostic only.

[Profiled installed comparison on 62af411](https://github.com/RuiCostafrg/rmut/actions/runs/50106978202)
matched all 396 reported edits and the prior raw Rmut results. The eight
selected edits matched the fresh controls and Stryker with three kills and
five survivors. The four pairs ran after 2, 4, 6 and 8 classifications.
Each edit ran 118 tests. No cached outcomes were reused.

| Process-tree measurement | Rmut | Stryker.NET | Ratio | Target |
| --- | ---: | ---: | ---: | ---: |
| Elapsed seconds | 30.448 | 18.425 | 1.653 | 0.50 |
| CPU seconds | 50.177 | 25.355 | 1.979 | 0.80 |
| Peak bytes | 456855552 | 436346880 | 1.047 | 0.80 |

This diagnostic exceeded every target. Sampling showed a 431 MiB peak
during the switched build with both MSBuild and VBCSCompiler active.
Switched control reached 425 MiB and the four test batches stayed below
328 MiB. The later compiler-only interval reached 373 MiB. These are
sampled cgroup charges and can miss the exact peak. The earlier unprofiled
pair ran on another runner, so these results cannot quantify the savings
from scheduling alone.

### Private build runtime trial

With compact builds and memory edits enabled, request disabled tiered PGO
for both private builds and the separate restore. Leave runtime overrides,
test hosts and standalone retries unchanged. The harness verifies that
both builds requested the setting when no override exists.

Profiled comparisons record cumulative user plus system CPU microseconds
with each memory sample. Both tools produce `process-intervals.json`
grouped by the set of live process IDs. Each interval shows the processes
at its highest sampled cgroup charge and approximate CPU seconds from the
first sample until the next process change or exit. Short-lived processes
can fall between samples. Time before the first sample is tracked separately.
Only the final cgroup counters determine the benchmark ratios.

[Profiled installed comparison on 2f60ec5](https://github.com/RuiCostafrg/rmut/actions/runs/50115363461)
confirmed the setting on both private builds. All 396 reported edits
matched Stryker and all raw outcomes matched the earlier Rmut control.
The eight selected edits matched both fresh controls, with three kills
and five survivors across 118 tests per edit. Neither tool reused outcomes.

| Process-tree measurement | Rmut | Stryker.NET | Ratio | Target |
| --- | ---: | ---: | ---: | ---: |
| Elapsed seconds | 47.502 | 27.919 | 1.701 | 0.50 |
| CPU seconds | 75.584 | 37.761 | 2.002 | 0.80 |
| Peak bytes | 423018496 | 393220096 | 1.076 | 0.80 |

All three ratios exceeded the targets. The interval sums including the
first sample reconcile with both cgroup CPU totals. The interval after
the last selected batch with just the CLI, Rust engine and compiler
client consumed about 38.773 CPU seconds, already over the entire 30.209
second CPU budget. Across all requests, production emission including
concurrent analyzers took 18.007 elapsed seconds and downstream compiler
requests took 4.241 seconds. The highest sampled charge was 421990400
bytes during switched VSTest with the private build compiler still live.

### Stop the private compiler before switched control

The memory-edits experiment now releases the transferred build compiler
after verifying the instrumented assembly and before starting VSTest.
The original project tests, switched VSTest and independent xUnit control
still run. Only after validation can the local compiler claim the seed.
A shared compiler retry requests the pipe again and re-enables cleanup.
The harness checks the shutdown timing and marker order. Profiled
comparisons also require a direct VSTest sample and reject an overlapping
build compiler. Samples cannot exclude overlap between observations.

[Profiled installed comparison on 7c1c35f](https://github.com/RuiCostafrg/rmut/actions/runs/50124656743)
confirmed shutdown in 0.108 seconds with no sampled build compiler during
direct switched VSTest. Its sampled control peak was 159338496 bytes.
Baseline project tests produced the highest sample at 410734592 bytes.
All 396 reported edits matched Stryker and all raw outcomes matched the
prior incremental Rmut control. The eight selected edits matched the
fresh controls with three kills and five survivors, 118 tests per edit.

| Process-tree measurement | Rmut | Stryker.NET | Ratio | Target |
| --- | ---: | ---: | ---: | ---: |
| Elapsed seconds | 48.042 | 29.007 | 1.656 | 0.50 |
| CPU seconds | 75.299 | 38.861 | 1.938 | 0.80 |
| Peak bytes | 412024832 | 396959744 | 1.038 | 0.80 |

All three targets were missed. The late compiler interval consumed about
39.2 CPU seconds. Emission including concurrent analyzer work consumed
18.192 elapsed seconds across 260 requests. The compiler reported 2.71 GB
allocated through the last edit.

On ARM64, disabling tiered compilation for a local replay with tiered PGO
already off reduced cumulative JIT time from 13.01 to 3.08 seconds. It
increased elapsed time from 47.20 to 71.75 seconds and child CPU time
from 73.11 to 131.23 seconds. Both matched all 241 SDK diagnostic sets,
exit codes and successful reference hashes. Keep tiered compilation enabled.

### Reuse per-path options and emission buffers

The disposable compiler resolves analyzer settings once per source path
for each captured plan. It still checks configuration file contents before
each edit and falls back on a change. Unknown paths use normal resolution.
Each serial request truncates the implementation and metadata streams,
replacing buffers over 1 MiB. Returned reference bytes remain independent.

One ARM64 replay ran the candidate first, then the unchanged 7c1c35f client
with tiered compilation on and tiered PGO off. Both matched all 241 SDK
diagnostic-code sets, exit codes and successful reference hashes.

| Compiler replay | Elapsed seconds | Child CPU seconds | Allocated bytes | Child max RSS KiB |
| --- | ---: | ---: | ---: | ---: |
| Reused options and buffers | 43.50 | 72.71 | 1981693440 | 212636 |
| Original | 44.95 | 76.48 | 2146264856 | 215512 |

The difference in cumulative managed allocations was 164571416 bytes.
This single compiler-only comparison does not establish an end-to-end
improvement or a reduction of that size in peak memory.

[Unprofiled installed comparison on 262d526](https://github.com/RuiCostafrg/rmut/actions/runs/50134867942)
matched all 396 reported edits and the prior raw Rmut results. The eight
selected edits matched both fresh controls and Stryker with three kills
and five survivors across 118 tests per edit. Neither tool reused outcomes.

| Process-tree measurement | Rmut | Stryker.NET | Ratio | Target |
| --- | ---: | ---: | ---: | ---: |
| Elapsed seconds | 29.471 | 18.122 | 1.626 | 0.50 |
| CPU seconds | 48.814 | 24.860 | 1.964 | 0.80 |
| Peak bytes | 455962624 | 453840896 | 1.005 | 0.80 |

This single pair missed all three targets. The baseline and preparation
requests took 7.471 and 2.286 seconds against a 9.061 second total budget.
The 269 compiler requests took 15.632 seconds, including 11.046 seconds
of production emission and 3.038 seconds of downstream compiler work.

### Original project inventory as the xUnit control

The memory-edits trial keeps the original project baseline and its TRX
inventory. With the opt-in default-settings xUnit 2.9.3 launcher and no
speculative mutant, compare the pre-test and switched test assembly,
dependency manifest, runtime configuration, core, execution library and
adapter by SHA-256. Require the selector in the production assembly and
an isolated unselected xUnit run matching every baseline method, display
name and passing outcome. This avoids starting a second VSTest console
before the same xUnit control. Missing or changed inputs and unsuccessful
controls retain the VSTest path in a separate workspace.

The pinned benchmark requires exactly one direct xUnit control and no
switched VSTest retry. In profiled runs it also checks the xUnit process
before local classification and excludes later mutant batches.

[Installed trial 50142799165](https://github.com/RuiCostafrg/rmut/actions/runs/50142799165)
on `8493b5b` matched all 118 tests in the direct control and all 396
reported mutations. The eight selected edits matched fresh controls
(three killed and five survived). The invalidated cache supplied no
outcomes. The unprofiled pair missed every target. Rmut took 42.411 s
against 24.543 s (1.728×), consumed 74.277 against 37.413 CPU seconds
(1.985×), and peaked at 411,299,840 against 391,655,424 bytes (1.050×).
This is a diagnostic pair. The control took 0.361 s. The persistent
compiler took 22.576 s including 16.660 s in 260 emissions with attached
analyzers and 3.713 s in nine downstream requests.

### Compiler costs by result

In the memory trial, partition the disposable compiler's cumulative CPU,
JIT time and managed allocations across successful production emissions,
rejections and downstream requests. Include startup in the first interval.
Background work counts against the interval where it ran. JIT time overlaps
CPU and managed allocations measure churn. The process-tree gates continue
to use independent cgroup measurements.

Send the complete edit argument list once per consecutive sequence of
identical plans in the same project directory. Keep downstream commands
separate. Recheck analyzer configuration and every source edit, and emit
each compilation independently. Keep analyzer drivers and managers local
to each request. Reusing the manager matched all 241 local SDK reference
digests and error sets but raised sampled compiler high-water RSS from
212,520 to 327,300 KiB on ARM64, so that experiment was discarded.

[Installed pair 50152535889](https://github.com/RuiCostafrg/rmut/actions/runs/50152535889)
on `507cd3d` reused 257 argument lists. All 396 reported outcomes matched,
the eight selected edits matched fresh controls (three killed and five
survived), and the invalidated cache provided no outcomes. All raw Rmut
outcomes also matched the earlier incremental Rmut reference. The pair
missed every gate.

| Measurement | Rmut | Stryker.NET | Ratio |
| --- | ---: | ---: | ---: |
| Elapsed seconds | 31.727 | 20.068 | 1.581 |
| CPU seconds | 54.697 | 29.389 | 1.861 |
| Peak bytes | 408006656 | 379691008 | 1.075 |

| Compiler result | Calls | CPU seconds | CPU ms per call | Allocated MB |
| --- | ---: | ---: | ---: | ---: |
| Emitted | 195 | 20.555 | 105.4 | 1652 |
| Rejected | 65 | 5.685 | 87.5 | 421 |
| Downstream | 9 | 5.329 | 592.1 | 467 |

The compiler consumed 16.983 elapsed seconds. Even subtracting that
entire interval leaves 14.744 seconds against a 10.034 second budget.
The baseline alone took 6.974 seconds, including 0.715 seconds for a
separate restore process. The next comparison runs restore inside the
existing baseline build for the seed, measured invocation and fresh
control. Each must confirm the successful private build mode. Keep the
original project test suite and the pre-test build snapshot.

Prebinding the original Roslyn assembly before branching each compiler
plan matched all 241 SDK cases in a local ARM64 replay. It took 59.33 s
and 92.01 CPU seconds against 58.10 s and 88.75 CPU seconds for the
unchanged client. Discarded after this single pair.

[Combined restore pair 50160843765](https://github.com/RuiCostafrg/rmut/actions/runs/50160843765)
on `d08a8ac` confirmed the default build mode in all three invocations.
All 396 reported edits matched and all eight selected edits matched
fresh controls (three killed and five survived). The cache was invalidated
with zero hits. Rmut took 41.465 s against 24.187 s (1.714×), used
72.865 CPU seconds against 36.507 (1.996×), and peaked at 413,921,280
bytes against 371,216,384 (1.115×). All targets were missed. Different
runner speeds prevent attribution to restore mode from these single pairs.

### Early rejection of stale outcomes

Baseline setup took 9.224 s of the 12.093 s elapsed budget, including
1.289 s for cache validation. The memory experiment now saves the
intermediate SHA-256 digest after hashing execution options, paths,
platform and workspace. On a changed-source run with captured build
inputs, a different digest rules out reuse before hashing SDK and package
contents. This path leaves the old cache untouched even if a switched
test falls back to fresh execution. An identical prefix or an older
entry without this field still requires the complete fingerprint before
reuse. The trial requires exactly one early rejection and zero hits.

[Installed pair on 27a4588](https://github.com/RuiCostafrg/rmut/actions/runs/50169506825)
matched all 396 reported outcomes and the previous Rmut raw inventory.
The eight selected edits matched fresh controls, with three kills and
five survivors. No cached results were reused. The cache phase took
0.077 s and the baseline request took 8.614 s including validation.
All three limits failed in this single unprofiled pair.

| Process tree | Rmut | Stryker.NET | Rmut budget |
| --- | ---: | ---: | ---: |
| Elapsed seconds | 43.975 | 26.600 | 13.300 |
| CPU seconds | 76.656 | 39.556 | 31.645 |
| Peak bytes | 410,607,616 | 399,368,192 | 319,494,553 |

Compiler requests consumed 24.344 s including 17.900 s of production
emission and 4.306 s in the downstream compiler. Even subtracting the
entire client time leaves 19.631 s. The 195 successful production calls,
65 rejected calls and nine downstream calls used 29.60, 9.09 and 7.44
client CPU seconds respectively. The 16.02 s of JIT work overlaps those
measurements. The next probe isolates method code generation by emitting
each edit as an independent delta from a single debug build.

### Bound the private build heaps

The [earlier process samples](https://github.com/RuiCostafrg/rmut/actions/runs/50124656743)
showed the shared compiler at 244 MiB proportional set size while the
baseline suite ran and 282 MiB during the switched build. With both
`memory_edits` and `compact_build` enabled, try the same managed heap
budgets as the private NUnit experiment. The baseline uses 128 MiB per
process, including the compiler it starts. The no-restore switched MSBuild
client uses 64 MiB while the retained compiler keeps its original budget.
These limits exclude native allocations. They do not cap process-tree
memory. The trial leaves project tests, the separate classification
client, and standalone clean retries on their inherited settings.

The harness requires the two requests in order on the incremental run
and neither on the seed or fresh run. Any inherited global or per-heap
hard limit, including percentage forms, suppresses both requests. Only
the cgroup results establish whether peak usage fell within budget.

[Profiled installed run on ce1758f](https://github.com/RuiCostafrg/rmut/actions/runs/50178878765)
confirmed both heap requests. All 396 reported outcomes matched Stryker,
all raw Rmut outcomes matched the earlier incremental control and the eight
selected edits matched fresh controls (three killed and five survived).
Neither tool reused outcomes. All three targets failed in this single pair.

| Process tree | Rmut | Stryker.NET | Ratio |
| --- | ---: | ---: | ---: |
| Elapsed seconds | 60.785 | 36.067 | 1.685 |
| CPU seconds | 96.075 | 50.054 | 1.919 |
| Peak bytes | 373,952,512 | 397,811,712 | 0.940 |

The peak occurred during baseline tests with the compiler still holding
214,166 KiB proportional set size. Compiler requests took 33.949 seconds
including 25.270 seconds in production emission. The 260 snapshot resets
took 1.996 seconds. Even eliminating the entire compiler request interval
would leave 26.836 seconds against an 18.033 second elapsed budget.

[The independent Hot Reload probe](https://github.com/RuiCostafrg/rmut/actions/runs/50178372328)
matched the SDK error sets and successful reference hashes for all 241 cases.
The delta pass took 11.04 seconds and 22.01 CPU seconds, including 29 full
compilations. The batched method pass took 6.72 seconds and 18.47 CPU seconds
with the same number of full compilations. Full emission took 27.94 seconds
and 79.20 CPU seconds. These are isolated compiler trials. Neither prediction
path supplies installed mutation outcomes.

### Stream restore inputs during validation

The installed runner now streams each restore file through SHA-256 during
capture and revalidation. Both checks still read every byte, including
changes that preserve size and timestamp. The memory experiment records
pre-compile checks (packages, imports, SDK settings and restore inputs)
and post-compile checks (restore inputs and packages) separately for each
production request. These are nested timings within the protocol requests.
The benchmark requires both counts to match the production inventory.

[Installed pair on ab5d920](https://github.com/RuiCostafrg/rmut/actions/runs/50195783394)
matched 396 reported outcomes and all prior raw Rmut outcomes. Three
selected mutants were killed and five survived, matching both fresh
controls. No cached outcomes were reused. This single unprofiled pair
missed all three limits.

| Process tree | Rmut | Stryker.NET | Ratio |
| --- | ---: | ---: | ---: |
| Elapsed seconds | 47.931 | 28.624 | 1.675 |
| CPU seconds | 85.420 | 45.773 | 1.866 |
| Peak bytes | 462,368,768 | 463,138,816 | 0.998 |

Pre-compile validation took 1.149 seconds and post-compile validation
took 0.799 seconds across 260 requests each. The 269 compiler requests
took 26.626 seconds including 19.676 seconds of production emission and
4.609 seconds of downstream compilation. Baseline and preparation alone
took 13.674 seconds of the 14.312 second elapsed budget.

### Downstream compile-only analyzer trial

For memory edits only, apply the existing warning-only Sonar check to
the downstream test compiler. Retain all xUnit analyzers and SDK generators.
Require exact SHA-256 matches for any xUnit 1.18.0 analyzer binaries
outside the SDK. Unknown analyzers or possible warning promotion retain
the full arguments. Original and switched builds keep all analyzers.
The harness requires nine omissions, excluding the two known reference
matches which do not run the downstream compiler.

A local ARM64 test used identical output paths in two disposable compiler
clients and deleted both DLLs before each replay. All eleven repaired
production references yielded byte-identical test DLLs with and without
Sonar. Both clients rejected an incompatible same-name reference. The full
pass used 35.52 CPU seconds and allocated 440 MB. The second pass used
22.67 CPU seconds and allocated 231 MB. This fixed-order local diagnostic
includes startup and the negative control. It does not measure a complete
mutation run.

[Installed pair on 426c7e4](https://github.com/RuiCostafrg/rmut/actions/runs/50203568254)
confirmed exactly nine downstream omissions. The nine calls consumed
1.157 seconds and 1.856 compiler CPU seconds. All 396 reported edits
matched Stryker and all raw outcomes matched the earlier Rmut run. The
eight selected edits matched fresh controls with three kills and five
survivors. Neither tool reused outcomes. All targets remain unmet.

| Process tree | Rmut | Stryker.NET | Ratio |
| --- | ---: | ---: | ---: |
| Elapsed seconds | 26.417 | 20.940 | 1.262 |
| CPU seconds | 43.582 | 26.466 | 1.647 |
| Peak bytes | 414,572,544 | 440,844,288 | 0.940 |

The 260 production requests used 22.325 compiler CPU seconds, more than
the entire 21.173 CPU second budget. Emission including concurrent
analyzers lasted 11.042 seconds. Baseline, preparation and four test
batches consumed 10.163 of the 10.470 elapsed seconds available.
Runner variation prevents attributing the difference from earlier pairs
to analyzer selection alone.

A local ARM64 follow-up omitted warning-only analyzer classes from three
framework generator assemblies while keeping their generators, suppressors
and error rules. Both passes matched all 241 SDK error sets, exit codes and
reference hashes. The candidate allocated 1.906 GB against 1.923 GB and
used 96.04 against 93.48 child CPU seconds. Other local tests overlapped
the comparison. There was no clear gain, so the filtering was discarded.
The error controls for SYSLIB1042 and promoted SYSLIB1045 remain.

[Hosted grouped emission on a90ab67](https://github.com/RuiCostafrg/rmut/actions/runs/50209675116)
matched all 241 SDK cases. The 14 grouped emissions covered 157 edits.
There were 55 local rejections and 29 isolated builds. This compiler-only
pass took 6.05 seconds and 16.45 CPU seconds versus 21.20 and 59.33 for
isolated emission. Two edits can still mask each other's errors, so this
experiment remains outside the runner.

### Run the changed baseline against the seed test inventory

The memory trial records a SHA-256 digest of sorted display names and
method names from the original project TRX alongside the seed cache.
The digest supplies no test results. A changed-source run using the
explicit xUnit 2.9.3 default-settings launcher builds the current project
and runs the entire unmutated suite in a disposable copy. It requires a
validated build capture, a supported SDK launch configuration, and an
exact inventory match with every test passing. A missing digest, failed
test, duplicate, mismatch or unavailable launcher sends the untouched
workspace through the normal project test path. The switched control
and each mutant still run independently. The independent fresh control
uses project VSTest. Benchmark logs must show exactly one seed TRX
inventory and one fresh 118-case xUnit baseline on the measured run.

On local ARM64 a stale experimental output directory contained different
production DLLs under the test output and production intermediate paths.
The isolated host and archived VSTest run each reported 39 failures there.
After rebuilding from clean source, the host and project TRX matched all
118 display names, methods and passing results. The runtime baseline
capture requires equal production DLL bytes before the shortcut is eligible.

[Installed run on c10a1e2](https://github.com/RuiCostafrg/rmut/actions/runs/50211062415)
matched the 118-case baseline, the switched control and all 396 reported
outcomes. The eight selected edits matched both fresh controls with three
kills and five survivors. Excluded edits matched the previous raw Rmut
control. Neither tool reused an outcome. This single unprofiled pair missed
all three limits.

| Process tree | Rmut | Stryker.NET | Rmut / Stryker.NET |
| --- | ---: | ---: | ---: |
| Elapsed seconds | 38.157 | 25.398 | 1.502 |
| CPU seconds | 65.853 | 37.453 | 1.758 |
| Peak bytes | 337,936,384 | 384,671,744 | 0.879 |

The new `compiler_budget` field in measured pair files counts the 269
serial client calls once. They consumed 20.571 seconds (54% of elapsed)
and 39.129 CPU seconds (59% of process-tree CPU). Even if every call were
free, another 4.887 seconds would have to come from elsewhere. The same
calculation on 50203568254 and 50178878765 leaves 2.113 and 8.803 seconds.
These estimates hold other costs fixed. Peak memory needs a separate
30,198,989-byte reduction on c10a1e2 because overlapping processes
contribute to the peak.

An ARM64 experiment ran whole-compilation diagnostics before emission
on shortened sources containing empty blocks. It matched the 241 SDK
diagnostic sets and reference digests, including nine CS0161/CS0177
combinations. It took 63.38 seconds and 99.05 compiler CPU seconds
against 59.70 and 87.80 for the control. Another local build overlapped
the control. Disabling quick JIT for loops took 62.93 seconds and 92.66
compiler CPU seconds against 65.64 and 94.06 in one follow-up pair.
Neither experiment showed a convincing gain. Both were discarded.

### Replay the switched production build

The baseline build took 5.743 seconds and the switched build took 2.399
seconds. In the memory-edits experiment, replay the captured production
compiler arguments in the restored private baseline workspace. Keep all
analyzers and require matching reference bytes before updating both output
copies. A failed replay discards that workspace and triggers a clean build.
The benchmark requires the replay marker, a valid switched control and
only one MSBuild heap request when the default limits apply.

[Installed replay on 0bff083](https://github.com/RuiCostafrg/rmut/actions/runs/50235512803)
matched the baseline and switched control across 118 tests. Each of the
eight selected edits ran the complete suite and matched both fresh controls
(three kills, five survivors). The 396 reported outcomes matched Stryker,
including 368 ignored and 20 build failures. All raw Rmut records matched
the prior incremental Rmut control. The excluded edits do not establish
raw parity with Stryker. No outcomes were reused.

| Process tree | Rmut | Stryker.NET | Ratio |
| --- | ---: | ---: | ---: |
| Elapsed seconds | 23.356 | 19.285 | 1.211 |
| CPU seconds | 38.524 | 26.027 | 1.480 |
| Peak bytes | 417,591,296 | 461,570,048 | 0.905 |

This single unprofiled pair missed all three targets. Switched compilation
took 0.714 seconds. The 269 compiler requests took 13.125 elapsed seconds
and 23.111 CPU seconds. Successful production emissions alone used 16.935
CPU seconds. Even eliminating the entire client interval would leave
0.589 seconds to save elsewhere. Peak usage exceeded the budget by
48,335,258 bytes. Runner variation prevents attributing the difference
between runs to replay alone.

### Measure the compiler heap separately

A local ARM64 replay with 96 MiB and 1024 MiB managed heap limits matched
the SDK exit codes, error sets and reference digests across 241 cases each.
The smaller limit used 213,100 KiB maximum RSS and 91.68 compiler CPU
seconds versus 215,848 KiB and 92.55 CPU seconds. This single pair excludes
downstream checks, builds and tests. The hosted compiler had only 31
generation-zero collections, compared with over 330 locally, so the local
RSS difference cannot predict hosted peak memory.

With both compact builds and memory edits enabled, request 96 MiB for
the disposable compiler only when the caller supplied no heap override.
Record the runtime's available memory, maximum observed committed bytes
after collections and cumulative GC pause duration through the last client
response. Pauses overlap request time. These samples exclude native memory
and cannot replace the cgroup peak.

[Profiled run on 88e4f18](https://github.com/RuiCostafrg/rmut/actions/runs/50241119571)
matched all 396 reported outcomes and the prior raw Rmut records. The eight
selected edits matched both fresh controls, with three kills and five
survivors across 118 tests per edit. Neither tool reused an outcome.

| Process tree | Rmut | Stryker.NET | Ratio |
| --- | ---: | ---: | ---: |
| Elapsed seconds | 53.744 | 38.750 | 1.387 |
| CPU seconds | 84.628 | 55.264 | 1.531 |
| Peak bytes | 309,473,280 | 410,681,344 | 0.754 |

Only memory was within budget in this diagnostic pair. The highest
sample (307,638,272 bytes) occurred during the baseline build with
MSBuild and VBCSCompiler active. The classifier reported 72,896,512
bytes maximum observed GC commitment and 2.701 seconds of cumulative
GC pauses. Production emission including analyzer work took 25.286
seconds within 30.569 seconds of client requests. The client reported
21.270 seconds of JIT work, which can overlap other phases.

Two ARM64 trials setting DOTNET_TC_CallCountThreshold to 100 and 300
matched all 241 SDK cases. Compiler CPU time was 99.60 and 100.76
seconds versus 91.28 with the default setting. The trial retained the
default. Compiler checkpoints now separate the first response, multiples
of 32 and the final response, recording JIT work and GC pauses alongside
CPU cost per call. These intervals include background work.

### Avoid retransmitting identical reference images

The child still emits each edit independently. After a byte-for-byte
match against its last transmitted reference, it sends a repeat marker.
The parent keeps a private copy and rejects a repeat on an error, a disk
write or a missing prior image. The benchmark expects 183 repeats from
195 successes minus 11 materialized images and the first reference.
The parent still validates each reconstructed image against the baseline.

The separate ARM64 compiler replay matched all 241 SDK cases with 162
repeat responses. That replay sends all successful images over the pipe,
including changed references, and excludes the 19 compatibility probes.
Its count therefore differs from the installed workload.

[The installed bbfc034 pair](https://github.com/RuiCostafrg/rmut/actions/runs/50249388092)
omitted 2,342,400 raw bytes across 183 identical references. All 396
reported results matched Stryker. The eight changed-file edits matched
the fresh controls and raw outcomes matched the earlier incremental Rmut run.
This unprofiled pair took 33.30 versus 23.39 seconds elapsed, 57.04 versus
31.60 CPU seconds and 343,465,984 versus 458,010,624 bytes peak memory.
The ratios were 1.424, 1.805 and 0.750. Only peak memory met its target
in this pair.

The client accounted for 20.05 seconds across 269 requests, including
16.40 seconds for production emission with attached analyzers. Even
subtracting all client time leaves 13.25 seconds against an 11.69-second
budget. The baseline request alone took 5.99 seconds. The client used
36.73 CPU seconds, including 26.78 on successful production emissions.
The 12.45 seconds of cumulative JIT time overlap those costs.

### Audit isolated compilation across a message edit

[Hosted analyzer control](https://github.com/RuiCostafrg/rmut/actions/runs/50281804858)
matched edited-file and whole-project analyzer errors on 237 cases. Both
caught CA2252. The edited-file check missed the separate caller error,
so the installed runner retains project-wide analysis.

Use `classification_audit=true` with `memory_edits=true` and
`compact_build=true` for one diagnostic pair. Rust hashes each source
after folding ASCII case only in literal text of eligible interpolated
exception messages. The harness requires the changed source to differ
in content but retain that hash. It matches independent requests by path
and the entire edited source, including default-return repairs. A test
timeout after a successful build still supplies compilation evidence.

The audit requires all 233 unchanged-file requests to agree on compilation
success or the complete set of C# error IDs. It excludes eight changed-file
edits and counts 56 rejections. Summed request durations include snapshot
validation and downstream compilation. They estimate the work under review,
not guaranteed savings. No outcome, build or validation is skipped. Source
hashes alone cannot validate a compiler plan, dependencies or generators.

### Reject empty method bodies before full emission

Set `empty_body_rejection=true` with `memory_edits=true` for the
experimental incremental comparison. After running generators, the
disposable compiler checks whether exactly one method body became an
empty block with unchanged declarations. It asks Roslyn for diagnostics
over the entire method. Only CS0161, optionally accompanied by CS0177,
can stop emission. The repair still gets its own full compilation.
Strict probes, materialized outputs, changed declarations, directives
in the removed body and possible analyzer error promotion retain the
existing path. No successful result is inferred from local diagnostics.

An ARM64 replay matched all 241 SDK error sets, exit codes and successful
reference digests. It rejected 36 bodies early, including all nine
CS0161/CS0177 combinations. One local pass used 80.74 compiler CPU
seconds versus 92.18 with full emission and took 59.43 versus 62.58
seconds. These are isolated compiler numbers. The installed benchmark
must account for 224 full emissions or attempts and 36 early failures
across the 260 production requests, including the 19 strict probes.

A follow-up with the explicit per-request flag again matched all 241
cases and took the early path 36 times. It used 89.33 compiler CPU seconds
and 56.98 seconds elapsed. The variation warrants an installed comparison.

[Installed early rejection](https://github.com/RuiCostafrg/rmut/actions/runs/50332802957)
matched all 396 reported edits and all eight selected results (three killed,
five survived). It rejected 36 bodies in 149 ms total. The remaining 224
emission attempts took 15.05 seconds. Rmut used 35.35 vs 25.96 seconds,
60.68 vs 39.06 CPU seconds and 306,814,976 vs 390,397,952 bytes peak.
Only memory passed in this single pair. Keep the option experimental.

### Check the rest of the compilation inputs

[Initial audit](https://github.com/RuiCostafrg/rmut/actions/runs/50331461406)
matched all 396 reported edits with zero test outcome hits. The 233
unchanged-file requests (177 successful and 56 rejected) consumed 18.695
of 34.612 seconds. Even removing those requests entirely leaves 15.917
seconds against a 12.076-second target. Another 3.754 seconds went into 19
strict probes. The same groups passed ten times and failed nine times in
both runs. Group IDs alone cannot prove identical generated source.

The extended audit hashes probe source after normalizing the random block
selector, then compares every probe and its C# error IDs. It also recomputes
the seed fingerprint with just the changed C# file's original byte digest.
The current file mode, workspace, SDK, packages, manifest, restore graph,
environment and execution settings still participate. Both launches use
the same shell so the working directory is reflected consistently in PWD.
A reconstructed fingerprint grants no cache hits. Every compilation runs.

Audit results split time by successful and rejected edits and probes.
The pair's compiler budget projects the remaining elapsed time if all
unchanged-file edits cost zero, then if all unchanged probes were free
as well. Both estimates use disjoint request timers. Neither subtracts
nested client time again. Applying the initial audit's 3.754-second probe
timer leaves 12.163 seconds in the second scenario, still 0.087 seconds
above budget before paying any reuse validation cost.

### Discarded portable symbols

A local ARM64 replay disabled portable PDB generation for in-memory
classifications only. With early rejection enabled on both sides, all 241
SDK error sets, exit codes and successful reference hashes matched.
Allocations fell from 1,713,449,448 to 1,568,259,776 bytes, but compiler CPU
was 73.80 vs 73.57 seconds and process peak RSS rose from 213,244 to
215,900 KiB. Elapsed time was 53.30 vs 51.01 seconds in one pair. Retain
debug emission to preserve symbol-related diagnostics. This trial cannot
explain the remaining process-tree CPU gap.

[Extended audit](https://github.com/RuiCostafrg/rmut/actions/runs/50385647182)
reconstructed the full seed fingerprint and matched all 233 unchanged
requests and 19 strict probes, including their C# error IDs. All 396
reported results agreed. The installed pair used 30.480 vs 22.995 seconds,
52.390 vs 32.631 CPU seconds and 304,869,376 vs 379,027,456 peak bytes.
All three targets failed. Successful unchanged edits accounted for 13.473
seconds, including 2.220 seconds for 11 downstream checks. Rejections took
3.230 seconds. The 2.991-second probe phase excluded 2.2 ms of per-probe
audit overhead that the individual timers included. The next revision
stops individual timers before computing audit hashes.

### Trusted message-only trial

Use `trust_message_edits=true`, `memory_edits=true` and `compact_build=true`
for one incremental diagnostic pair. This assumes changing only ASCII case
in the eligible exception message cannot change compilation elsewhere.
A custom analyzer or generator can violate that assumption. Keep this
experiment disabled for general projects.

After verifying the seed fingerprint and Rust message shape, the host
can reuse isolated build successes keyed by path and entire mutated
source for unselected files. It still executes all 19 probes, 56
rejections, 11 downstream checks and eight selected classifications
and suites. It rechecks the changed workspace and seed dependencies
before returning, retrying without the cache on mismatch. The benchmark
requires 166 distinct hits, each independently compiled successfully in
both seed and fresh controls. The 94 remaining production compilations
and nine downstream replays must use the verified client. Reused
compilations never count as test results.

[Installed trusted-message pair](https://github.com/RuiCostafrg/rmut/actions/runs/50392881101)
verified all 166 compilation hits against the seed and fresh builds. No
test outcomes were reused. All 396 reported outcomes matched, including
three kills and five survivors on the changed file. Each selected edit
ran the complete 118-test suite. All three targets failed in this pair.

| Process tree | Rmut | Stryker.NET | Ratio |
| --- | ---: | ---: | ---: |
| Elapsed seconds | 25.504 | 24.038 | 1.061 |
| CPU seconds | 43.649 | 36.696 | 1.190 |
| Peak bytes | 307,843,072 | 381,952,000 | 0.806 |

The 103 remaining compiler requests took 9.847 seconds. The 65 rejected
requests consumed 8.583 compiler CPU seconds, exceeding the 7.875 seconds
for 29 successful production emits. The nine downstream requests used
2.600 CPU seconds. Removing all client time would still leave 3.637 seconds
above the elapsed budget. Baseline setup through cache validation took
7.653 seconds, including 5.493 seconds for the build and 1.381 for cache
validation. The final dependency recheck was part of process-tree elapsed
time but had no separate timer. Subsequent runs report it independently.

### Reuse source-local compiler diagnostics

The additional opt-in input `trust_rejections=true` requires the trusted
message trial and excludes early rejection. It assumes the same narrow
message change cannot affect diagnostics in other files. The cache keeps
the edited source's compiler messages and locations without temporary
workspace prefixes. Rust still decides which edits need default returns.
No selected edit, downstream check or strict probe can use these records.

The harness checks all 56 reused rejection keys against independent seed
and fresh compiler error sets, including the nine cases with both CS0161
and CS0177. The expected live compiler workload is 38 production requests
and nine downstream builds. This is diagnostic only and unsuitable for
projects whose analyzers or generators can react to the literal change.

### Strict probe trial

Add `trust_probes=true` to the trusted rejection experiment. A separate
key identifies each strict compilation by source path and complete
instrumented content, normalizing the per-run selector. A collision with
authored selector text or the normalization marker disables reuse.
This additionally assumes the random selector spelling cannot influence
analyzer or generator behavior. Keep the experiment opt-in.

The harness requires all 19 records to agree with the independent seed
and fresh builds, including ten successes and nine sets of C# errors.
The first live classification takes ownership of the validated baseline
snapshot when no probe needs a compiler. The installed run must still
perform eight selected classifications, 11 downstream-sensitive repairs
and nine downstream builds. Reused probes are excluded from live compiler
counts but their lookup time remains in the process-tree measurement.

### Installed trusted message experiments

Each row is one diagnostic pair on a separate runner. Ratios divide installed
Rmut by Stryker.NET 5.1.0. None qualifies for the release gate.

| Trial | Live compiler calls | Elapsed | CPU seconds | Peak memory |
| --- | ---: | ---: | ---: | ---: |
| [Success reuse and early rejection](https://github.com/RuiCostafrg/rmut/actions/runs/50554878698) | 103 | 0.969 | 1.074 | 0.804 |
| [Success and rejection reuse](https://github.com/RuiCostafrg/rmut/actions/runs/50556558550) | 47 | 0.811 | 0.980 | 0.779 |
| [Also reuse strict probes](https://github.com/RuiCostafrg/rmut/actions/runs/50556782752) | 28 | 0.807 | 0.883 | 0.824 |

All 396 reported identities and outcomes matched. All 396 raw Rmut outcomes
also matched the [earlier incremental run](https://github.com/RuiCostafrg/rmut/actions/runs/49774678175).
The eight selected edits each ran the complete 118-case xUnit suite in an
isolated process. Three were killed and five survived, matching fresh controls.
No test outcomes were reused.

The strict probe run took 25.343 seconds against 31.410, leaving 9.638
seconds to save. Baseline work consumed 10.497 seconds, including 7.751
building, 0.768 testing and 1.687 validating the cache. Fresh compiler
requests took 7.131 seconds, four two-worker batches took 3.867 seconds,
preparation took 2.009 seconds and the final input check took 1.240 seconds.
The 19 strict probe lookups together took 0.001 seconds.

### Overlap baseline tests and dependency validation

Add `overlap_audit=true` to the strict probe trial. The direct baseline
uses a private project copy while a separate cache instance validates the
snapshot. Both tasks finish before fallback. Only a matched inventory,
unchanged build evaluation and reconstructed fingerprint allow adoption.
The final dependency check still runs. Seed and fresh controls stay serial.
The pair's `concurrent_audit` records the combined interval and the remaining
post-test validation time. Both are nested within the baseline request.

### Private baseline task profile

For an incremental diagnostic run, `memory_profile=true` also requests
MSBuild's performance summary. The pair stores task counts and milliseconds
in `rmut.baseline_tasks`, sorted by elapsed time. Expect two Csc invocations
and one restore. Task durations are nested within the baseline build and
must not be added to the total. Keep profiling off for acceptance runs.

A Linux ARM64 SDK 10.0.404 local probe rebuilt SmartEnum.UnitTests four
times in the same directory with one MSBuild node, no restore and build
servers disabled. The two middle builds removed only the known Sonar
binary after checking its SHA-256 before CoreCompile in both projects.
The first and last builds kept every analyzer.

| Build order | Csc total (s) | MSBuild elapsed (s) | Warnings |
| --- | ---: | ---: | ---: |
| Full | 14.993 | 27.56 | 14 |
| Without Sonar | 8.356 | 19.50 | 0 |
| Without Sonar | 7.981 | 18.95 | 0 |
| Full | 15.498 | 23.60 | 14 |

All four builds produced byte-identical production and test DLLs and PDBs.
The warning difference rules out claiming equivalent diagnostics. The
installed baseline retains the analyzer. The local timing excludes restore
and uses a different compiler lifetime from the hosted benchmark.

The [installed overlap trial](https://github.com/RuiCostafrg/rmut/actions/runs/50582294618)
matched 396 reported outcomes and the previous raw incremental Rmut results.
All eight selected edits ran isolated suites with three kills and five
survivors. The combined interval took 1.449 seconds, followed by 0.024
seconds of validation. The final input check took 1.061 seconds.

Elapsed time was 18.623 vs 24.787 seconds (0.751), CPU was 31.910 vs
36.344 seconds (0.878), and peak memory was 306,515,968 vs 393,478,144
bytes (0.779). Only memory passed in this single diagnostic pair.
The elapsed gap was 6.230 seconds. The baseline build took 5.462 seconds
and the 11 downstream-sensitive repairs took 2.591 seconds including
nine test compilations and two previously verified reference matches.

### Reuse successful project builds for unchanged repairs

Add `trust_project_builds=true` to the strict probe experiment. This assumes
the change in message casing cannot influence downstream compilation or
generators. It is an opt-in diagnostic for the pinned edit. A separate cache
key requires a successful test project build of the exact repair in the
seed. A production-only success cannot qualify. Only compile-only requests
outside the selected file may use it. The benchmark requires 11 unique
hits matching independent seed and fresh project builds. It still requires
eight live production compilations and eight isolated xUnit executions.

### Profile the compiler lifetime

The [overlap profile](https://github.com/RuiCostafrg/rmut/actions/runs/50582743968)
matched all 396 reported results, the earlier raw incremental outcomes and
all eight selected fresh controls. This diagnostic pair used 20.404 vs
25.919 seconds, 32.106 vs 36.257 CPU seconds and 304,480,256 vs 381,145,088
peak bytes. Sampling was enabled, so exclude it from acceptance evidence.

The baseline build took 6.014 seconds. Its two Csc tasks accounted for
4.255 seconds, restore 0.440 and packing 0.131. The highest sample
(303,185,920 bytes) included MSBuild and VBCSCompiler together. The
subsequent local compiler had already spent 1.927 CPU seconds through
its first response, including 1.060 seconds of overlapping JIT work.

Add `warm_selected=true` and `memory_profile=true` to the project build
reuse trial. Keep the direct xUnit baseline and switched control but route
the eight selected classifications to the existing SDK server. Each
classification writes its edit into a restored workspace and compares
the emitted reference bytes with the original. Require eight client
responses, seven verified resets after the initial copy and the same
private server PID sampled during the build and client phases. The pipe
name alone cannot establish that the process survived. Process-tree
accounting includes the server throughout the test batches and shutdown.

### Separate selected compilation from test execution

Both diagnostic pairs matched all 396 reported outcomes and the previous
raw incremental Rmut results. The eight changed-file edits each compiled
independently and ran the complete 118-case xUnit suite with three kills
and five survivors. Each of the 11 reused project builds matched its
independent seed and fresh controls. Neither pair reused test outcomes.

| Single pair | Elapsed ratio | CPU seconds ratio | Peak memory ratio |
| --- | ---: | ---: | ---: |
| [Project reuse with local compiler](https://github.com/RuiCostafrg/rmut/actions/runs/50586131479) | 0.645 | 0.697 | 0.652 |
| [Warm SDK compiler with profiling](https://github.com/RuiCostafrg/rmut/actions/runs/50586584599) | 0.620 | 0.728 | 0.892 |

The first pair missed elapsed by 3.917 seconds. The second missed elapsed
by 2.202 seconds and memory by 40.64 MB. Different runners and profiling
prevent attributing the difference to the compiler alone. The warm server
(PID 37117) persisted through eight requests taking 0.872 seconds in total.
The highest memory sample included both the compiler and its client
alongside two xUnit hosts. The cgroup peak was 392,396,800 bytes.

Add `stage_selected=true` to the warm server profile to run all isolated
selected compilations first. Rust consumes each result by mutant ID in
original order, retaining failed builds and excluding them from test
execution. The CLI closes the client and shuts down the private server
before the first mutant batch. Later fallback requests can restart it.
The profile requires eight distinct mutant host PIDs and rejects sampled
compiler overlap. Check the cgroup peak separately.

The [staged profile](https://github.com/RuiCostafrg/rmut/actions/runs/50589967543)
matched all 396 reported outcomes and the prior raw incremental results.
The eight selected edits matched both fresh controls, with three kills and
five survivors. The same compiler PID handled the build and classification.
All eight xUnit host PIDs were sampled after compiler shutdown without any
observed compiler overlap. The largest sample was during classification.

Elapsed was 10.842 vs 19.818 seconds (0.547), CPU was 17.018 vs 25.478
seconds (0.668) and peak memory was 321,630,208 vs 439,545,856 bytes
(0.732). Elapsed missed by 0.933 seconds. This single profiled comparison
is diagnostic only. The baseline build took 4.533 seconds, concurrent
testing and input validation took 1.001 seconds, and the final input
validation took 0.698 seconds.

### Verify dependency trees in parallel

Add `parallel_digests=true` to the staged comparison with
`overlap_audit=true`. Keep the initial seed fingerprint serial. For both
the reconstructed fingerprint and the final recheck, process at most two
independent dependency trees concurrently. Buffer the 32-byte field digests
and feed them to SHA-256 in the original sorted order. Read every file on
both passes. Missing or changed dependencies still invalidate reuse.
The harness checks for exactly two passes and records final validation time
in `rmut.parallel_digests`. No test outcomes may be reused.

[Serial verification](https://github.com/RuiCostafrg/rmut/actions/runs/50608677529)
and [parallel verification](https://github.com/RuiCostafrg/rmut/actions/runs/50608901889)
each matched all 396 reported edits, with three kills and five survivors
among the eight selected edits. Neither reused test outcomes. These were
individual unprofiled comparisons on different runners.

| Verification | Elapsed ratio | CPU ratio | Peak memory ratio | Seconds over elapsed budget |
| --- | ---: | ---: | ---: | ---: |
| Serial | 0.582 | 0.683 | 0.852 | 2.138 |
| Parallel | 0.598 | 0.672 | 0.785 | 2.391 |

Both missed elapsed, and serial also missed memory. The parallel run spent
5.673 of 14.563 seconds on its baseline build and 0.762 on final verification.
Even eliminating the final check would leave a substantial elapsed gap.

For repeated staged comparisons set `measure_incremental=true` and leave
profiling off. The aggregate checks one warmup and five alternating measured
pairs for stable inputs, configuration, raw Rmut outcomes and reported parity.
The summary ranks top-level requests by median seconds and records the
elapsed savings needed per measured pair. Nested phases such as the build
are already included in their parent request.

### Private baseline warning experiment

Use `trim_baseline_warnings=true` alone for a standalone staged comparison.
This is a diagnostic trial. It intentionally changes warning output and is
excluded from repeated acceptance runs. Seed and fresh controls run with
the original analyzers. The private edited baseline can omit only the
pinned SonarAnalyzer.CSharp binary. Before testing, recover both original
compiler plans and check the analyzer binaries, compiler flags and analyzer
configs. Missing evidence or an unsupported plan forces a clean retry.
The switched executable still uses the original production analyzer list.

On local ARM64 the ordinary build emitted 14 Sonar warnings. The trial
removed those warnings and produced byte-identical production and test DLLs
and PDBs. Promoting S3993 to an error in the captured test plan correctly
invalidated the trial. A separate four-build ABBA experiment delaying JIT
optimization retained all warnings but did not consistently improve elapsed
time, so the trial retains the existing JIT settings.

[Staged comparison with all baseline and switched analyzers](https://github.com/RuiCostafrg/rmut/actions/runs/50613766764)
on `4075496` passed parity on all 396 edits for the warmup and five
measured pairs. No test outcomes were reused. The combined job failed its
performance gate.

| Metric | Ratio of medians | Measured pair range | Verdict |
| --- | ---: | ---: | --- |
| Elapsed | 0.595 | 0.531–0.603 | Fail |
| CPU seconds | 0.677 | 0.617–0.692 | Pass |
| Peak memory | 0.844 | 0.697–0.857 | Inconclusive |

Three pairs missed memory by up to 21.67 MB. Elapsed needs savings of
0.722–2.517 seconds. The median baseline request cost 7.292 seconds,
including 5.528 seconds of build time. Test batches took 2.245 seconds,
independent classifications 1.734 and switched preparation 1.721.

[Private baseline trial](https://github.com/RuiCostafrg/rmut/actions/runs/50614895835)
on `5a0f709` matched all reported edits and the prior raw Rmut outcomes.
The eight selected edits yielded three kills and five survivors. This
single pair measured 0.560 elapsed, 0.638 CPU and 0.755 peak memory.
The build took 2.932 seconds but switched compilation took 1.467 seconds.
Elapsed missed by 1.188 seconds. Different runners prevent attributing
the difference to one optimization.

Add `trim_switched_warnings=true` to that diagnostic run to repeat
the binary and compiler configuration checks immediately before switched
compilation. The verifier rejects either missing or mixed plan markers.
Seed and fresh controls retain the original analyzers.

[Both warning checks](https://github.com/RuiCostafrg/rmut/actions/runs/50618810638)
on `ec95dbc` matched all 396 reported edits and the prior raw outcomes.
The eight selected edits had three kills and five survivors. Switched
compilation took 0.252 seconds. The single pair measured 8.191 vs 18.620
elapsed seconds, 13.246 vs 24.692 CPU seconds and 275,161,088 vs
422,756,352 peak bytes. All three ratios were below their thresholds.

With both warning flags set, `measure_incremental=true` now repeats the
diagnostic across six jobs. The aggregate labels this configuration
`diagnostic_warning_trial` and checks that only the measured edited route
reported both omissions. Keep this evidence separate from standard builds.

[Repeated warning diagnostic](https://github.com/RuiCostafrg/rmut/actions/runs/50623050475)
on `8fdd30a` matched all 396 reported edits and stable raw Rmut outcomes
across one warmup and five measured pairs. The local aggregate reproduced
the hosted verdict. CPU and memory passed in every pair. Elapsed was
inconclusive. Three pairs needed to save 1.261, 0.206 and 0.005 seconds.

| Metric | Ratio of medians | Measured pair range |
| --- | ---: | ---: |
| Elapsed | 0.5002 | 0.425–0.541 |
| CPU seconds | 0.541 | 0.521–0.584 |
| Peak memory | 0.685 | 0.594–0.725 |

The worst pair spent 7.482 seconds in baseline setup, build and testing,
3.163 in four xUnit batches, 2.804 in eight independent classifications,
1.540 in switched preparation and 0.931 in final cache validation.

The next trial writes xUnit results directly with Utf8JsonWriter in each
fresh process and splits dependency roots into immediate children for
two-worker verification. All files are still hashed in both passes and
the parent consumes the digests in serial traversal order. On local ARM64
all 14 launches returned the same 118 passing tests. The direct writer
was faster in four of six post-warmup comparisons.

[Balanced dependency checks and streamed reports](https://github.com/RuiCostafrg/rmut/actions/runs/50629127333)
on `c891afb` retained all 396 reported outcomes and stable raw Rmut
results. The diagnostic used both warning filters. The ratio of medians
was 0.4581 elapsed, 0.5282 CPU seconds and 0.6861 peak memory. CPU and
memory passed in all five pairs. Elapsed ranged from 0.4240 to 0.5112.
Pair 3 needed to save 361 ms, so the elapsed verdict remains inconclusive.

### Share the SDK client across staged compilation

Set `share_switched_client=true` with the staged SDK route. Send the
switched compiler plan through the client used for the subsequent eight
independent classifications. Retain the reference, symbol, output and
control checks. The measured edited run must report exactly nine responses
from one client before shutdown. Seed and fresh controls must report none.
The client experiment is independent of the two warning filters.

[Shared SDK client with both warning filters](https://github.com/RuiCostafrg/rmut/actions/runs/50638735107)
on `7031cd3` passed the diagnostic thresholds across one warmup and five
measured pairs. Pair 5 was retried after an upstream checkout failed before
measurement. Re-aggregating the downloaded pair artifacts reproduced the
hosted summary exactly.

| Process-tree metric | Rmut median | Stryker median | Ratio of medians | Measured ratio range |
| --- | ---: | ---: | ---: | ---: |
| Elapsed seconds | 14.064 | 30.324 | 0.464 | 0.433–0.490 |
| CPU seconds | 24.048 | 46.902 | 0.513 | 0.513–0.541 |
| Peak bytes | 276,303,872 | 382,070,784 | 0.723 | 0.576–0.730 |

Each edited run matched all 396 reported identities and outcomes. Eight
selected edits independently compiled and ran the 118-case xUnit suite
(three kills, five survivors). The raw incremental report also contains 56
build failures and 332 edits marked not run. Each pair logged nine responses
from a single SDK client and zero reused test outcomes. The full fresh
controls still contain one test-host crash and one timeout. This result
does not establish clean performance or general equivalence.

The [single pair retaining baseline and switched analyzers](https://github.com/RuiCostafrg/rmut/actions/runs/50638765405)
matched the raw and reported incremental outcomes of all six diagnostic
pairs. Its ratios were 0.636 elapsed, 0.686 CPU and 0.856 peak memory.
The baseline build alone took 8.987 seconds. The diagnostic filters remove
14 warnings in the local baseline, so keep the two configurations separate.

## Standard analyzer control

[Six pairs with both warning filters disabled](https://github.com/RuiCostafrg/rmut/actions/runs/50671240391)
matched the earlier diagnostic trial by identity for all 396 raw and reported
Rmut outcomes in each seed, edited and fresh run. The package hashes differed.
After warmup, the ratios of medians against Stryker were 0.556 elapsed
(0.521–0.571 across pairs), 0.672 CPU (0.616–0.672) and 0.807 peak memory
(0.715–0.816). Elapsed failed every pair, CPU passed and memory was
inconclusive. The worst pair needed to save 2.416 seconds.

Repeated filtered trials now run a second Rmut checkout with the same
installed package after each timed pair. It uses its own seed because the
environment participates in cache validation. Aggregation requires matching
raw and reported outcomes at all three stages. The filtered-to-standard
ratios exclude warmup and are diagnostic only. The standard control always
runs last and may benefit from warm filesystem caches. Only the original
matched pair contributes to the Stryker performance verdict.

Reprocessing the six standard-control artifacts with the phase breakdown
puts the baseline build first at 4.431 seconds median and 40.3% median
share of elapsed time. The batch of mutant tests took 1.793 seconds median.
The breakdown replaces parent timers only when their disjoint children
are available and fit within rounding tolerance. The concurrent audit
stays inside baseline testing. A phase large enough to cover the gap is
an optimization candidate, not an estimate of achievable savings.

## Same-package control on 8dee76b

[Run 50702992846](https://github.com/RuiCostafrg/rmut/actions/runs/50702992846)
passed after one warmup. Across five measured pairs, the filtered trial
used 0.429 elapsed (0.429–0.496), 0.490 CPU (0.490–0.555) and 0.688 peak
memory (0.577–0.745) relative to Stryker, using ratios of medians. The
baseline build still led at 3.160 seconds median. The filtered trial took
72.5–87.7% of the elapsed time of its same-package standard control.

Both Rmut configurations agreed on raw and reported outcomes for all 396
edits in all three stages of every pair. Stryker matched the reported
outcomes. The edited run executed eight mutants (three killed and five
survived), with 56 raw build failures and 332 not run. Seed and fresh
raw reports each included one runner error and one timeout. This verifies
the opt-in incremental experiment only. It does not establish a clean
whole-project pass or preservation of analyzer warnings.
