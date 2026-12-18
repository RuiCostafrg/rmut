# SmartEnum compiler diagnostic

Use the Matched SmartEnum workflow with `compiler_probe=true` to compare seven
Roslyn strategies against independent SDK compilations. This diagnostic leaves
the installed tool and performance gates unchanged. It measures the edit loop
inside the probe process. It excludes setup, the baseline and the negative controls.
The process peak includes startup. These figures cannot establish elapsed,
CPU or memory parity for a complete mutation run.

For a local run, use Linux with SDK 10.0.404, set DOTNET_ROOT to the SDK
installation root and start in an empty scratch directory. Pass the absolute
path of the extracted pair-01/rmut directory from
[the original matched run](https://github.com/RuiCostafrg/rmut/actions/runs/49774678175)
to `bash /absolute/path/to/benchmarks/roslyn-probe/run.sh`. A later download
can fail after the artifact expires. The script clones and patches a private
checkout and restores the edited file after every compiler invocation.

The 241 cases comprise 205 unselected edits, 28 missing-return retries and
eight selected edits. The SDK runs the complete captured analyzer inventory
for each case. The probe checks the distinct error IDs and reference assembly
SHA-256 for each edit, including 11 repairs that change the reference.
It does not compare diagnostic wording or positions, run downstream test
compilation, execute tests or cover the separate block probes.

The first pass emits the reference on every edit. The second tries method
diagnostics and predicts an unchanged reference after a successful check.
A method error predicts rejection without emitting a reference. Successful
method checks fall back to emission for changed declarations, local functions,
queries, method-group conversions, generator output and edits outside methods.
Lambdas require unchanged syntax, no captured variables and the same converted
delegate type to qualify for prediction. Both passes check every prediction
against the SDK. Neither models arbitrary analyzer configuration or proves
that method diagnostics include all errors discovered during emission.
Keep these predictions out of the mutation report and cache.

The SDK also recompiles all 233 cases outside ThrowHelper with the production
patch reversed, using a separate private compiler server. The comparison
requires identical rejection IDs and reference assembly digests for every
edit and repair. It checks this one exception-message change only. It
does not establish that edits in other files generally preserve compilation,
or authorize reusing test results. The eight edits in ThrowHelper are always
excluded from the seed comparison. Neither pass writes to Rmut's cache.

[Run 49947837761](https://github.com/RuiCostafrg/rmut/actions/runs/49947837761)
matched all 233 cases across the message change, including 56 compiler
rejections and 177 identical reference digests. In a separate control both
baselines compiled. Changing a private constant in one partial declaration
made an edit in the other declaration fail with CS0152 (duplicate case).
An unchanged source hash alone therefore cannot authorize reuse.

On that runner full emission took 22.62 seconds and 62.88 CPU seconds.
Method diagnostics with 29 full compilations took 7.70 seconds and 15.58
CPU seconds. Both matched all 241 SDK cases. These are isolated compiler
measurements, excluding the before-and-after SDK comparison itself.

## Independent method deltas

The fourth pass (`--delta`) uses the Hot Reload compiler API to generate
IL for one changed method at a time. Every request starts from generation
zero. No patch is applied. The probe includes baseline creation in elapsed
time and CPU and records method analyzer time separately from delta emission.
It checks each prediction against the independent SDK result and fails if
the set of routes changes size.

On local ARM64 the probe attempted 237 of 241 edits, emitted 182 nonempty
patches and rejected 55 edits. Four edits were ineligible and 25 successful
patches still needed full emission for reference validation. The 212
remaining predictions and 29 full compilations matched the recorded SDK
error sets and successful reference hashes. Counts overlap because the
closure check follows delta generation.

This measures code generation only. Debug information and local signature
callbacks return defaults, so the patches must never be applied to a live
process. A delta produces no independent reference assembly. A method-local
analyzer pass can miss project-wide failures. The probe neither supplies
classification results to the runner nor writes cache entries.

## Recompile successful groups

The fifth pass (`--lane-emit`) starts with the same one-edit-per-method
groups as `--lanes`. Remove rejected and unstable edits, reconstruct each
group from the untouched baseline, rerun generators and analyzers and emit
both implementation and reference assemblies. Require a nonempty image
and the exact baseline reference digest. A failed group sends its positive
predictions to isolated compilation. The pinned inventory check also fails
the experiment if the measured route changes.

Local ARM64 results covered 157 edits in 14 successful group emissions,
55 method-local rejections and 29 isolated compilations. All 241 results
matched independent SDK error IDs and reference digests. The additional
emissions check code generation but cannot rule out two edits masking each
other. No grouped result enters the installed runner or outcome cache.

## Isolated deltas with project-wide analysis

The sixth pass (`--delta-reference`) runs the probe's retained analyzers
over the entire edited compilation. It emits an independent IL delta for
each eligible edit and checks successful candidates against a separate
metadata-only baseline. The closure and method-group checks still apply.
The independent SDK oracle verifies every predicted reference digest and
diagnostic set. No delta is applied and no result enters the runner.

A negative control removes a static method-group conversion. Full emission
produces two different reference images because one includes a generated
delegate cache. Metadata-only emission gives the same bytes in both cases.
The probe requires this difference to remain visible. Matching a metadata
image alone cannot justify skipping an isolated build.

On Linux ARM64 with SDK 10.0.404 and tiered PGO disabled, the first pass
with a metadata-only baseline matched the 241 SDK cases in 43.71 seconds
and 85.84 CPU seconds. Project-wide analysis took 22.40 seconds across
237 attempts. Independent delta emission used 6.05 seconds and the 157
metadata checks used 5.12 seconds. The 29 fallback compilations took
6.41 seconds, including their analyzer work. These are compiler-only
diagnostics and exclude the installed test runner.

A repeat with the negative control enforced matched the same inventory
in 62.99 seconds and 98.31 CPU seconds. Analysis took 31.65 seconds.
Both samples put about half the elapsed time in project-wide analysis.

[Hosted run 50253240711](https://github.com/RuiCostafrg/rmut/actions/runs/50253240711)
matched all 241 SDK cases in each of the first six modes. Full emission
took 21.57 seconds and 61.73 CPU seconds. Independent deltas with project
analysis and metadata checks took 20.75 seconds and 58.03 CPU seconds.
Project analysis consumed 11.17 seconds of the latter run.

## Analyzer cost and scope

The profile of the sixth mode (`--analyzer-cost`) times compiler diagnostics
on a sibling compilation for each of the 237 eligible edits. It requires
55 compiler-only rejections. It also collects analyzer execution telemetry
on the candidate. Callback durations can overlap and the sibling repeats
work. Do not subtract these timers or use the profiled total for a speed claim.

On ARM64, compiler diagnostics alone took 20.52 seconds and project analysis
took 24.16 seconds. The largest analyzer callback total was 3.14 seconds
for preview feature checks. Removing individual rules would leave much
of the cost of checking unchanged code.

The seventh mode (`--file-delta`) checks syntax and semantic analyzer
diagnostics on the edited file, with the same delta and metadata checks.
Its negative control changes one method body while a compilation-wide
rule reports an error on the caller in another file. Both versions compile.
The probe requires the local check to miss the error and the full check
to catch it. This mode estimates potential savings only. It cannot certify
an isolated build or populate the outcome cache.

[Hosted run 50280203558](https://github.com/RuiCostafrg/rmut/actions/runs/50280203558)
matched all 241 SDK cases in every mode and reproduced the caller error
miss. Independent deltas with project analysis took 19.15 seconds and
52.14 CPU seconds. File analysis with the same delta and metadata checks
took 12.84 seconds and 24.72 CPU seconds. In the separate callback profile,
project analysis took 9.28 seconds. Compiler-only diagnostics took 6.77
seconds and the largest callback total was 1.48 seconds for preview checks.

A separate local ARM64 replay omitted portable PDB generation for
compile-only requests whose implementation never leaves memory. Both
versions matched the 241 SDK cases. Allocations dropped from 1.91 GB to
1.77 GB, but CPU went from 96.47 to 96.87 seconds. This single comparison
does not justify changing debug symbol generation.

The callback profile now compares analyzer failures on separate compilation
clones for every eligible case and prints the registered action counts.
All 237 local comparisons agreed. The six retained SDK analyzers registered
compilation-start, operation, symbol, syntax-node or suppression actions.
None registered a compilation or compilation-end action. Registration counts
cannot establish that a rule only reads the edited tree. The file probe
also checks a method-body edit that adds a call to a preview API defined
in another file. Both scopes must detect CA2252 after the edit.
