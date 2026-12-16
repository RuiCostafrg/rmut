# Compare Rmut with Stryker.NET 5.1.0

Use Python 3.11+, Git, tar and the same .NET SDK and runtimes for both installed tools. The conformance projects target .NET 10. The harness uses Linux for both modes and needs a writable, delegated cgroup v2 subtree with CPU and memory accounting for measurement.

## Install and compare

From the repository root, use a new tool and output directory outside Git checkouts for each build.

```sh
run_root=$(mktemp -d)
dotnet tool install dotnet-stryker --version 5.1.0 --tool-path "$run_root/stryker"
dotnet pack src/Rmut.Cli -c Release -p:PackageVersion=0.0.1-benchmark -o "$run_root/feed"
dotnet tool install Rmut --version 0.0.1-benchmark --add-source "$run_root/feed" \
  --tool-path "$run_root/rmut"

python3 -B benchmarks/run.py compare shared-operators \
  --stryker "$run_root/stryker/dotnet-stryker" --rmut "$run_root/rmut/rmut" \
  --output "$run_root/comparison"
```

`compare` runs both tools once and emits a differential result without collecting timings. The harness normalizes edits using a relative source path, UTF-16 offset, original text, and replacement text. This distinguishes multiple edits on one line and lets a token edit match a reference report that replaces its containing expression. Status reasons are retained for inspection. The gate checks the reported status, including exclusions, for each matching edit. Some Stryker replacements discard inline trivia, and C# line directives can change Stryker report coordinates. Such edits may appear as mismatches and require inspection. It fails on missing or ambiguous identities, incomplete execution, and differing status sets.

| Workload | Scope |
| --- | --- |
| `switched-operators` | Five independent arithmetic and equality edits supported by the Rust switched runner. One xUnit test kills four mutants and leaves one survivor. |
| `switched-assembly` | Same fixture with Rmut opting into direct VSTest DLL execution. |
| `shared-operators` | Equivalent arithmetic, equality and logical mutants. Two edits share a line. The tests kill four mutants and leave one survivor with coverage analysis off. |
| `relational-gap` | Stryker has a second replacement for the same comparison expression. |
| `no-coverage-gap` | Stryker per-test coverage distinguishes an uncovered mutation from a survivor. |
| `operator-exclusion-gap` | A configured Stryker mutator exclusion changes the outcome for the logical edit. |
| `smart-enum` | Small real library and its unit tests. The pinned upstream project is multi-targeted. |
| `fluent-validation` | Larger real library and its unit tests. The pinned test project targets multiple runtimes. |

For a real project, clone the repository listed in [workloads.json](workloads.json), fetch the exact revision, and pass the checkout with `--checkout`. The harness extracts that revision with `git archive`. The checkout may contain unrelated local edits. The gap and real-project workloads are limited to compare mode. The current compatibility gaps are listed in the [feature inventory](STRYKER-5.1.0.md).

## Measure the switched runner

Run the [Paired mutation benchmark](../.github/workflows/paired-benchmark.yml) workflow
on the candidate branch through GitHub Actions. It installs the Release Rmut
package built from that revision and Stryker.NET 5.1.0, uses an isolated .NET
10.0.404 SDK, and delegates cgroup v2 accounting on an Ubuntu x64 runner. Download
the `paired-benchmark` artifact from the run for the raw evidence, including when
a gate fails. Select `switched-assembly` to measure the opt-in DLL path. The
optional `profile` input collects a separate Rmut trace after measurement with
process and file-copy syscalls, MSBuild performance summaries, and TRX timings.

Use a quiet Linux host with a delegated cgroup v2 parent whose child groups expose `cpu.stat`, `memory.peak` and `cgroup.kill`. Use a fixed CPU affinity, a stable SDK and package source, and the same environment and worker budget for both tools. Record any changes to the host, repository or tool settings with the results. Use separate output directories for clean and incremental scenarios.

```sh
python3 -B benchmarks/run.py measure switched-operators \
  --stryker "$run_root/stryker/dotnet-stryker" --rmut "$run_root/rmut/rmut" \
  --cgroup "$delegated_cgroup" --pairs 5 --warmups 1 \
  --output "$run_root/clean"
```

