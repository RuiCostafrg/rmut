<img src="assets/icon.svg" width="64" height="64" alt="">

# Rmut

Rmut is a .NET tool that checks how well your tests detect changes to C# code. It runs the original tests first, then runs them with one operator changed at a time. A mutant is killed when the change causes a test to fail. It survives when the tests still pass.

## Install and run

Install the .NET 10 SDK, then install the `Rmut` package from NuGet.org once a release is available. The package contains a Rust engine built for one operating system and processor type. The release workflow currently builds it for Linux x64.

```sh
dotnet tool install --global Rmut --source https://api.nuget.org/v3/index.json
```

From your project directory, point `rmut` at the production and xUnit test projects.

```sh
rmut run --project src/MyApp/MyApp.csproj --test-project tests/MyApp.Tests/MyApp.Tests.csproj
```

Add `--json report.json` to save the baseline and individual mutant outcomes.

Rmut stops with a discovery error, before running any mutant, when a production file contains conditional compilation (`#if`) or C# syntax its Rust parser does not support.

### Discovery modes

Use `--discovery stryker` to opt into the broader Rust discovery profile used
for SmartEnum conformance. It adds block and statement removal, pattern
negation, condition and boolean negation, string replacement, and additional
unary, update and bitwise operators, plus conditional forcing, LINQ member
substitutions and initializer removal. The default `--discovery binary` selects
the binary operator inventory, including both Stryker relational alternatives
for each of `<`, `<=`, `>` and `>=`. Runs on older versions with one
alternative per comparison can report fewer mutants. New non-switchable edits run in
fresh mode, including when switched execution is requested. See the
[SmartEnum comparison](benchmarks/STRYKER-5.1.0.md#smartenum-discovery) for
the remaining inventory and outcome gaps.

### Execution modes

Fresh execution is the default. It copies the workspace, restores and builds the test project and its references, and runs the full suite for each mutant.

Use `--execution switched` to opt into compiling supported mutations together. Rmut switches supported single-line expression-bodied methods over built-in operands. It supports integer arithmetic chains made from `int` parameters and decimal integer literals, simple integer comparisons, and logical operators over two `bool` parameters. A separate test process selects one mutation at startup and runs the full suite in a private copy of the build. Unsupported mutations, failed instrumented builds or control runs, and indeterminate switched results use fresh execution.

For single-target VSTest projects with a self-contained test configuration, pass
`--switched-test-assembly bin/Debug/net10.0/Example.Tests.dll` to run the switched
control and mutants directly from a built DLL. The path is relative to the test
project directory and must point to a DLL written by the build. Use this option when running the DLL directly executes the
same suite as running the project. Projects that configure runsettings, filters,
adapters, or test targets through MSBuild should use project-based execution.
The original baseline and fresh fallback still run through the test project.

Three more options make runs with `--switched-test-assembly` faster. All are off by default.

`--switched-test-host warm` runs the switched mutants in one test process that stays alive,
instead of starting a process for each. Every mutant loads its own copy of your assemblies, so
their static state starts clean. The original baseline still runs in its own process. If the warm
process cannot give a clear result, for example because a mutant crashed it or a test
timed out, Rmut runs that mutant in a new process and says so in the log. State that .NET itself
keeps, and files outside the workspace copy, can still pass from one mutant to the next. See
the [known gaps](src/Rmut.TestHost/README.md#known-gaps).

`--switched-build split` lowers peak memory. MSBuild and the compiler run one after the other
instead of being in memory together. MSBuild then finishes the build and must accept the compiled files as up to
date. If it does not, Rmut starts over with the normal build. The option needs
`--switched-compiler private-server-replay --switched-replay-process before-baseline-test`.

With `--switched-baseline direct`, `--switched-baseline-threads extra` starts the original
baseline test with one more thread pool thread than the CPUs it may use. Without it, the
xUnit adapter can block every pool thread, and the test then waits about 0.8 seconds
for .NET to add another. The setting is off by default. It
reaches only that baseline test process, and Rmut leaves your own thread pool settings
alone. If the baseline does not pass with it, Rmut starts over without it and reports
that second result. One risk remains: a test that fails only when the pool is
short of threads can pass, so Rmut would miss that failure. Tests can also see the
`DOTNET_ThreadPool_ForceMinWorkerThreads` variable.

Use switched mode with relocatable SDK-style builds and tests that exercise runtime behavior. Use fresh execution if your build inspects source bodies, embeds absolute workspace paths, or your tests rely on uninstrumented source or assembly contents.

Use `--execution switched --switched-test-assembly RELATIVE_DLL --switched-workers 2 --switched-tests-isolated true` only when concurrent test
runs can safely share the same machine. Each mutant gets a private workspace and
test process. The suite must isolate resources outside that workspace, including
fixed ports, absolute paths, and databases. Use one worker if isolation is uncertain.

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
mutation testing, and build and installed-tool tests on Linux x64 and ARM64,
macOS ARM64, and Windows x64. The advisory audit checks direct and transitive
packages and also runs weekly. CI retains the Cobertura and Stryker.NET reports.
Stryker.NET 5.1.0 mutates the managed discovery engine, and the installed-tool
fixture checks CLI behavior for one killed mutant and one survivor.

The `pdd` check proves two rules of the Rust engine with Verus and tests the built engine over its protocol. See [what it covers](verification/README.md).

The `Performance` workflow fails when a change makes Rmut slower or heavier than the commit it is based on. See [how to read or accept a result](performance/README.md).

## Publish a release

The GitHub Actions workflow publishes package `Rmut` to the NuGet.org V3 feed. A tag of the form `vMAJOR.MINOR.PATCH` sets the NuGet version by dropping the leading `v`. For example, `v0.1.0` publishes `Rmut` version `0.1.0`. The publish job uses the package that passed the build, tests, and installed-tool
smoke check. GitHub Actions attests the original package before publishing. After
NuGet.org indexes the release, CI verifies the attestation and NuGet signature,
checks that every package file matches the attested payload, and smoke-tests the
download from the public feed.

Before cutting the first tag, configure a NuGet.org account authorized to publish `Rmut`. In NuGet.org, add a GitHub Actions trusted publishing policy for repository `RuiCostafrg/rmut`, workflow file `ci.yml`, and environment `nuget`. Select the user or organization that will own the package. Scope the policy to `Rmut` and allow publishing a new package for the first release and new versions for subsequent releases. Create the `nuget` environment in GitHub and set its `NUGET_USER` secret to the account's NuGet.org profile name. The workflow exchanges its GitHub OIDC token for a short-lived NuGet API key. [NuGet trusted publishing setup](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing)

Created in [T3 Code](https://t3.codes).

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
