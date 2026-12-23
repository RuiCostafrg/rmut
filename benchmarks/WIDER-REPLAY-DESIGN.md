# Compiler replay for more projects: design for review

Status: proposal. Nothing here is built.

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
| 3 | Every file named in the arguments, except the mutated sources, has the same digest before and after each replay. | Changed inputs |
| 4 | The reference assembly for S1 equals the one for S0. This check exists today. | Other projects would need a new compile |
| 5 | The build trace contains only known steps, as described below. | Gaps 1, 2 and 3 for S1 |
| 6 | The instrumented assembly contains the mutant selector, and the control run passes with the same number of tests. These checks exist today. | A stale or broken copy |

## The open question: custom steps around the compile

This is a real case. Noda Time adds the `SauceControl.InheritDoc` package to every
project. Its target runs between the compile and the copy, reads the compiled
assembly, and writes a documentation file. It does not run for the project
in our workload, because that project writes no documentation file. It does run for
`NodaTime.csproj`. Checks 1 to 4 pass whether or not it runs.

**Proposal: refuse unknown steps, and decide from the steps that ran.** A small
MSBuild logger records each target and task that runs, and the file that defines it.
Rmut accepts the build only when both of these hold:

- Every task that ran, in any project of the build, comes from the selected SDK or
  from a package task that we audited and pinned by hash. SDK tasks that run
  arbitrary commands or code, such as `Exec`, are refused. So are inline tasks.
- Every target that ran and is defined outside the SDK contains no tasks, or only
  tasks from that audited list.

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

## An alternative for refused projects

Rmut could learn from one full comparison. The first time it sees a project, it builds
S1 with both MSBuild and the replay, and compares every output file. If they match, it
stores that fact with a key over the SDK, project files, imports, packages, environment
and options. Later runs with the same key use the replay.

This costs more on the first run and helps only runs after an edit. It is also weaker
evidence, because it compares two sources and not all sources. I suggest leaving it
out of the first version and never using it to accept a step that rule 5 refused.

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

## Order of work

1. Measure only: run the logger on Noda Time and FluentValidation, and list the steps
   that ran, those the rule refuses, and the logger's cost. Use no replay results.
2. In the same runs, build S1 both ways and compare every output file. A difference in a
   build that the checks accepted means that the design is wrong.
3. Only then add an opt-in option. Its tests need one project for each gap: a step
   that rewrites only S1, a generated file that depends on the source, a property that
   reads a source file, and a target that copies a source file. Each must be refused.

## Decisions for the reviewer

1. Is refusing every unknown step the right default?
2. May the audited list include package tasks pinned by hash, or only SDK tasks at first?
   I suggest SDK tasks only.
3. Is step 1 worth doing now, given the small saving for Noda Time?
