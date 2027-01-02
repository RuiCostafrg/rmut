using Xunit;

namespace Rmut.Cli.Tests;

public sealed partial class MutationRunnerTests
{
    private const string NoCopy = "No method copy for ";

    [Fact]
    public async Task MethodCopiesMatchNormalBuilds()
    {
        using var outside = OutsideTheTestBuild();
        const string source = """
            using System.Runtime.CompilerServices;
            public interface IThing { int Explicit(); }
            public class Calculator : IThing
            {
                public int Value;
                [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "Rule", Justification = "A copy repeats this.")]
                public static int Expression() => 3 + 2;
                public static int Block(int first, int second)
                {
                    // The closure and the local function are part of the copy.
                    int Sum(int other) => first + other;
                    System.Func<int> all = () => Sum(second);
                    return all();
                }
                public static int Generic<T, TItem>(T items) where T : class, System.Collections.Generic.IEnumerable<TItem>, new()
                {
                    var count = 3;
                    foreach (var item in items)
                        count = count + 1;
                    return count;
                }
                public static void Passing(ref int total, in int add, out int twice, params int[] more)
                {
                    total = total + add + more[1];
                    twice = total + add;
                }
                public Calculator(int value) : this(value, 3) => Value = Value + 0;
                private Calculator(int value, int more)
                {
                    if (value == int.MaxValue)
                        return;
                    Value = value + more;
                }
                public static Calculator operator +(Calculator left, Calculator right) => new(left.Value + right.Value);
                public static explicit operator int(Calculator value)
                {
                    return value.Value + 0;
                }
                int IThing.Explicit() => Value + 3;
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public static int Inlined(int value)
                    => value + 1;
                private const int Invalid = 3 * 0;
                public static int Unassigned(bool known)
                {
                    int result;
                    if (known || (result = 4) > 0)
                        return 1;
                    return 0;
                }
                public static int Assigned(bool known)
                {
                    int result;
                    if (known && (result = 4) > 0)
                        return result;
                    return 0;
                }
                public static int Line([CallerLineNumber] int line = 0) => line;
                public static int Where() =>
                    Line(); // caller
                public static int Fails(int value)
                {
                    if (value == 1)
                        throw new System.InvalidOperationException(); // failure
                    return 0;
                }
            }
            public struct Point
            {
                public int X;
                public readonly int Far() => X + 2;
                public int Moved()
                {
                    X = X + 1;
                    return X + 1;
                }
            }
            public class Base { public virtual int Overridden(int value) => value + 1; }
            public class Derived : Base { public override int Overridden(int value) => base.Overridden(value) + 4; }
            public static class More { public static int Extended(this int value) => Calculator.Inlined(value) + 0; }
            public static partial class Generated
            {
                [System.Text.RegularExpressions.GeneratedRegex("a+")]
                public static partial System.Text.RegularExpressions.Regex Pattern();
            }
            """;
        int LineOf(string text) => source[..source.IndexOf(text, StringComparison.Ordinal)].Count(character => character == '\n') + 1;
        // Copies must not move the lines that tests can see in the rest of the file or in the copies themselves.
        using var fixture = new Fixture($$"""
            Assert.Equal(5, Calculator.Expression());
            Assert.Equal(5, Calculator.Block(3, 2));
            Assert.Equal(6, Calculator.Generic<System.Collections.Generic.List<int>, int>([1, 2, 3]));
            var total = 1;
            Calculator.Passing(ref total, 2, out var twice, 4, 5);
            Assert.Equal((8, 10), (total, twice));
            Assert.Equal(5, new Calculator(2).Value);
            Assert.Equal(8, (new Calculator(2) + new Calculator(-3)).Value);
            Assert.Equal(8, (int)new Calculator(5));
            Assert.Equal(6, 5.Extended());
            Assert.Equal(7, ((IThing)new Calculator(1)).Explicit());
            var point = new Point { X = 1 };
            Assert.Equal((3, 2), (point.Moved(), point.X));
            Assert.Equal(9, new Derived().Overridden(4));
            Assert.Equal(1, Calculator.Unassigned(true));
            Assert.Equal({{LineOf("// caller")}}, Calculator.Where());
            Assert.Contains("Calculator.cs:line {{LineOf("// failure")}}", Assert.Throws<System.InvalidOperationException>(() => Calculator.Fails(1)).StackTrace);
            """, source);

        var (report, log) = await CompareCopiesWithNormalBuildsAsync(fixture);

        var refused = log.Where(line => line.StartsWith(NoCopy, StringComparison.Ordinal)).Select(line => line[(NoCopy.Length + 66)..].Split(". ")[0]).ToArray();
        // The mutant of the constant and the one that reads a variable before it is assigned do not compile.
        Assert.Equal(["The change is not inside a method.", "The copy does not compile"], refused.Order());
        Assert.Equal(2, report.Mutants.Count(mutant => mutant.Outcome == Outcome.BuildFailed));
        // Only the error of the mutant itself, and none about the code that the source generator adds to this file.
        var unassigned = Assert.Single(report.Mutants, mutant => mutant.Outcome == Outcome.BuildFailed && mutant.Original == "&&");
        Assert.Matches($@"^[^\n]*Calculator\.cs\({LineOf("return result;")},\d+\): error CS0165: [^\n]*$", unassigned.Details!);
        Assert.Contains(report.Mutants, mutant => mutant.Outcome == Outcome.Survived);
        Assert.Equal(report.Mutants.Count - 2, log.Count(line => line.StartsWith("Method copy ", StringComparison.Ordinal) && line.Length == "Method copy ".Length + 64));
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task OnlyTheRealSuppressMessageIsRepeated()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("""
            Assert.Equal(5, Calculator.Tested());
            Assert.Equal(5, Calculator.Other());
            Assert.Single(typeof(Calculator).GetMethod("Tested").GetCustomAttributes(typeof(System.Diagnostics.CodeAnalysis.SuppressMessageAttribute), false));
            """, """
            namespace Own { public sealed class SuppressMessageAttribute(string category, string rule) : System.Attribute { public string Text => category + rule; } }
            public static class Calculator
            {
                [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "Rule")]
                public static int Tested() => 3 + 2;
                [Own.SuppressMessage("Usage", "Rule")]
                public static int Other() => 3 + 2;
            }
            """);
        // With this symbol, the compiler stores the attribute in the assembly.
        fixture.Replace("prod/Calculator.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><DefineConstants>$(DefineConstants);CODE_ANALYSIS</DefineConstants></PropertyGroup></Project>");

        var (report, log) = await CompareCopiesWithNormalBuildsAsync(fixture);

        Assert.Contains($"Method copy {report.Mutants.Single(mutant => mutant.Line == 5).Id}", log);
        var other = report.Mutants.Where(mutant => mutant.Line != 5).ToArray();
        Assert.NotEmpty(other);
        Assert.All(other, mutant => Assert.Contains(log, line => line.StartsWith(NoCopy + mutant.Id, StringComparison.Ordinal)));
        Assert.Contains($"{NoCopy}{other.Single(mutant => mutant.Line == 7).Id}. The method has an attribute that the copy would lack.", log);
    }