Each trial starts with a fresh source copy and uses the same shared NuGet package cache. Both tools build in Debug with the configured workload and the installed binaries themselves come from release packages. The switched workload uses one Stryker worker and the serial Rust-backed Rmut runner. Both require a passing baseline and run the full fixture suite for each eligible mutant. For both comparison and measurement, the switched workloads require every Rmut mutant to use switched execution. Tool-owned restore, build and test work runs inside the timed process tree. Fixture extraction, report comparison, warmups and incremental seeding are outside the aggregate. Pair order alternates across warmups and measured trials.

The child cgroup measures peak charged memory, including charged file cache and short-lived descendants, and total user plus system CPU seconds. Average CPU percentage is CPU seconds divided by elapsed seconds times 100 and can exceed 100% on a multicore host. Peak cgroup memory depends on kernel page-cache accounting. Compare runs on the same host with consistent cache preparation.

`summary.json` reports each metric's median and range, both ratio of medians and median paired ratio, and the gate verdict. The elapsed-time gate is 0.50× of Stryker. The memory and CPU gates are 0.80×. Observations crossing a gate are inconclusive. A run with any correctness mismatch or process failure emits no performance summary. Exit 0 means the requested gate passed, 1 means a comparison or performance gate failed or was inconclusive, and 2 means setup failed.

