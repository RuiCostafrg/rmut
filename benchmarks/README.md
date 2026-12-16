# Compare Rmut with Stryker.NET 5.1.0

Use Python 3.11+, Git, tar and the same .NET SDK and runtimes for both installed tools. The conformance projects target .NET 10. The harness uses Linux for both modes and needs a writable, delegated cgroup v2 subtree with CPU and memory accounting for measurement.

See the [SmartEnum incremental results](SMARTENUM-INCREMENTAL.md) for the installed package profiles, outcome checks and remaining performance gap.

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
| `relational-gap` | Both tools agree on the two replacements for the same comparison expression. |
| `no-coverage-gap` | Stryker per-test coverage distinguishes an uncovered mutation from a survivor. |
| `operator-exclusion-gap` | A configured Stryker mutator exclusion changes the outcome for the logical edit. |
| `smart-enum` | Small real library and its unit tests. The pinned upstream project is multi-targeted. |
| `fluent-validation` | Larger real library and its unit tests. The pinned test project targets multiple runtimes. |

For a real project, clone the repository listed in [workloads.json](workloads.json), fetch the exact revision, and pass the checkout with `--checkout`. The harness extracts that revision with `git archive`. The checkout may contain unrelated local edits. The manifest applies a shared build patch to the archived source before making the two tool copies. SmartEnum uses its .NET 10 library and unit test targets. FluentValidation uses its .NET 10 unit test target with its existing .NET 8 production target and an explicit reference to the library already in its dependency graph. Both comparisons use the selected upstream test project and all default mutators. The gap and real-project workloads are limited to compare mode. The current compatibility gaps are listed in the [feature inventory](STRYKER-5.1.0.md).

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

Incremental comparison uses `--scenario incremental` with a workload manifest that supplies both `stryker_seed_config` / `stryker_config` and `rmut_seed_args` / `rmut_args`. The seed and measured stages reuse the same source and output root per tool. Rmut arguments may reference `{workspace}` and `{run_dir}`. An optional `incremental_patch` relative to the workload manifest is applied after both tools have independently seeded from identical source. The seed Git commit is on branch `benchmark-base`. Incremental timing remains disabled until Rmut exposes verifiable cache reuse.

Keep `environment.json`, `summary.json`, and every `pair.json`, tool log and report for audit. The [baseline log](BASELINE.md) records current evidence.

### Full SmartEnum seeded production edit

`smart-enum-matched` starts with the frozen project. `smart-enum-matched-edit`
starts clean with the production patch already applied. The latter is the
edited-clean control.

Use `smart-enum-matched-incremental --scenario incremental` to seed each
installed tool independently, apply the same production patch once to each
seeded checkout, then measure the second invocation. Each tool also runs an
untimed, cache-free control from separately extracted edited inputs. The
harness checks all 396 edit identities and reported outcomes against the
other tool and against the changed-source selection applied to each full
control. Rmut preserves compilation failures outside the changed source and
marks compile-only successes as ignored, with raw outcome `notRun`. Raw
outcome parity is required for edits in the changed source. A reported timeout
backed by an explicit test-host crash stays visible in the raw evidence.

Stryker uses the Disk baseline, a local Git target and two test sessions.
The harness checks that Stryker loaded its own baseline and detected one
changed file. The harness independently derives the same path from each
seeded Git checkout. Rmut uses the same worker limit, with actual switched
execution counts recorded separately. It enables its opt-in
`--outcome-cache` and `--cache-inputs` options. Its cache fingerprints the
entire authored workspace and dependencies. A production source edit
invalidates cached isolated test outcomes. The harness requires an existing
seed cache and zero cache hits after the edit. Rmut still runs its baseline,
switched tests and required compatibility classification. Only completed
isolated test outcomes are eligible for caching.

The changed-source compile-only experiment recognizes one SHA-256 digest
of SonarAnalyzer.CSharp 10.36.0.15337. An inventory of this binary found
451 C# analyzers with 474 descriptors, no default error descriptors,
no generators and no suppressors. Only production classification replays
can omit it. The original, switched, downstream, seed and full control
builds still load it. SDK analyzers and generators stay enabled. Unknown
binaries, warning promotion outside the SDK defaults, rule sets, additional
files and analyzer configuration containing `error` retain the original
arguments. Diagnostic text for failed replays can omit Sonar warnings.
The harness checks the omission marker separately for each run and compares
the resulting mutation outcomes with the full control and Stryker.

The incremental sample opts into `--switched-xunit default-settings` for
xUnit 2.9.3 with the verified VSTest adapter. Use it only with default
runner settings. Both VSTest controls must agree on every executed method
and display name. The isolated framework control and each mutant must
return the same complete inventory, including distinct theory rows.
An unsupported host or mismatched result falls back to VSTest in a fresh
workspace. The harness requires all eight switched edits to use the host.
Only fresh project results can be cached. The unfiltered seed and fresh
control continue to use VSTest.

The paired configurations explicitly select Stryker coverage analysis
`off`, disable mutant mixing and bail, and set concurrency to two. The
workload manifest records the Rmut execution, compiler and compatibility
options. Both tools share the same two-CPU affinity during the hosted
benchmark.

Each comparison summary includes per-pair raw and reported outcome agreement
with stock Stryker. The transition counts include identical outcomes and
differences for shared edits. Reference, candidate and shared edit counts
make missing edits visible.

In the original and edited-clean hosted artifacts, all six pairs in each
scenario matched 298 of 396 raw outcomes and all 396 reported outcomes.
The seeded trial on `6826841` verified Rmut cache invalidation with zero
hits and complete raw and reported agreement with its fresh control before
Rmut adopted changed-source selection. Stryker loaded its own baseline and found one changed file, but reused no
outcomes. Its since filter reported 275 edits as ignored that its fresh
control reported as killed (83), survived (191), or timed out (1).
The seeded comparison failed the outcome gate.


The follow-up seeded run on `f4fa753` matched all 396 reported outcomes
and both independent fresh controls. The eight changed-file mutants ran
through Rmut's isolated fallback. There were 332 raw `notRun` edits and
56 required compatibility builds. Neither tool reused an outcome.
This was one instrumented pair and produced no performance verdict.

Dispatch the matched SmartEnum workflow with workload
`smart-enum-matched-incremental` and `measure_incremental=true` to run six
bounded jobs, one per independent pair. Pair 1 is the warmup and the
remaining five feed the resource gates. Tool order alternates by pair index.
Each job uploads its seed, fresh control, measured reports and cgroup
results. The aggregate also records the full elapsed cost of each pair,
including seeding and controls. It withholds performance verdicts if a
pair is missing, fails parity, changes outcomes across runs, or differs
in frozen inputs, tool payloads or required measurement settings.

The prior single-pair step took 81 minutes 31 seconds, from 19:08:59 to
20:30:30 UTC on 2026-12-03. Six pairs at that pace would exceed the original
350-minute job limit.