    [Fact]
    public async Task ThePackageOfTheBuildHoldsTheMethodCopies()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("""
            Assert.Equal(5, Calculator.Tested());
            var directory = new System.IO.DirectoryInfo(System.AppContext.BaseDirectory);
            while (!System.IO.Directory.Exists(System.IO.Path.Combine(directory.FullName, "prod")))
                directory = directory.Parent;
            var package = Assert.Single(System.IO.Directory.GetFiles(System.IO.Path.Combine(directory.FullName, "prod", "bin"), "*.nupkg", System.IO.SearchOption.AllDirectories));
            using var archive = System.IO.Compression.ZipFile.OpenRead(package);
            using var stream = Assert.Single(archive.Entries, entry => entry.Name == "Calculator.dll").Open();
            using var packed = new System.IO.MemoryStream();
            stream.CopyTo(packed);
            Assert.Equal(System.IO.File.ReadAllBytes(System.IO.Path.Combine(System.AppContext.BaseDirectory, "Calculator.dll")), packed.ToArray());
            """, """
            public static class Calculator
            {
                public static int Tested() => 3 + 2;
                public static int Untested() => 3 + 2;
            }
            """);
        fixture.Replace("prod/Calculator.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><GeneratePackageOnBuild>true</GeneratePackageOnBuild></PropertyGroup></Project>");

        var (report, log) = await CompareCopiesWithNormalBuildsAsync(fixture);

