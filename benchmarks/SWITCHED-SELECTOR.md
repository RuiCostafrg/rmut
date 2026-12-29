# Switched selector benchmark

The source is a fixed-point luma calculation over one synthetic 1920 × 1080 frame.
It exercises repeated calls to one instrumented method. A suite that calls each
method once has much less to gain.

Build the Release CLI at e2f48d6 and with the selector change. Use identical
managed files and change only the Release `rmut-native` executable. Copy
`fixtures/Consumer` outside the checkout and create an empty `.git` directory in
the copy to bound workspace discovery. Keep the two projects and replace the
contents of `Calculator/Calculator.cs` with the following code.

```csharp
namespace Consumer;
public static class Calculator
{
    public static int Luma(int r, int g, int b) => r * 77 + g * 150 + b * 29;
}
```

Use this test in `Calculator.Tests/CalculatorTests.cs`.

```csharp
using Xunit;
namespace Consumer;
public sealed class CalculatorTests
{
    [Fact]
    public void FullFrame()
    {
        long sum = 0;
        for (int i = 0; i < 1920 * 1080; i++)
            sum += Calculator.Luma(i & 255, (i >> 4) & 255, (i >> 8) & 255);
        Assert.Equal(67611551744L, sum);
    }
}
```

From the copy, time the following command from process launch through exit.
Set `CLI` to the absolute path of each CLI DLL and use a separate `REPORT`
outside the workspace each time.

```sh
taskset -c 7 dotnet "$CLI" run --project Calculator/Calculator.csproj \
  --test-project Calculator.Tests/Calculator.Tests.csproj --execution switched \
  --switched-test-assembly bin/Debug/net10.0/Calculator.Tests.dll \
  --test-host warm --json "$REPORT"
```

Require exit 0, passing controls, five warm switched executions and identical
reports. Check the actual sums in source order. They must be 47256462344,
-11674157056, 27969555520, 52389293056 and 60008488704. This distinguishes
correct selection from repeatedly killing the same mutant.

## Results

Five alternating pairs started with the changed version on a shared ARM64 Linux
device under PRoot, .NET SDK 11.0.101, with `NuGetAudit=false` and
`DOTNET_GCHeapHardLimit=0x60000000`. Times are medians in seconds with ranges.
The speedup column summarizes the five individual baseline/change ratios.

| Scope | Baseline | Changed | Paired speedup |
| --- | ---: | ---: | ---: |
| Whole CLI | 120.594 (85.360–123.365) | 66.875 (56.622–75.617) | 1.65× (1.38–1.80) |
| Through switched build | 59.906 (52.979–64.274) | 62.043 (51.019–69.368) | 0.92× (0.86–1.06) |
| Five mutants | 49.632 (28.803–54.635) | 2.658 (2.354–3.298) | 16.57× (11.46–21.08) |

Timestamp each output line with a monotonic clock. The mutant interval starts
at `Switched build ready.` and ends at the `Mutants:` summary. The whole
command also includes the final control and shutdown. Medians are calculated
separately, so dividing the two median times can differ from the median ratio.
All ten JSON reports matched byte for byte.

Each instrumented file now declares one internal class. In a separate stress
case with one addition per file across 1,000 files, generated C# grew from
287,890 to 499,670 bytes. The build intervals above overlap and do not establish
a build speedup. The benchmark measures switched execution on this workload.
Default fresh execution does not use this selector.