Incremental comparison uses `--scenario incremental` with a workload manifest that supplies both `stryker_seed_config` / `stryker_config` and `rmut_seed_args` / `rmut_args`. The seed and measured stages reuse the same source and output root per tool. Rmut arguments may reference `{workspace}` and `{run_dir}`. An optional `incremental_patch` relative to the workload manifest is applied after both tools have independently seeded from identical source. The seed Git commit is on branch `benchmark-base`. The harness compares each tool's incremental outcomes with its own fresh outcomes and checks
Rmut's cache hits. To exercise the shared fixture, use `compare incremental-operators --scenario
incremental` with the usual installed tool paths and a separate output directory. Run it with no
patch for unchanged inputs, then repeat with `--incremental-patch
benchmarks/incremental/test-only.patch` and `--incremental-patch
benchmarks/incremental/production.patch`. These runs validate correctness. The clean timing
workflow uses its existing workloads and output directories.

Keep `environment.json`, `summary.json`, and every `pair.json`, tool log and report for audit. The [baseline log](BASELINE.md) records current evidence.

This fixture uses Stryker.NET 5.1.0's Disk baseline. The harness records baseline loading
and counts report entries marked `Result based on previous run`. In this version the
baseline writer keys files by full path and the filter looks up relative paths, so a
loaded baseline can produce zero reused outcomes. Its Git diff ignores generated
`bin`, `obj`, and `TestResults` files so build output does not trigger reruns in the
unchanged case. The comparison records ignored mutants as differences from fresh
results. In the test-only fixture, Stryker's filter ignored every mutant while fresh
execution killed the newly asserted mutant. Rmut invalidated all outcomes and reported
the new kill.
[Report writer](https://github.com/stryker-mutator/stryker-net/blob/7052fa6c646a6bdfb143608e695d11542e2be815/src/Stryker.Core/Stryker.Core/Reporters/Json/JsonReport.cs#L60-L69)
[Baseline filter](https://github.com/stryker-mutator/stryker-net/blob/7052fa6c646a6bdfb143608e695d11542e2be815/src/Stryker.Core/Stryker.Core/MutantFilters/BaselineMutantFilter.cs#L69-L108)

Use the paired benchmark workflow's `incremental-operators` workload for production-edit
measurement. Every pair has independent seeds and untimed fresh controls. Both timed runs
must execute all five mutants, with no cache hits or ignored outcomes, and match both fresh
reports. The clean benchmark thresholds remain visible as reference values in the incremental
summary. They govern the clean performance gate. This small production edit measures the cost
of a full mutant rerun after invalidation. The unchanged and test-only scenarios are correctness
checks because Stryker skips mutants in those scenarios.

### Hosted production-edit result

On Ubuntu 24.04 x64 with .NET SDK 10.0.404 and two pinned logical CPUs, five
measured pairs followed one warmup. Each tool completed the same five mutants
in each pair. All identities and outcomes matched fresh controls. Both tools
reported zero reuse, and the aggregate excludes seeds and fresh controls.
[Hosted run and artifacts](https://github.com/RuiCostafrg/rmut/actions/runs/46134791637)

| Metric | Stryker.NET median (range) | Rmut median (range) | Rmut / Stryker median |
| --- | ---: | ---: | ---: |
| Elapsed | 19.17 s (18.97–19.38) | 44.50 s (44.29–45.37) | 2.32× |
| CPU | 24.91 s (24.75–25.15) | 60.65 s (60.41–61.81) | 2.44× |
| Peak cgroup memory | 227.0 MiB (226.8–227.3) | 208.2 MiB (205.2–209.5) | 0.92× |

Rmut's fresh evaluator builds and tests each mutant in a private workspace.
Stryker instruments mutants into a shared build. The run measures these
configurations end to end. It did not profile their individual phases, so the
share of the gap attributable to builds, tests, and cache validation is unknown.
The unchanged and test-only scenarios contributed no timing samples.


The hosted production-edit run collected valid evidence and missed all three
performance targets. Its Rmut configuration used fresh per-mutant builds. The
`incremental-switched-assembly` workload repeats the same production edit with
one instrumented Rmut build and direct VSTest assembly execution. Every timed
Rmut mutant must run through that route. The control still builds each mutant
separately, and the unchanged and test-only scenarios remain correctness checks.

### Hosted switched production-edit result

The switched candidate completed one warmup and five measured pairs on an
Ubuntu 24.04 x64 runner with two pinned logical CPUs. In every pair Rmut ran
all five mutants through the switched assembly. Neither tool reused outcomes,
and both matched fresh outcomes and identities. The three switched conformance
scenarios passed separately.
[Benchmark artifacts](https://github.com/RuiCostafrg/rmut/actions/runs/46150622217)
[Conformance checks](https://github.com/RuiCostafrg/rmut/actions/runs/46150626237)

| Metric | Stryker.NET median (range) | Rmut median (range) | Median paired ratio | Reference target |
| --- | ---: | ---: | ---: | ---: |
| Elapsed | 11.80 s (11.66–12.66) | 14.40 s (13.60–16.05) | 1.24× | 0.50× |
| CPU | 13.40 s (13.16–13.53) | 16.07 s (15.88–16.33) | 1.20× | 0.80× |
| Peak cgroup memory | 236.7 MiB (235.8–237.1) | 244.0 MiB (242.7–245.2) | 1.03× | 0.80× |

The green workflow confirms valid evidence collection. All three reference
targets were missed. The fresh-run benchmark above used an AMD EPYC host and
this run used an Intel Xeon host, so the elapsed times across the two runs
do not establish a speedup from switching. The switched run did not profile
individual phases. Unchanged and test-only inputs contributed no timing samples.

### Production-edit discovery profile

The hosted workflow ran an untraced paired benchmark and a separate process
diagnostic on an AMD EPYC 7763 runner. The parent and candidate diagnostics
seeded independently and applied the same patch. All four diagnostic runs
reported the same five mutant IDs and outcomes as the fresh rebuild control.
[Hosted run and artifacts](https://github.com/RuiCostafrg/rmut/actions/runs/46176701594)

| Rmut path | Build calls / seconds | Test calls / seconds | MSBuild query calls / seconds |
| --- | ---: | ---: | ---: |
| Fresh rebuilds | 6 / 33.06 | 6 / 8.37 | 1 / 0.47 |
| Clean switched | 2 / 10.93 | 7 / 7.34 | 1 / 0.46 |
| Parent incremental | 2 / 10.95 | 7 / 7.36 | 3 / 1.43 |
| Combined-query incremental | 2 / 11.02 | 7 / 7.43 | 2 / 0.93 |

The diagnostic confirms one fewer MSBuild process. The two SDK builds were
the largest remaining cost, followed by the seven test invocations. The
single diagnostic per path establishes which calls ran. A repeated parent
versus candidate timing comparison would be needed to isolate an end-to-end
speedup.

All five untraced pairs matched fresh outcomes, ran all five mutants per
tool and recorded zero reused outcomes. The median paired Rmut-to-Stryker
ratios were 1.11× elapsed (1.09–1.12), 1.12× CPU (1.10–1.13), and 0.90× peak
memory (0.89–0.91). All three reference targets were missed.

The private compiler experiment on the clean switched branch shared one
compiler process across builds but still had memory variability. Its worker
count and cache policy differ from this production-edit workload. It is
separate evidence, so this result assigns it no incremental performance
effect. The production fixture has one test method and one mutated source
file. Every mutant ran after the edit, so this fixture offers no demonstrated
safe subset for affected-test invalidation.
[Private compiler experiment](https://github.com/RuiCostafrg/rmut/actions/runs/46102735349)

The `incremental-switched-replay` experiment applies the same production patch with
guarded compiler replay at the baseline build path. Each invocation captures its
own compiler plan. The paired timer includes baseline capture, replay, validation,
and all mutant tests. Seeds and independent fresh controls are excluded for both
tools. The diagnostic archives child-process logs separately for each seed and
production-edit invocation.

### Hosted replay before captured discovery

The production-edit run at `e2ec63f` completed five equal-work pairs and one
warmup. Median paired ratios were 0.742× elapsed (0.733–0.800, fail), 1.024×
peak memory (1.012–1.025, fail), and 0.687× CPU (0.683–0.831, inconclusive).
Each candidate used compiler replay and matched fresh results. Traced totals
for the candidate seed and production-edit invocation respectively were
3.19 s and 3.19 s for the baseline SDK build, 7.13 s and 6.45 s for tests,
and 0.84 s and 0.77 s for the two MSBuild queries. The diagnostic recorded
process timings but did not sample memory by process. Cgroup peak memory
does not identify which processes overlapped at the peak.
[Hosted benchmark and phase logs](https://github.com/RuiCostafrg/rmut/actions/runs/46238862259)

The captured-discovery follow-up benchmarks against this replay revision.
It retains the same restore policy and checks that the captured production
target and source list were used during both seed and measured invocation.

### Hosted replay with captured discovery

At `a03527f`, all five measured pairs and the warmup matched independent
fresh runs. Every Rmut seed and measured invocation used captured discovery
and replay. Every measured mutant ran and neither tool reused an outcome.

On the same diagnostic runner, the parent made two MSBuild queries in each
stage and the candidate made one. Query time summed to 0.69 s in the parent
seed and 0.61 s after the edit, compared with 0.35 s and 0.33 s respectively
in the candidate. The captured target path still goes through cache
attribution. These one-off traces demonstrate the removed query.

The candidate's median paired ratios were 0.800× elapsed (0.781–0.968, fail),
0.920× memory (0.913–0.973, fail) and 0.705× CPU (0.685–0.714, pass).
The earlier replay run used a different hosted VM. The paired ratios measure
each candidate against its own Stryker control. They do not isolate the
end-to-end effect of captured discovery. This run kept restore policy fixed.
[Hosted benchmark and diagnostic artifacts](https://github.com/RuiCostafrg/rmut/actions/runs/46263773953)

### Separate restore experiment

The `incremental-switched-separate-restore` workload changes only Rmut's
baseline restore policy relative to `90562f3`. It runs restore in a separate
SDK process and builds the same private baseline with `--no-restore`. The
paired timer includes both processes and every later phase. Both tools
independently seed outside the timer and run all five mutants serially.
Every seed and measured Rmut sample must confirm separate restore, captured
discovery, and compiler replay. Independent fresh outcomes gate the paired
results. The primary target is peak cgroup memory at or below 0.80× Stryker.
The separate diagnostic records the added restore process and the build and
test phases in both seed and measured invocations.

The hosted separate-restore run at `41cb57c` completed five equivalent pairs
and one excluded warmup. Every Rmut seed and measured invocation used the
separate restore, captured discovery, and replay. Both tools ran all five
mutants, reused zero outcomes, and matched fresh results. Median paired
Rmut-to-Stryker ratios were 0.755× elapsed (0.746–0.767, fail), 0.927× peak
memory (0.925–0.992, fail), and 0.718× CPU (0.702–0.721, pass).
[Hosted benchmark and profiles](https://github.com/RuiCostafrg/rmut/actions/runs/46291993426)

The same hosted diagnostic recorded one trace per configuration. Separate
restore plus compilation took 3.28 s in the seed and 3.40 s after the edit.
Integrated restore plus compilation took 2.98 s and 3.01 s respectively.
Testing was the largest measured phase in the candidate trace, at about
6.15 s in each stage. The traces identify where time was spent in those
samples. Estimating a repeatable restore overhead or isolating a memory
effect would require repeated same-host comparisons against integrated restore. The separate-restore candidate missed the memory
target on every measured pair.

### Compiler residency experiment

A separate cgroup diagnostic captured the production-edit stage for both
installed tools. The highest sampled Rmut charge occurred during the
original baseline test. It was 226.2 MiB, with the idle private compiler
at 118.3 MiB PSS alongside the project-based test launcher (68.3 MiB PSS),
VSTest console (35.6 MiB), and testhost (40.0 MiB). The highest sampled
Stryker charge was 228.0 MiB during test execution. Its main process
(163.5 MiB PSS), VSTest console (49.8 MiB), and testhost (53.8 MiB)
overlapped. PSS identifies resident processes. Its sum differs from cgroup
charge. The diagnostic produced zero timed pairs.
[Initial memory diagnostic](https://github.com/RuiCostafrg/rmut/actions/runs/46307682151)

The candidate stops the private compiler before running the original
baseline test and replays the validated compiler arguments in a standalone
process afterward. A same-host control keeps the compiler resident.
Both workloads independently seed and apply the same production edit.
Each executes all mutants with a single worker and checks fresh outcomes.
Each workload has five unprofiled pairs, followed by separate memory
diagnostics. The objective is to remove compiler and baseline-test overlap
and reduce peak cgroup memory while retaining fresh outcome parity.

The first same-host run collected all five measured pairs and the warmup
for each configuration before the diagnostic step was canceled. The retained
server's median paired ratios were 0.746× elapsed, 0.925× memory, and 0.689×
CPU. Standalone replay measured 0.813× elapsed, 0.805× memory, and 0.752× CPU.
All outcomes matched fresh. Standalone replay lowered the measured memory
range at the cost of more elapsed and CPU time. Its memory ratios crossed
the 0.80× target (0.773–0.845). The candidate's post-benchmark memory trace
was incomplete. This trade-off leaves the shared compiler as the default.
[Completed timing blocks and partial diagnostic](https://github.com/RuiCostafrg/rmut/actions/runs/46319764352)

The `incremental-switched-replay-before-test` candidate keeps the same compiler
server for the baseline build and instrumented replay. It restores the untouched
baseline to its original build path, stops the server, and runs the original
tests before selecting any mutant or returning reused outcomes. The unchanged
case validates the baseline and reuses the complete outcome set without replay.
The installed, serial production-edit comparison and retained-server control
are pending.

The hosted run at `6956bfd` completed five equivalent timed pairs and one
warmup per configuration on the same runner. All timed runs agreed with the
fresh controls and executed every mutant with zero outcome reuse. The job
then reached its time limit during the staged candidate's memory diagnostic.
The installed timing artifacts are complete, while the staged candidate's
production-edit memory trace is absent from this run.
[Hosted timing and partial diagnostic](https://github.com/RuiCostafrg/rmut/actions/runs/46350775500)

| Replay scheduling | Median paired elapsed ratio (range) | Median paired peak-memory ratio (range) | Median paired CPU ratio (range) |
| --- | ---: | ---: | ---: |
| Retain compiler during baseline test | 0.740× (0.739–0.743) | 0.925× (0.921–0.982) | 0.686× (0.683–0.687) |
| Replay before baseline test | 0.745× (0.742–0.749) | 0.772× (0.770–0.828) | 0.690× (0.688–0.692) |

Staged replay lowered median Rmut peak cgroup charge from 209.8 MiB to
175.0 MiB in this same-run comparison. The memory ratios still straddled
the 0.80× target. The elapsed target was missed and the CPU target passed.
The observed memory reduction does not by itself identify which processes
were resident at the new peak.

### Matched switched workers

The clean captured-discovery workload uses two workers on each tool, launches
the SDK VSTest console directly, and overlaps its unselected control with the
first isolated mutant. The production-edit baseline at `7d08c52` has one
worker per tool, invokes switched tests through `dotnet test <assembly>`, and
runs the control before any mutant. The latter's completed memory trace
observed seven distinct Rmut testhosts with one resident at a time. Observed
launcher spans were 1.65, 0.58, 0.58, 0.58, 0.58, 1.37, and 0.59 seconds.
These are sampled process spans from one diagnostic.
[Clean winning run](https://github.com/RuiCostafrg/rmut/actions/runs/46238821590)
[Serial production-edit run](https://github.com/RuiCostafrg/rmut/actions/runs/46384845835)

The two-worker trial keeps the production-edit launcher and control ordering.
It changes the worker budget on both tools and requires two concurrent Rmut
batches in every five-mutant execution. Each mutant retains a separate
workspace and test process. Seeds and fresh controls are outside the timing
aggregate, and the equivalent one-worker workload runs separately on the same
VM. The harness records cache validation and publication time for each stage.
The separate memory traces show whether testhosts actually overlap and whether
concurrent execution shifts the memory peak.

The hosted run completed five measured pairs and one warmup per worker
configuration on the same VM. Every measured mutant ran and matched
independent fresh outcomes. The sampled testhost overlap was two for both
tools in the two-worker run and one in the serial control.
[Hosted benchmark and memory traces](https://github.com/RuiCostafrg/rmut/actions/runs/46432104555)

| Workers per tool | Median paired elapsed ratio (range) | Median paired memory ratio (range) | Median paired CPU ratio (range) |
| --- | ---: | ---: | ---: |
| 1 | 0.787× (0.757–0.799, fail) | 0.781× (0.774–0.844, inconclusive) | 0.725× (0.707–0.803, inconclusive) |
| 2 | 0.707× (0.693–0.734, fail) | 0.649× (0.643–0.685, pass) | 0.717× (0.707–0.724, pass) |

Rmut's median elapsed time was 14.57 s with one worker and 13.76 s with
two. Rmut's median absolute peak cgroup charge increased from 177.5 MiB
to 183.6 MiB. The lower relative memory ratio reflects a larger increase
on the Stryker side. The two-worker Rmut diagnostic reached its sampled
peak during build or compiler replay. The corresponding Stryker peak
included two VSTest console processes and two testhosts.

Median Rmut cache validation and save times were 1.51 s and 0.88 s in
the two-worker measured runs, compared with 1.51 s and 0.87 s in the
serial measured runs. These phases are outside the switched test batches
and remain on the serial path. The timing blocks ran sequentially rather
than interleaving worker configurations, so the results compare observed
configurations on this VM.

### Captured cache attribution

Across the five measured two-worker runs above, median cache validation
and save times were 1.51 s and 0.88 s. The captured-attribution trial records
the test-project query and the initial fingerprint separately. It captures
the evaluated SDK path, restore graph path, and test assembly path during
the guarded baseline build. The harness requires that capture in each seed
and production-edit invocation. The usual SDK query is the fallback when
capture cannot be attributed.

Initial and final full-content checks still cover the same dependencies.
A run that already revalidated a reused outcome shares that final fingerprint
check with the immediately following save step. Atomic publication and the
payload checksum are unchanged. The two-worker candidate and control use
the same launcher, seeds, production patch, and independently rebuilt
fresh controls. The hosted comparison is pending.

### Guarded direct original baseline on a production edit

The `incremental-switched-direct-baseline` workload uses the same
production patch, worker budgets, captured discovery and attribution,
and replay-before-baseline ordering as `incremental-switched-captured-attribution`.
The original test launcher is the experimental variable. The benchmark
requires the guarded direct launcher in both Rmut seed and measured runs
and records original baseline test time for each arm. Each arm retains
independent fresh outcome checks. The [hosted production-edit run](https://github.com/RuiCostafrg/rmut/actions/runs/46594269470)
verified five equivalent measured pairs per arm with five mutants and zero
outcomes reused by either tool. The direct original test took a median
0.600 s (0.586–0.612 s) versus 0.927 s (0.921–1.708 s) for the project
launcher in the measured stage. Seed medians were 1.364 s and 1.691 s.

The candidate's median paired Rmut/Stryker ratios were 0.612 elapsed,
0.668 peak memory, and 0.695 CPU. The control recorded 0.648, 0.667,
and 0.728. Both passed memory and CPU and missed the 0.500 elapsed
target. The arms ran in successive blocks on the same VM, so the
baseline-stage timings isolate the change more closely than the
end-to-end arm medians.

### Guarded direct switched tests

The measured production-edit run for the direct baseline still spent about
0.6 s on the initial cache fingerprint. The reuse decision consumes that
fingerprint before replay so a complete hit can skip switched compilation.
The final fingerprint remains after evaluation to protect publication.

The `incremental-switched-direct-tests` workload tests the launcher used for
the unselected control and selected mutants against the direct-baseline
control. It retains the audited original test plan and uses it only on
validated compiler-replay output in private test workspaces. The harness
requires direct-launch markers for every executed switched test and records
control and mutant process durations in the seed and measured stages.
Fresh parity, invalidation, and performance results are pending.

### Cache fingerprint overlap on known misses

The `incremental-switched-cache-overlap` workload uses the same direct
launchers, workers, and production edit as the direct-tests control.
A workspace fingerprint can rule out a cache hit before hashing the
rest of the declared inputs. A missing or unreadable cache can also
take this path. Entries without the workspace fingerprint retain
the serial validation path.

The full initial fingerprint runs alongside instrumentation and replay
preparation on a known miss. The runner joins it before invoking the
compiler, which can read mutable dependencies. It still checks the full
fingerprint after evaluation before publishing the replacement entry.
Complete hits retain the serial checks around original baseline testing.
The harness records the intersection of the fingerprint and replay
preparation intervals. The paired run and separate phase diagnostic
will show whether the overlap moves the end-to-end result.

### Isolated xUnit trial on FluentValidation

Run the FluentValidation all-operator workflow with both `full_trial` and
`xunit_host` enabled. The harness selects two workers for both tools and
passes `--switched-assembly-launch xunit` to Rmut. The installed package
includes a separate .NET 8 host for the pinned xUnit 2.2.0 execution library,
VSTest adapter and serial runner configuration. VSTest runs the original
project tests and the full switched control.

The `after_build_trial` workflow also uses the isolated xUnit host to verify
an apparently uncovered edit. It runs the whole suite in a new workspace.
Each passing row must match a unique display name and its method in the
original VSTest inventory, including parameterized rows. The live probe IDs
must exactly match the switched control. A mismatch triggers a fresh VSTest
run with separate coverage markers. A hit on the selected edit prevents a
later miss from qualifying it as uncovered. The benchmark requires all 927
executed cases and rejects fallback for this verification.

Before accepting a filtered kill, Rmut requires passing controls from VSTest
and the isolated host for the same 15 named cases. Each host invocation uses
a new process and workspace. Ambiguous names, changed runner settings or an
incomplete report disable the shortcut. A passing filtered attempt still
requires the full suite. The benchmark rejects fallback and requires 18
distinct filtered witnesses matching the reported selections.

When the xUnit control and attributed build both validate, the Rust engine
sends up to 64 independent edits per request. Two workers start the full-suite
checks first and take the next edit as soon as a slot opens. The runner records
results in request order and retries inconclusive filtered attempts with the
full suite. Enclosing blocks still wait for their nested witnesses.

For RegexValidator, the harness checks the timing windows of all 18 filtered
kills and the full 927-test verification. It requires the full run to overlap
filtered execution, a peak of exactly two simultaneous runs and the same
mutant IDs in the windows and outcome evidence. The measured overlap in
`coverage_queue_overlap` is diagnostic. The acceptance gates still use the
entire installed process tree.

Inspect the raw differential as well as the timing summary. In the
[build-reuse run](https://github.com/RuiCostafrg/rmut/actions/runs/49026443101),
Stryker reported one constructor edit as uncovered in clean and production-edit
runs and ignored it after the test-only edit. Rmut ran the suite and reported
a survivor in all three cases. That run allowed the uncovered versus survived difference.

The attributed build trial now requires exact statuses for clean and production
edits, including `noCoverage` for the constructor. The uninstrumented fresh
Rmut control must report that same edit as surviving and match all other
outcomes. The harness keeps this difference in `fresh_differential`. The
test-only control compares both reports exactly. Use `--test-changes` with
the incremental comparison to pass `--since-filter test-changes` to Rmut
during the seed and edited runs. The uninstrumented control runs separately.

This opt-in filter requires attributed coverage and an outcome cache. Only
the contents of existing C# files under a separate test directory may change.
Nested project directories and production sources in the test directory
disable this filter. A hit on an older cache without a test baseline seeds
one for the next run. Writers use a sibling `.lock` file and skip publication
if another run replaced the cache. A failed write leaves the verified report
intact.

The full cache key still invalidates. After execution, an edit uncovered in
both runs is reported as ignored, with its measured outcome and explanation
in `rawOutcome` and `rawDetails`. The harness checks the raw evidence against
the seed, the full-suite log and the independent fresh run. The test-only
comparison contributes no performance samples.

### Original tests after private compiler shutdown

Select `after_build_trial` in the FluentValidation all-operator workflow for
clean and production-edit measurements on two workers. The benchmark requires
the same private compiler for both builds, followed by shutdown, restoration
of the original project snapshot, a passing original suite and the switched
control. A failing original baseline prevents mutant execution.

The trial uses `--switched-baseline after-build` with attributed coverage and
`--switched-project-compiler single-node-private`. With an incremental cache,
`--cache-validation overlap` lets the immutable input fingerprint run during
switched compilation on a verified cache miss. The harness requires positive
overlap and still checks the independent fresh run and all 22 outcomes.

### Private compiler trial for attributed coverage

Enable `full_trial` and `attributed_compiler` in the FluentValidation
all-operator workflow. This selects the isolated xUnit host and
`--switched-project-compiler single-node-private` for the two-worker seed and
measured commands. The harness sets `RMUT_LIMIT_ATTRIBUTED_BUILD_HEAP=1`
to request a 160 MiB managed heap limit per process for both private builds.
Outside the trial, leave this variable unset for larger projects. Any caller
heap limit takes precedence. Tests keep their original heap settings.
The separate 128 MiB cap applies only to NUnit baseline discovery, which
the xUnit trial does not use. The clean trial records an additional
unmeasured cgroup profile after the timed runs to identify peak contributors.

The clean and production-edit cases use five measured pairs
after a warmup. The test-only case checks filtered and raw results separately.

The [isolated host trial](https://github.com/RuiCostafrg/rmut/actions/runs/49052009332)
used identical worker budgets and captured 18 filtered witnesses in every pair.
Median elapsed ratios were 0.524 clean and 0.542 incremental. Both ranges crossed
the 0.50 threshold. CPU and memory passed in both workloads. The constructor
coverage difference described above remained in every pair.

Compiler reuse requires a baseline workspace and a pre-test build snapshot
that were copied without skipping symbolic links or other reparse points.
If either copy skips a link, Rmut cannot verify the copied inputs. It stops
the private compiler and falls back to a clean switched build with build
servers disabled. The CLI can continue testing, but the benchmark rejects
that run because it lacks evidence of compiler reuse. Use a checkout without
links in the copied directories for this trial.

The private compiler trial requests the same per-run Roslyn pipe for the
original and switched MSBuild invocations. It restores the pre-test workspace
before the second build and requires shutdown before the switched control.
The harness checks the requested pipe IDs, build order and cleanup alongside
the existing inventory and outcome checks. Pipe selection alone cannot prove
that Roslyn served every request from a warm process. All compiler time and
memory stay inside the measured process tree.

### Clean Noda Time private compiler trial

Dispatch `nodatime-nunit-benchmark.yml` with `clean_private_trial=true`.
For a clean, single-file NUnit run with `--switched-project-compiler single-node-private`,
Rmut retains the private compiler when the baseline build captured the source
and project targets. The original tests still run through the project.
The switched build reuses the compiler. Rmut then stops the compiler,
restores the original build at its original paths, and requires the original
project tests to pass before running the switched NUnit control.

For a single NUnit worker, Rmut copies the next private workspace from
the switched template during control or mutant execution. Each process
still runs the complete test suite in its own directory. The clean trial
checks that the prepared workspace IDs match the switched execution IDs.

Both private NUnit builds disable dynamic profile-guided optimization
unless the caller sets `DOTNET_TieredPGO` or `COMPlus_TieredPGO`. The shared
compiler inherits this setting. Test processes retain the caller's settings.
The baseline build sets a 128 MiB managed heap limit per process when no
caller heap limit is set. This includes the compiler it starts. The second MSBuild
process runs without restore and has a 64 MiB managed heap limit under the
same conditions. The existing compiler keeps its original limit. Tests and
standalone retries inherit the caller's environment. This limit does not
bound total process-tree memory. A failed private build retries from clean
inputs and the benchmark rejects that fallback.

The diagnostic comparison checks compiler calls in both MSBuild logs and
one server start and shutdown in the process trace. The five timed pairs
check the pipe names and shutdown order. A separate comparison samples
cgroup memory and per-process PSS in `memory-profile`. Only the timed pairs
count toward the elapsed, CPU and peak memory gates.
