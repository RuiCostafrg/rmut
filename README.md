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

### Execution modes

Fresh execution is the default. It copies the workspace, restores and builds the test project and its references, and runs the full suite for each mutant.

Use `--execution switched` to opt into compiling supported mutations together. Rmut currently switches single-line binary expressions that form the entire body of an expression-bodied `int` or `bool` method, with operands drawn from `int` parameters and decimal integer literals. A separate test process selects one mutation at startup and runs the full suite in a private copy of the build. Unsupported mutations, failed instrumented builds or control runs, and indeterminate switched results use fresh execution.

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

With compiler replay, `--switched-baseline-test guarded-direct` lets
audited Linux x64 SDK and xUnit project combinations run the original
test assembly directly. The build must identify the original assembly
and default VSTest settings. Projects with custom test settings, build
imports or unsupported packages use the SDK project test.

Use `--baseline-results DIRECTORY` to export the VSTest baseline TRX to a new directory.
Add `--collect "XPlat Code Coverage"` to export Coverlet's Cobertura report from that
baseline. The test project needs a reference to `coverlet.collector`.
Coverlet collection uses the SDK project test for the baseline.

Use switched mode with relocatable SDK-style builds and tests that exercise runtime behavior. Use fresh execution if your build inspects source bodies, embeds absolute workspace paths, or your tests rely on uninstrumented source or assembly contents.

## Verify a local package

Run these commands from the repository root with the .NET 10 SDK, Bash, and jq.

```sh
feed="$(mktemp -d)"
dotnet pack src/Rmut.Cli/Rmut.Cli.csproj --configuration Release \
  -p:PackageVersion=0.0.0-ci --output "$feed"
bash scripts/smoke-package.sh "$feed" 0.0.0-ci
```

The smoke test installs the package from the local feed and runs it from a temporary consumer directory. It compares fresh and switched execution and checks that both mutants used the switched build. The fixture expects `+` changed to `-` to be killed and `>` changed to `>=` to survive.

The installed-package smoke test passed with .NET SDK 10.0.404, xUnit 2.9.3, and VSTest 18.12.0 on Linux ARM64. The local PRoot environment required setting `VSTestConsolePath` to the 18.12.0 console from `Microsoft.TestPlatform.CLI` to work around SDK-bundled VSTest host detection. GitHub Actions is configured for Ubuntu 24.04. [VSTest host detection issue](https://github.com/microsoft/vstest/issues/16446)

The framework matrix installs the same package and runs each framework with
Coverlet off and on. It requires incremental builds and both mutants to complete
through the SDK's direct VSTest console. For example, with SDK 10.0.404 installed,
run the xUnit cell with a new output directory.

```sh
bash scripts/test-framework-matrix.sh "$feed" 0.0.0-ci XUNIT 10.0.404 "$(mktemp -d)"
```

Use `MSTEST`, `XUNIT`, or `NUNIT` and an installed .NET 10 or 11 SDK version.
Set `RMUT_MATRIX_RUNNER=assembly` to put the SDK pin inside the workspace
and verify the incremental `dotnet test` assembly fallback. The .NET 10 runtime
is required to launch the tool in a .NET 11 cell.

## Publish a release

The GitHub Actions workflow publishes package `Rmut` to the NuGet.org V3 feed. A tag of the form `vMAJOR.MINOR.PATCH` sets the NuGet version by dropping the leading `v`. For example, `v0.1.0` publishes `Rmut` version `0.1.0`. The publish job uploads the same package that passed the build, tests, installed-tool smoke check, and framework matrix.

Before cutting the first tag, configure a NuGet.org account authorized to publish `Rmut`. In NuGet.org, add a GitHub Actions trusted publishing policy for repository `RuiCostafrg/rmut`, workflow file `ci.yml`, and environment `nuget`. Select the user or organization that will own the package. Scope the policy to `Rmut` and allow publishing a new package for the first release and new versions for subsequent releases. Create the `nuget` environment in GitHub and set its `NUGET_USER` secret to the account's NuGet.org profile name. The workflow exchanges its GitHub OIDC token for a short-lived NuGet API key. [NuGet trusted publishing setup](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing)

Created in [T3 Code](https://t3.codes).
