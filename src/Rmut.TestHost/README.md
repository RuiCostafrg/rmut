# Warm test host

Runs many mutants in one .NET process instead of starting a test process for each. Rmut does not use it yet.

Each mutant runs in a fresh collectible `AssemblyLoadContext`. The project, its tests and its other packages are loaded again for every mutant, so their static state starts clean. Only the test framework and its adapter stay loaded.

Try it on a built test project whose mutants are selected by an environment variable:

    dotnet rmut-testhost.dll <test assembly> <environment variable> <mutant id>...

## When the process is reused

After each mutant the host restores environment variables, the current directory, default cultures, the console, trace listeners and thread pool limits. It starts a new process, with a new copy of the files, when:

- the mutant crashed, exited or ran out of time;
- something still refers to the mutant's code, such as a thread, a timer, an event handler or a cache;
- a file in the working copy changed.

The outcome is `unknown`, and the caller must use a fresh process, when:

- project code was loaded outside the mutant's own context;
- the adapter reported an error, no tests ran, or a test ended without a clear result;
- the project cannot run warm: it uses xUnit v3, calls native code, or calls an API from the list in `ProjectScan.cs` that changes the whole process.

`crashed` and `timedOut` are also not verdicts. The caller should confirm them in a fresh process.

## Known gaps

- State that .NET itself keeps and that holds no project type is not checked. Examples are a changed switch set through reflection, or a warmed regex cache.
- Files outside the working copy are not watched. Fresh test processes share those as well.
- Run settings files are not read. A project that has one must run fresh.
- Clearing NUnit's and MSTest's own caches relies on private fields. If a version renames them, every mutant gets a new process. That is slower but still correct.
