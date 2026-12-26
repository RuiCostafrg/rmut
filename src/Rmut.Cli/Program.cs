using System.Text.Json;
using System.Text.Json.Serialization;
using Rmut.Cli;

const string usage = "Usage: rmut run --project PATH --test-project PATH [--json PATH] [--discovery binary|stryker] [--execution fresh|switched] [--switched-test-assembly RELATIVE_DLL] [--switched-compiler standalone|private-server-replay] [--switched-restore integrated|separate] [--switched-replay-process shared|standalone|before-baseline-test] [--switched-workers 1 | --switched-workers 2 --switched-tests-isolated true] [--outcome-cache PATH --cache-inputs PATH] [--cache-attribution evaluate|capture] [--cache-validation serial|overlap] [--switched-baseline project|direct|direct-all] [--test-host fresh|warm] [--switched-build together|split] [--switched-baseline-threads default|extra] [--mutate-file PATH] [--test-framework TFM] [--switched-project-build clean|reuse-baseline] [--switched-project-compiler standalone|private-server] [--original-build normal|without-analyzers] [--project-build-artifacts DIRECTORY] [--mutant-build msbuild|in-memory|method-copies] [--since-last-run DIRECTORY --cache-inputs PATH] [--last-build ignore|reuse] [--last-build-failures ignore|reuse]\n--switched-project-build reuse-baseline requires --execution switched without --switched-test-assembly. The other project build options require it, except --original-build, which also works with --mutant-build in-memory and method-copies.\n--project-build-artifacts also requires --mutate-file and --cache-inputs PATH.\n--since-last-run cannot be combined with --mutate-file or --outcome-cache.\n--last-build reuse and --last-build-failures reuse require --since-last-run and --mutant-build in-memory or method-copies.\n--mutant-build in-memory and method-copies require --execution fresh and cannot be combined with --outcome-cache. method-copies also requires --test-host warm.\n--test-framework cannot be combined with --outcome-cache or --switched-compiler private-server-replay.\n--switched-workers 2 requires --execution switched, --switched-test-assembly RELATIVE_DLL, and --switched-tests-isolated true.\n--cache-attribution capture requires --outcome-cache PATH, --cache-inputs PATH, and --switched-compiler private-server-replay with --execution switched and --switched-test-assembly RELATIVE_DLL.\n--switched-baseline direct and direct-all require --switched-compiler private-server-replay.\n--cache-validation overlap requires --cache-attribution capture and --switched-replay-process before-baseline-test.\n--switched-baseline-threads extra requires --switched-baseline direct or direct-all. It starts the original baseline test with one more thread pool thread than there are CPUs. A test that fails only when the pool is short of threads can then pass, and tests can see the DOTNET_ThreadPool_ForceMinWorkerThreads variable.";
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
        report.Mutants.Any(mutant => mutant.Outcome is not (Outcome.Killed or Outcome.Survived or Outcome.Ignored))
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
