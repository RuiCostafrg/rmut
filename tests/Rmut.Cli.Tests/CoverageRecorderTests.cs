using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Rmut.Compiler;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed partial class MutationRunnerTests
{
    private static byte[] CompileRecorder(string selector)
    {
        const string source = "class C { static void Main() => A(); static int A() => 1; static int B() => 2; static int D() => 3; }";
        var tree = CSharpSyntaxTree.ParseText(source);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path) is "System.Private.CoreLib.dll" or "System.Runtime.dll")
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("Recorder", [tree], references,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, nullableContextOptions: NullableContextOptions.Enable));
        var copies = new MethodCopies(compilation, new() { ["C.cs"] = tree }, selector, coverage: true);
        foreach (var value in new[] { "1", "2", "3" })
            copies.Add(value, "C.cs", CSharpSyntaxTree.ParseText(source.Replace(value, "0")));
        using var buffer = new MemoryStream();
        var result = copies.Build().Emit(buffer);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Equal(3, copies.Places.Count);
        return buffer.ToArray();
    }

    [Fact]
    public void EachContextRecordsOnceAndReleasesItsFile()
    {
        var selector = "RMUT_" + Guid.NewGuid().ToString("N");
        var assembly = CompileRecorder(selector);
        using var temp = new TemporaryDirectory();
        var directory = temp.Directory;
        var variable = selector + CopiesRequest.HitsSuffix;
        // With no coverage request even an out-of-range hit must do nothing.
        RunRecorder(assembly, hit => hit(int.MaxValue));
        using var enabled = new EnvironmentVariable(variable, directory.FullName);
        var partial = RunRecorder(assembly, hit =>
        {
            Parallel.For(0, 1000, i => hit(i % 2));
            var file = Assert.Single(directory.GetFiles());
            Assert.Contains(File.ReadAllText(file.FullName), new[] { "0\n1\n", "1\n0\n" });
            RunRecorder(assembly, other =>
            {
                other(2);
                var second = Assert.Single(directory.GetFiles(), candidate => candidate.Name != file.Name);
                Assert.Equal("2\n", File.ReadAllText(second.FullName));
                // Another context's file alone would make this run look like valid, incomplete coverage.
                second.Delete();
                other(0);
                other(2);
                Assert.Equal("2\n0\n", File.ReadAllText(second.FullName));
                other(1);
                other(2);
                Assert.Equal("2\n0\n1\n", File.ReadAllText(second.FullName));
                second.Delete();
            });
        });
        for (var attempt = 0; attempt < 12 && partial.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(partial.IsAlive);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        using var exclusive = Assert.Single(directory.GetFiles()).Open(FileMode.Open, FileAccess.Read, FileShare.None);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RunRecorder(byte[] assembly, Action<Action<int>> test)
    {
        var context = new AssemblyLoadContext(null, isCollectible: true);
        var loaded = context.LoadFromStream(new MemoryStream(assembly));
        var hit = loaded.GetType("RmutSwitch")!.GetMethod("Hit")!.CreateDelegate<Action<int>>();
        test(hit);
        context.Unload();
        return new WeakReference(context);
    }

    [Fact]
    public async Task AnUnwritableRecordStopsTheProcess()
    {
        using var temp = new TemporaryDirectory();
        var directory = temp.Directory;
        var path = Path.Combine(directory.FullName, "Recorder.dll");
        var selector = "RMUT_" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(path, CompileRecorder(selector));
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory.FullName,
            ArgumentList = { "exec", "--runtimeconfig", Path.ChangeExtension(GetType().Assembly.Location, ".runtimeconfig.json"), path },
            Environment = { [selector + CopiesRequest.HitsSuffix] = Path.Combine(directory.FullName, "missing") },
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var child = Process.Start(start)!;
        var error = await child.StandardError.ReadToEndAsync();
        await child.WaitForExitAsync();
        Assert.NotEqual(0, child.ExitCode);
        Assert.Contains("Rmut could not record", error);
    }
}
