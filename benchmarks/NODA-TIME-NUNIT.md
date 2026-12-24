# Noda Time NUnit workload

The workload is pinned to [Noda Time’s SharpCompress removal commit](https://github.com/nodatime/nodatime/tree/769ee7b1a2895b693245263f7824b1048edb768d). It mutates the full `Tokens.cs` lexer in the TZDB compiler and uses the complete upstream `NodaTime.TzdbCompiler.Test` NUnit project at net10.0. The lexer handles empty input, quoted words, whitespace and token boundaries. Its dedicated tests and the parser integration tests exercise the production lexer. Both tools build the original project graph, including upstream build imports, signing, resources and dependencies.

The 3.3.0 tag makes NuGet audit warnings fatal for the compiler’s SharpCompress dependency. The selected upstream commit removes that dependency while leaving the lexer and its test project intact.

Two candidates were evaluated before timing. `ZoneYearOffset` required 43 individual builds with Rmut's safe execution rules. The `Transition` preflight found that stock Stryker's filtered VSTest run did not complete its baseline after unfiltered discovery. Rmut also reported a stack overflow from a recursively mutated operator and a compiler error from a mutation that invalidated pattern-variable assignment. The smaller upstream compiler test project needs no filter.

The production edit preallocates four entries in the lexer's token list. It changes the allocation path while preserving token results and leaves all mutation operators available. No tests or build settings change between the seed and edited samples.

The comparison uses the common operator set, one mutation worker per tool, Stryker.NET 5.1.0 with its normal coverage analysis, bail, and mixing settings, and an installed Rmut package from this branch. Before interpreting timing, require equivalent per-mutant identities and terminal outcomes, retain all surviving mutants, and verify that the edited runs match fresh controls. The hosted measurement uses five alternating pairs and one warmup, with cgroup CPU usage and peak memory. A difference smaller than the spread or a difference without an identified limiter is inconclusive.

For parity with Stryker, Rmut opts into relational reversals in addition to its default boundary changes. The lexer has one relational site, so both tools execute its `<` to `>` and `<` to `<=` mutants. The raw Stryker audit also retains its out-of-scope LINQ candidates that fail compilation before the operator filter.

Rmut uses its project-based VSTest path so NUnit and the upstream MSBuild test hooks remain active. Compiler replay and the guarded direct launcher support a narrower project graph. The run log records which mutants used switched execution.

The compile-once run requires an accepted MSBuild project control and one switched log entry for every mutant ID. The lexer getter uses explicit return branches to preserve its Boolean return conversion. Each `if` mutation selects an entire condition so the quote handling and whitespace check retain their respective short-circuit semantics. Each test still uses the upstream NUnit project via VSTest. The pinned source and the production-edit patch are identical to the per-mutant baseline.

The parity pass is also the untimed diagnostic. `RMUT_PROFILE_PHASES=1` records baseline, workspace copies and VSTest command wall times. The MSBuild performance summary records the integrated restore target and build work. The process trace and `testhost-wall.json` record testhost lifetimes independently of NUnit's test-duration totals. The five measured pairs run with profiling disabled.

The baseline-reuse workload opts into `--switched-project-build reuse-baseline`. The workspace snapshot is taken before the baseline tests and restored at the same path so projects retain their resolved assets and intermediates. MSBuild evaluates the original test graph and checks incremental inputs with restore skipped. The switched control must pass and the test output must contain a byte-for-byte copy of the newly instrumented production DLL. If validation fails, Rmut tries a pristine switched build. The benchmark requires the reuse marker before accepting a sample, and its fresh controls omit the opt-in flag.

The untimed diagnostic records the original and switched MSBuild wall times, actual `Csc` invocation counts, and compiler output names where MSBuild logs them. The matched timing jobs retain the unmodified upstream project and test inputs and run without diagnostics.

The private-compiler trial compares the same baseline-reuse path with standalone and private Roslyn compilation of the original project graph. `--switched-project-compiler private-server` passes the existing Rmut-owned shared compilation ID to MSBuild and stops the server before running NUnit. The switched build keeps its standalone single-compiler invocation. A failed private build retries from a pristine workspace after shutdown. The benchmark requires server-backed original compiler invocations in the diagnostic and a clean shutdown in every candidate sample. The testhost trace and workspace timings cover the original, switched control, and mutant tests. Every process still launches through the upstream NUnit project.

The first-build trial adds `--switched-original-build without-analyzers`. It is off by default and needs `--switched-project-build reuse-baseline`. The option changes only the build of the original projects: Rmut passes `-p:RunAnalyzers=false` and `-maxcpucount:1`. The instrumented build and every fresh build keep their normal command, with analyzers and the normal node count.

The SDK marks a build without analyzers with `*.BuildWithSkipAnalyzers` files, so that the next build with analyzers compiles every project again. That costs more than the option saves. Rmut deletes these files from its private copy after the original build. It never touches your own files, and it keeps the normal build if your project already contains such a file. The instrumented build then compiles, with analyzers, only the project whose source changed. **With this option, the analyzers of your other projects never run**, and that includes the test project. There are two exceptions. A project compiles again, with analyzers, if the instrumented code changes the reference assembly it uses. Mutants that need a fresh build also compile everything with analyzers.
Rmut writes one log line when it applies the option.

Know these two things before you use it:

- An analyzer error that breaks your own build no longer stops Rmut. The baseline can pass although `dotnet build` fails. If the error is in the mutated project, its mutants are reported as build failures, because the instrumented and fresh builds still run analyzers. If the error is in another project, only mutants that need a fresh build are.
- Stryker.NET builds with analyzers on. Part of the time saved in a comparison comes from work that Rmut skips and Stryker.NET does.

A command-line property overrides every project, including one that sets it on purpose. Rmut therefore keeps the normal build, and logs the reason, when the environment, a project or an imported file outside the SDK mentions `RunAnalyzers` or `RunAnalyzersDuringBuild`. It does the same when it cannot follow an import: an import outside the checkout, a path built from an unknown property, a project SDK that is not part of .NET, a changed `MSBuildSDKsPath` or similar setting, or a `Directory.Build.rsp` with options. Packages are known only after restore, so Rmut checks their build files after the build. If a package mentions the property, or the build without analyzers fails, Rmut restores a clean copy and uses the normal build.

With `--switched-project-compiler private-server`, the option also stops the private compiler after each project with more than 100 source files, and MSBuild starts a new one for the next project. The server keeps the memory of the largest project it compiled, and that would otherwise add to the peak at the end of the build. Rmut logs each restart.

`nodatime-first-build-a.json` measures this option alone. `nodatime-first-build-b.json` adds the private compiler. `nodatime-first-build-c.json` combines the option with `--project-build-artifacts` for the edited workload. There, a complete Rmut run on the original source fills the artifact directory, and Stryker.NET fills its baseline from the original source in the same way. Neither seeding run is timed or measured, for either tool. The timed run starts from the edited source. In an untimed step, `original_build_outputs.py` takes the build arguments that Rmut logged, builds at one path with and without the option, and compares every file in the test output directory. Any difference fails the benchmark.

Compare each variant to its own matched Stryker pairs. A shift that fits inside the observed spread is inconclusive, and results from separate jobs may reflect host differences. Retain the standalone measurements if the private trial cannot establish a meaningful improvement in both scenarios.

The seeded-artifact trial adds `--project-build-artifacts DIRECTORY` to the edited workload. It requires a scoped source file and the complete external-input manifest. Use an artifact directory outside the checkout. The supported edit changes only that source file. Project evaluation and restore must be independent of that file's contents. Source files, signing inputs, imported build files, and declared external inputs participate in the boundary. The key also binds the selected SDK, runtime and reference packs, environment, graph configuration, and restored package contents. Files under the seed are hashed before reuse. An exclusive lease protects the seed and its fixed private build path.

Rmut publishes pre-test build artifacts only after the seed baseline passes. It restores them at their original path and writes the edited source with a new timestamp. MSBuild still evaluates the project graph and runs restore. Rmut accepts reuse only if the production DLL changed and its copy in the test output matches. It then runs the full NUnit baseline and uses the existing switched-DLL validation for mutant execution. Independent fresh controls remove the artifact option. Separate controls change dependency source, select a second installed SDK, change the signing key path while retaining the strong name, and change an imported target input. They require a pristine four-compiler baseline and compare all mutant outcomes with an independently clean build.

The seeded-artifact job also runs the unseeded standalone workload on the same runner and CPU affinity, with identical Stryker and fresh-control checks. The two sets run in sequence and each has its own warmup and alternating tool order.

The seeded direct-launch trial keeps the project baseline, original and switched MSBuild builds, and the project-based switched control. Its opt-in is for projects whose mutant test execution needs only VSTest and the built test output. The pinned NUnit project has no custom VSTest targets, filters, or runsettings. The launcher checks its SDK and ambient test settings. Each mutant starts a fresh testhost and writes a TRX. The runner compares the full executed test identities with the project control and retries from a pristine project workspace if direct execution cannot establish a complete result.

The original seeded diagnostics showed about 12 seconds of switched test commands in each 30-second edited sample. The process trace showed a separate project evaluation ahead of each VSTest launch. The direct trial removes that evaluation for the five mutants and requires evidence that every result used the new route. It retains the fresh parity controls and runs the previous seeded project route on the same host as a reference.

## Confirmed results

The option set for each scenario was fixed before its confirming run. Values are Rmut divided by Stryker.NET 5.1.0: the median, then the worst of five pairs. Outcomes matched in every run.

| Scenario | Run | Time (≤0.50) | Peak memory (≤0.80) | CPU (≤0.80) |
| --- | --- | --- | --- | --- |
| Clean, `nodatime-first-build-b.json` | 51417765793 | 0.448 (0.471) | 0.726 (0.752) | 0.423 (0.444) |
| | 51465092369 | 0.459 (0.486) | 0.691 (0.716) | 0.419 (0.447) |
| Edit, `nodatime-first-build-c.json` | 51401267357 | 0.441 (0.465) | 0.673 (0.716) | 0.383 (0.411) |
| | 51465092369 | 0.394 (0.399) | 0.657 (0.666) | 0.331 (0.334) |

Every pair meets every target in two separate runs. Three limits apply. Rmut skips analyzers in the original build and Stryker.NET does not, so part of the gain comes from work that Rmut leaves out. The edit runs start from artifacts filled by an earlier run that is not timed, and Stryker.NET's baseline is filled the same way. The first edit run predates the compiler restart, which the edit options never use.
