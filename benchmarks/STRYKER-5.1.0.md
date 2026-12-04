# Stryker.NET 5.1.0 feature inventory

The reference is the released `dotnet-stryker` NuGet tool **5.1.0** and [its tagged source](https://github.com/stryker-mutator/stryker-net/tree/7052fa6c646a6bdfb143608e695d11542e2be815). Rmut refers to the managed prototype. The [baseline log](BASELINE.md) records which comparisons have actually run.

## Language, projects, and runners

| Reference behavior | Fixture or validation needed | Rmut status |
| --- | --- | --- |
| Mutates C# source, including language-version selection. F# support was abandoned. VB is outside the C# mutation path. | SDK C# conformance, language-version matrix, unsupported-project exit | SDK C# exercised by the conformance workload. Other cases pending. |
| Resolves source, test-project, and solution contexts. Selects a production project from references and can combine multiple test projects. | One reference in both conformance fixtures, ambiguous references, >1 test project, solution context | Explicit pair of project paths. Automatic resolution and multiple test projects are gaps. |
| Builds modern SDK-style projects and .NET Framework projects. The latter require solution context and the appropriate Windows MSBuild and NuGet setup. Selects a valid target for multi-target projects. | SmartEnum multi-target, SDK/TFM matrix, .NET Framework on Windows | Single production TFM. Framework and multi-target support pending. |
| VSTest and Microsoft.Testing.Platform (MTP). Relevant adapters include xUnit, NUnit, MSTest and MTP-native TUnit. Test-case filtering can differ by runner. | xUnit/VSTest in conformance, adapter matrix, MTP filtering and fallback paths | VSTest xUnit exercised. Other adapters, MTP and test filters pending. |
| Control-flow, asynchronous, compiler-generated and linked source can affect injection and build rollback. | Linked files in FluentValidation, async/static and compile-rollback conformance cases | MSBuild Compile item discovery. Stryker injection and rollback semantics pending. |

Sources include [operating modes](https://github.com/stryker-mutator/stryker-net/blob/7052fa6c646a6bdfb143608e695d11542e2be815/docs/operating-modes.md), [configuration](https://github.com/stryker-mutator/stryker-net/blob/7052fa6c646a6bdfb143608e695d11542e2be815/docs/configuration.md), [language history](https://github.com/stryker-mutator/stryker-net/blob/7052fa6c646a6bdfb143608e695d11542e2be815/docs/technical-reference/project-components.md).

## Mutation operators

Each row names a 5.1.0 `ignore-mutations` family. A fixture name links the family to current differential coverage. The remaining rows identify fixture inputs still needed.

| Family | Fixture or input | Rmut status |
| --- | --- | --- |
| `arithmetic` | `shared-operators`, `relational-gap`; also exercise subtraction, division, remainder and string concatenation | Partial. Fixtures cover addition and multiplication. |
| `equality` | `shared-operators` (`==`), `relational-gap` (`>`); add other relational operators and relational patterns | Partial. Rmut emits one replacement per comparison. |
| `logical` | `shared-operators`, `operator-exclusion-gap`; add `\|\|`, logical XOR and binary patterns | Partial. |
| `bitwise` | AND, OR, XOR and signed/unsigned shifts | Gap. |
| `boolean` | Both Boolean literals | Gap. |
| `assignment` | Compound arithmetic, bitwise and coalescing assignment | Gap. |
| `statement` | Replaceable statement and compile rollback | Gap. |
| `block` | Block deletion with value and void return paths | Gap. |
| `initializer` | Arrays, collection/object initializers and construction | Gap. |
| `unary` | Sign, Boolean negation and other prefix operators | Gap. |
| `update` | Pre/post increment and decrement | Gap. |
| `checked` | Checked/unchecked expressions and blocks | Gap. |
| `linq` | Enumerable predicate and aggregate substitutions, including filtering individual LINQ names | Gap. |
| `string` | String literals, interpolated strings and empty strings | Gap. |
| `stringmethod` | Case conversion, string predicates and constant replacements | Gap. |
| `regex` | Anchors, classes, groups, lookaround and quantifiers | Gap. |
| `math` | Math method substitutions | Gap. |
| `nullcoalescing` | Left/right replacement and coalescing behavior | Gap. |
| `conditional` | Ternary expressions, condition negation and patterns | Gap. |
| `collectionexpression` | Collection expressions and their elements | Gap. |

The reference supports Basic, Standard (default), Advanced and Complete levels. Mutators may emit multiple replacements at one location. Compare the individual replacements and compile-rejected mutants. Rmut currently has a fixed operator set.

Sources include [mutator enum](https://github.com/stryker-mutator/stryker-net/blob/7052fa6c646a6bdfb143608e695d11542e2be815/src/Stryker.Abstractions/Mutator.cs), [operator docs](https://github.com/stryker-mutator/stryker-net/blob/7052fa6c646a6bdfb143608e695d11542e2be815/docs/mutations.md), [regex operator docs](https://github.com/stryker-mutator/stryker-net/blob/7052fa6c646a6bdfb143608e695d11542e2be815/docs/regex-mutations.md).

## Execution, selection, and reporting

| Reference behavior | Fixture or validation needed | Rmut status |
| --- | --- | --- |
| Reads JSON/YAML config, `--config-file`, `init`, command-line overrides. | Config syntax, precedence, invalid options and generated config | Explicit CLI flags only. |
| Build selection via `solution`, `project`, `test-projects` (`--test-project`), `target-framework`, `configuration`, `language-version`, `msbuild-path`. | SDK and Framework project matrix above | Partial explicit selection. |
| Mutant selection via `mutate` glob/pattern ranges, `ignore-mutations`, `ignore-methods`, and inline disable/restore, once and reasons. | `operator-exclusion-gap`; add range, method, inline, and excluded-file cases | Gap. |
| `coverage-analysis` modes off, all, perTest and perTestInIsolation. Per-test selection, explicit NoCoverage, static handling. | `no-coverage-gap`; add tests whose coverage overlaps and static initialization cases | Runs all tests for every mutant. |
| `concurrency`, early bail, VSTest mutant batching, timeouts from baseline test timing and configuration `additional-timeout` / `timeout-ratio`. | Parallel/bail/mixing matrix; slow and hanging mutations | Serial runs with fixed process timeout. |
| Incremental Git `since` with target and ignored change globs. Experimental baseline reuses results with fallback versions and Disk, Dashboard, Azure Files, and S3 storage. | Seed, source edit, test edit and unchanged repeat for each supported cache provider | Gap. The harness can run explicitly configured seed and measured stages once Rmut exposes incremental arguments. |
| Initial failing-test handling via `break-on-initial-test-failure`; score thresholds high/low/break. Reference exits 0 for success, 1 for general errors and 2 for break threshold. | Baseline fail, mixed initial outcomes and threshold boundary matrix | Stops on failing baseline; usage exit 2 and run error exit 1; no score thresholds. |
| JSON mutation testing report includes locations, mutations, statuses, reasons, coverage/killing test IDs and test metadata. Statuses include Killed, Survived, NoCoverage, Timeout, CompileError, Ignored, Pending and RuntimeError. | Conformance and exact JSON schema checks including error/timeout/ignored cases | Own JSON schema with a subset of statuses. Differential adapter compares edits and outcomes. |
| HTML, progress, dots, cleartext, cleartexttree, Dashboard, realtime Dashboard, Markdown, GitLab, baseline and all reporter options. `open-report`, `report-file-name`, `output`. | Reporter artifact/snapshot matrix and dashboard test endpoint | Console text and own JSON only. |
| Project info name/module/version, Dashboard endpoint/credential, optional SourceLink. Baseline-specific Azure SAS/fileshare URL and S3 endpoint/region/bucket. | Local mock endpoints plus controlled provider integration | Gap. |
| `verbosity`, `log-to-file`, `diag`, `skip-version-check`. | CLI diagnostics and error fixtures | No corresponding configuration. |

Sources include [configuration](https://github.com/stryker-mutator/stryker-net/blob/7052fa6c646a6bdfb143608e695d11542e2be815/docs/configuration.md), [CLI inputs](https://github.com/stryker-mutator/stryker-net/blob/7052fa6c646a6bdfb143608e695d11542e2be815/src/Stryker.CLI/Stryker.CLI/CommandLineConfig/CommandLineConfigReader.cs), [reporter enum](https://github.com/stryker-mutator/stryker-net/blob/7052fa6c646a6bdfb143608e695d11542e2be815/src/Stryker.Abstractions/Options/Reporter.cs), [exit codes](https://github.com/stryker-mutator/stryker-net/blob/7052fa6c646a6bdfb143608e695d11542e2be815/src/Stryker.Configuration/ExitCodes.cs).

## Pinned upstream comparisons

The [hosted conformance run at `7f00fb5`](https://github.com/RuiCostafrg/rmut/actions/runs/46043654813)
installed both tools and captured the two comparisons. Download
`conformance-smart-enum` and `conformance-fluent-validation` for the raw reports,
tool logs, package fingerprints and normalized differences.

- **SmartEnum.** Both baselines passed. Stryker discovered 79 tests and reported
  396 edits. Rmut reported 63 edits, each with a Stryker counterpart. The 333
  Stryker-only identities establish a mutation inventory gap before test outcome
  comparisons. Of the 63 shared edits, 61 outcomes match. In `SmartEnum.cs`,
  changing `==` to `!=` at UTF-16 offset 16521 causes recursive operator calls
  and a test-host stack overflow in Rmut (`runnerError`). Stryker reports
  `timedOut` for the same edit. In `SmartFlagEngine.cs`, changing `-` to `+`
  at offset 7299 survives Rmut's source rebuild, while Stryker reports a compile
  error. Close the inventory gap and investigate crash classification and
  compile rollback before using this workload for paired measurement.
- **FluentValidation.** The explicit project reference let Stryker select and
  build the library and discover 843 tests. It failed to build the mutated
  assembly in generated `AbstractValidator<T>` code and could not restore it
  to a buildable state. Stryker exited zero without a mutation report. Rmut
  passed the baseline and stopped at conditional compilation in
  `DefaultValidatorExtensions.cs`. Rmut needs discovery using the evaluated
  target's preprocessor symbols. The Stryker generator failure needs an
  upstream reproduction or a reference version that can run the pinned
  source and generator unchanged.

Both workloads remain compare-only. Green capture jobs indicate that the
workflow saved evidence. Neither workload established parity, so no elapsed
time, CPU or memory comparison was collected.

### Standalone generated-source rollback reproduction

The [GeneratedRollback fixture](../fixtures/GeneratedRollback) reproduces the
FluentValidation failure with one method, one test and the same
Zomp.SyncMethodGenerator 1.6.17. The subject targets .NET 8 and the test
project targets .NET 10, matching the pinned upstream build.

```sh
dotnet tool install dotnet-stryker --version 5.1.0 --tool-path /tmp/rmut-stryker-repro
cd fixtures/GeneratedRollback/Subject.Tests
dotnet test
/tmp/rmut-stryker-repro/dotnet-stryker --skip-version-check --diag
```

The baseline passes. Stryker creates a LINQ mutation that replaces
`List<string>.Count` with `Sum` in the async method. Zomp regenerates the sync
method from the instrumented source. The generated copy then fails with
CS1061. Stryker identifies the generated file and method, fails to roll back
the originating edit, and confirms it can still build the original project.
It exits zero without writing the requested mutation report. This reproduces
the failure without running Rmut or building FluentValidation.

The hosted conformance job preserves both the standalone generator logs and
the full-project evidence. The full-project configuration retains the pinned
patch, generator, tool version, and mutation scope.

The [first hosted follow-up](https://github.com/RuiCostafrg/rmut/actions/runs/46078926680)
reproduced the standalone failure and captured the same failure on pinned
FluentValidation. Rmut passed its baseline and logged outcomes for 202
mutants before the 50-minute harness deadline. The workflow now allows two
hours per tool on FluentValidation to capture the slower fresh-build run.

### FluentValidation 11.12.0

The separately named `fluent-validation-11.12.0` workload uses the exact
source revision named in the published
[11.12.0 NuGet package](https://www.nuget.org/packages/FluentValidation/11.12.0).
This release has no Zomp dependency. The
[upstream changelog](https://github.com/FluentValidation/FluentValidation/blob/ffdfb3f9ff86a3ea75134fef01c17e195de29795/Changelog.txt)
records the release, and the 12.0.0 release introduced Zomp.

The harness patch selects a single .NET 8 build, uses the .NET 10 SDK for
Rmut's compiler-input capture, and adds a direct reference so Stryker selects
the production project. It preserves all production C# and upstream test
sources. The run covers the full production project and upstream test suite.
It remains comparison-only pending per-mutant equivalence.

The full-release run exceeded the two-hour limit per tool. Stryker enumerated
5,315 mutants, and Rmut logged 400 outcomes before the timeout. Neither
completed a report.

The separate `fluent-validation-11.12.0-regex-validator` run limits both tools
to `RegularExpressionValidator.cs`, the shared operator set, and the 15
upstream tests in `RegularExpressionValidatorTests`. The full project is
still compiled. Raw reports retain Stryker exclusions. The differential
omits explicit file and operator exclusions for this scoped run.

The first scoped run kept the original test project and passed an identical
VSTest filter. Rmut ran 15 tests and killed all three edits. Stryker aborted
its filtered baseline without a report. The scoped workload now links the
unchanged test class and four upstream helpers into a dedicated test project.
Both tools discover the same test assembly without a runtime filter.
[First scoped run](https://github.com/RuiCostafrg/rmut/actions/runs/46639621815)

The [linked-test run](https://github.com/RuiCostafrg/rmut/actions/runs/46695338163)
produced the same three edits and kills. The 115 excluded-file markers and
25 compile-error records in its differential all belong to other files.
The raw report also contains 549 ignored mutations outside the file and 19
explicitly disabled operator mutations within it. The comparison now
publishes the raw report, a per-record scope audit, the unscoped
differential, and the scoped differential. Compile errors and unexpected
exclusions inside the validator still block equivalence.

The clean measurement applies only to this module and these 15 tests.
Incremental performance still requires an Rmut build with verified cache
reuse for the scoped workload. The installed package on this branch does
not provide that feature.

The [full inventory and unfiltered validator run](https://github.com/RuiCostafrg/rmut/actions/runs/46833858868)
matched all 5,315 discovery records. In the 22-edit validator slice, 17
outcomes matched. Three block deletions were redundant under Stryker's
block filter, and two value-returning method blocks failed Rmut's fresh
build without a default return. The original reports retain all five
disagreements. The follow-up run only suppresses a block when it can cite an
enclosed edit that was built and tested, and it records that edit's ID in
the report. Once the 15-test run agrees, the same mutation scope runs against
the full upstream test project before any expanded performance claim.

### Whole-project FluentValidation outcome verification

The 22-edit validator matched for both the linked test assembly and the
full upstream suite in [run 46881476789](https://github.com/RuiCostafrg/rmut/actions/runs/46881476789).
That same run verified the 5,315 identities used in the full outcome jobs.

The Stryker reference uses stock 5.1.0 with four test hosts, coverage
analysis off, and the original full 11.12.0 test project. It performs one
whole-project compilation and rollback. Its final report must contain the
verified inventory. The workflow retains raw reports, logs and exit
status, including when a run cannot complete.

Rmut evaluates 12 file batches with the full upstream test project. The
verified inventory balances them at 442–444 edits each. Keeping a file
together preserves the evidence used to skip redundant blocks. Each batch
writes an append-only outcome journal and can resume matching inputs from
the preceding GitHub attempt. Failed infrastructure runs and timeouts are
retained as evidence and retried on resume.

To compare downloaded batch artifacts with the complete Stryker reference,
pass the original checkout and each batch directory to
`benchmarks/compare_full_outcomes.py` using repeated `--batch` arguments.
The comparison retains missing and unfinished edits. The module performance
results remain separate from this full-project outcome verification.

The [whole-project Stryker artifact](https://github.com/RuiCostafrg/rmut/actions/runs/46933700133/artifacts/15646684876)
contains all 5,315 identities from one invocation. Stryker exited zero
with 4,187 killed, 471 survived, 138 compile errors, 512 ignored, and
seven timeouts. The workflow failed its completeness gate because of
the timeouts.

All 12 [Rmut batch artifacts](https://github.com/RuiCostafrg/rmut/actions/runs/46933700119#artifacts)
also contained their full identity lists. Batches 4, 8, and 9 failed
the same gate with one, four, and two test timeouts respectively.
Six timeouts match by edit identity across tools. The other Stryker
timeout is an `Extensions.cs` break deletion that Rmut classifies as
a build failure. The other Rmut timeout is the `>=` to `<` change
in the precision loop in `ScalePrecisionValidator.cs`, which Stryker
classifies as killed. At zero that changed loop condition stays true
while dividing by ten.

Running the comparison script over both artifact sets produced
5,166 equal raw outcomes, including the six shared timeouts, and
149 differences. The counts below retain the original classifications.

| Stryker | Rmut | Edits |
| --- | --- | ---: |
| Killed | Build failed | 58 |
| Compile error | Ignored | 30 |
| Survived | Build failed | 28 |
| Compile error | Killed | 19 |
| Survived | Killed | 6 |
| Compile error | Survived | 3 |
| Ignored | Build failed | 2 |
| Killed | Survived | 1 |
| Timeout | Build failed | 1 |
| Killed | Timeout | 1 |

For example, Stryker killed the edit that empties the first return block
in `AbstractValidator<T>.CascadeMode.get`. Rmut's direct source edit
fails with CS0161 because the getter can fall through. Reconciliation
requires checking the code emitted for the switched branch against the
direct edit, as well as identifying the edits affected by whole-project
compiler rollback. The full-project outcomes still fail the equivalence
gate.

The differential includes the Rmut batch number and raw diagnostic for
each mismatch. Of the 89 Rmut build failures in the differential, 70
report warnings promoted to errors by the pinned SDK build, including
33 CS0642 empty-statement and 25 CS0649 unassigned-field diagnostics.
The remaining 19 report CS0161 (16) or CS1643 (3), which are C#
control-flow errors. The pinned project sets `TreatWarningsAsErrors`.

Stryker 5.1.0's function orchestrator instruments control flow before
compilation. Its [ending-return engine](https://github.com/stryker-mutator/stryker-net/blob/7052fa6/src/Stryker.Core/Stryker.Core/Instrumentation/EndingReturnEngine.cs)
can append a typed default return when the body contains an explicit
return and its last statement permits a fallthrough. This accounts for
the getter example above. Rmut's direct edit has no such return.
Changing warning severity alone would leave these control-flow errors,
and neither change explains the reverse compile-error mismatches.

The next full diagnostic repeats stock Stryker with the same configuration.
For Rmut, the full batch harness disables blanket warning promotion during
mutant builds to model Stryker 5.1.0's compiler options. The SDK baseline
still uses the pinned settings. Per-ID `WarningsAsErrors` and `NoWarn`
settings remain in effect. The override applies to the mutation build
graph, including its test project, and the batch provenance records it.
Compare this run separately from the original SDK-strict run before
drawing conclusions about the 70 warning-only build failures. Neither
report is a timing comparison.

The warning-policy diagnostic at `f7a5790` reported all 5,315 edit
identities in both the [stock Stryker reference](https://github.com/RuiCostafrg/rmut/actions/runs/47048663141#artifacts)
and the [12 Rmut batches](https://github.com/RuiCostafrg/rmut/actions/runs/47048663148#artifacts).
The differential fell from 149 to 80 raw disagreements. The
completeness checks still failed because Stryker reported seven
timeouts and Rmut reported nine. Seven timeout identities agree.
The remaining differences were:

| Stryker | Rmut | Edits |
| --- | --- | ---: |
| Compile error | Ignored | 30 |
| Compile error | Killed | 19 |
| Killed | Build failed | 18 |
| Compile error | Survived | 5 |
| Survived | Killed | 5 |
| Survived | Build failed | 1 |
| Ignored | Timeout | 1 |
| Killed | Timeout | 1 |

The exact line 74 string edit in `CollectionPropertyRule.cs` was killed
in the strict Rmut batch and survived in the warning-policy batch.
Stryker mutant 489 survived in both full references. In the [fresh-process
probe](https://github.com/RuiCostafrg/rmut/actions/runs/47063164066#artifacts),
both baselines passed and all eight mutant builds succeeded. The same
accessor-cache `InvalidCastException` occurred in one of four strict
trials and two of four warning-policy trials. The other trials passed.
The raw test logs and TRX files preserve which upstream tests failed.
The only Stryker result that changed across the two full references
was the analogous line 87 string edit (mutant 491), from killed to
survived. The probe establishes intermittent behavior under both build
policies. These raw outcomes remain part of the equivalence assessment.

The [getter-instrumentation rerun](https://github.com/RuiCostafrg/rmut/actions/runs/47112533442#artifacts)
at `8d67fb3` confirmed six fixes in batches 1 and 7. The three
`CascadeMode` getter deletions in each of `AbstractValidator.cs` and
`ValidatorOptions.cs` now build and are killed, matching the second
whole-project Stryker reference. Each record retains the direct CS0161
diagnostic and the result of testing the same edit with a default
return. The changed execution path is enabled only in the full outcome
diagnostic. Batch 4 still reports all 443 identities and repeats its
three `Internal/Extensions.cs` test timeouts. These remain raw timeouts
in the outcome report.

The [nested-function rerun](https://github.com/RuiCostafrg/rmut/actions/runs/47221688314#artifacts)
at `f9bab0b` matched all five targeted `DefaultValidatorOptions.cs`
outcomes. The two emptied `WithState` lambdas were killed, and the
three emptied `SeverityProvider` local functions yielded two kills
and one survivor. A runnable probe using the installed Stryker 5.1.0
orchestrator showed the active branches falling through to a default
return. The Rmut reports retain the original compiler diagnostics
alongside the test outcomes after applying the fallback.

All 12 batches reported the full set of 5,315 identities. Compared
with the same stock Stryker reference, 67 raw outcome differences
remain. Of these, 54 have a Stryker compile error: Rmut ignored 30,
killed 19, and reported five survived. The other differences were six
Stryker kills with Rmut build failures, five Stryker survivors with
Rmut kills, and two Rmut-only timeouts. Seven timeout identities still
agree. Batches 4, 8, and 9 failed the completeness gate with exactly
the same three, four, and two timeout identities as in the
warning-policy rerun.
