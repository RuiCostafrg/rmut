# SmartEnum compiler diagnostic

Use the Matched SmartEnum workflow with `compiler_probe=true` to compare two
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