        Assert.Equal([Outcome.Killed, Outcome.Survived], report.Mutants.Select(mutant => mutant.Outcome));
        Assert.All(report.Mutants, mutant => Assert.Contains($"Method copy {mutant.Id}", log));
        // The project's own folder gets no package and no build output.
        fixture.AssertInputsUnchanged();
    }

    [Fact]
    public async Task MembersThatACopyWouldChangeAreCompiledOnTheirOwn()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("""
            Assert.Equal(5, Calculator.Property);
            Assert.Equal(5, Calculator.Later().Result);
            Assert.Equal([5], Calculator.Items());
            Assert.Equal(5, Calculator.Started);
            Assert.Equal(5, Calculator.Old());
            Assert.Equal("Stack5", Calculator.Stack());
            Assert.Equal("Current5", Calculator.Current());
            Assert.Equal("Caller5", Calculator.Caller());
            Assert.Equal(5, Calculator.Selected());
            Assert.Equal(0, Calculator.Depth(3));
            """, """
            #nullable disable
            #pragma warning disable CS1998
            public static class Calculator
            {
                public static int Started;
                static Calculator() { Started = 3 + 2; }
                public static int Property => 3 + 2;
                public static async System.Threading.Tasks.Task<int> Later() => 3 + 2;
                public static System.Collections.Generic.IEnumerable<int> Items() { yield return 3 + 2; }
                [System.ComponentModel.Description("old")] public static int Old() => 3 + 2;
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
                public static string Stack() => new System.Diagnostics.StackTrace().GetFrame(0).GetMethod().Name + (3 + 2);
                public static string Current() => System.Reflection.MethodBase.GetCurrentMethod().Name + (3 + 2);
                public static string Caller() => Name(3 + 2);
                private static string Name(int value, [System.Runtime.CompilerServices.CallerMemberName] string name = "") => name + value;
                public static int Selected()
                {
            #if NET
                    return 3 + 2;
            #endif
                }
                public static int Depth(int value) => value is 0 ? 0 : Depth(value - 1);
            }
            """);

        var (report, log) = await CompareCopiesWithNormalBuildsAsync(fixture);

        string?[] reasons =
        [
            "The constructor is static.", "The change is not inside a method.", "The method is async.", "The method is an iterator.",
            "The method has an attribute that the copy would lack.", "The method uses StackTrace.", "The method uses GetCurrentMethod.",
            "The method calls one that asks for the name, file or line of its caller.",
            "The method has an attribute that the copy would lack.", "The method contains a directive such as #if.", null
        ];
        // The string that a mutant of "+" changes is covered by the same reasons.
        foreach (var (line, reason) in new[] { 6, 7, 8, 9, 10, 12, 13, 14, 15, 19, 22 }.Zip(reasons))
        {
            foreach (var mutant in report.Mutants.Where(mutant => mutant.Line == line))
                Assert.Equal(reason is null ? null : $"{NoCopy}{mutant.Id}. {reason}", log.SingleOrDefault(entry => entry.StartsWith(NoCopy + mutant.Id, StringComparison.Ordinal)));
        }
        // It never ends its recursion. A copy has a deeper stack, so a crash counts only after a compile of its own.
        var crashed = report.Mutants.Single(mutant => mutant.Outcome == Outcome.RunnerError);
        Assert.Contains($"Method copy not used for {crashed.Id}. The mutant runs again with a compile of its own.", log);
        Assert.Contains($"In-memory build {crashed.Id}", log);
        // The compile for that mutant leaves the others alone, although some of them are repeated after it.
        Assert.Contains(log, line => line.StartsWith("Warm kill repeated ", StringComparison.Ordinal));
        Assert.Equal(1 + log.Count(line => line.StartsWith(NoCopy, StringComparison.Ordinal)), log.Sum(line =>
            line.StartsWith("In-memory build compiled ", StringComparison.Ordinal) ? int.Parse(line.Split(' ')[3]) : 0));
    }

    [Fact]
    public async Task AMutantThatMakesAMethodCallItselfDoesNotEndTheWarmProcess()
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture("""
            Assert.Equal(5, Calculator.Tested());
            Assert.False(new Endless(1) != new Endless(1));
            Assert.False(new Ending(1) != new Ending(1));
            Assert.Equal(3, (int)new Converted(2));
            """, """
            #pragma warning disable CS0660, CS0661
            public static class Calculator { public static int Tested() => 3 + 2; }
            public class Endless(int value)
            {
                public readonly int Value = value;
                public static bool operator ==(Endless left, Endless right) => left.Value.Equals(right.Value);
                public static bool operator !=(Endless left, Endless right) =>
                    !(left == right);
            }
            public class Ending(int value)
            {
                public readonly int Value = value;
                public static bool operator ==(Ending left, Ending right) => left.Value.Equals(right.Value);
                public static bool operator !=(Ending left, Ending right) => !left.Value.Equals(right.Value) &&
                    !(left == right);
            }
            public class Unused(int value)
            {
                public readonly int Value = value;
                public static bool operator ==(Unused left, Unused right) => left.Value.Equals(right.Value);
                public static bool operator !=(Unused left, Unused right) =>
                    !(left == right);
            }
            public class Converted(int value)
            {
                public readonly int Value = value;
                public static int operator +(Converted left, int right) => left.Value + right;
                // There is no such operator for "-", so that one converts its operand first.
                public static implicit operator int(Converted value) =>
                    value + 1;
            }
            """);

        var (report, log) = await CompareCopiesWithNormalBuildsAsync(fixture);

        Outcome Of(int line) => report.Mutants.Single(mutant => mutant.Line == line && mutant.Original == "==").Outcome;
        // The second one calls itself only for values that no test uses.
        Assert.Equal((Outcome.RunnerError, Outcome.Survived, Outcome.Survived), (Of(8), Of(15), Of(22)));
        Assert.Equal(Outcome.RunnerError, report.Mutants.Single(mutant => mutant.Line == 30).Outcome);
        Assert.Equal(4, log.Count(line => line.EndsWith(" The change makes a method call itself, so a fresh process runs the mutant.", StringComparison.Ordinal)));
        Assert.DoesNotContain(log, line => line.StartsWith("Warm process retired", StringComparison.Ordinal) || line.StartsWith("Warm kill repeated", StringComparison.Ordinal));
        // They were compiled together with the other mutants that need a compile of their own.
        Assert.Single(log, line => line.StartsWith("In-memory build compiled ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("<TreatWarningsAsErrors>true</TreatWarningsAsErrors>", "", "", "Method copies unavailable. The project treats a warning as an error.")]
    [InlineData("<WarningsAsErrors>CS0652</WarningsAsErrors>", "", "", "Method copies unavailable. The project treats a warning as an error.")]
    [InlineData("", "[*.cs]\ndotnet_diagnostic.CA1827.severity = error\n", "", "Method copies unavailable. The project treats a warning as an error.")]
    // This test sees the copies themselves.
    [InlineData("", "", "Assert.Single(typeof(Calculator).GetMethods((System.Reflection.BindingFlags)60), method => method.DeclaringType == typeof(Calculator));",
        "Method copies not used. Their assembly did not pass the tests in the warm process.")]
    public async Task ProjectsWhereCopiesCouldDifferCompileEveryMutantOnItsOwn(string properties, string editorConfig, string test, string reason)
    {
        using var outside = OutsideTheTestBuild();
        using var fixture = new Fixture($"Assert.Equal(5, Calculator.Tested()); {test}", "public static class Calculator { public static int Tested() => 3 + 2; }");
        fixture.Replace("prod/Calculator.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>{properties}</PropertyGroup></Project>");
        if (editorConfig.Length != 0)
            fixture.Add("prod/.editorconfig", editorConfig);
        var log = new List<string>();

        var report = await fixture.RunInMemoryAsync(log.Add, copies: true);

        Assert.True(log.Contains(reason), string.Join('\n', log));
        var mutant = Assert.Single(report.Mutants);
        Assert.Equal(Outcome.Killed, mutant.Outcome);
        Assert.Contains($"Warm execution {mutant.Id}", log);
        Assert.Contains($"In-memory build {mutant.Id}", log);
    }

    private static async Task<(RunReport Report, List<string> Log)> CompareCopiesWithNormalBuildsAsync(Fixture fixture)
    {
        var normal = await fixture.RunNativeAsync();
        var log = new List<string>();
        var report = await fixture.RunInMemoryAsync(log.Add, copies: true);
        var lines = string.Join('\n', log);
        Assert.True(report.Baseline.Outcome == Outcome.Passed, report.Baseline.Details);
        Assert.True(normal.Mutants.Select(Identity).SequenceEqual(report.Mutants.Select(Identity)),
            string.Join('\n', normal.Mutants.Zip(report.Mutants).Where(pair => !Identity(pair.First).Equals(Identity(pair.Second)))
                .Select(pair => $"{pair.First.Line}: {pair.First.Original} {pair.First.Outcome} {pair.Second.Outcome}")) + "\n" + lines);
        Assert.True(log.Any(line => line.StartsWith("Method copies ready for ", StringComparison.Ordinal)), lines);
        Assert.False(log.Any(line => line.Contains("control failed") || line.StartsWith("Starting over") || line.StartsWith("Method copies not used")), lines);

        // The record of what the tests reach may only turn survivors into mutants that no test reaches.
        var coverageLog = new List<string>();
        var covered = await fixture.RunInMemoryAsync(coverageLog.Add, copies: true, coverage: true);
        lines = string.Join('\n', coverageLog);
        Assert.True(coverageLog.Any(line => line.StartsWith("Coverage ready. ", StringComparison.Ordinal)), lines);
        Assert.True(report.Mutants.Select(Identity).SequenceEqual(covered.Mutants.Select(mutant =>
            Identity(mutant.Outcome == Outcome.NoCoverage ? mutant with { Outcome = Outcome.Survived } : mutant))), lines);
        Assert.Equal(coverageLog.Count(line => line.StartsWith("No test reaches ", StringComparison.Ordinal)),
            covered.Mutants.Count(mutant => mutant.Outcome == Outcome.NoCoverage));
        return (report, log);
    }
}
