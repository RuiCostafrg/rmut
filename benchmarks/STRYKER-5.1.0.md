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
| `equality` | `shared-operators` (`==`), `relational-gap` (`>`); add other relational operators and relational patterns | Partial. Both binary relational replacements match. Relational patterns remain open. |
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
  `timedOut` for the same edit. The pinned [Stryker VsTest runner](https://github.com/stryker-mutator/stryker-net/blob/7052fa6c646a6bdfb143608e695d11542e2be815/src/Stryker.TestRunner.VsTest/VsTestRunner.cs#L189-L222)
  classifies an uncancelled session with fewer test results than expected as a
  timeout. That status alone cannot distinguish a crash from deadline expiry.
  In `SmartFlagEngine.cs`, changing `-` to `+`
  at offset 7299 survives Rmut's source rebuild, while Stryker reports a compile
  error. The neighboring LINQ mutation replaces `enumList.Count` with
  `enumList.Sum` and also receives a compile error. Debug logging is enabled
  for this comparison to identify which diagnostics caused Stryker to roll
  back each edit. Track crash classification and compile rollback separately
  from the mutation inventory gap.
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

### SmartEnum discovery

The `conformance-smart-enum` artifact from the original hosted run above
records 333 Stryker-only edit identities. Joining those identities to the raw
Stryker report gives these counts. The candidate discovery inventory comes from
the Rust engine on the same pinned source, with edits compared using
`benchmarks/reports.py`.

| Stryker operator | Originally missing | Missing after the first expansion |
| --- | ---: | ---: |
| Block removal | 100 | 0 |
| Statement removal | 49 | 0 |
| Equality | 48 | 0 |
| Negate expression | 32 | 0 |
| Boolean literal | 32 | 0 |
| Remove logical not | 18 | 0 |
| String | 18 | 0 |
| Bitwise | 8 | 0 |
| Conditional true | 5 | 5 |
| Conditional false | 5 | 5 |
| Unary minus to plus | 3 | 0 |
| LINQ Count to Sum | 3 | 3 |
| LINQ OrderBy to OrderByDescending | 2 | 2 |
| LINQ FirstOrDefault to First | 2 | 2 |
| LINQ Last to First | 2 | 2 |
| LINQ Append to Prepend | 2 | 2 |
| Collection initializer | 1 | 1 |
| Post-decrement to increment | 1 | 0 |
| LINQ First to FirstOrDefault | 1 | 1 |
| LINQ Any to All | 1 | 1 |
| **Total** | **333** | **24** |

With `--discovery stryker`, all 372 Rmut edit identities match a Stryker
identity. This includes the relational alternatives from PR #17. Conditional
forcing, member-name substitutions from the LINQ mutator and collection
initializer removal remain outside this profile.

The historical Stryker report marked 93 of the 100 block edits ignored because
another eligible edit covered the same block. Rmut evaluates the whole
discovered inventory by rebuilding each fresh mutant. Stryker's filter depends
on the result of instrumented compilation and other exclusions, so it cannot be
reproduced by a syntax-only nested-edit check. The crash classification and
compile rollback differences described above also remain separate from discovery.
SmartEnum stays comparison-only.

The [first expanded hosted run](https://github.com/RuiCostafrg/rmut/actions/runs/46079222401)
confirmed the inventory and matched 274 of the 372 shared outcomes. Of the 98
differences, 93 are block edits Stryker ignored. The five other differences
below use UTF-16 source offsets.

| File and offset | Edit | Stryker | Rmut |
| --- | --- | --- | --- |
| `SmartEnum.cs` 3140 | Empty the comparer method body | Killed | Build failed |
| `SmartEnum.cs` 16521 | Replace `==` with `!=` | Timed out | Runner error |
| `SmartEnumComparerAttribute.cs` 1997 | Remove the throw statement | Survived | Build failed |
| `SmartFlagEngine.cs` 7299 | Replace `-` with `+` | Build failed | Survived |
| `SmartFlagEnum.cs` 14004 | Replace `>` with `<` | Build failed | Survived |

The two statement and block removals that fail Rmut's build remove required
control flow from the fresh source. The two edits that survive Rmut and fail
Stryker's build are collaterally rolled back during instrumented compilation.
In the debug log, Stryker pairs arithmetic mutant 239 with LINQ mutant 240,
and relational mutant 323 with LINQ mutant 325. In both cases, the LINQ
replacement turns the integer property `enumList.Count` into the
`enumList.Sum` method group. The resulting conditional cannot provide an
integer operand for subtraction or comparison, and Stryker rolls back both
the outer operator mutant and the LINQ mutant. The one unfinished result is Rmut's recursive-operator crash.
The capture contains both reports and the full differential.

#### Inventory completion and block eligibility

Conditional forcing, member-name substitutions and explicit object or collection
initializer removal close the remaining 24 discovery gaps. A discovery-only
protocol run against the pinned files matched all 396 source edits in the
[PR #24 hosted artifact](https://github.com/RuiCostafrg/rmut/actions/runs/46102469764).
The hosted regression requires both tools to report all 396 edits with an empty
inventory differential.

The hosted regression also reports and checks Stryker's block-filter decisions.
It takes the original spans from the raw report and reconstructs the eligible
mutants before the block filter ran. An ignored nested block is eligible for
containment if this filter itself ignored it. A block rejected by instrumented
compilation cannot be ignored by the filter. This replay accounts for 93
ignored blocks, four compile errors and three executed blocks.

Fresh compilation cannot substitute for Stryker's eligibility evidence. On the
pinned run, ignoring every block containing an edit would incorrectly ignore
all four Stryker compile errors. Keeping blocks that fail fresh compilation
instead would miss 36 of the 93 ignored blocks. The audit records the observed
eligibility independently of the outcome differential. The benchmark gate
still requires matching outcomes and SmartEnum stays comparison-only.

#### Independent block compilation probes

`--discovery stryker --block-probes compile` independently builds the
original test project with guarded block alternatives. A guard leaves the
original block reachable and provides an empty branch. Each file starts
with one group. On a compiler rejection, Rmut splits the group and rebuilds
both subsets. Logs retain every group, its stable IDs, and its diagnostics.
Fresh or switched evaluation still produces the regular per-edit outcomes.

Probes are optional for ordinary mutation evaluation and required when collecting
the independent block classification. `--block-probes compile-private-server`
runs the same isolated SDK builds using a private compiler server for supported
projects. Unsupported inputs or uncertain build results use the ordinary probe.
The hosted probe comparison verifies the complete group classifications and all
raw mutation outcomes before interpreting the wall, CPU, and peak memory
measurements. The probes-off measurement is a separate workload.

The runtime stack is checked against an independent fresh run on every raw
outcome. For a future Stryker performance comparison, pin the runtime stack
and the reported-outcome policy from PR #33 together. Verify the policy against
the full source-edit inventory and keep raw outcomes in the evidence. Include
any classification work required by the policy in the measured command, and
keep optional diagnostic probes outside that measurement.

The probe does not consume Stryker data. Its compilation result is evidence
for the guard shape being tried, and it does not yet authorize ignoring a
block. Stryker also changes method epilogues and compiles expression edits
alongside block edits. Both differences can affect definite assignment and
rollback. SmartEnum remains comparison-only while the reports disagree.

The pinned Stryker 5.1.0 block orchestrator emits a guarded original branch
followed by a typed default return for both `SmartEnumThen.Then` (ignored)
and `SmartEnum.GetValueComparer` (killed). Without that exit, the independent
guard fails both small reproductions with CS0161. Adding the exit compiles
both. Rmut's probe includes this exit for ordinary methods whose original
body ends in a value return. Mixed mutation rollback still needs its own
eligibility evidence.

The follow-up probe also compiles direct declaration-pattern conditions
alongside their nearest enclosing block mutant. A rejected mixed probe is
retried with only the nested edit. The logs identify both IDs in the mixed
group and the remaining ID in isolation, with diagnostics for each build.
Guarded ordinary methods also assign default values to out parameters on
the empty path. These are compilation experiments. The normal test pass
still records the raw outcomes of every discovered edit.

The next probe extends default exits to local functions, operators, and
lambdas that end in a value return. These cover the five remaining
rejections in the block-only run: the dictionary lambda, two `FromName`
local functions, and two equality operators. The remaining standalone
compilation failures in `SmartEnum.FromValue` are definite-assignment
errors for `result` when either assignment branch is removed.

For the declaration-pattern diagnostics in `SmartEnumNameAttribute`,
the mixed probe now includes the compatible block alternatives in the
entire enclosing method. This includes the `GetValidSmartEnumNames`
method body as well as its loop body. Stryker's rollback implementation
can expand a diagnostic to all annotated block alternatives in its
enclosing member. The independent probe logs the grouped and isolated
builds as evidence. It does not classify members as rolled back merely
because the isolated pattern fails.

Stryker's emitted scope for `IsValid` puts the pattern declaration and the
subsequent return using `name` in each guarded branch. The probe likewise
copies the rest of the lexical block into both branches. This preserves
the declaration's scope and lets the compiler judge definite assignment
on the mutated path. The probe still leaves rollback and production
block-ignore decisions to a later, verified attribution policy.

The hosted differential now records each mismatch with both tools' edit IDs,
the original Stryker location, and the independent Rmut probe evidence.
A diagnostic block candidate requires a successful guarded build and a
contained edit with a killed or survived outcome. Rejected mixed groups
are excluded from candidacy. Stryker results are joined afterward for
verification, never supplied to Rmut.

On the existing pinned run, this identifies 92 of 93 ignored blocks without
an extra candidate. The remaining ignored block is the loop body at line 80
in `SmartEnumNameAttribute.cs` (Stryker mutant 142). It shares the failing
mixed group with the enclosing method and the declaration-pattern edit.
The group failure is insufficient to distinguish the loop from the method.
The diagnostic candidates do not change raw outcomes or benchmark eligibility.

Use `--discovery stryker --block-probes ignore` to apply the conservative
block policy to the CLI report. A successful guarded build and a contained
completed edit are required, and a rejected mixed group prevents ignoring
its members. The JSON report records the original outcome as `rawOutcome`
for each ignored block and preserves its original diagnostics. The mode
still evaluates the full inventory before classifying it. It makes no
runtime savings claim. The hosted comparison checks the raw differential
and independently verifies the reported ignored IDs.

With block probes enabled, Rmut retries a rejected empty callable body or
removed terminal throw with a default return when the compiler reports
only CS0161. Block retries require a successful guarded build, and any
edit in a rejected mixed group is withheld. The original source edit, ID, build outcome and diagnostics
remain in the report. The retry supplies the reported outcome only when
the tests complete. An explicit VSTest host crash is reported separately
from a deadline timeout, with the original runner outcome retained.

`--discovery stryker --compatibility stryker` reports a confirmed VSTest host
crash as `timedOut` for comparison with Stryker's incomplete-session outcome.
The report retains the original `runnerError` in `rawOutcome` and the crash
diagnostic in `details`. Generic infrastructure failures remain
`runnerError`. Hosted conformance checks the compatibility outcomes for
unfinished statuses separately from the preserved raw differential.

The two collateral rollback differences involve integer expressions
`enumList.Count - 1` and `enumList.Count > 1`. Stryker compiles an intervening
conditional whose LINQ branch substitutes the method group `enumList.Sum`
for the integer-valued property, making the enclosing arithmetic or
comparison expression ill-typed. Its rollback log names both alternatives
in each group. Rmut's single-edit builds do not encounter that interaction.
The compatibility mode leaves these results and the uncertain loop result
as observed until independent rollback attribution is available.

The pinned Stryker rollback fixture emits CS0019 over the binary expression
and CS0173 over the inner LINQ conditional. It rolls back the LINQ selector
and the first operator selector, leaving the second relational alternative.
Compatibility mode tests that same grouping when a direct member edit
fails alone and its enclosing operator edit completes. It reports the
operator rollback only if the independent mixed compiler probe emits
both diagnostics. The original outcome and details remain available.

For a declaration-pattern group, a previously compiled loop block can
remain eligible if removing it cannot erase an explicit assignment or
control-flow exit, and the isolated pattern probe repeats the same CS0165
for the same local. The enclosing callable is still withheld. Hosted
conformance requires all 93 ignore identities, all 396 reported outcomes,
and zero unfinished compatibility outcomes.


### Parity-gated SmartEnum resource runs

The matched workflow packages Rmut with the optimized runtime and opt-in
reported-outcome policy. It compares all 396 edit identities and reported
outcomes with stock Stryker.NET 5.1.0 before calculating resource ratios.
The raw Rmut records, raw differential, and diagnostic reasons accompany
each pair. Both tools request two workers with the same CPU affinity.
Stryker uses full test execution with coverage analysis, mixing, and bail
disabled. Each installed invocation has its own wall, CPU, and peak memory
measurement. Required classification and retry builds are inside those
measurements. The production-edit variant changes an exception message before
running the full suite from a clean workspace.
