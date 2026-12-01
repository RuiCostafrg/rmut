# Switched assembly execution

The process profile identified repeated test launch work as a cost that can
be removed while keeping the compile-once template, private copies, and a
fresh testhost per invocation. The DLL path is opt-in because project-based
VSTest can supply MSBuild settings and target hooks. The original project
baseline still runs first. The switched control and mutants use the
assembly produced by the instrumented build, with the same full-suite TRX
checks and fresh-project fallback.

## Diagnostic profile

The [baseline diagnostic run](https://github.com/RuiCostafrg/rmut/actions/runs/46006327894/artifacts/15202297497)
traced the installed project-based runner after its five timed pairs. The
trace includes two builds, one source-discovery invocation, and seven
testhosts for the original baseline, switched control, and five mutants.
The [initial assembly diagnostic](https://github.com/RuiCostafrg/rmut/actions/runs/46007176860/artifacts/15201013914)
also shows seven fresh testhosts, with the test command targeting a private
DLL for the switched control and all five mutants.

| Work in the traced runs | Project-based | Direct DLL |
| --- | ---: | ---: |
| Restore entry point, per build, inclusive MSBuild summary | 1.023–1.030 s | 0.999–1.011 s |
| C# compiler tasks, per build, summed over two projects | 4.448–4.490 s | 4.252–4.293 s |
| Private build copy, per switched invocation | 19–34 ms | 29–33 ms |
| SDK command start to testhost launch, switched median | 1.125 s | 0.492 s |
| Testhost launch to TRX finish, switched median | 0.918 s | 0.913 s |
| Test case duration recorded in TRX | 11–24 ms | 11–27 ms |
| Complete SDK test command, switched median | 2.090 s | 1.449 s |

These figures describe instrumented runs. The phase estimates use
MSBuild's inclusive restore entry point and summed compiler task timings.
The copy interval spans workspace creation to the last observed successful
copy syscall and excludes cleanup. Both traces moved about 5.36 MiB per
switched copy. The interval after testhost launch includes runtime and
adapter startup, discovery, test execution, and result transport. The test
case itself took only tens of milliseconds. The launch saving of about
0.63 s per invocation across six switched invocations bounds the expected
opportunity at roughly 3.8 s on the traced run. Tracing materially
inflates timings, so the untraced paired measurements are the end-to-end
comparison.

## Hosted paired measurements

The [candidate rerun](https://github.com/RuiCostafrg/rmut/actions/runs/46039046714/artifacts/15217709540)
used the package from `5d35e09`, which requires the private build to produce
the selected DLL. The [PR 16 reference](https://github.com/RuiCostafrg/rmut/actions/runs/46004075790/artifacts/15199592826),
project-based replication, initial DLL candidate, and candidate rerun each
completed five measured pairs and one excluded warmup. All tool invocations
exited successfully with identical edit identities and outcomes, four killed
and one survived per pair. All five Rmut mutations in each pair used switched
execution.

Each run used Ubuntu 24.04 x64, .NET SDK 10.0.404, two pinned logical CPUs,
the same Stryker.NET 5.1.0 package and fixture hash, a shared NuGet cache
within the run, and fresh input copies. Tools were packaged in Release
and built the fixture in Debug. Stryker used one worker with coverage
analysis, mutant mixing, and bail disabled to match the serial full-suite
workload. Order alternated between pairs. Initial one-minute host load
was 1.82, 1.61, 2.10, 2.29 respectively.
Hosted runs used separate VMs.

Median paired Rmut-to-Stryker ratios with observed pair ranges follow.
Lower ratios indicate less cost.

| Metric | PR 16 | Project replication | Initial DLL | DLL rerun | Gate |
| --- | ---: | ---: | ---: | ---: | ---: |
| Wall time | 1.124× (1.087–1.149) | 1.103× (1.070–1.141) | 0.956× (0.831–1.037) | 1.073× (0.920–1.094) | 0.50×, fail |
| Peak cgroup memory | 0.921× (0.920–0.930) | 0.921× (0.919–0.931) | 0.923× (0.917–0.928) | 0.921× (0.914–0.928) | 0.80×, fail |
| Process-tree CPU | 1.109× (1.090–1.117) | 1.105× (1.097–1.119) | 0.986× (0.980–0.992) | 1.000× (0.984–1.011) | 0.80×, fail |

The DLL rerun had the following absolute medians and ranges.

| Metric | Stryker | Rmut |
| --- | ---: | ---: |
| Wall time | 13.01 s (12.91–13.66) | 13.96 s (12.57–14.12) |
| Peak cgroup memory | 249.04 MiB (247.08–249.93) | 229.20 MiB (228.32–230.72) |
| Process-tree CPU | 14.90 CPU-s (14.84–14.96) | 14.89 CPU-s (14.71–15.00) |

All three gates still failed. The median paired wall ratio moved toward
parity compared with PR 16, but both DLL runs had pairs on either side of
parity and the rerun's range overlapped PR 16's. The end-to-end wall
improvement is inconclusive across hosted runs. The rerun's trace
reproduced the launch reduction at 0.524 s to testhost start and 1.466 s
for the full switched test command. Both DLL runs used less CPU relative
to Stryker than either project-based run. The final CPU ratio was near
parity, and memory ratios stayed in the same range. CPU counters stayed
within the two-core budget. These runs cover one small, serial fixture
and leave larger suites and incremental runs unmeasured.

The [installed-package differential](https://github.com/RuiCostafrg/rmut/actions/runs/46039227637)
confirmed the candidate's five matching outcomes and checked that every
Rmut mutant used switched execution. The runner test compares the opt-in
mode with fresh execution using static initialization, a mutable static
counter, and a filesystem marker. It also verifies fresh fallback when
the requested DLL is missing.

## Incremental build candidate

The [hosted evidence](https://github.com/RuiCostafrg/rmut/actions/runs/46042907049/artifacts/15220887890)
contains the six raw pairs, runtime logs, TRX timing summaries, process trace,
and memory samples for revision `2d04589`. One pair was an excluded warmup.
Both tools exited successfully with identical mutation identities and four
kills plus one survivor in every pair. Rmut logged incremental build success
and used the switched binary for every mutant. The run used the same fixture,
SDK, versions, CPU affinity and benchmark settings as the DLL rerun above,
with a one-minute starting host load of 1.71.

| Metric | Stryker median (range) | Rmut median (range) | Paired median ratio (range) | Gate |
| --- | ---: | ---: | ---: | ---: |
| Wall time | 12.90 s (12.76–13.61) | 11.40 s (10.49–12.95) | 0.883× (0.771–0.952) | 0.50×, fail |
| Peak cgroup memory | 248.36 MiB (247.21–249.38) | 218.81 MiB (218.22–220.55) | 0.883× (0.876–0.892) | 0.80×, fail |
| Process-tree CPU | 14.67 CPU-s (14.62–14.80) | 11.89 CPU-s (11.84–11.97) | 0.809× (0.806–0.814) | 0.80×, fail |

The CPU and peak-memory ratios were below both prior DLL candidates across
all observed pairs. Wall time was lower than Stryker in all five measured
pairs. The wall-ratio range overlaps measurements from both prior DLL runs,
so the size of the incremental wall improvement across hosted VMs is
uncertain. The time saved fits within the eliminated restore and compiler
work, and both tools' CPU usage fits within the two-core budget.

In the separate instrumented run, the baseline build ran restore (1.047 s
inclusive) and two C# compiler tasks (4.449 s combined). The incremental
build ran one C# compiler task (1.815 s) and skipped restore. The trace
showed seven separate testhosts. The six switched VSTest command invocations
took 1.417–1.520 s apiece under tracing. Saving their roughly 0.5 s launch
interval alone would leave a substantial wall-time gap to the gate.

The maximum sampled proportional set size (PSS) was 305.18 MiB across 427
samples, during the original baseline build. MSBuild accounted for 179.18 MiB
and its second C# compiler process for 93.88 MiB at that sample. This
trace-session diagnostic includes the tracer and shim and may miss shorter
peaks. PSS apportions shared mappings and excludes the cgroup's unmapped
page cache. The timed memory gate uses the separate, untraced cgroup peak.

## Direct VSTest console experiment

The [first direct-console run](https://github.com/RuiCostafrg/rmut/actions/runs/46074562230/artifacts/15234573339)
measured revision `3b8bc26` on AMD EPYC 9V74. The preceding incremental run
used Intel Xeon 6975P-C. The first direct-console run used two pinned
logical CPUs and had a starting load of 1.75. All five measured pairs and
the excluded warmup matched the mutation identities and outcomes, confirmed
incremental preparation, and used switched execution for all five mutants.

| Metric | Stryker median (range) | Rmut median (range) | Paired median ratio (range) | Gate |
| --- | ---: | ---: | ---: | ---: |
| Wall time | 16.21 s (16.17–16.32) | 11.86 s (11.85–11.95) | 0.733× (0.726–0.737) | 0.50×, fail |
| Peak cgroup memory | 230.90 MiB (230.74–231.25) | 179.64 MiB (179.56–180.30) | 0.778× (0.777–0.781) | 0.80×, pass |
| Process-tree CPU | 20.31 CPU-s (20.29–20.37) | 15.11 CPU-s (15.09–15.19) | 0.744× (0.741–0.749) | 0.80×, pass |

The direct-console trace measured seven new testhosts. Median command
startup to testhost execution was 0.383 s for the six direct invocations,
compared with 0.510 s in the earlier incremental wrapper trace. The runs
used different VM types, and the direct run's absolute Rmut CPU use and
wall time were higher than the preceding incremental run. The paired
results establish the gates for each hosted run. They leave the size of
the direct launcher's end-to-end contribution unconfirmed.

The trace peaked at 264.90 MiB sampled PSS in the original baseline build,
with MSBuild at 139.83 MiB and the compiler at 93.47 MiB. The same baseline
phase dominated the previous trace. Rmut needs to save about 3.75 s on
this VM to reach the wall gate, while the observed launcher interval
accounts for about 2.30 s across the six switched invocations.

## Direct-console replication and parallel pilot

All three runs completed five equivalent measured pairs and one excluded
warmup. Each verified direct-console selection and all five switched
mutants. Each was pinned to two logical CPUs. The two serial runs used
Intel Xeon 6975P-C VMs, and the parallel pilot used AMD EPYC 9V45.

| Rmut configuration | Wall ratio (range) | Peak memory ratio (range) | CPU ratio (range) |
| --- | ---: | ---: | ---: |
| [Direct launch with SDK host forwarding](https://github.com/RuiCostafrg/rmut/actions/runs/46074808513/artifacts/15235140089) | 0.803× (0.726–0.874), fail | 0.883× (0.874–0.889), fail | 0.771× (0.770–0.792), pass |
| [Direct launch and workstation GC in the build processes](https://github.com/RuiCostafrg/rmut/actions/runs/46074988025/artifacts/15234778337) | 0.910× (0.778–0.980), fail | 0.887× (0.882–0.891), fail | 0.776× (0.771–0.782), pass |
| [Two Rmut workers against the serial Stryker reference](https://github.com/RuiCostafrg/rmut/actions/runs/46075358751/artifacts/15234870897) | 0.740× (0.703–0.818), fail | 0.785× (0.784–0.793), pass | 0.779× (0.754–0.806), inconclusive |

The workstation GC trial failed to reduce build memory. The sampled compiler
at the peak used 95.67 MiB PSS with workstation GC and 94.33 MiB in the
direct-launch replication. The experiment was reverted. The parallel
pilot retained workstation GC and used a different CPU model. Its two
pairs of mutant testhosts overlapped by 1.01 s and 0.93 s, respectively,
and the trace showed seven distinct testhosts. The pilot confirms overlapping
execution in private workspaces. The parallel gate workload uses two
workers on both tools.

## Matched two-worker runs

Both tools had two workers on two pinned logical CPUs. Each run used an
Intel Xeon 6975P-C VM with starting loads of 1.67 and 2.11 respectively.
All five measured pairs and the excluded warmup agreed on every mutation
and used the direct console for all Rmut mutants.

| Rmut configuration | Wall ratio (range) | Peak memory ratio (range) | CPU ratio (range) |
| --- | ---: | ---: | ---: |
| [Control first, then two workers](https://github.com/RuiCostafrg/rmut/actions/runs/46076076304/artifacts/15235636478) | 0.728× (0.701–0.803), fail | 0.746× (0.734–0.763), pass | 0.746× (0.735–0.751), pass |
| [Control overlaps the first mutant](https://github.com/RuiCostafrg/rmut/actions/runs/46076429944/artifacts/15234744786) | 0.631× (0.599–0.687), fail | 0.746× (0.735–0.762), pass | 0.748× (0.745–0.755), pass |

The latter run measured Rmut at 8.64 s median wall time (7.94–8.69 s)
and Stryker at 12.90 s (12.65–13.70 s). This leaves a 2.19 s gap
between the Rmut median and half the Stryker median. The diagnostic
confirmed three waves of two distinct testhosts after the original
baseline, with the paired testhosts overlapping by 0.91–1.04 s. The
highest sampled PSS was again in the original build, at 306.08 MiB.
The measured CPU use of 11.44 CPU-s implies a lower bound of 5.72 s
on two logical CPUs even if all work were parallelizable.

## Private Roslyn compiler

The private compiler runs across the two SDK builds under a unique pipe
name, while each test invocation retains its own testhost. Both hosted
runs used two workers per tool on two pinned CPUs. Five measured pairs and
one excluded warmup matched every mutant identity and outcome in each run.

| Revision and host | Wall ratio (range) | Peak memory ratio (range) | CPU ratio (range) |
| --- | ---: | ---: | ---: |
| [Initial, AMD EPYC 7763](https://github.com/RuiCostafrg/rmut/actions/runs/46102611817/artifacts/15246327824) | 0.555× (0.531–0.561), fail | 0.727× (0.719–0.787), pass | 0.590× (0.583–0.591), pass |
| [Clean-fallback revision, AMD EPYC 9V45](https://github.com/RuiCostafrg/rmut/actions/runs/46102735349/artifacts/15245498816) | 0.489× (0.463–0.499), pass | 0.728× (0.723–0.803), inconclusive | 0.578× (0.575–0.581), pass |

The clean-fallback revision finished in 6.49 s (6.38–6.54 s) against
Stryker's 13.16 s (13.00–14.11 s). Four memory pairs were at or below
0.735×. The last pair was 0.803×, so no run passed all three gates.
The initial run had an analogous final-pair increase from roughly
209 MiB to 224 MiB in Rmut. The sources of those individual cgroup peak
values are unverified.

The Roslyn logs show three successful server compilation requests and
the trace shows a single server PID, no standalone compiler, and a clean
exit before the switched tests. The second build's Csc task took 0.163 s
on the newer AMD VM. The sampled memory peak shifted to the original test
while the compiler server remained idle. The server accounted for
124.80 MiB PSS out of 301.45 MiB total sampled PSS in that run.
The tests and profiler each use separate processes. The untraced memory
gate uses cgroup accounting.

A [compact-heap trial](https://github.com/RuiCostafrg/rmut/actions/runs/46103175410/artifacts/15246058100)
on an Intel Xeon Platinum 8573C VM also matched all five pairs. Its median
ratios were 0.554× wall (0.523–0.560, fail), 0.815× peak memory
(0.812–0.845, fail), and 0.588× CPU (0.584–0.600, pass). The diagnostic
peak was 332.49 MiB PSS during the original build. The trial used a
different CPU model, so it cannot isolate the effect of the GC setting.
The setting was reverted because this run did not demonstrate a memory
gate improvement.

The [untuned Xeon replication](https://github.com/RuiCostafrg/rmut/actions/runs/46103692441/artifacts/15246702580)
used an Intel Xeon 6975P-C VM. All five measured pairs matched. The
median paired wall ratio was 0.472× (0.442–0.567), which crossed the
0.50× gate. Peak memory failed at 0.813× (0.807–0.830). CPU passed
at 0.585× (0.583–0.598). The diagnostic peak of 333.59 MiB PSS occurred
during the original build, with 178.92 MiB in MSBuild and 122.29 MiB
in the private compiler.

The [private compiler workstation GC trial](https://github.com/RuiCostafrg/rmut/actions/runs/46125413191/artifacts/15255855705)
used the same Xeon 6975P-C CPU model as the untuned replication on a
separate VM. All five measured pairs matched. Wall time was inconclusive
at 0.529× (0.443–0.598), peak memory failed at 0.845× (0.831–0.878),
and CPU passed at 0.586× (0.585–0.592). The original build again reached
the sampled PSS peak at 333.57 MiB, within 0.03 MiB of the untuned trace.
The workstation setting was reverted.

## Original build phase isolation

Both trials used two workers per tool on Intel Xeon 6975P-C VMs.
The requested baseline mode was required in every timed sample. All five
pairs matched the mutation identities and outcomes in both trials.

| Baseline mode | Wall ratio (range) | Peak memory ratio (range) | CPU ratio (range) |
| --- | ---: | ---: | ---: |
| [Single MSBuild node](https://github.com/RuiCostafrg/rmut/actions/runs/46134823755/artifacts/15258888775) | 0.527× (0.470–0.552), inconclusive | 0.805× (0.80001–0.816), fail | 0.588× (0.583–0.591), pass |
| [Separate SDK restore](https://github.com/RuiCostafrg/rmut/actions/runs/46134823879/artifacts/15258918572) | 0.540× (0.528–0.618), fail | 0.705× (0.692–0.753), pass | 0.608× (0.603–0.626), pass |

The single-node trace had a 337.00 MiB sampled PSS peak in the original
build. The node cap was removed. Separate restore reduced the observed
median cgroup peak to 208.84 MiB and shifted the sampled PSS peak to the
original test, with the compiler still resident. The traced critical
path included SDK restore (1.90 s), the original build (4.49 s), the
original test (3.12 s), source discovery (0.78 s), the instrumented build
(1.82 s), compiler shutdown (0.37 s), and three switched test waves
(2.05–2.17 s each). The untraced median wall-time gap to half of Stryker's
median was 0.53 s. The option remains available for builds where peak
memory is the priority.

## Compiler replay diagnostic

The [hosted replication and diagnostic](https://github.com/RuiCostafrg/rmut/actions/runs/46168996286/artifacts/15273136984)
ran on an AMD EPYC 7763. All five measured separate-restore pairs matched.
Median paired ratios were 0.554× wall (0.550–0.560, fail), 0.736× peak
memory (0.723–0.787, pass) and 0.606× CPU (0.601–0.611, pass).

The separate diagnostic captured SDK-evaluated Csc arguments for the
production and test projects. Each evaluation exited before direct Csc
started. The SDK still performed output copying and finalization. Both
replayed assemblies matched the normal SDK build byte for byte. The usual
project test command passed against the replayed baseline. Reusing the
production arguments after adding a switch produced an assembly that
passed the unselected control and failed the expected assertion when
selected.

| Diagnostic path | Sum of wall time before tests | Highest phase cgroup peak |
| --- | ---: | ---: |
| SDK build with inline restore | 5.53 s | 164.50 MiB |
| Separate restore, evaluation, compiler, and finalization | 7.78 s | 72.12 MiB |

The diagnostic measured one fixture after the timed pairs and used a new
cgroup for each phase. The SDK comparison ran after the replay, with a
warm host cache. Treat these as phase observations. The separate
evaluations and finalization accounted for 3.37 s before testing, and
neither project can drop those SDK steps solely because its compiler
arguments were captured. Replay remains diagnostic-only. The supported
separate-restore option retains the SDK build and ordinary project
baseline.

A [warm replay diagnostic](https://github.com/RuiCostafrg/rmut/actions/runs/46175507563/artifacts/15276020258)
captured the production command line during a normal original build.
Five alternating pairs reused the same private compiler. The median
instrumented SDK build took 1.173 s (0.917–1.220 s). Replay and placement
of the production DLL took 0.166 s (0.115–0.170 s). The instrumented
assemblies were byte-identical in every pair, and normal project tests
passed with the switch off and failed the expected assertion with it
selected. This diagnostic timed the instrumented compilation stage.

## Guarded instrumented compiler replay

The [first guarded run](https://github.com/RuiCostafrg/rmut/actions/runs/46176156316/artifacts/15275478768)
matched all five pairs and proved replay was active. CPU and memory
passed. Wall time crossed the threshold with a 0.534× median paired
ratio and a 0.449–0.573× range.

The [initial import-guard run](https://github.com/RuiCostafrg/rmut/actions/runs/46176337012/artifacts/15275907207)
exited normally on the warmup but used SDK compilation. The trace showed
capture arguments on the original build and an ordinary SDK build in
place of replay. The wildcard check was rejecting SDK files under
`Current/Microsoft.Common.targets/ImportAfter`. The exception now names
`Microsoft.TestPlatform.ImportAfter.targets` and
`Microsoft.NET.Build.Extensions.targets` in the selected SDK directory.
Custom imports in that directory or the user extensions directory still
disable replay.

The [corrected run](https://github.com/RuiCostafrg/rmut/actions/runs/46176830115/artifacts/15276221300)
used the pinned .NET SDK 10.0.404 on an AMD EPYC 7763 and two workers per
tool. All five measured pairs matched and required the replay success
marker. The trace shows direct compiler execution and the marker.

| Metric | Median paired ratio (range) | Gate |
| --- | ---: | ---: |
| Wall time | 0.537× (0.514–0.542) | 0.50×, fail |
| Peak memory | 0.752× (0.738–0.783) | 0.80×, pass |
| CPU time | 0.591× (0.574–0.628) | 0.80×, pass |

Rmut's median wall time was 11.70 s against 22.14 s for Stryker.
The median still needs to drop about 0.63 s to reach half the
Stryker median on that run.

## Source discovery from the original build

The [reference replay run](https://github.com/RuiCostafrg/rmut/actions/runs/46238705814/artifacts/15300902809)
used the production code from `b98b779` with additional diagnostic tooling.
All five timed pairs matched. Median paired ratios were 0.532× wall
(0.470–0.537, inconclusive), 0.720× peak memory (0.705–0.753, pass),
and 0.561× CPU (0.556–0.566, pass).

A separate shim run omitted strace, process memory sampling, and compiler
debug logs. It observed 10.430 s end to end on the Xeon Platinum 8573C.
The stages below come from the same hosted run. Each switched wave
contains two overlapping test commands.

| Reference stage | Untraced shim | Traced |
| --- | ---: | ---: |
| Restore | 1.055 s | 2.132 s |
| Original build | 2.463 s | 5.039 s |
| Original project test | 1.269 s | 3.106 s |
| Standalone MSBuild source discovery | 0.392 s | 0.807 s |
| Instrumented compiler replay | 0.149 s | 0.372 s |
| Private compiler shutdown | 0.092 s | 0.204 s |
| Three switched test waves | 4.084 s | 7.324 s |

The original build and tests still dominate. Capturing authored source
paths and launch metadata during the original build removes a separate
serial SDK invocation. The runner checks that the original project and
the private workspace's authored C# file set still match after the
baseline tests. It uses normal MSBuild discovery when validation fails.

The [first captured-discovery run](https://github.com/RuiCostafrg/rmut/actions/runs/46238821590/artifacts/15301635858)
used `6871f16` on AMD EPYC 9V45. Both tools used two workers and
all five pairs matched. The harness required capture and replay in
every sample. The untraced shim confirmed that no standalone MSBuild
discovery ran.

| Metric | Median paired ratio (range) | Gate |
| --- | ---: | ---: |
| Wall time | 0.455× (0.443–0.472) | 0.50×, pass |
| Peak memory | 0.769× (0.739–0.787) | 0.80×, pass |
| CPU time | 0.544× (0.530–0.560) | 0.80×, pass |

The reference and candidate used different CPU models. The candidate's
gate verdict applies to the matched fixture on that runner. This evidence
does not cover the real-project or incremental benchmark branches.

The real-project conformance branch shares the benchmark driver and
workload definitions with this branch. Its pinned SmartEnum and
FluentValidation comparisons need fresh parity and timing evidence.
The incremental replay branch also changes `CompilerReplay` and
`EvaluationSession`. Integrating captured discovery there requires
keeping its input and outcome cache checks and retaining standard
discovery when the capture is missing or stale. The clean fixture
results here do not verify that integration.

The [independent replication](https://github.com/RuiCostafrg/rmut/actions/runs/46238992582/artifacts/15301870397)
used the pruned source validator in `703579f` on AMD EPYC 9V74. All
five pairs matched and required capture and replay. Median paired
ratios were 0.493× wall (0.473–0.516, inconclusive), 0.766× peak memory
(0.729–0.788, pass), and 0.561× CPU (0.560–0.570, pass). The untraced
shim recorded 8.911 s overall, with 0.946 s in restore, 2.361 s in the
original build, 1.179 s in the original project test, and 3.427 s across
the three switched waves. The final source-set regression uses ordinary
discovery when the baseline adds a C# file.

## Direct MSBuild after SDK restore

Both trials preserved the SDK restore and original project test. The
second aligned the forwarded no-restore arguments with the CLI and
added a clean SDK retry if baseline verification rejected the direct
build. All five pairs matched in each run and used two workers per tool.

| Trial | Wall ratio (range) | Peak memory ratio (range) | CPU ratio (range) |
| --- | ---: | ---: | ---: |
| [Initial direct invocation, Xeon 6975P-C](https://github.com/RuiCostafrg/rmut/actions/runs/46239630676/artifacts/15301591695) | 0.522× (0.442–0.575), inconclusive | 0.711× (0.708–0.717), pass | 0.551× (0.547–0.558), pass |
| [Aligned direct invocation, EPYC 7763](https://github.com/RuiCostafrg/rmut/actions/runs/46239811864/artifacts/15301179025) | 0.496× (0.486–0.511), inconclusive | 0.738× (0.735–0.778), pass | 0.563× (0.551–0.567), pass |

The direct original build took 1.740 s and 2.918 s in the two untraced
diagnostics. The captured-discovery reference used a different CPU
model and took 2.361 s in that stage. These observations do not
isolate a speedup from removing CLI forwarding. The experimental
direct-build mode was removed. Captured discovery retains the normal
SDK build and normal project baseline.

## VSTest controller reuse probe

The [guarded captured-discovery trace](https://github.com/RuiCostafrg/rmut/actions/runs/46238992582/artifacts/15301870397)
shows six switched VSTest controller processes over three two-worker
waves. The controller's executable start to testhost executable start
took 471–525 ms per invocation under tracing. Testhost lifetime took
1,653–1,873 ms and controller shutdown after testhost exit took 116–194
ms. The corresponding untraced switched waves took 1.167, 1.103 and
1.133 s. Tracing inflates these intervals, and controller-to-testhost
time includes testhost selection and launch, so it is an upper bound on
the startup that reuse could remove.

An untraced ARM64 probe compared starting a TranslationLayer controller
for every invocation with using one controller for three sequential
runs. Both modes copied the same built fixture to a fresh directory for
each run and required one executed test and a per-directory TRX. The
local SDK-bundled VSTest console failed to resolve the ARM64 testhost in
both direct and TranslationLayer execution, so the measurement used
the portable VSTest 18.12.0 console with .NET SDK 10.0.404.

| Mode in execution order | Run 1 | Run 2 | Run 3 | Total including teardown |
| --- | ---: | ---: | ---: | ---: |
| Fresh | 7.603 s | 6.099 s | 6.198 s | 20.197 s |
| Reuse | 7.478 s | 5.323 s | 3.504 s | 16.407 s |
| Reuse | 6.185 s | 4.017 s | 3.493 s | 13.823 s |
| Fresh | 9.244 s | 6.486 s | 7.537 s | 23.627 s |

All twelve tests passed. The adapter reported discovery on every run,
including with reuse. This measures the potential to reuse a
controller. It does not establish installed benchmark performance
against the direct CLI or preserve its failure classifications.

The [first hosted probe on EPYC 7763](https://github.com/RuiCostafrg/rmut/actions/runs/46291948585/artifacts/15322920498)
confirmed testhost isolation with the bundled SDK console. The first
direct block was cold and the TranslationLayer timers omitted wrapper
process startup and exit. The [corrected probe on Xeon 8573C](https://github.com/RuiCostafrg/rmut/actions/runs/46292324941/artifacts/15322437037)
warmed the direct path, measured the whole block at a common boundary,
and verified the parent controller PID from each fresh testhost.

| Launch mode | First measured block | Second measured block |
| --- | ---: | ---: |
| Direct VSTest CLI | 2.608 s | 2.353 s |
| Fresh TranslationLayer controller per invocation | 2.989 s | 2.933 s |
| One reused TranslationLayer controller | 2.599 s | 2.537 s |

Each block ran the fixture three times serially on the same two-CPU
allocation. All runs passed with independent testhost PIDs, private
working directories, distinct selector values and valid TRX files.
Reused controllers each served three fresh testhosts. Reuse reduced
TranslationLayer overhead but yielded no measured gain over the
current direct CLI. Keep direct launch for production.

## Original project test startup probe

The untraced captured-discovery diagnostic spent 1.179 s in the
original SDK project test. The traced counterpart started the VSTest
controller 1.385 s after entering the SDK test process. That traced
interval includes SDK evaluation and tracing overhead.

A [hosted follow-up on Xeon 6975P-C](https://github.com/RuiCostafrg/rmut/actions/runs/46293117515/artifacts/15322967153)
compared `dotnet test --no-build --no-restore` and `dotnet exec
vstest.console.dll` against the same fixture, with a newly built private
workspace per invocation and build time excluded. Every test ran in
its expected output directory, received its selector, and produced a
passing TRX. After the single 1.170 s project warmup, the measured
project runs were 1.072, 1.018 and 1.770 s. Direct runs were 0.567,
1.368 and 0.568 s. The medians differ by 0.504 s on this fixture,
with overlap between the observed ranges. This bounds the potential
gain from avoiding repeated SDK test evaluation for a simple project.
The production baseline still runs the SDK project test, whose target
hooks can change behavior for other projects.

## Guarded original baseline assembly

The opt-in guarded launch uses the original assembly identified by the SDK
build. The installed harness requires the guard to activate during each
warmup and measured run. Each runner completed five equivalent pairs
with two workers per tool.

| Runner and raw evidence | Wall ratio (range) | Peak memory ratio (range) | CPU ratio (range) |
| --- | ---: | ---: | ---: |
| [Xeon 8573C](https://github.com/RuiCostafrg/rmut/actions/runs/46350623675/artifacts/15346416500) | 0.487× (0.471–0.529), inconclusive | 0.654× (0.643–0.707), pass | 0.550× (0.533–0.611), pass |
| [EPYC 9V45](https://github.com/RuiCostafrg/rmut/actions/runs/46350630222/artifacts/15346058416) | 0.434× (0.417–0.443), pass | 0.629× (0.612–0.633), pass | 0.530× (0.528–0.539), pass |
| [EPYC 9V74](https://github.com/RuiCostafrg/rmut/actions/runs/46384681867/artifacts/15360546714) | 0.478× (0.444–0.484), pass | 0.623× (0.610–0.669), pass | 0.541× (0.533–0.564), pass |

The separate differential step on the first two runs inherited VSTest overrides
from its outer testhost and failed its activation assertion. The
installed benchmark ran from the shell and observed the guarded launch
in every pair. The Xeon wall range still crosses the 0.50 gate.

The [shell-equivalent differential](https://github.com/RuiCostafrg/rmut/actions/runs/46384681867)
passed after isolating the verification fixture from the outer testhost
environment. It checks both test rows and the assembly name for passing
and failing baselines, plus execution of a project VSTest hook on fallback.

### Full-project integration

Keep the original project's SDK test command as the default when
extending the workload. The direct original test is an explicit opt-in
that depends on the same simple two-project compiler replay shape.
It requires Linux x64, SDK 10.0.404, the default .NET 10 output layout,
and the audited xUnit, adapter and Microsoft.NET.Test.Sdk build
imports. A different SDK, import, target assembly, runsettings,
test adapter override, filter, collector or runner uses the normal
project command. Keep the switched control and fresh-workspace tests
in the full-project benchmark, and inspect the activation marker
before attributing any result to the guarded original test.

The existing Xeon pairs retain end-to-end times and Stryker bootstrap
logs. They cannot locate Rmut's slow phase within a pair. Dispatch
`trace_paired_phases=true` to collect monotonic child start and end
times in each installed Rmut log without the process shim or strace.
Compute the union of overlapping child intervals when comparing
worker waves. The two tools' absolute times and Stryker's own
phase logs are needed to distinguish Rmut delay from a faster
denominator.

The [instrumented Xeon 6975P-C run](https://github.com/RuiCostafrg/rmut/actions/runs/46388296850/artifacts/15362435821)
localized the extra time to the original VSTest child. Between pairs
05 and 06, Rmut wall time rose 0.863 s and original VSTest rose 0.766 s.
Restore rose 0.008 s, original build 0.032 s and the combined switched
windows 0.065 s. The original VSTest child ran in two clusters across
the five measured pairs, at 0.569–0.588 s and 1.344–1.353 s. Stryker
also ran 0.706 s faster in pair 06. Use `diag_original_vstest=true`
with phase tracing to investigate the delay inside VSTest. Diagnostic
logging can change timings, so use those logs to locate waits and
keep gate evidence from the non-diagnostic run.

Two VSTest diagnostic runs followed. On
[EPYC 9V74](https://github.com/RuiCostafrg/rmut/actions/runs/46510266007/artifacts/15422187546),
the measured original child stayed between 0.796 and 0.807 s. On
[EPYC 9V45](https://github.com/RuiCostafrg/rmut/actions/runs/46592902187/artifacts/15460906250),
the same delay reproduced outside Xeon. Pair 04 took 1.382 s in
the original child versus 0.597 s in pair 05. The xUnit testhost
spent 0.771 s between Discovery Start and Discovery Complete in
pair 04 versus 0.022 s in pair 05. The console observed the same
gap while waiting for the host's discovery message. This localizes
the outlier to discovery inside testhost. The available trace has
no finer-grained xUnit events in that interval.
