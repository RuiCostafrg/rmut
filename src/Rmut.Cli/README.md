# Rmut

**Fast mutation testing for C#, with a Rust engine.** Code coverage tells you which lines your tests run. Rmut tells you which bugs they would miss. It changes your code in small ways, such as `>` to `>=`, and runs your tests against each change. If a test fails, the mutant is killed. If every test still passes, the mutant survives, and you have found a gap in your tests.

```sh
dotnet tool install --global Rmut
rmut run --project src/MyApp/MyApp.csproj --test-project tests/MyApp.Tests/MyApp.Tests.csproj
```

Rmut works with xUnit, NUnit and MSTest projects and needs the .NET 10 or 11 SDK. It runs on Linux (x64 and arm64, with glibc 2.35 or newer), macOS and Windows (x64), but not on Alpine Linux or Windows on Arm.

## How fast is it?

![Rmut finishes the same mutants 2.3 to 2.9 times as fast as Stryker.NET 5.1.0 on SmartEnum, FluentValidation and Noda Time](https://raw.githubusercontent.com/RuiCostafrg/rmut/main/assets/speed.svg)

| Project | What was tested | Stryker.NET 5.1.0 | Rmut | Faster |
| --- | --- | ---: | ---: | ---: |
| SmartEnum | Whole project, 299 mutants | 260.7 s | **102.5 s** | **2.5×** |
| FluentValidation | One file, 19 mutants | 59.1 s | **25.1 s** | **2.4×** |
| Noda Time | One file, 5 mutants | 27.7 s | **12.2 s** | **2.3×** |

These are median times with one worker and with Rmut's fast options, which are not its defaults. In the FluentValidation and Noda Time rows, Rmut also skipped the code analyzers, which Stryker.NET runs. In the SmartEnum row, both tools ran every test for every mutant. By default, Stryker.NET runs only the tests that cover a mutant, and then it finished that project in about 59 s, faster than Rmut in this table.

New in version 0.2.0: `--coverage all` skips the mutants that no test reaches. With it, Rmut took 0.81 times as long as Stryker.NET's defaults on the whole SmartEnum project, and 0.86 times in the slowest of 15 pairs of runs.

```sh
rmut run --project src/MyApp/MyApp.csproj --test-project tests/MyApp.Tests/MyApp.Tests.csproj \
  --discovery stryker --mutant-build method-copies --test-host warm --coverage all
```

`--coverage all` needs `--mutant-build method-copies` and `--test-host warm`.

[Read how we measured, how to turn on the fast options, and all other options](https://github.com/RuiCostafrg/rmut#readme).
