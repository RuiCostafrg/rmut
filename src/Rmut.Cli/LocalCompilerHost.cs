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
    private readonly string compilerDirectory;
    private readonly object host;
    private readonly ConstructorInfo request;
    private readonly MethodInfo compile;
    private readonly Type completed;
    private readonly FieldInfo exitCode;
    private readonly FieldInfo output;

    public LocalCompilerHost(string directory)
    {
        compilerDirectory = directory;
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

    private readonly IncrementalCompiler.SdkReferences sdkReferences = new();
    private readonly Dictionary<(string Directory, bool Strict, bool InMemory, bool Audit), IncrementalCompiler> compilations = new();

    public ProcessResult Compile(string directory, string[] arguments, bool audit = false, bool emit = false, CompilerClient.Edit? edit = null)
    {
        var key = (directory, arguments.Contains("/warnaserror+:0436"), edit is not null, audit);
        // A cached plan was already allowlisted. TryEmit still requires every
        // argument and the on-disk analyzer configuration to match.
        if (emit && !audit && (compilations.ContainsKey(key) ||
            IncrementalCompiler.SupportsEmission(directory, arguments, compilerDirectory)))
        {
            if (!compilations.TryGetValue(key, out var emitter))
                compilations.Add(key, emitter = new IncrementalCompiler(directory, arguments, sdkReferences));
            if (emitter.TryEmit(arguments, edit) is { } emitted)
                return emitted;
        }
        // The disk tree deliberately has no edit. Only the parent can retry
        // after restoring the workspace and materializing the mutated source.
        if (edit is not null)
            return new ProcessResult(-1, "", "Cannot compile an in-memory edit with this plan.");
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
        if (!compilations.TryGetValue(key, out var comparison))
            compilations.Add(key, comparison = new IncrementalCompiler(directory, arguments));
        comparison.Verify(arguments, result);
        return result with { AuditSeconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds };
    }
}
