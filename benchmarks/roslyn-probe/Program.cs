// Diagnostic for the pinned SmartEnum fixture only. Never supplies runtime outcomes.
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var folder = Path.GetFullPath("source/src/SmartEnum");
var inputs = File.ReadAllLines("arguments.rsp");
var command = CSharpCommandLineParser.Default.Parse(inputs, folder, null, null);
if (command.Errors.Any(d => d.Severity == DiagnosticSeverity.Error))
    throw new InvalidDataException(string.Join("\n", command.Errors));

// Keep SDK generators, suppressors and analyzers that can report default errors.
// The independent SDK oracle runs the complete original analyzer set.
var paths = command.AnalyzerReferences.Select(a => Path.GetFullPath(a.FilePath, folder))
    .Where(p => Path.GetFileName(p) != "SonarAnalyzer.CSharp.dll").ToArray();
AssemblyLoadContext.Default.Resolving += (ctx, name) =>
    paths.FirstOrDefault(x => Path.GetFileNameWithoutExtension(x) == name.Name) is { } path
        ? ctx.LoadFromAssemblyPath(path) : null;
var loader = new Loader();
var refs = paths.Select(p => new AnalyzerFileReference(p, loader)).ToArray();
foreach (var reference in refs)
    reference.AnalyzerLoadFailed += (_, e) => throw new InvalidDataException(e.Message);
var analyzers = refs.SelectMany(r => r.GetAnalyzers(LanguageNames.CSharp))
    .Where(a => a is DiagnosticSuppressor || a.SupportedDiagnostics.Any(d => d.DefaultSeverity == DiagnosticSeverity.Error))
    .ToImmutableArray();
var generators = refs.SelectMany(r => r.GetGenerators(LanguageNames.CSharp)).ToArray();
var trees = command.SourceFiles.Select(f =>
{
    using var file = File.OpenRead(f.Path);
    return CSharpSyntaxTree.ParseText(SourceText.From(file, Encoding.UTF8), command.ParseOptions, f.Path);
}).ToArray();
var metadata = command.MetadataReferences.Select(r =>
    MetadataReference.CreateFromFile(Path.GetFullPath(r.Reference, folder), r.Properties));
var baseline = CSharpCompilation.Create("Ardalis.SmartEnum", trees, metadata, command.CompilationOptions);
GeneratorDriver driver = CSharpGeneratorDriver.Create(generators, parseOptions: command.ParseOptions);
driver = driver.RunGeneratorsAndUpdateCompilation(baseline, out var updated, out var diagnostics);
var expected = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes("baseline.dll")));
var (errors, digest) = await Classify(updated, diagnostics);
if (errors.Length != 0 || digest != expected)
    throw new InvalidDataException($"Baseline reference mismatch {digest} vs {expected} [{string.Join(',', errors)}]");

async Task<(string[], string)> Classify(Compilation compilation, ImmutableArray<Diagnostic> messages)
{
    var reports = await compilation.WithAnalyzers(analyzers).GetAnalyzerDiagnosticsAsync();
    using var reference = new MemoryStream();
    using var resources = compilation.CreateDefaultWin32Resources(true, false, null, null);
    var result = compilation.Emit(Stream.Null, win32Resources: resources, metadataPEStream: reference,
        options: command.EmitOptions.WithIncludePrivateMembers(false));
    var ids = result.Diagnostics.Concat(reports).Concat(messages)
        .Where(d => d.Severity == DiagnosticSeverity.Error || d.Id is "AD0001" or "CS8784" or "CS8785")
        .Select(d => d.Id).Distinct().Order().ToArray();
    return (ids, ids.Length == 0 ? Convert.ToHexString(SHA256.HashData(reference.ToArray())) : null);
}

var controls = new (string source, string error)[] {
    ("class Broken { int Missing() {} }", "CS0161"),
    ("[System.Runtime.Versioning.RequiresPreviewFeatures] class Preview {} class Consumer { Preview x = new Preview(); }", "CA2252"),
    ("partial class Invalid { [System.Text.RegularExpressions.GeneratedRegex(\\\"[\\\")] private static partial System.Text.RegularExpressions.Regex Bad(); }", "SYSLIB1042"),
    ("public class Changed { public const int Value = 23; }", "")
};
foreach (var (source, error) in controls)
{
    var test = baseline.AddSyntaxTrees(CSharpSyntaxTree.ParseText(source, command.ParseOptions, "Control.cs", Encoding.UTF8));
    driver.RunGeneratorsAndUpdateCompilation(test, out var output, out var reports);
    var (ids, hash) = await Classify(output, reports);
    if (error == "" ? hash == expected || ids.Length != 0 : !ids.Contains(error))
        throw new InvalidDataException($"Invalid control {source} [{string.Join(',', ids)}]");
}
Console.WriteLine("Baseline and four controls passed.");
using var cases = JsonDocument.Parse(File.ReadAllText("oracle.json"));
using var process = Process.GetCurrentProcess();
var startCpu = process.TotalProcessorTime;
var timer = Stopwatch.StartNew();
int count = 0, rejected = 0, changed = 0;
foreach (var item in cases.RootElement.EnumerateArray())
{
    var path = Path.GetFullPath("source/" + item.GetProperty("path").GetString());
    var tree = trees.Single(t => t.FilePath == path);
    var original = item.GetProperty("original").GetString();
    var span = new TextSpan(item.GetProperty("offset").GetInt32(), original.Length);
    if (tree.GetText().ToString(span) != original)
        throw new InvalidDataException($"Bad source offset {path} {span}");
    var edit = tree.WithChangedText(tree.GetText().WithChanges(new TextChange(span, item.GetProperty("replacement").GetString())));
    // Each edit branches from the same unmodified compilation and generator state.
    var sample = baseline.ReplaceSyntaxTree(tree, edit);
    driver.RunGeneratorsAndUpdateCompilation(sample, out var compiled, out var messages);
    var (ids, hash) = await Classify(compiled, messages);
    if (!ids.SequenceEqual(item.GetProperty("errors").EnumerateArray().Select(i => i.GetString())) ||
        hash != item.GetProperty("digest").GetString())
        throw new InvalidDataException($"Mismatch {item.GetProperty("id")} [{string.Join(',', ids)}] {hash}");
    if (ids.Length > 0) rejected++;
    else if (hash != expected) changed++;
    count++;
}
Console.WriteLine($"Cases {count}, rejected {rejected}, changed references {changed}, elapsed {timer.Elapsed.TotalSeconds:F2}s, " +
    $"CPU {(process.TotalProcessorTime - startCpu).TotalSeconds:F2}s, process peak {process.PeakWorkingSet64} bytes");
if ((count, rejected, changed) != (241, 56, 11))
    throw new InvalidDataException("Unexpected case inventory.");

sealed class Loader : IAnalyzerAssemblyLoader
{
    public void AddDependencyLocation(string path) { }
    public Assembly LoadFromPath(string path) => AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
}
