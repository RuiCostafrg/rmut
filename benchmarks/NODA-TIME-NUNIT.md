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
