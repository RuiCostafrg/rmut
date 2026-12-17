using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Rmut.Cli;

// Experimental, only inside the pinned, disposable SDK client. Consume the
// compiler events raised by Emit instead of forcing a second semantic pass.
internal sealed class AttachedAnalyzers : IDisposable
{
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic |
        BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
    private static readonly Type Driver = typeof(Compilation).Assembly.GetType(
        "Microsoft.CodeAnalysis.Diagnostics.AnalyzerDriver", throwOnError: true)!;
    private static readonly MethodInfo Attach = Driver.GetMethods(Members).Single(m =>
        m.Name == "CreateAndAttachToCompilation" && m.GetParameters().Length == 10 &&
        m.GetParameters()[4].ParameterType == typeof(Action<Diagnostic>));
    private static readonly MethodInfo Complete = typeof(Compilation).GetMethod("EnsureCompilationEventQueueCompleted", Members)!;
    private static readonly MethodInfo Read = Driver.GetMethod("GetDiagnosticsAsync", Members)!;
    private static readonly PropertyInfo Completed = Driver.GetProperty("WhenCompletedTask", Members)!;
    private readonly ConcurrentQueue<Diagnostic> failures = new();
    private readonly IDisposable driver;
    public Compilation Compilation { get; }

    public AttachedAnalyzers(Compilation input, ImmutableArray<DiagnosticAnalyzer> analyzers, AnalyzerOptions options)
    {
        var parameters = Attach.GetParameters();
        var manager = parameters[3].ParameterType.GetConstructor(Members, null, [analyzers.GetType()], null)!.Invoke([analyzers]);
        object?[] args = [input, analyzers, options, manager, (Action<Diagnostic>)failures.Enqueue,
            false, Enum.Parse(parameters[6].ParameterType, "None"), false, null, CancellationToken.None];
        driver = (IDisposable)Attach.Invoke(null, args)!;
        Compilation = (Compilation)args[8]!;
    }

    public ImmutableArray<Diagnostic> Finish()
    {
        Complete.Invoke(Compilation, null);
        ((Task)Completed.GetValue(driver)!).GetAwaiter().GetResult();
        var reports = (Task<ImmutableArray<Diagnostic>>)Read.Invoke(driver, [Compilation, CancellationToken.None])!;
        var diagnostics = reports.GetAwaiter().GetResult();
        if (!failures.IsEmpty)
            throw new InvalidDataException("An attached SDK analyzer failed.");
        return diagnostics;
    }

    public void Dispose() => driver.Dispose();
}
