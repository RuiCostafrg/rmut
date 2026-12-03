# Rmut implementation plan

Rmut aims to replace Stryker.NET with a Rust mutation engine delivered as the NuGet tool `rmut`. The existing C# implementation provides an executable correctness reference. Rust will own mutant generation, scheduling, resource accounting and report assembly. Keep managed code at the boundaries that require MSBuild, test discovery or the .NET tool host.

## Release acceptance

Pin [Stryker.NET 5.1.0](https://github.com/stryker-mutator/stryker-net/releases/tag/dotnet-stryker%405.1.0) for the first comparison. Inventory its languages, mutation operators, project and runner support, config and CLI options, coverage and selection, incremental runs, thresholds, exit codes, dashboards and report formats. Track each supported behavior with a fixture and differential result. Document any gap before claiming parity.

Test the installed NuGet tool with MSTest, xUnit and NUnit on both .NET 10 and .NET 11. Each of the six CI jobs must select and record the actual SDK and test target framework, discover and execute a known nonzero set of tests, and verify expected killed and survived mutants. Run with and without Coverlet collection. Verify the coverage report contains the expected production file with both covered and uncovered lines and confirm that enabling collection preserves mutation outcomes. Record the adapter, runner mode and collector version for each passing configuration.

Use a frozen corpus of small and large real projects plus conformance fixtures. Run both installed release tools on the same machine with identical SDK, tests, eligible mutants, worker budget and cache conditions. Compare mutant identities, outcomes and exclusions before comparing costs. Report mismatches and failures. Split clean and incremental runs, alternate tool order, record warmups, at least five measured pairs, raw results and variation. Include restore/build costs consistently.

For each agreed workload, require median elapsed time at most 0.50 times Stryker.NET, peak process-tree memory at most 0.80 times, and total user plus system CPU seconds at most 0.80 times. Use isolated Linux cgroups for peak memory and CPU accounting including short-lived child processes. Record average CPU utilization separately. Report an inconclusive result if noise crosses a gate. These are release targets pending measurement.

## Performance evidence

The figures below are median paired Rmut/Stryker.NET 5.1.0 ratios. Each hosted Linux x64 run used two workers, one warmup pair and five measured pairs. The harness compared individual mutant outcomes and measured the whole process tree.

| Workload | Elapsed | CPU seconds | Peak memory | Result |
| --- | ---: | ---: | ---: | --- |
| [Clean five-mutant xUnit fixture, guarded direct baseline](https://github.com/RuiCostafrg/rmut/actions/runs/46510266007) | 0.478 | 0.547 | 0.609 | All five pairs met all three gates. |
| [Clean fixture replication at the same revision](https://github.com/RuiCostafrg/rmut/actions/runs/46592902187) | 0.420 | 0.545 | 0.620 | All five pairs met all three gates. Elapsed ratios ranged from 0.389 to 0.491. |
| [Incremental fixture, two matched workers](https://github.com/RuiCostafrg/rmut/actions/runs/46432104555) | 0.707 | 0.717 | 0.649 | All five pairs exceeded the elapsed target. CPU and memory passed. |
| [Incremental production edit, guarded direct baseline](https://github.com/RuiCostafrg/rmut/actions/runs/46594269470) | 0.612 | 0.695 | 0.668 | All outcomes matched. Elapsed ratios ranged from 0.526 to 0.689. |
| [Incremental production edit, overlapping cache validation with compiler replay](https://github.com/RuiCostafrg/rmut/actions/runs/46753358974) | 0.623 | 0.642 | 0.625 | All outcomes matched. Only 39–43 ms of validation overlapped with replay in each measured pair. |

The clean fixture exercises an opt-in execution path. A release claim still requires matched clean and incremental evidence on representative upstream code. On SmartEnum, compare each mutant with Stryker after verifying switched execution against isolated fresh execution. On FluentValidation, track failures to compile the upstream comparator separately from performance measurements.

On FluentValidation 11.12.0, both installed tools killed the same two equality edits and one logical edit in `RegularExpressionValidator.cs`. Stryker's raw report lists 19 other edits in that file as excluded by the mutation-type filter. All 140 additional entries in the normalized differential belong to other files, including all 25 compiler failures. Use this evidence only for the selected module and operators. On a runner restricted to two CPUs, one warmup and five alternating clean pairs met all three gates. Median paired ratios were 0.414 elapsed, 0.344 CPU seconds and 0.508 peak memory. The slowest elapsed ratio was 0.497. Both tools ran end to end on the selected module and upstream tests. The Stryker configuration used one worker with coverage analysis, mutant mixing and early exit after a kill disabled. A comparison with normal Stryker execution optimizations enabled remains open. Incremental performance and full-project parity remain open. [Clean benchmark](https://github.com/RuiCostafrg/rmut/actions/runs/46705508485) [Regex-validator conformance artifact](https://github.com/RuiCostafrg/rmut/actions/runs/46695338163)

The [second clean regex-validator run](https://github.com/RuiCostafrg/rmut/actions/runs/46754514774) reproduced the CPU and memory passes. Its elapsed ratio ranged from 0.391 to 0.538 across five equivalent pairs, making the elapsed gate inconclusive on that runner.

The [Noda Time NUnit benchmark](https://github.com/RuiCostafrg/rmut/actions/runs/46900000867) matched all five edits in the Tokens module. Across five pairs per scenario, Rmut/Stryker median paired ratios for elapsed time, CPU seconds and peak memory were 2.898, 3.051 and 0.961 on clean runs and 3.026, 3.210 and 1.003 after a production edit. Both scenarios missed all three targets.

The [Noda Time compile-once run](https://github.com/RuiCostafrg/rmut/actions/runs/46987420275) executed all five edits from one instrumented build and matched the five kills in every pair. Median paired ratios for elapsed time, CPU seconds and peak memory were 1.216, 1.284 and 0.888 on clean runs and 1.460, 1.493 and 1.057 after a production edit. Both scenarios still missed all three targets.

## Next implementation tasks

The getter fix matched 5,240 of 5,315 raw outcomes across all 12 FluentValidation batches. Six previously failing getter edits now compile and are killed as in Stryker. The known intermittent collection-cache edit changed from survived to killed, leaving 75 differences overall. Of these, 54 are edits Stryker rejected at compile time but Rmut reported as ignored, killed or survived. Nine Rmut and seven Stryker timeouts remain in the comparison. [Rmut reports](https://github.com/RuiCostafrg/rmut/actions/runs/47112533442#artifacts) [Stryker reference](https://github.com/RuiCostafrg/rmut/actions/runs/47048663141#artifacts)

For the seeded SmartEnum production patch, the independent stock Stryker reports establish an eight-mutant execution scope in the changed ThrowHelper.cs file. Three were killed and five survived. Across the full report, 368 edits were ignored and 20 failed to compile. Applying changed-file selection to the fresh stock report reproduced each of the 396 seeded stock outcomes. Use this as a check on the installed Rmut run. [Stock seeded and fresh reports](https://github.com/RuiCostafrg/rmut/actions/runs/47110926112#artifacts)

The seeded SmartEnum production-edit trial matched edit identities but stopped before measuring performance. All 275 differing reported outcomes correspond to edits Stryker marked “Removed by since filter”. The pair recorded zero reused outcomes for either tool. Implement and verify the same changed-source selection before retrying this comparison. [Seeded trial and fresh controls](https://github.com/RuiCostafrg/rmut/actions/runs/47110926112#artifacts)

The Noda Time private compiler server matched outcomes in five clean and five incremental pairs. Median elapsed, CPU and peak memory ratios were 0.789, 0.758 and 1.015 clean and 0.884, 0.833 and 1.130 incremental. Only clean CPU met its target. The standalone compiler used less peak memory in both scenarios. Keep the private server experimental while reducing compiler and testhost costs. [Compiler comparison](https://github.com/RuiCostafrg/rmut/actions/runs/47112645961#artifacts)

The 22-edit RegexValidator benchmark exercised 927 upstream tests and produced equivalent clean and production-edit results. Across five measured pairs per scenario, peak memory passed, elapsed time failed and CPU was inconclusive. The separate test-only comparison produced zero equivalent measured pairs. The next performance experiment targets repeated testhost startup while preserving isolated mutant outcomes and a full-suite check for survivors. [Paired benchmark artifacts](https://github.com/RuiCostafrg/rmut/actions/runs/47063592907#artifacts)

| Scenario | Elapsed ratio, median (range) | CPU ratio, median (range) | Peak memory ratio, median (range) |
| --- | --- | --- | --- |
| Clean | 0.971 (0.898–1.017) | 0.793 (0.721–0.837) | 0.684 (0.645–0.702) |
| Production edit | 1.000 (0.935–1.028) | 0.819 (0.737–0.865) | 0.695 (0.664–0.718) |

On the entire FluentValidation 11.12.0 project, changing the mutant-build warning policy reduced raw outcome disagreements from 149 to 80 across the same 5,315 identities. Both tools timed out on seven common identities and Rmut timed out twice more. Eighteen mutants killed by Stryker failed to build under Rmut. Reproduce the compiler diagnostics for these edits before timing the full project. [Stock Stryker report](https://github.com/RuiCostafrg/rmut/actions/runs/47048663141#artifacts) [Rmut batches](https://github.com/RuiCostafrg/rmut/actions/runs/47048663148#artifacts)

The [full SmartEnum benchmark](https://github.com/RuiCostafrg/rmut/actions/runs/47063272297) matched all 396 reported edits and outcomes across five measured pairs for each source revision. Median paired elapsed, CPU and peak memory ratios were 9.332, 6.569 and 1.703 on the original source and 7.190, 5.212 and 2.090 after the production patch. Both workloads started clean. A separate incremental comparison must seed both tools before applying the production edit.

On the original SmartEnum source, the warmup and all five measured pairs each matched 298 of 396 raw Rmut outcomes against Stryker. Compatibility reporting changed 98 outcomes. Of these, 93 were reported as ignored, including one raw timeout. Four changed between build failure and a kill or survival. A stack-overflow testhost crash was reported as a timeout. Track raw and reported agreement separately when evaluating runner changes. [Per-pair reports and test logs](https://github.com/RuiCostafrg/rmut/actions/runs/47063272297#artifacts)

The [isolated collection-cache probe](https://github.com/RuiCostafrg/rmut/actions/runs/47063164066) reproduced both killed and survived outcomes for the exact same string edit at `CollectionPropertyRule.cs:74`. All eight fresh mutant builds succeeded. The full tests killed the edit in one of four trials under strict SDK warnings and two of four with Stryker's warning policy. Both unmutated baselines passed. Track this edit as unstable when interpreting cross-tool outcome differences.

The [Noda Time build-reuse experiment](https://github.com/RuiCostafrg/rmut/actions/runs/47048863277) matched five clean and five production-edit pairs. Median paired elapsed ratios reached 0.893 clean and 1.032 after the edit, both above the 0.500 gate. The [22-edit RegexValidator full-suite experiment](https://github.com/RuiCostafrg/rmut/actions/runs/47048838196) matched all measured clean and production-edit pairs and passed peak memory in both scenarios. Elapsed ratios were 1.319 and 1.425. A separate test-only input had one reported difference: Stryker's since filter ignored the mutant that survived Rmut. That input produced no matched timing.

The [whole-project Stryker reference](https://github.com/RuiCostafrg/rmut/actions/runs/46933700133) covered every FluentValidation edit in a single invocation. It reported 4,187 kills, 471 survivors, 512 ignored edits, 138 compile errors and seven timeouts. Its process exited successfully and its completeness check flagged the timeouts. The [12 Rmut batches](https://github.com/RuiCostafrg/rmut/actions/runs/46933700119) covered the same 5,315 identities. Their comparison found 149 raw outcome differences, including 86 edits where Rmut reported a failed build and Stryker reported a kill or survival. Resolve those compiler differences against the generated code before using this workload for timing.

The [compile-once benchmark](https://github.com/RuiCostafrg/rmut/actions/runs/46833772474) passed all three gates against Stryker with its normal execution optimizations for RegexValidator's three selected edits. Across five equivalent clean pairs, median paired ratios were 0.355 elapsed, 0.297 CPU seconds and 0.597 peak memory. Across five production-edit pairs they were 0.423, 0.347 and 0.632 respectively. Every measured production edit executed all three mutants with zero reused outcomes. The [full discovery inventory](https://github.com/RuiCostafrg/rmut/actions/runs/46833858868) matched all 5,315 edits. The [subsequent all-operator comparison](https://github.com/RuiCostafrg/rmut/actions/runs/46881476789) matched all 22 outcomes with both test projects, recording 18 killed, one survived and three ignored. Timings above cover the three selected edits.

The [incremental RegexValidator benchmark](https://github.com/RuiCostafrg/rmut/actions/runs/46798633895) matched three kills after a production edit in each of five measured pairs with Stryker's normal execution optimizations. Median paired ratios were 0.595 elapsed, 0.498 CPU seconds and 0.633 peak memory. On unchanged inputs and a test-only edit, Stryker loaded its disk baseline and reported the three edits as ignored by its since filter. Its independent fresh runs killed all three, as did Rmut in both scenarios. Keep those two scenarios out of matched timing results until the reported outcomes agree.

1. Build a Rust vertical slice that discovers mutations and drives the existing fixture through the installed NuGet tool. Check per-mutant outcomes against the managed reference and ship the native executable for each validated runtime.
2. Build the Stryker.NET feature inventory, differential fixtures and reproducible process-tree benchmark harness. Establish baseline data before optimizing.
3. Close repository CI and release gaps against typescript-crap, including dependency audits, workflow lint, platform checks, coverage, mutation checks, release provenance and verification of the published package. Keep GitHub protections active throughout.

## Completed managed prototype

1. **Engine** owns src/Rmut.Engine and tests/Rmut.Engine.Tests. Expose Rmut.Engine.MutationEngine.Discover(string path, string source) returning an ordered sequence of mutants with Id, Path, Line, Original, Replacement and MutatedSource properties. Use Roslyn to replace exactly one supported arithmetic, equality, comparison or Boolean token per candidate. Verify stable IDs, one-based locations, comments, strings and distinct mutations on one line.
2. **Runner** owns src/Rmut.Cli and tests/Rmut.Cli.Tests. Reference ../Rmut.Engine/Rmut.Engine.csproj. Implement rmut run --project PATH --test-project PATH and optional --json PATH. Build and run a clean baseline, then run each mutant in an isolated copy. Preserve relative project references and original files. Distinguish test failures, build failures, timeouts and runner errors. Verify killed and survived fixtures plus failing baseline and cancellation. Set PackAsTool, PackageId Rmut and ToolCommandName rmut on the CLI project.
3. **Distribution and integration** owns fixtures, scripts, README and .github/workflows. Add a small consumer fixture, CI build/tests and a Release pack, local-feed tool install and end-to-end invocation. Configure version-tagged NuGet publication only after tests and package smoke checks pass. Document feed identity, credential setup, version mapping and the exact install command. A real release requires the maintainer to configure the NuGet identity and cut a tag.

Integrate engine, runner, then distribution. The first delivery passes when an installed package reports the fixture’s expected kills and survivors from outside the repository. Check all three components together before tagging.

## Follow-on milestones

| Milestone | Depends on | Acceptance gate |
| --- | --- | --- |
| M2 instrumented execution | Fresh runner | Compile switched mutants once. Compare every outcome against isolated fresh execution on static state, initialization and parallel tests. Fall back on unsupported constructs. |
| M3 test selection | M2 and runner discovery | Attribute baseline hits to tests. Run the full suite on ambiguous attribution and compare outcomes with selection disabled. |
| M4 cache | Stable IDs and reports | Separate compilation and outcome caches. Validate baseline each run. Exercise invalidation for source, tests, references, SDK, settings and declared external inputs. |
| M5 resource limits | Reliable cancellation | Bound concurrent workers and process-tree resources. Exercise hung tests and memory pressure. Report exhaustion separately from kills. |
| M6 release evaluation | M2–M5 | Compare fresh, optimized and Stryker.NET on matched fixtures and operators. Record repeated clean and incremental timings, peak memory, mutant counts, outcome differences and environment. Use evidence to choose defaults and document compatibility before stable NuGet release. |
