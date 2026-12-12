using System.Reflection;
using NUnit.Framework.Api;
using NUnit.Framework.Internal;

namespace Rmut.Cli;

// Invoked in a disposable process with the test project's deps and runtimeconfig.
// Only this entry point loads NUnit, from the test output rather than the tool.
internal static class NUnitHost
{
    internal static int Run(string assembly, string resultPath)
    {
        if (typeof(NUnitTestAssemblyRunner).Assembly.GetName().Version != new Version(4, 6, 0, 0))
            return 2;
        var runner = new NUnitTestAssemblyRunner(new DefaultTestAssemblyBuilder());
        runner.Load(Assembly.LoadFrom(assembly), new Dictionary<string, object>());
        var result = runner.Run(TestListener.NULL, TestFilter.Empty);
        File.WriteAllText(resultPath, result.ToXml(true).OuterXml);
        return 0;
    }
}
