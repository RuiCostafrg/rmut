# FluentValidation compiler rollback diagnostic

This diagnostic uses the assemblies shipped in dotnet-stryker 5.1.0 to replay its compiler rollback on the pinned FluentValidation 11.12.0 source. It emits each disputed source edit separately before compiling the instrumented project. The JSONL records contain the isolated compilation results, compiler diagnostics for each instrumented round and the canonical identities of the edits removed in that round.

Use a .NET 10 SDK, the production source directory from the benchmark, the .NET 8 reference assembly directory, and the differential JSON produced by `compare_full_outcomes.py`. The source's sibling `CommonAssemblyInfo.cs` must be present. Run from this directory:

```sh
dotnet tool install dotnet-stryker --version 5.1.0 --tool-path "$PWD/.tools"
stock="$PWD/.tools/.store/dotnet-stryker/5.1.0/dotnet-stryker/5.1.0/tools/net10.0/any"
dotnet build -c Release -p:StockStrykerAssemblies="$stock"
python3 compare.py --probe bin/Release/net10.0/RollbackProbe.dll \
  --source "$upstream/src/FluentValidation" --references "$net8_ref" \
  --differential "$differential_json" --log "$diagnostics_jsonl" \
  --evidence "$per_edit_evidence_json"
```

The optional evidence JSON records the canonical identity, stock rollback round, and isolated compiler result for each disputed edit. Use new paths for both output files to preserve earlier runs. A successful comparison requires every disputed identity to appear in the isolated compilation records and in stock rollback. An edit removed during a rollback round can be collateral to another edit in the same member. The round-level compiler message alone cannot establish that the isolated edit caused the error. This diagnostic does not change Rmut reports.

On the 5,315-edit FluentValidation inventory, the probe reproduced all 54 disputed compiler rejections across nine rollback rounds. Compiling each canonical edit directly against the same source and references succeeded for 43 and failed for 11. The 11 produced CS0161 or CS0165. The 43 successful direct compilations show why a stock rollback label alone cannot establish that the isolated edit fails to compile. [Rmut batches](https://github.com/RuiCostafrg/rmut/actions/runs/47221688314#artifacts) [Stock reference](https://github.com/RuiCostafrg/rmut/actions/runs/47048663141#artifacts)

Using the complete nested-function rerun as input, all 11 isolated
compiler failures were among the 30 edits Rmut reported as ignored.
The other 19 ignored edits compiled in isolation. All 24 disputed
edits that Rmut tested also compiled in isolation. This identifies
which ignored edits need a compiler check before the enclosing-block
filter can be evaluated against the reference.

The full outcome diagnostic now builds a skipped block's reported
deletion before marking it ignored. It preserves compiler failures and
timeouts from that build. A successful build still requires the
existing enclosed-edit witness for the ignored outcome. Four disputed
blocks receive a default return in the executable mutation path, so the
compiler-only request uses the reported deletion directly.

A targeted protocol replay fed the independent compiler results back
to the updated Rust driver for the 30 disputed ignored edits. All 11
failed builds retained their diagnostics, and all 19 compiling controls
remained ignored. The replay used recorded compiler results. A fresh
full-project run through the SDK-backed protocol is still pending.
