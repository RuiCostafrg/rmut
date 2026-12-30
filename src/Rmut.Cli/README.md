# Rmut

Rmut checks how well your tests detect changes to C# code. It runs the original tests first, then runs them with one operator changed at a time. A mutant is killed when the change makes a test fail. It survives when the tests still pass.

Rmut needs the .NET 10 SDK and works with xUnit test projects on Linux, macOS and Windows.

```sh
dotnet tool install --global Rmut
rmut run --project src/MyApp/MyApp.csproj --test-project tests/MyApp.Tests/MyApp.Tests.csproj
```

See the [documentation](https://github.com/RuiCostafrg/rmut#readme) for all options.
