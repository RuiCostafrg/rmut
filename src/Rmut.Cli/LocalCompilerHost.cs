using System.Reflection;
using System.Runtime.Loader;

namespace Rmut.Cli;

// Runs only inside the disposable compiler client. This opt-in experiment
// uses the pinned SDK's own server implementation with its normal analyzer,
// generator and metadata caches, without a second long-lived process.
internal sealed class LocalCompilerHost
{
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic |
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
    private readonly object host;
    private readonly ConstructorInfo request;
    private readonly MethodInfo compile;
    private readonly Type completed;
    private readonly FieldInfo exitCode;
    private readonly FieldInfo output;

    public LocalCompilerHost(string directory)
    {
        var sdk = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(directory, "VBCSCompiler.dll"));
        Type Find(string suffix) => sdk.GetType("Microsoft.CodeAnalysis." + suffix, throwOnError: true)!;
        var logger = Find("CommandLine.EmptyCompilerServerLogger").GetProperty("Instance", Members)!.GetValue(null);
        var server = Find("CompilerServer.CompilerServerHost");
        var constructor = server.GetConstructors(Members).Single(c => !c.IsStatic);
        request = Find("CompilerServer.RunRequest").GetConstructors(Members).Single(c => !c.IsStatic);
        if (!constructor.GetParameters().Select(p => p.Name).SequenceEqual(["clientDirectory", "sdkDirectory", "logger"]) ||
            !request.GetParameters().Select(p => p.Name).SequenceEqual(
                ["requestId", "language", "workingDirectory", "tempDirectory", "libDirectory", "arguments"]))
            throw new NotSupportedException("Unrecognized SDK compiler host signature.");
        host = constructor.Invoke([directory, null, logger]);
        compile = server.GetMethod("RunCompilation", Members)!;
        completed = Find("CommandLine.CompletedBuildResponse");
        exitCode = completed.GetField("ReturnCode", Members)!;
        output = completed.GetField("Output", Members)!;
    }

    private readonly Dictionary<(string Directory, bool Strict), CompilationAudit> audits = new();

    public ProcessResult Compile(string directory, string[] arguments, bool audit = false)
    {
        string[] command = ["/noconfig", .. arguments];
        var input = request.Invoke([Guid.NewGuid().ToString(), "C#", directory, Path.GetTempPath(),
            Environment.GetEnvironmentVariable("LIB"), command]);
        var response = compile.Invoke(host, [input, CancellationToken.None]);
        // A server rejection (including changed analyzer binaries) must go
        // through a restored workspace. It is never a mutant build failure.
        if (!completed.IsInstanceOfType(response) || exitCode.GetValue(response) is not int code ||
            code is not (0 or 1) || output.GetValue(response) is not string text)
            throw new InvalidDataException("SDK compiler host did not complete the request.");
        var result = new ProcessResult(code, text, "");
        if (!audit)
            return result;

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var key = (directory, arguments.Contains("/warnaserror+:0436"));
        if (!audits.TryGetValue(key, out var comparison))
            audits.Add(key, comparison = new CompilationAudit(directory, arguments));
        comparison.Verify(arguments, result);
        return result with { AuditSeconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds };
    }
}
