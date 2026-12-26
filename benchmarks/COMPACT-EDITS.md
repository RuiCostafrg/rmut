# Compact mutation requests

Compared with 4e8edd6 on a shared Linux ARM64 host, .NET SDK 11.0.101 and Rust 1.100.
Build each revision with `dotnet build src/Rmut.Cli -c Release` and save separate
copies of the entire `src/Rmut.Cli/bin/Release/net10.0` directories as BASE and HEAD.
Use `CC=gcc`, `DOTNET_GCHeapHardLimit=0x60000000` and a temporary directory
outside the input workspace. Each measurement used five pairs, reversing the
order each pair, starting with BASE.

## Native process

Run `taskset -c 4 python3 benchmarks/compact_edits.py BASE/rmut-native HEAD/rmut-native`
with an available CPU. The timer includes startup, reading scripted replies,
discovery, serialization and writing stdout to a temporary file. The script
then reconstructs each edit and compares the message sequence and full report.
Each case has 1,000 announcements, 1,000 evaluations and 1,000 ignored blocks.

| Files × methods | Revision | Edit request bytes | All stdout bytes | Median ms (min–max) |
| --- | --- | ---: | ---: | ---: |
| 20 × 50 | BASE | 4,971,700 | 5,843,785 | 119.7 (115.5–123.5) |
| 20 × 50 | HEAD | 314,076 | 1,186,161 | 99.8 (88.2–107.9) |
| 1 × 1,000 | BASE | 94,058,000 | 94,929,347 | 511.2 (502.0–540.8) |
| 1 × 1,000 | HEAD | 315,514 | 1,186,861 | 96.3 (83.1–139.1) |

The single file used about 298 times fewer bytes for edits and 80 times fewer
bytes overall. The native process took about one fifth as long. This excludes
managed reconstruction, compilation and test execution.

## End to end

Copy `fixtures/Consumer` outside the checkout, create an empty `.git` directory
in the copy to bound workspace discovery, and run from that copy. Time each
process through exit, using absolute paths and a different report outside the
copy each time. Use the same fixture for both builds, without CPU pinning.

```sh
NuGetAudit=false dotnet "$build/Rmut.Cli.dll" run --project Calculator/Calculator.csproj \
  --test-project Calculator.Tests/Calculator.Tests.csproj --test-host warm \
  --mutant-build method-copies --json "$report"
```

All ten JSON reports were byte-identical, with one kill and two survivors.
BASE took 69.140 s median (48.949–83.916), HEAD 56.801 s (52.499–64.431).
The ranges overlap and other work ran on the host. This small project exercises
both requests but cannot establish a CLI speedup.
