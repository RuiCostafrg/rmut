<img src="assets/icon.svg" width="64" height="64" alt="">

# Rmut

**Fast mutation testing for C#, with a Rust engine.** Code coverage tells you which lines your tests run. Rmut tells you which bugs they would miss. It changes your code in small ways, such as `>` to `>=`, and runs your tests against each change. A changed copy is called a mutant. If a test fails, the mutant is killed. If every test still passes, the mutant survives, and you have found a gap in your tests.

```sh
dotnet tool install --global Rmut
rmut run --project src/MyApp/MyApp.csproj --test-project tests/MyApp.Tests/MyApp.Tests.csproj
```

## How fast is it?

![Rmut finishes the same mutants 2.3 to 2.9 times as fast as Stryker.NET 5.1.0 on SmartEnum, FluentValidation and Noda Time](https://raw.githubusercontent.com/RuiCostafrg/rmut/main/assets/speed.svg)

We ran Rmut and Stryker.NET 5.1.0 in turns on the same GitHub machines, against three well-known open source libraries. **In all 195 pairs of runs, Rmut was at least 2.1 times as fast, used at least 46% less CPU time and needed at least 20% less memory.**

| Project | What was tested | Stryker.NET | Rmut | Faster | Slowest pair | CPU time | Peak memory |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| SmartEnum | Whole project, 299 mutants | 260.7 s | **102.5 s** | **2.5×** | 2.3× | at least 46% less | at least 20% less |
| SmartEnum | One file after an edit, 8 mutants | 27.4 s | **11.8 s** | **2.3×** | 2.2× | at least 56% less | at least 28% less |
| FluentValidation | One file, 19 mutants | 59.1 s | **25.1 s** | **2.4×** | 2.1× | at least 70% less | at least 40% less |
| FluentValidation | The same file after an edit | 61.8 s | **24.7 s** | **2.5×** | 2.1× | at least 70% less | at least 38% less |
| Noda Time | One file, 5 mutants | 27.7 s | **12.2 s** | **2.3×** | 2.2× | at least 56% less | at least 21% less |
| Noda Time | The same file after an edit | 30.4 s | **10.5 s** | **2.9×** | 2.8× | at least 67% less | at least 29% less |

The times are medians across the machines. "Slowest pair" is Rmut's worst result, and the CPU and memory columns come from the worst pair too. [Every run is linked here](https://github.com/RuiCostafrg/rmut/blob/main/PLAN.md#status-on-27-december-2026).

**Read this before you compare:**

- **The whole-project row does not use Stryker.NET's defaults.** By default, Stryker.NET runs only the tests that cover a mutant. In the SmartEnum rows, that selection and Stryker.NET's early stop were off, so that both tools ran the same tests. With them on, Stryker.NET finished the whole SmartEnum project in about 59 s, and Rmut took 1.6 to 1.9 times as long. [With `--coverage all`](#skipping-mutants-that-no-test-reaches), a later version of Rmut took 0.64 times as long as those defaults. After the edit, Rmut was still about 1.8 times as fast as those defaults. In the FluentValidation and Noda Time rows, Stryker.NET used both.
- **These are Rmut's fast options, not its defaults.** The next section shows them. Except in the whole-project row, Rmut also skipped the code analyzers, which Stryker.NET runs.
- **Both tools used one worker.** The runs are from December 2026, on development builds from before version 0.1.0.

## Make it fast

The default mode builds and tests every mutant separately, which is simple but slow. Start with these options, which the whole-project row used:

```sh
rmut run --project src/MyApp/MyApp.csproj --test-project tests/MyApp.Tests/MyApp.Tests.csproj \
  --discovery stryker --mutant-build method-copies --test-host warm
```

This finds Stryker.NET's kinds of mutants, puts many of them into one build, and runs the tests in a process that stays alive. If your project cannot use a shortcut, Rmut builds those mutants normally and logs why. [Read how the tested assembly differs](#many-mutants-in-one-assembly).

- **To skip mutants that no test reaches,** add [`--coverage all`](#skipping-mutants-that-no-test-reaches).
- **After an edit,** add [`--since-last-run`](#testing-only-what-changed) and [`--last-build reuse`](#reusing-the-last-build) to test only the files you changed.
- **For a signed project,** such as FluentValidation or Noda Time, use the [project build options](#reusing-the-project-build) instead.

## Rmut and Stryker.NET

[Stryker.NET](https://stryker-mutator.io/docs/stryker-net/introduction/) is the established tool and has more features. This table compares Rmut with version 5.1.0.

| | Rmut | Stryker.NET 5.1.0 |
| --- | --- | --- |
| **Speed** | | |
| Many mutants in one build | Yes, optional | Yes |
| Test process that stays alive between mutants | Yes, optional | Yes |
| Tests that killed recent mutants run first | Yes, with `--test-host warm` | Not documented |
| Skips mutants that no test reaches | Yes, optional | Yes |
| Runs only the tests that cover a mutant | No, a mutant survives only after the full suite | Yes |
| Parallel workers | Up to 2, in one mode | Yes |
| **After an edit** | | |
| Tests only what changed | Yes, by comparing every input with the last run | Yes, with Git |
| Reuses the last build and its build failures | Yes, optional | Not documented |
| **Mutants** | | |
| Arithmetic, comparison, logical and bitwise operators | Yes | Yes |
| Statements, blocks, conditions, strings, assignments, initializers and LINQ | Yes, with `--discovery stryker` | Yes |
| Regular expressions, `Math` methods and `checked` | No | Yes |
| Choosing operators, methods or line ranges | Only one source file, with `--mutate-file` | Yes |
| **Trust** | | |
| Verdict rules of the engine proved for every input | [Yes, with Verus](https://github.com/RuiCostafrg/rmut/blob/main/verification/README.md) | Not documented |
| **Projects and reports** | | |
| Test frameworks | xUnit, NUnit and MSTest, through VSTest | The same, and Microsoft.Testing.Platform |
| .NET Framework, or several test projects in one run | No | Yes |
| Reports | Console and JSON | Also HTML, Markdown, dashboard and more |
| Configuration file and score thresholds | No | Yes |
| Homebrew package from the project | Yes | Not documented |

On SmartEnum, Rmut found the same 396 mutants as Stryker.NET, and [all but 8 had the same outcome](https://github.com/RuiCostafrg/rmut/blob/main/benchmarks/STRYKER-5.1.0.md#smartenum-discovery).

## Install and run

Install the .NET 10 or 11 SDK, then install Rmut from NuGet.org or with Homebrew.

```sh
dotnet tool install --global Rmut --source https://api.nuget.org/v3/index.json
brew install RuiCostafrg/tap/rmut
```

The package has a Rust engine for Linux (x64 and arm64, with glibc 2.35 or newer), macOS (Apple silicon and Intel) and Windows (x64). Alpine Linux and Windows on Arm are not supported.

From your project directory, point `rmut` at the production project and its test project.

```sh
rmut run --project src/MyApp/MyApp.csproj --test-project tests/MyApp.Tests/MyApp.Tests.csproj
```

Add `--json report.json` to save the baseline and individual mutant outcomes.

The exit code is 0 when every mutant was killed, survived, ignored or reached by no test. It is 1 when the baseline or the run failed, and also
when any mutant could not be built, timed out or ended with a runner error, even if the run finished. The report says
which mutants those are. It is 2 for options that Rmut does not accept, and 130 when you cancel the run.

Rmut reads the production compiler inputs from the baseline test build when that
build runs on a .NET 10 or newer SDK and compiles the production project once.
It then mutates only code that is active under the build's `#if` symbols, includes
source files that build targets add, and skips files marked `<auto-generated>`.
Rmut stops with a discovery error, before running any mutant, when a production file contains C# syntax its Rust parser does not support. The same happens for conditional compilation (`#if`) when the compiler inputs are not available: on an older SDK, when the build compiles the production project more than once, or with `--switched-compiler private-server-replay`.

### Selecting what to mutate

Use `--mutate-file PATH` to mutate one production source file. Rmut reports a
discovery error when the production build does not compile that file as authored
source. If the test project targets several frameworks, choose one with
`--test-framework net10.0`. The production project may target several frameworks
too, and Rmut mutates the target that this test build uses. `--test-framework`
cannot be combined with `--outcome-cache` or `--switched-compiler private-server-replay`.

### Testing only what changed

`--since-last-run DIRECTORY --cache-inputs MANIFEST` tests only the source files that changed since the last run. It is
off by default. Rmut keeps a record of the inputs of each run that finished in that directory, which must be outside the
workspace. The [manifest](#reuse-mutation-outcomes) lists every external input. The first run tests everything.
The record is `run.json`. If the directory has a file of that name that is not a record, or that is damaged, Rmut leaves
it alone, saves no record and says so.

In the next run, Rmut compares every input with the record. If only source files of the mutated project changed, it
tests the mutants of those files. The mutants of the other files are reported as `ignored` with the reason. The console
and the JSON report, under `partial`, say that it was a partial run, which files changed and how many mutants were not
tested. Rmut tests every file, and logs the reason, when anything else changed: a test, a project file, any other file
of the workspace, a source file that another project also compiles, a deleted source file, a package, the SDK, an
environment variable, an external input, an option or the version of Rmut. The report that the last run wrote with
`--json` does not count as a change, even inside the workspace. Deleting an older report there does.

Know this before you use it:

- **An edit can change the outcome of a mutant in a file that did not change.** A partial run does not find that. Delete
  the directory to test everything again.
- The outcomes of earlier runs are not repeated in the report, and that includes build failures and survivors.
- Rmut cannot tell a mutated project's source file from one that a test reads as data. List such a test's inputs as
  external inputs, or do not use the option.
- **Any changed environment variable makes Rmut test every file.** Variables such as `PWD`, `SHLVL` or a terminal's
  session number can differ between ordinary runs. In GitHub Actions, `GITHUB_RUN_ID` and similar variables differ in
  every run, so there the option tests every file each time. To keep the environment the same, start Rmut with only the
  variables that your build and tests need, for example `env -i PATH="$PATH" HOME="$HOME" rmut run …` on Linux.
  Add `DOTNET_ROOT` if .NET is not in its default directory. The log names the variables that are new or missing. If
  only values changed, it says so but not in which variable, because the record holds the names and just one hash of all
  values together.
  You can also [name variables that Rmut ignores](#ignoring-environment-variables).
- It cannot be combined with `--mutate-file` or `--outcome-cache`, and `--switched-compiler private-server-replay` always
  tests every file.

### Reusing the last build

Three more options help with a run after an edit. All are off by default, and they work with `--mutant-build in-memory`
or `method-copies`.

- `--last-build reuse` needs `--since-last-run`. Rmut also keeps the original build in that directory, and the next run
  lets MSBuild compile only what the edit changed. It does so only if a partial run is possible and no file of the kept
  build changed. In any other case it builds from the start and logs the reason. The kept build takes as much
  disk space as the workspace with its `bin` and `obj` directories. Rmut writes and replaces it in `rmut-last-build`
  inside that directory, briefly also in `rmut-last-build-new`, and marks both as its own with `rmut-last-build.owner`.
  If one of them exists without that file, Rmut leaves it alone, does not keep the build and says so.
- `--original-build without-analyzers` does not run code analyzers in the original build. Read
  [what that means](#reusing-the-project-build) before you use it.
- `--last-build-failures reuse` needs `--since-last-run`. Mutants of unchanged files that did not compile in the last run
  are reported as build failures again, with `"reused": true` in the JSON report, and not as `ignored`. Rmut does this
  only if the edit changed nothing except the bodies of methods and properties, because anything else, such as a
  signature, a constant, an attribute or a `global using`, can decide whether another file compiles. The project
  must also not treat warnings as errors, apart from the two that the SDK always does. As in a full run, build failures
  set the exit code to 1.

None of these options needs the others. `--last-build reuse` alone still runs the analyzers. It also does not restore packages
again, so a floating package version stays the same until a full build.

The last build is reused only while [the environment stays the same](#testing-only-what-changed). Stryker.NET runs the
analyzers in its build. If you skip them in Rmut, keep running them in your normal build.

After an edit of one SmartEnum file, on six GitHub machines with two CPUs and five pairs of runs each, Rmut took this
share of Stryker.NET 5.1.0's time and peak memory with the last build and its failures reused:

| Analyzers | Time, medians of the machines | Time, worst pair | Peak memory |
| --- | --- | --- | --- |
| Skipped | 0.45 to 0.48 | 0.56 | 0.58 to 0.69 |
| Run | 0.50 to 0.53 | 0.58 | 0.71 to 0.86 |

The project aims for at most 0.50 of the time and 0.80 of the memory in every pair. With analyzers, runs miss the time
limit, and on some machines the memory limit too.

### One more thread for the tests

`--test-threads extra` starts the test processes with one more thread pool thread than the CPUs they may use. Without it,
the xUnit adapter can block every pool thread, and the tests then wait up to about a second until .NET adds another. That
happens mostly on machines with few CPUs. The option is off by default. It works with `--mutant-build in-memory` or
`method-copies`, where it covers `dotnet test` and the warm test process, and with `--switched-baseline direct`, where it
covers the original baseline test and the warm test process. `--switched-baseline-threads` is the older name.

**A test that fails only when the pool is short of threads can pass, and Rmut would then miss that failure.** Under
`dotnet test`, tests can also see the `DOTNET_ThreadPool_ForceMinWorkerThreads` variable. Only the test processes get the
setting. Rmut leaves a thread pool alone that you configure in the environment, in the test project's runtime
configuration or in a `.runsettings` file of the workspace. If the baseline does not pass with the extra thread, Rmut
starts over, and the whole second run uses the default. The console and the JSON report, under `testThreads`, say which
setting the run used and why.

After an edit of one SmartEnum file, on six GitHub machines with two CPUs and 30 pairs of runs, Rmut took 0.47 to 0.49 of
Stryker.NET's time without this option and 0.40 to 0.43 with it (medians of each machine). The worst pair was 0.50 without
it and 0.43 with it. Both used the options for the last build and skipped the analyzers. Stryker.NET hardly gained from
the same extra thread.

Two later runs ([1](https://github.com/RuiCostafrg/rmut/actions/runs/52165857522), [2](https://github.com/RuiCostafrg/rmut/actions/runs/52165875309)) measured the same edit
with the same options on 12 machines and in 60 pairs. Rmut took 0.42 to 0.43 of Stryker.NET's time (medians of each
machine), and 0.45 in the worst pair. Stryker.NET ran there without its coverage analysis and early stop. Against its
default settings, Rmut took 0.55 to 0.56 of the time.

### Discovery modes

Use `--discovery stryker` to opt into the broader Rust discovery profile used
for SmartEnum conformance. It adds block and statement removal, pattern
negation, condition and boolean negation, string replacement, and additional
unary, update and bitwise operators, plus conditional forcing, LINQ member
substitutions and initializer removal. The default `--discovery binary` selects
the binary operator inventory, including both Stryker relational alternatives
for each of `<`, `<=`, `>` and `>=`. Runs on older versions with one
alternative per comparison can report fewer mutants.

Like Stryker.NET, this profile reports the removal of a block as `ignored` when a mutant inside that
block was tested. An ignored mutant does not change the exit code. If a method must return a value, Rmut
removes its body by returning `default`, so that the mutant compiles.

Switched execution also covers these edits of the profile: a removed constructor body, a removed
body that returns `default`, a removed call statement, string literals in such a call or in a
`string` property, a returned `true` or `false`, and the negations in a supported condition. The other
edits run in fresh mode, including when switched execution is requested. See the
[SmartEnum comparison](benchmarks/STRYKER-5.1.0.md#smartenum-discovery) for
the remaining inventory and outcome gaps.

### Execution modes

Fresh execution is the default. It copies the workspace, restores and builds the test project and its references, and runs the full suite for each mutant.

Use `--execution switched` to opt into compiling supported mutations together. Rmut switches supported single-line expressions over built-in operands in expression-bodied methods. With default discovery, it also switches the same expressions in method bodies containing only a single return statement. It supports integer arithmetic chains made from `int` parameters and decimal integer literals, simple integer comparisons, and logical operators over two `bool` parameters. It also switches a whole `if` condition, or an expression-bodied `bool` property, that compares two names or literals. A condition may instead combine two names or calls, with or without `!`, by `&&` or `||`. The condition must fit on one line and must not assign a variable. A separate test process selects one mutation at startup and runs the full suite in a private copy of the build. Unsupported mutations, failed instrumented builds or control runs, and indeterminate switched results use fresh execution.

For single-target VSTest projects with a self-contained test configuration, pass
`--switched-test-assembly bin/Debug/net10.0/Example.Tests.dll` to run the switched
control and mutants directly from a built DLL. The path is relative to the test
project directory and must point to a DLL written by the build. Use this option when running the DLL directly executes the
same suite as running the project. Projects that configure runsettings, filters,
adapters, or test targets through MSBuild should use project-based execution.
The original baseline and fresh fallback still run through the test project.

Three more options make runs with `--switched-test-assembly` faster. All are off by default.

`--test-host warm` runs the mutants in one test process that stays alive,
instead of starting a process for each. Every mutant loads its own copy of your assemblies, so
their static state starts clean. The original baseline still runs in its own process. If the warm
process cannot give a clear result, for example because a mutant crashed it or a test
timed out, Rmut runs that mutant in a new process and says so in the log. The tests that
killed the last mutants run first, with the other tests of their classes. For the first mutant,
and only when one file is mutated, the test class named after that file runs first: for
`Calculator.cs` that is `CalculatorTests`, `CalculatorTest`, `CalculatorSpecs` or
`CalculatorSpec`, with at most 50 tests. The log names the class. If none of these tests fails,
the full suite decides, so this order only saves time. With xUnit v2, Rmut looks for these first
tests only in their own classes, because listing every test takes longer than running a few. They
must first pass that way without a mutant. A project with its own xUnit test framework, or with
an `xunit.runner.json` setting that Rmut does not know, lists every test. After every 50 kills, and
after the last mutant, Rmut runs the unchanged tests once more in that process. If they do not
pass, it starts over without the warm host. If the process ends before such a check, the mutants
killed since the last check run again, starting with the tests that killed them. State that .NET itself keeps, and files outside the
workspace copy, can still pass from one mutant to the next. See
the [known gaps](src/Rmut.TestHost/README.md#known-gaps). The option was called `--switched-test-host` before, and that
name still works.

`--switched-build split` lowers peak memory. MSBuild and the compiler run one after the other
instead of being in memory together. MSBuild then finishes the build and must accept the compiled files as up to
date. If it does not, Rmut starts over with the normal build. The option needs
`--switched-compiler private-server-replay --switched-replay-process before-baseline-test`.

With `--switched-baseline direct`, you can also use [`--test-threads extra`](#one-more-thread-for-the-tests).

### Reusing the project build

These options are for projects that must be built and tested through their project file.
They work with `--execution switched` and without `--switched-test-assembly`. All are off by default.
`--original-build` also works with `--mutant-build in-memory` or `method-copies`.

- `--switched-project-build reuse-baseline` lets MSBuild build the instrumented source on top of the original
  build, so it compiles only what changed. Rmut checks that the tests use the new assembly. If they
  do not, it builds in a clean copy and logs the reason. `--test-host warm` works with this option too.
- `--switched-project-compiler private-server` lets the original build share one compiler process, which
  Rmut stops before the tests run.
- `--original-build without-analyzers` (older name `--switched-original-build`) builds the original projects
  without code analyzers and on one MSBuild node. Together with the private compiler, Rmut also restarts that compiler after each
  project with more than 150 source files, because it never gives memory back.
- `--project-build-artifacts DIRECTORY` keeps the original build for the next run. It needs `--mutate-file` and a
  `--cache-inputs` file that lists every external input. The next run reuses the build only if nothing
  except that one source file changed. Use a directory outside the checkout.

Know this before you use `without-analyzers`:

- **The analyzers of projects without mutants never run**, and that includes the test project. The instrumented
  build and every fresh build still run them for what they compile.
- The baseline can pass although `dotnet build` fails on an analyzer error. If the error is in the
  mutated project, Rmut reports its mutants as build failures.
- Rmut keeps the normal build, and logs the reason, when a project, a package or the environment
  mentions `RunAnalyzers` or `RunAnalyzersDuringBuild`, or when it cannot follow an import.

Switched builds that use compiler replay or reuse the baseline project build read the selector inline to preserve
the reference assembly. Other switched builds add an internal static class to each instrumented file.
When .NET initializes that class, it reads the run’s
`RMUT_MUTANT_…` environment variable and caches the value for the lifetime of the load context. Different files
can read the selector at different times, so leave it unchanged throughout the run. Each mutant gets a fresh
process or a separate load context in the warm host.

Use switched mode with relocatable SDK-style builds and tests that exercise runtime behavior. Use fresh execution if your build inspects source bodies, embeds absolute workspace paths, or your tests rely on uninstrumented source or assembly contents.

Use `--execution switched --switched-test-assembly RELATIVE_DLL --switched-workers 2 --switched-tests-isolated true` only when concurrent test
runs can safely share the same machine. Each mutant gets a private workspace and
test process. The suite must isolate resources outside that workspace, including
fixed ports, absolute paths, and databases. Use one worker if isolation is uncertain.

### Building mutants in memory

`--mutant-build in-memory` replaces most of the builds in fresh execution. It is off by default. Rmut builds the
original projects as usual. A separate process then keeps the mutated project in memory, using the compiler of the SDK
that built it, and compiles only the changed file of each mutant again. Rmut compiles all mutants first and then ends
that process, so it takes no memory while the tests run. For each mutant, Rmut puts the new assembly and symbol file
into a copy of the original build and runs the full suite there in a new process, as it does without the option. The
compiled mutants take up to about 256 MB in the temporary directory. When there are more, Rmut compiles the rest
later.

In every run, Rmut first compiles the unchanged project this way. The assembly, the symbol file, the reference
assembly and the documentation file must be byte for byte the ones that MSBuild wrote. If they are not, every mutant
gets a normal build. The same happens, and the log gives the reason, when the project:

- is not a library
- uses a compiler option that Rmut does not know, such as one for an icon or a Windows manifest. Signing, resources and
  embedded symbols are fine.
- has a resource file (`.resx`) that stores the content of other files
- has a build step that Rmut does not know, in any project of the build, such as one that runs a command or changes
  the assembly, or defines a build step inside a project file
- lets MSBuild treat a warning as an error without telling the compiler, such as with `MSBuildTreatWarningsAsErrors`,
  or with `-warnaserror` in a `Directory.Build.rsp`. `WarningsAsErrors` and `TreatWarningsAsErrors` are fine.
- selects another compiler with `CscToolPath` or `CscToolExe`
- writes no symbols, or not in the portable format

The build may compile the project for several target frameworks, for example because another project uses it too. Rmut
then mutates the one that the tests load, and compiles each mutant for the others as well, as a normal build does.

A single mutant gets a normal build, and the log says why, when it:

- changes the reference assembly. Public constants and default values of parameters are copied into the projects that
  use them.
- changes which libraries the assembly uses
- triggers a warning that the project treats as an error, or an error from a code analyzer
- is in a file that another compile uses too, or that the build copies
- gives no clear result. Running into the time limit is a clear result, and so is a test process that crashes after
  the tests have started. Rmut recognizes that crash by the English message of `dotnet test`.

With `--test-host warm`, the tests of these mutants also run in one process that stays alive. Rmut puts the files of
each mutant into that process's copy of the build. Every run of the original code gets the original files back first.
After each run, Rmut checks that the tests used the assembly it had put there, and not an earlier one. When the warm
process gives no clear result, or a file cannot be replaced, the same mutant runs in a new process, and with a normal
build if that is not clear either.

A mutant that does not compile is reported as a build failure without a normal build, but only for errors that no
project setting can turn off. Rmut searches the project's own files, but not the files of packages or MSBuild files
installed for the user, for properties that read a file and for build steps defined inside them. It does not know what
an extra MSBuild logger does either. The option needs the .NET 10 SDK or later, and cannot be combined with switched
execution or the outcome cache.

### Many mutants in one assembly

`--mutant-build method-copies` goes one step further than `in-memory`. It is off by default, and it needs
`--test-host warm`. Rmut compiles the project once with a copy of each method for every mutant in it. An environment
variable selects the mutant, so most mutants need no compile of their own.

**The assembly that the tests run is then not the one that a normal build makes.** With `in-memory`, the original
assembly is byte for byte the normal one. With method copies, tests can see these differences:

- extra private methods such as `Add__rmut12`, an extra internal class `RmutSwitch`, and other names for the types
  that the compiler makes for lambdas
- another method name, and one more call, in the stack trace of a mutant. The line numbers stay the same.
- an environment variable whose name starts with `RMUT_MUTANT_`
- the original source file on disk, also while a mutant runs
- the original code in another process that a test starts without the environment of the test process. A mutant that only
  such a process would detect can then survive although the tests would kill it.
- another size and speed of each mutated method
- the same assembly and symbols inside the NuGet package, when the build makes one. The other files in the package stay
  as they are. This happens only in Rmut's temporary copy of the build, never in the project's own folders.

Rmut guards against these differences:

- The assembly with no mutant selected must pass the full suite, with as many tests as the original, before any mutant
  counts. If it does not, every mutant gets its own compile, as with `in-memory`.
- Only ordinary methods, operators, conversions and instance constructors of classes and structs get copies. Every
  other mutant gets its own compile, and the log gives the reason. Examples are properties, field initializers, async
  methods, iterators, static constructors, methods with an attribute other than `MethodImpl` or `SuppressMessage`,
  methods that contain `#if`, and methods that read the stack or ask for the name of their caller. A method elsewhere
  that reads the stack when a copy calls it is not noticed.
- A copy that does not compile is left out, and the mutant's own compile decides whether it is a build failure.
- A mutant that crashes the test process or gives no clear result runs again with its own compile, because the extra
  call can use up the stack earlier.
- A mutant that makes a method call itself where the original does not, such as `!(left == right)` changed to
  `!(left != right)` inside `operator !=`, usually never returns. Rmut compiles it on its own together with the others. When it
  has to be tested, it runs in a fresh process, so that it does not end the warm one. Rmut finds only direct calls.
- A project that treats warnings as errors, or that has an active analyzer rule that can stop the build, gets no
  copies. The few such rules that are active in every .NET project are fine, and Rmut also checks the assembly with
  the copies against them.

Every limit of `in-memory` applies here too. A project also gets no copies when the build compiles it for several target
frameworks, or when it uses a source generator that is not part of .NET, because that could copy the code of a method
elsewhere. Each mutant then gets its own compile in memory. FluentValidation and Noda Time are such projects. They also
treat warnings as errors.

### Skipping mutants that no test reaches

`--coverage all` finds the mutants whose code no test runs, and reports them as `noCoverage` without testing them. It is
off by default, and it needs `--mutant-build method-copies`. A test cannot detect such a mutant, so Rmut would report it as
a survivor without this option.

When a project can use method copies, Rmut runs the full suite once on the original code in the warm process before the
first mutant. It does that without the option too. A project that cannot use them gets no record,
and Rmut tests every mutant. With it, the original code also records which of the places with a mutant it reaches. That includes code
that runs before the first test, such as static initialization, and processes that inherit the environment of the tests.
A place is one statement, or a whole method when the statement is not certain.

Rmut skips a mutant only when that run passed and never reached its place. In every other case it tests the mutant as
before: tests that killed recent mutants run first, and **only the full suite can say that a mutant survives**. Rmut does
not leave out tests that did not reach a mutant, because one test can leave something behind that makes another one fail.
These mutants are always tested:

- mutants without a method copy, such as those in properties and async methods
- every mutant, when nothing was recorded, for example because a test removed the environment variables first. The log
  says so.

On SmartEnum, no test reaches 189 of the 299 mutants that Rmut tests otherwise. We compared this mode with Stryker.NET 5.1.0
and its default test selection and early stop, both with one worker, in
[15 pairs of runs on three machines](https://github.com/RuiCostafrg/rmut/actions/runs/53129297412). Rmut took 0.64 times as
long (0.68 in the worst pair), with 0.73 times the CPU time and 0.73 times the memory. Both tools killed 86 mutants.
[Version 0.2.0](https://github.com/RuiCostafrg/rmut/actions/runs/53032034062) took 0.81 times as long.

The record comes from one run. If your tests reach other code from run to run, such as with random input, a mutant can be
reported as `noCoverage` although another run would reach it. With this option, the original methods also contain calls
to `RmutSwitch.Hit`, and tests can see a second environment variable that ends with `_HITS`.

Tests compare method copies with normal builds. The [proof](verification/README.md) does not cover them.

## Verify a local package

Run these commands from the repository root with the .NET 10 SDK, Cargo, a C compiler, Bash, and jq.

```sh
feed="$(mktemp -d)"
dotnet pack src/Rmut.Cli/Rmut.Cli.csproj --configuration Release \
  -p:PackageVersion=0.0.0-ci --output "$feed"
bash scripts/smoke-package.sh "$feed" 0.0.0-ci
```

The smoke test installs the package from the local feed and runs it from a temporary consumer directory. It compares fresh and switched execution and checks that all three mutants used the switched build. The fixture expects `+` changed to `-` to be killed and both replacements of `>` (`<` and `>=`) to survive.

The installed-package smoke test passed with .NET SDK 10.0.404, xUnit 2.9.3, and VSTest 18.12.0 on Linux ARM64. The local PRoot environment required setting `VSTestConsolePath` to the 18.12.0 console from `Microsoft.TestPlatform.CLI` to work around SDK-bundled VSTest host detection. [VSTest host detection issue](https://github.com/microsoft/vstest/issues/16446)

## CI checks

The required `verify` check joins workflow lint, NuGet advisory audit, line coverage,
mutation testing, and build and installed-tool tests on Linux x64 and ARM64 and
Windows x64. Hosted macOS runners are scarce, so the macOS ARM64 tests run weekly,
on manual runs and for every release tag, but not on pull requests or on `main`. A
release is published only when they pass. The advisory audit checks direct and
transitive packages and also runs weekly. CI retains the Cobertura and Stryker.NET reports.
Stryker.NET 5.1.0 mutates the managed discovery engine, and the installed-tool
fixture checks CLI behavior for one killed mutant and one survivor.

The `pdd` check proves two rules of the Rust engine with Verus and tests the built engine over its protocol. See [what it covers](verification/README.md).

The `Performance` workflow fails when a change makes Rmut slower or heavier than the commit it is based on. See [how to read or accept a result](performance/README.md).

## Publish a release

A tag of the form `vMAJOR.MINOR.PATCH` starts a release. The NuGet version is the tag without the leading `v`, so `v0.1.0` becomes `Rmut` version `0.1.0`.

1. **Push the tag** on a commit whose checks on `main` are green. GitHub Actions runs every check again, builds the engines for all systems, tests the installed package on each system except Intel Macs, and attests the package and the Homebrew formula.
2. **Approve the `nuget` environment** in GitHub. The workflow then stages the package on NuGet.org, where it stays private, and publishes the GitHub release that Homebrew installs from. The release may ask for a second approval.
3. **Promote the package on NuGet.org.** Only the owner can do this. A staged package that nobody promotes expires.
4. **Check the public package** with `gh workflow run verify-published.yml --ref main -f version=0.1.0`. It verifies the attestation and the NuGet signature, compares every file with the attested package, and tests the installed tool.

The workflow signs in with [trusted publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing), so no lasting API key exists. The policy on NuGet.org names repository `RuiCostafrg/rmut`, workflow file `ci.yml`, environment `nuget` and package `Rmut`. Its only scope is "Stage packages", so even a compromised workflow cannot publish. The `NUGET_USER` secret of the `nuget` environment holds the owner's NuGet.org profile name.

### Reuse mutation outcomes

For deterministic builds and tests, opt in with `--outcome-cache PATH --cache-inputs MANIFEST`.
Use a writable cache location outside the source workspace and create its parent directory first.
The manifest is JSON with `"complete": true` and an `"externalInputs"` array of files or
directories, resolved relative to the manifest. Include every external file the build or tests
read, such as imported MSBuild settings, native libraries, test data, and user-level tool
configuration. Use an empty array only when all dependencies are covered by the workspace,
resolved NuGet packages, and the .NET installation. Leave reuse off for time-dependent tests,
network dependencies, or any build or test inputs you cannot enumerate.

Rmut always runs the unmodified baseline and rediscovers mutants. Any change to the input
fingerprint invalidates all outcomes. The .NET installation is identified by file names,
sizes and modification times. Everything else is compared by content. Only completed kills and survivors are eligible. Switched outcomes use a separate
cache fingerprint. A switched run publishes outcomes only when every mutant ran
in the validated switched build. An unchanged run can reuse the complete set
after the ordinary baseline passes. An unavailable dependency, an unresolved project reference, or a damaged cache
causes fresh execution. Cache entries are local to the workspace and can be deleted at any time.

### Ignoring environment variables

Every environment variable counts as an input for `--outcome-cache`, `--since-last-run` and `--project-build-artifacts`. If
one changed, Rmut does not use the earlier result. The manifest can name variables that do not count, for all three:

```json
{ "complete": true, "externalInputs": [], "ignoredVariables": ["GITHUB_RUN_ID"] }
```

**If the build or a test reads an ignored variable, you can get an old result, and Rmut cannot notice it.** MSBuild also makes
every environment variable a property that project files and packages can use. Name only variables that you are sure
about, and rather too few than too many.

Rmut ignores nothing that you do not name. It needs exact names, without wildcards. It stops with an error if you name a
variable that is known to change builds or tests: `PATH`, `HOME`, the directories for temporary files and user
settings, `Configuration`, `Platform`, and names that begin with, for example, `DOTNET_`, `MSBUILD`, `NUGET_` or `RMUT_`. The
console and the JSON report, under `ignoredVariables`, list the names but no values. If you change the list, the next run
starts without earlier results.

**In GitHub Actions**, Rmut also needs the same .NET SDK files, with the same modification times, in every run. An SDK that
`setup-dotnet` installs has new times on each machine, and the SDKs of the runner image differ between machines too. So
keep the SDK in a cache, and the record as well, outside the workspace and always at the same path:

```yaml
- uses: actions/cache@v6
  with:
    path: /home/runner/dotnet
    key: dotnet-10.0.405
- uses: actions/setup-dotnet@v6
  env:
    DOTNET_INSTALL_DIR: /home/runner/dotnet
  with:
    dotnet-version: 10.0.405
- uses: actions/cache@v6
  with:
    path: /home/runner/rmut-record
    key: rmut-record-${{ github.run_id }}
    restore-keys: rmut-record-
- run: >-
    rmut run --project src/App/App.csproj --test-project tests/App.Tests/App.Tests.csproj
    --since-last-run /home/runner/rmut-record --cache-inputs rmut-inputs.json
```

These variables differed between runs of such a job on `ubuntu-24.04` in December 2026. `GITHUB_RUN_ATTEMPT` also differs when
you run a job again, and only some machines have `SGX_AESM_ADDR`:

```json
{
  "complete": true,
  "externalInputs": [],
  "ignoredVariables": [
    "GITHUB_RUN_ID", "GITHUB_RUN_NUMBER", "GITHUB_RUN_ATTEMPT", "GITHUB_SHA", "GITHUB_WORKFLOW_SHA",
    "GITHUB_ENV", "GITHUB_OUTPUT", "GITHUB_PATH", "GITHUB_STATE", "GITHUB_STEP_SUMMARY",
    "GITHUB_ARTIFACTS", "GITHUB_ARTIFACTS_LIST", "RUNNER_NAME", "RUNNER_TRACKING_ID",
    "ACTIONS_ORCHESTRATION_ID", "INVOCATION_ID", "JOURNAL_STREAM", "SYSTEMD_EXEC_PID",
    "SGX_AESM_ADDR"
  ]
}
```

Leave out `GITHUB_SHA` if the build writes it into an assembly, and any other name that your build or tests use.

GitHub can add variables, a new runner image changes `ImageVersion`, and other branches and events change more. Rmut then
tests every file, and the log says that the environment changed.

## License

Rmut is available under the [MIT License](LICENSE).

Created in [T3 Code](https://t3.codes).
