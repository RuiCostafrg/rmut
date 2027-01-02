# Warm test host

Runs many mutants in one .NET process instead of starting a test process for each. Rmut uses it with `--test-host warm`.

Each mutant runs in a fresh collectible `AssemblyLoadContext`. The project, its tests and its other packages are loaded again for every mutant, so their static state starts clean. Only the test framework and its adapter stay loaded.

Try it on a built test project whose mutants are selected by an environment variable:

    dotnet rmut-testhost.dll <test assembly> <environment variable> <mutant id>... [--test=<name>...] [--stop] [--timeout=<seconds>] [--workers=<count>]

`--test` runs only the test with that fully qualified name, and `--stop` ends a run at its first failure. A caller that selects tests must know that the others cannot reach the mutant. If a selected test does not run and nothing failed, the outcome is `unknown`.

`--workers` runs that many mutants at once, each in its own warm process. Memory grows with every worker. Mutants that run at the same time can still disturb each other through anything outside their own copy of the files, such as a fixed path in the temporary directory, a port or a database. Use one worker for such a project.

A mutant can also be a set of files. The caller of `WarmTestHost.RunAsync` names them, and the host puts them into the working copy before the run. They stay there, so a run of the original code has to name the original files. The host gives each path a new file instead of writing into one that may still be mapped.

The process uses the test project's own runtime configuration with one addition: `System.Runtime.TieredPGO` is `false`, unless the project sets it. .NET then does not profile code before it compiles it for good. Every mutant is new code to .NET, so the profiles cost more than they give back. A project that still has a `.runtimeconfig.dev.json` file keeps its configuration unchanged.

.NET also fully optimizes the packages that a mutant loads, because it can unload them again. It does that for every mutant, and most short tests end before it pays off. `WarmTestHost.RestartAsync(compilesQuickly: true)` starts the next process with `DOTNET_JITMinOpts=1`, so .NET compiles everything quickly and optimizes nothing. Tests that calculate for long get slower. Each result says how much processor time the run took and how much of it was compiling, and Rmut uses that of the first run to choose. The host removes the variable before the tests run, so processes that they start do not get it.

## When the process is reused

After each mutant the host restores environment variables, the current directory, default cultures, the console, trace listeners and thread pool limits. It starts a new process, with a new copy of the files, when:

- the mutant crashed, exited or ran out of time;
- something still refers to the mutant's code, such as a thread, a timer, an event handler or a cache;
- a file in the working copy changed.

The outcome is `unknown`, and the caller must use a fresh process, when:

- project code was loaded outside the mutant's own context;
- the host itself failed to load an assembly;
- a file could not be replaced, or an assembly with the name of a replaced one was loaded and has another module ID. If no assembly of that name was loaded, from anywhere, the run did not depend on it and counts;
- the adapter reported an error, no tests ran, or a test ended without a clear result;
- the project cannot run warm: it uses xUnit v3, a run called native code, or a run loaded code that refers to an API in `ProjectScan.cs` that changes the whole process.

`crashed` and `timedOut` are also not verdicts. The caller should confirm them in a fresh process.

## Known gaps

- State that .NET itself keeps and that holds no project type is not checked after each mutant. Examples are a changed switch set through reflection, or a warmed regex cache. Rmut runs the unchanged tests once more in the last process and starts over without the warm host if they do not pass. It first repeats the kills of processes that ended earlier in that last process. It also runs that control after every 50 kills that need it, both between the mutants and during the repetitions, so that a process that ends costs at most the kills since the last control. A mutant that ran first in its process needs no check. This does not cover state that breaks no test of the unchanged code.
- Files outside the working copy are not watched. Fresh test processes share those as well.
- Run settings files are not read. A project that has one must run fresh.
- Native calls that name a library by its full path are not noticed.
- Stopping at the first failure can crash the process with xUnit 2.8 and 2.9, when test classes still wait for a free thread. The host prevents this on .NET 10 and later. On older versions the outcome is `crashed`, and the next mutant gets a new process.
- The host empties some private caches of the test frameworks and of .NET, so that a finished mutant can unload. If a version renames them, mutants that fill them get a new process, and the log names the caches of xUnit that the host did not find. That is slower but still correct.
