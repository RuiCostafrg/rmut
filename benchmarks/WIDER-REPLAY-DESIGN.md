# Compiler replay for more projects: a proposal

Status: proposal. Rmut does not contain any of this. The two measuring steps are done.
The option is approved in principle for the strict rule only, and has not been started.

## The question

Rmut can skip the second MSBuild run. It records the compiler arguments from the
normal build, runs only the compiler on the instrumented source, and copies the
result next to the tests. Today it does this only for very simple projects. Any
`Directory.Build.props`, central package file, extra property or extra package makes
it fall back to a full second build. Noda Time and FluentValidation both fall back.

The new idea is to replace the list of accepted project shapes with a proof in each
run. A wrong proof gives wrong mutant results, so this document separates what the
proof shows from what it does not.

## What must be true

Call the original source S0 and the instrumented source S1. Replay is correct if its
output for S1 equals what a full MSBuild run would have produced for S1, for every
file the tests can load. If any check fails, Rmut uses the second MSBuild run as today.

## What a byte-identical replay proves

After the normal build of S0, Rmut replays the unmodified compile and compares the
assembly, the symbols and the reference assembly with MSBuild's own files.

If they match, the recorded arguments and Rmut's way of starting the compiler are
complete **for S0**. This covers signing keys, generators, analyzers, editor
settings, defines and generated files, without a list of them.

It does **not** prove these three things about S1:

1. **Same arguments.** A step before the compile may read the source and change
   the arguments or a generated file. Its result for S1 could differ.
2. **Same steps after the compile.** A step after the compile may change the
   assembly, or write another file from it, only for some contents. A tool that
   rewrites assemblies can leave S0 alone and still change S1.
3. **Same result for other projects.** Another project may use the production
   assembly itself, and not only its reference assembly.

So byte identity is necessary and not sufficient. The other checks close these gaps.

## Proposed checks

| # | Check | Gap it closes |
|---|---|---|
| 1 | The replay of S0 is byte-identical: assembly, symbols, reference assembly. The arguments include `/deterministic+`. | Wrong or missing arguments |
| 2 | Every copy of the production assembly in the build outputs has the same bytes as the compiler's output. | A rewriting step that acts on S0 |
| 3 | Every file named in the arguments, except the mutated sources, has the same digest before and after each replay. This includes additional files, editor settings, and the generators and analyzers themselves. | Changed inputs |
| 4 | The reference assembly for S1 equals the one for S0. This check exists today. | Other projects would need a new compile |
| 5 | The build trace contains only known steps, as described below. | Gaps 1, 2 and 3 for S1 |
| 6 | The instrumented assembly contains the mutant selector, and the control run passes with the same number of tests. These checks exist today. | A stale or broken copy |

Generators and analyzers run again inside the replayed compile of S1, as they would
in MSBuild. They are covered only because check 3 includes every file they are given.
A generator that reads any other file, the environment or the network is not covered.

### Acceptance rule

Checks 1 to 6 run in every build. They are accepted as a design only if this
measurement holds: build S0 and S1 fully with MSBuild and compare **every** file in the
test output. The files that differ must be exactly the production assembly and its
symbols. The replay for S1 must then reproduce both files byte for byte.

## The open question: custom steps around the compile

This is a real case. Noda Time adds the `SauceControl.InheritDoc` package to every
project. Its target runs between the compile and the copy, reads the compiled
assembly, and writes a documentation file. It does not run for the project
in our workload, because that project writes no documentation file. It does run for
`NodaTime.csproj`. Checks 1 to 4 pass whether or not it runs.

**Decision: refuse unknown steps, and decide from the steps that ran.** A small
MSBuild logger records each target and task that runs, and the file that defines it.
Rmut accepts the build only when both of these hold:

- Every task that ran, in any project of the build, comes from the selected SDK.
  SDK tasks that run arbitrary commands or code, such as `Exec`, are refused. So are
  inline tasks and, in the first version, every task from a package.
- Every target that ran and is defined outside the SDK contains no tasks, or only
  SDK tasks that this rule accepts.

This refuses Noda Time today, because `InheritDocTask` runs in `NodaTime.csproj`.

Recording what ran is better than reading project files. A target that is
switched off by a condition is not counted, and a target that arrives through a
package is not missed.

