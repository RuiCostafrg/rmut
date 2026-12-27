# CLI JSON report allocations

The writer now sends UTF-8 directly to the temporary file. The report objects
still live in memory. This measures the cost of writing an existing report,
including serializer setup, file close and publication. It excludes report
construction, hashing and removal. Allocations are process-wide managed bytes,
not peak memory. Timings cover only the writer.

Linux arm64, .NET SDK 11.0.101, runtime 10.0.16, Release, one logical CPU.
Each size had one warm-up pair and five measured pairs in the same process,
original first in each pair. Values are median (min–max).

| Results | Writer | Allocated bytes | Wall ms |
| ---: | --- | ---: | ---: |
| 100 | Original | 192,248 (192,248–192,672) | 5.379 (3.631–6.733) |
| 100 | Stream | 86,208 (86,208–97,032) | 6.061 (3.833–19.108) |
| 10,000 | Original | 11,223,248 (11,223,168–19,598,728) | 41.881 (39.165–60.168) |
| 10,000 | Stream | 110,120 (107,432–164,800) | 41.127 (33.176–62.426) |
| 100,000 | Original | 111,912,904 (111,897,672–178,944,136) | 539.711 (424.633–657.264) |
| 100,000 | Stream | 342,432 (326,904–365,576) | 559.404 (346.333–586.038) |

The allocation reduction grows with report size. Wall times overlap and the
largest median increased by 3.6%. There is no demonstrated runtime speedup.
All writes at each size had identical SHA-256 and length (27,853, 2,785,588
and 27,954,088 bytes respectively), including six additional streaming
writes per size under a 96 MiB managed heap limit.

## Reproduce from the repository root

Select an available logical CPU in place of 4 if needed. The standalone
project links the production writer and report records. It supplies the
unused PartialRun record to avoid building the rest of the CLI. Original
uses the writer from commit 4e8edd6.

```bash
export TMPDIR=/root/.cache/rmut-tests DOTNET_GCHeapHardLimit=0x60000000
mkdir -p "$TMPDIR"
dir=$(mktemp -d)
cat > "$dir/render.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="$PWD/src/Rmut.Cli/RunReport.cs;$PWD/src/Rmut.Cli/ReportWriter.cs"/>
  </ItemGroup>
</Project>
XML
cat > "$dir/Program.cs" <<'CS'
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rmut.Cli;

using var cancellation = new CancellationTokenSource();
var dir = Directory.CreateTempSubdirectory();
try
{
    foreach (var n in new[] { 100, 10000, 100000 })
    {
        var report = new RunReport(new(Outcome.Passed), Enumerable.Range(0, n).Select(i =>
            new MutantResult(i.ToString("X64"), $"src/Product/Feature{i/100}.cs", i%100+1,
                "+", "-", i%2 == 0 ? Outcome.Killed : Outcome.Survived, null, i%100*45)).ToArray());
        var path = Path.Combine(dir.FullName, "report.json");
        for (int j = 0; j < 12; j++)
        {
            bool old = j%2 == 0;
            if (old && args.Length > 0) continue;
            var start = GC.GetTotalAllocatedBytes(true);
            var t = Stopwatch.StartNew();
            if (old) await Original(report, path, cancellation.Token);
            else await ReportWriter.WriteAsync(report, path, cancellation.Token);
            t.Stop();
            var bytes = GC.GetTotalAllocatedBytes(true) - start;
            using (var file = File.OpenRead(path))
                Console.WriteLine($"{n} {j} {t.Elapsed.TotalMilliseconds:F3} {bytes} {file.Length} {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file))}");
            File.Delete(path);
        }
    }
}
finally { dir.Delete(true); }

static async Task Original(RunReport report, string reportPath, CancellationToken token)
{
    var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
    jsonOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
    var json = JsonSerializer.Serialize(report, jsonOptions);
    var temporaryPath = Path.Combine(Path.GetDirectoryName(reportPath)!, $".rmut-{Guid.NewGuid():N}.tmp");
    try
    {
        await File.WriteAllTextAsync(temporaryPath, json + Environment.NewLine, token);
        token.ThrowIfCancellationRequested();
        File.Move(temporaryPath, reportPath);
    }
    finally
    {
        File.Delete(temporaryPath);
    }
}
namespace Rmut.Cli {internal record PartialRun(IReadOnlyList<string> ChangedFiles,int UntestedMutants);}
CS
dotnet build "$dir/render.csproj" -c Release
dll="$dir/bin/Release/net10.0/render.dll"
taskset -c 4 dotnet "$dll" > "$dir/paired"
DOTNET_GCHeapHardLimit=0x06000000 taskset -c 4 dotnet "$dll" stream > "$dir/limited"
# Expect one unique length and digest per size.
cat "$dir/paired" "$dir/limited" | cut -d' ' -f1,5,6 | sort -u
# Columns are size, iteration, ms, allocated bytes, length, digest.
# Drop iterations 0 and 1. Even iterations are original, odd are streamed.
cat "$dir/paired"
```
