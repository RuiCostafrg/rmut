using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace Rmut.TestHost;

/// <summary>
/// Keeps the process alive when xUnit 2.8 or 2.9 stops at the first failure. It cancels the test classes that still wait
/// for a free thread, and the exception of a waiting class can leave xUnit unhandled, which would end the process. By then
/// the run has recorded its failure. Before .NET 10 nothing can prevent that, and the caller gets a crash as before.
/// </summary>
internal static class StoppedRun
{
    private static volatile bool stopping;

    /// <summary>Asks .NET to consult this class before an unhandled exception ends the process.</summary>
    public static void Install() =>
        typeof(ExceptionDispatchInfo).Assembly.GetType("System.Runtime.ExceptionServices.ExceptionHandling")?
            .GetMethod("SetUnhandledExceptionHandler", BindingFlags.Static | BindingFlags.Public, [typeof(Func<Exception, bool>)])?
            .Invoke(null, [(Func<Exception, bool>)(exception => stopping && IsWaitingClass(exception))]);

    /// <summary>The host stops a run now.</summary>
    public static void Begin() => stopping = true;

    /// <summary>A new run starts. An exception that comes later than this ends the process.</summary>
    public static void End() => stopping = false;

    // The wait must have thrown it, called from xUnit's own copy of this method. Project code is always collectible.
    internal static bool IsWaitingClass(Exception exception)
    {
        if (exception.GetType() != typeof(OperationCanceledException))
            return false;
        var caller = new StackTrace(exception).GetFrames().Select(frame => frame.GetMethod()?.DeclaringType)
            .FirstOrDefault(type => type?.Assembly != typeof(object).Assembly);
        // An async method runs inside a class of its own.
        return caller is { IsCollectible: false, DeclaringType.FullName: "Xunit.Sdk.XunitTestAssemblyRunner" } &&
            caller.Assembly.GetName().Name == "xunit.execution.dotnet" &&
            caller.Name.StartsWith("<RunTestCollectionAsync>", StringComparison.Ordinal);
    }
}
