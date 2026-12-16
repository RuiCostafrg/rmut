using System.Text.Json;
using System.Text.Json.Serialization;
using Rmut.Cli;

if (args is ["nunit-host", var testAssembly, var resultPath])
    return NUnitHost.Run(testAssembly, resultPath);

const string usage = "Usage: rmut run --project PATH --test-project PATH [--project-framework TFM] [--test-framework TFM] [--relational-operators boundary|boundary-and-reversal] [--json PATH] [--mutate-file PATH] [--operators shared|all] [--coverage off|attributed] [--execution fresh|switched] [--switched-project-build clean|reuse-baseline] [--switched-project-compiler standalone|private-server|single-node|single-node-private] [--project-build-artifacts DIRECTORY] [--switched-test-assembly RELATIVE_DLL] [--switched-assembly-launch sdk|direct|nunit|xunit] [--switched-compiler standalone|private-server-replay] [--switched-restore integrated|separate] [--switched-replay-process shared|standalone|before-baseline-test] [--switched-workers 1 | --switched-workers 2 --switched-tests-isolated true] [--outcome-cache PATH --cache-inputs PATH] [--since-filter test-changes] [--cache-attribution evaluate|capture] [--cache-validation serial|overlap] [--switched-baseline project|direct|direct-all|after-build]\n--switched-workers 2 requires --execution switched, --switched-test-assembly RELATIVE_DLL, and --switched-tests-isolated true.\n--cache-attribution capture requires --outcome-cache PATH, --cache-inputs PATH, and --switched-compiler private-server-replay with --execution switched and --switched-test-assembly RELATIVE_DLL.\n--switched-baseline direct and direct-all require --switched-compiler private-server-replay.\n--switched-baseline after-build requires attributed coverage and single-node-private project compilation.\n--cache-validation overlap requires an outcome cache and either --switched-project-build reuse-baseline with shared operators or after-build, or --cache-attribution capture with --switched-replay-process before-baseline-test.";
if (args is ["--help"] or ["-h"] or ["run", "--help"])
{
    Console.WriteLine(usage);
    return 0;
}

if (!RunOptions.TryParse(args, out var options))
{
    Console.Error.WriteLine(usage);
    return 2;
}

using var cancellation = new CancellationTokenSource();
ConsoleCancelEventHandler cancel = (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};
Console.CancelKeyPress += cancel;
try
{
    var reportPath = options.Json is null ? null : Path.GetFullPath(options.Json);
    if (reportPath is not null && Path.Exists(reportPath))
        throw new IOException($"Report path already exists: {reportPath}");

    var report = await NativeRunner.RunAsync(options, TimeSpan.FromMinutes(5), Console.WriteLine, cancellation.Token);
    if (reportPath is not null)
    {
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        jsonOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        var json = JsonSerializer.Serialize(report, jsonOptions);
        var temporaryPath = Path.Combine(Path.GetDirectoryName(reportPath)!, $".rmut-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temporaryPath, json + Environment.NewLine, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            File.Move(temporaryPath, reportPath);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    return report.Baseline.Outcome != Outcome.Passed || report.Error is not null ||
        report.Mutants.Any(mutant => mutant.Outcome is not (Outcome.Killed or Outcome.Survived or Outcome.NoCoverage or Outcome.Ignored))
        ? 1 : 0;
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    Console.Error.WriteLine("Run canceled.");
    return 130;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
    System.ComponentModel.Win32Exception or JsonException or ArgumentException)
{
    Console.Error.WriteLine($"Runner error: {ex.Message}");
    return 1;
}
finally
{
    Console.CancelKeyPress -= cancel;
}