Two holes remain after this rule:

- **Properties can read files without a task**, for example with
  `$([System.IO.File]::ReadAllText(...))`. The logger does not show this. Rmut
  must scan every imported file outside the SDK for functions that read files,
  the environment, the registry or the clock, and refuse the build if it finds one.
- **An SDK task can be given a source file as input.** A custom target could copy a
  `.cs` file next to the tests with the ordinary `Copy` task. Rmut must refuse a
  target outside the SDK if a task input names a mutated source or the compiled
  assembly. The logger must therefore record task inputs too.

### Open proposal: projects that do not use the mutated one

Status: not accepted. The strict rule above stays the default. The measuring step
reports both classifications side by side.

`InheritDocTask` shows why the strict rule may be stricter than needed. In the Noda
Time workload the mutated project is `NodaTime.TzdbCompiler`. It uses
`NodaTime.csproj`, where the task runs, and `NodaTime.csproj` does not use it back.
The task reads the compiled `NodaTime.dll` and its documentation file. A mutant in
`NodaTime.TzdbCompiler` changes neither.

The refined rule would accept a task from a package when both of these hold:

- The project in which it runs does not use the mutated project, directly or through
  other projects.
- No input of the task names a mutated source, the production assembly or its symbols.
  This input check then applies to every project, and not only to targets outside the SDK.

`Exec` and inline tasks stay refused everywhere, and so does every package task in the
mutated project and in each project that uses it.

The refinement has a hole that the strict rule does not have. A package task is
ordinary code. It can read a file that is not among its inputs, for example by listing
a directory. The logger cannot show that. The proposal needs an answer to this before
it can be accepted.

## Left out

Rmut could compare one full build of S1 with the replay, remember the result, and
trust the replay in later runs. It compares two sources and not all sources, so it is
weaker evidence. The first version does not include it.

## Interaction with the split build

In a split build MSBuild never compiles S0, so check 1 would compare the private
compiler with itself. The first version should therefore keep the normal build of S0
for these projects. Combining both needs its own argument.

## What it can save

These are single diagnostic runs, not benchmark results:

| Project | Second MSBuild run | Whole run with the warm host |
|---|---|---|
| Noda Time | 3.7 s, already reusing the first build | 19.5 s |
| FluentValidation | 7.4 s | 65.4 s |

The saving is smaller than the first column, because replay adds two compiler runs
and the logger has a cost. In the Noda Time clean run the first build takes about
12 s, and this design does not make it faster.

## Results of the measuring steps

One run for each project, with one instrumented source each
([run 51392042536](https://github.com/RuiCostafrg/rmut/actions/runs/51392042536)).
Rmut used no replay result.

| | Noda Time | FluentValidation |
|---|---|---|
| Strict rule | refuses: `InheritDocTask` in `NodaTime.csproj`, and nothing else | accepts |
| Refined rule (open proposal) | accepts | accepts |
| Functions that read files, the environment, the registry or the clock, in imported files | none | none |
| Test output files | 157 | 94 |
| Files that differ between full builds of S0 and S1 | the production assembly and its symbols | the production assembly, which contains its symbols |
| Replay of S0 and of S1 against the full builds | identical | identical |
| Steps that ran for only one of S0 and S1 | none | none |
| Median build time added by the logger | none measurable | 0.1 s of 7.9 s |
| One replayed compile | 1.4 s | 1.7 s |

An earlier run on a slower machine showed 1.8 s of logger cost for Noda Time, with
a similar spread between its own builds. The cost needs more builds to be exact.

The acceptance measurement holds for both projects. It covers one edit in each
project, so it does not prove the rule for other edits. The refined rule still has
the hole described above.

## Order of work

1. Done. Measure only: run the logger on Noda Time and FluentValidation, and list the steps
   that ran, those the rule refuses, and the logger's cost. Use no replay results.
2. Done. In the same runs, apply the acceptance rule above. A difference in a
   build that the checks accepted means that the design is wrong.
3. Not started. Add an opt-in option with the strict rule. Its tests need one project for each gap: a step
   that rewrites only S1, a generated file that depends on the source, a property that
   reads a source file, and a target that copies a source file. Each must be refused.
