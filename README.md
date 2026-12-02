<img src="assets/icon.svg" width="64" height="64" alt="">

# Rmut

Rmut is a .NET tool that checks how well your tests detect changes to C# code. It runs the original tests first, then runs them with one operator changed at a time. A mutant is killed when the change causes a test to fail. It survives when the tests still pass.

## Install and run

Install the .NET 10 SDK, then install the `Rmut` package from NuGet.org once a release is available.

```sh
dotnet tool install --global Rmut --source https://api.nuget.org/v3/index.json
```

From your project directory, point `rmut` at the production and xUnit test projects.

```sh
rmut run --project src/MyApp/MyApp.csproj --test-project tests/MyApp.Tests/MyApp.Tests.csproj
```

Add `--json report.json` to save the baseline and individual mutant outcomes.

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

`--fresh-build incremental` opts fresh mutants into an SDK build from a private baseline snapshot. It forces production compilation, lets MSBuild decide whether dependent outputs need rebuilding, and checks that the new assembly reached the test output. Unsupported build inputs, changed authored or restored dependency inputs, and failed incremental builds use the clean path. `--fresh-build incremental-private-server` also enables a run-local Roslyn compiler server while retaining the SDK build targets.

Use `--execution switched` to opt into compiling supported mutations together. Rmut currently switches single-line binary expressions that form the entire body of an expression-bodied `int` or `bool` method, with operands drawn from `int` parameters and decimal integer literals. With `--discovery stryker`, it also switches Boolean literals returned directly from methods declared to return `bool` and standalone identifier null checks in `if`, `while`, and `do` conditions, and removal of guarded standalone calls and eligible `if` branch, `foreach`, and ordinary `void` method blocks. It also switches relational operator bodies that compare a locally declared, same-type `int CompareTo` result with an integer literal. A separate test process selects one mutation at startup and runs the full suite in a private copy of the build. Unsupported mutations, failed instrumented builds or control runs, and indeterminate switched results use fresh execution.

For single-target VSTest projects with a self-contained test configuration, pass
`--switched-test-assembly bin/Debug/net10.0/Example.Tests.dll` to run the switched
control and mutants directly from a built DLL. The path is relative to the test
project directory and must point to a DLL written by the build. Use this option when running the DLL directly executes the
same suite as running the project. Projects that configure runsettings, filters,
adapters, or test targets through MSBuild should use project-based execution.
The original baseline and fresh fallback still run through the test project.

Use `--execution switched-incremental` with `--switched-test-assembly`
for projects whose restore and build inputs are independent of the
instrumented source bodies. Baseline tests must finish all writes to the
workspace before returning. Rmut snapshots the successful baseline build
before running the original project tests, then uses those intermediates
for the switched build at the same path. When the SDK ships a VSTest
console and there is no SDK or runner override, switched tests launch that
console directly. A failed incremental build or control run retries from
a clean copy. Add `--switched-workers 2` to run pairs of switched mutants
concurrently in separate processes and workspaces. The first switched
mutant can run alongside the control, and its result counts only if the
control passes. Use two workers when
the suite's simultaneous runs can use external resources independently.

For projects that support Roslyn shared compilation, `--switched-compiler
private-server` reuses a compiler process across the original and
instrumented SDK builds. The server is private to the run and shuts
down before switched tests start. If the SDK compiler is unavailable or
the shared baseline build fails, Rmut uses standalone compilation. Test
processes remain isolated. With the private compiler selected,
`--switched-baseline-build separate-restore` runs the SDK restore in its
own process before the original build to reduce peak build memory.

`--switched-compiler private-server-replay` also captures the original
production compiler arguments for a restricted two-project SDK build.
It checks the reference assembly and runs the usual switched control
after replay. Custom build imports, unsupported project shapes, and
failed output checks use the normal SDK build path.

Use switched mode with relocatable SDK-style builds and tests that exercise runtime behavior. Use fresh execution if your build inspects source bodies, embeds absolute workspace paths, or your tests rely on uninstrumented source or assembly contents.

## Verify a local package

Run these commands from the repository root with the .NET 10 SDK, Bash, and jq.

```sh
feed="$(mktemp -d)"
dotnet pack src/Rmut.Cli/Rmut.Cli.csproj --configuration Release \
  -p:PackageVersion=0.0.0-ci --output "$feed"
bash scripts/smoke-package.sh "$feed" 0.0.0-ci
```

The smoke test installs the package from the local feed and runs it from a temporary consumer directory. It compares fresh and switched execution and checks that all three mutants used the switched build. The fixture expects `+` changed to `-` to be killed and both replacements of `>` (`<` and `>=`) to survive.

The installed-package smoke test passed with .NET SDK 10.0.404, xUnit 2.9.3, and VSTest 18.12.0 on Linux ARM64. The local PRoot environment required setting `VSTestConsolePath` to the 18.12.0 console from `Microsoft.TestPlatform.CLI` to work around SDK-bundled VSTest host detection. GitHub Actions is configured for Ubuntu 24.04. [VSTest host detection issue](https://github.com/microsoft/vstest/issues/16446)

## Publish a release

The GitHub Actions workflow publishes package `Rmut` to the NuGet.org V3 feed. A tag of the form `vMAJOR.MINOR.PATCH` sets the NuGet version by dropping the leading `v`. For example, `v0.1.0` publishes `Rmut` version `0.1.0`. The publish job uploads the same package that passed the build, tests, and installed-tool smoke check.

Before cutting the first tag, configure a NuGet.org account authorized to publish `Rmut`. In NuGet.org, add a GitHub Actions trusted publishing policy for repository `RuiCostafrg/rmut`, workflow file `ci.yml`, and environment `nuget`. Select the user or organization that will own the package. Scope the policy to `Rmut` and allow publishing a new package for the first release and new versions for subsequent releases. Create the `nuget` environment in GitHub and set its `NUGET_USER` secret to the account's NuGet.org profile name. The workflow exchanges its GitHub OIDC token for a short-lived NuGet API key. [NuGet trusted publishing setup](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing)

Created in [T3 Code](https://t3.codes).
