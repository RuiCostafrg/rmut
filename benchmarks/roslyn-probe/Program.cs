// Diagnostic for the pinned SmartEnum fixture only. Never supplies runtime outcomes.
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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
    ("""partial class Invalid { [System.Text.RegularExpressions.GeneratedRegex("[")] private static partial System.Text.RegularExpressions.Regex Bad(); }""", "SYSLIB1042"),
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
// Removing a static method-group conversion can remove the compiler's
// synthesized <>O cache even when no anonymous function is present.
var controlHashes = new HashSet<string>();
foreach (var value in new[] { "M", "null" })
{
    var source = "public class DelegateControl { static void M() {} public System.Action Get() { return " + value + "; } }";
    var tree = CSharpSyntaxTree.ParseText(source, command.ParseOptions, "DelegateControl.cs", Encoding.UTF8);
    var test = baseline.AddSyntaxTrees(tree);
    var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Last();
    if (HasMethodGroup(test, method) != (value == "M"))
        throw new InvalidDataException("Incorrect delegate conversion classification.");
    var (ids, hash) = await Classify(test, ImmutableArray<Diagnostic>.Empty);
    if (ids.Length != 0 || !controlHashes.Add(hash))
        throw new InvalidDataException("Expected a distinct method-group reference.");
}
// Even textually identical lambdas can bind to a different delegate or
// capture a local in place of a constant after an edit elsewhere in the method.
(Compilation Compilation, MethodDeclarationSyntax Method) LambdaControl(string declaration, string type)
{
    var source = $"class LambdaControl {{ void Run() {{ {declaration} int n = 1; System.Func<{type}> f = () => n; }} }}";
    var tree = CSharpSyntaxTree.ParseText(source, command.ParseOptions, "LambdaControl.cs", Encoding.UTF8);
    var compilation = baseline.AddSyntaxTrees(tree);
    var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
    if (compilation.GetSemanticModel(tree).GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
        throw new InvalidDataException("Invalid lambda control.");
    return (compilation, method);
}

var stable = LambdaControl("const", "int");
var same = LambdaControl("const", "int");
var captured = LambdaControl("", "int");
var converted = LambdaControl("const", "long");
if (!StableClosures(stable.Compilation, stable.Method, same.Compilation, same.Method) ||
    StableClosures(stable.Compilation, stable.Method, captured.Compilation, captured.Method) ||
    StableClosures(stable.Compilation, stable.Method, converted.Compilation, converted.Method))
    throw new InvalidDataException("Failed to distinguish stable and changed lambda bindings.");
Console.WriteLine("Baseline and compiler, analyzer, generator, reference and closure controls passed.");
using var cases = JsonDocument.Parse(File.ReadAllText("oracle.json"));
bool scoped = args is ["--method"];
Console.WriteLine(scoped ? "Method diagnostics with predicted unchanged references" : "Full reference emission");
using var process = Process.GetCurrentProcess();
var startCpu = process.TotalProcessorTime;
var timer = Stopwatch.StartNew();
int count = 0, rejected = 0, changed = 0, predicted = 0;
var fullTime = TimeSpan.Zero;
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
    string[] ids;
    string hash;
    var method = scoped ? EnclosingMethod(tree, span) : null;
    var replacement = new TextSpan(span.Start, item.GetProperty("replacement").GetString().Length);
    var body = method is null ? null : EnclosingMethod(edit, replacement);
    string[] localErrors = null;
    if (body is not null && body.SpanStart == method.SpanStart && tree.IsEquivalentTo(edit, topLevel: true) &&
        messages.Length == 0 && compiled.SyntaxTrees.Count() == trees.Length)
    {
        var model = compiled.GetSemanticModel(edit);
        var reports = await compiled.WithAnalyzers(analyzers).GetAnalyzerSemanticDiagnosticsAsync(model, body.Span, default);
        localErrors = model.GetDiagnostics(body.Span).Concat(reports)
            .Where(d => d.Severity == DiagnosticSeverity.Error || d.Id == "AD0001")
            .Select(d => d.Id).Distinct().Order().ToArray();
    }
    if (localErrors is { Length: > 0 })
    {
        // A compiler error needs no assembly. Still check the exact diagnostic IDs against the SDK.
        ids = localErrors;
        hash = null;
        predicted++;
    }
    else if (localErrors is not null && StableClosures(updated, method, compiled, body) &&
        !HasMethodGroup(updated, method) && !HasMethodGroup(compiled, body))
    {
        ids = localErrors;
        hash = expected;
        predicted++;
    }
    else
    {
        var started = timer.Elapsed;
        (ids, hash) = await Classify(compiled, messages);
        fullTime += timer.Elapsed - started;
    }
    if (!ids.SequenceEqual(item.GetProperty("errors").EnumerateArray().Select(i => i.GetString())) ||
        hash != item.GetProperty("digest").GetString())
        throw new InvalidDataException($"Mismatch {item.GetProperty("id")} [{string.Join(',', ids)}] {hash}");
    if (ids.Length > 0) rejected++;
    else if (hash != expected) changed++;
    count++;
}
Console.WriteLine($"Method predictions {predicted}, full compilations {count - predicted}, full time {fullTime.TotalSeconds:F2}s");
if (scoped && predicted == 0)
    throw new InvalidDataException("No method predictions exercised.");
Console.WriteLine($"Cases {count}, rejected {rejected}, changed references {changed}, elapsed {timer.Elapsed.TotalSeconds:F2}s, " +
    $"CPU {(process.TotalProcessorTime - startCpu).TotalSeconds:F2}s, process peak {process.PeakWorkingSet64} bytes");
if ((count, rejected, changed) != (241, 56, 11))
    throw new InvalidDataException("Unexpected case inventory.");

static bool HasMethodGroup(Compilation compilation, BaseMethodDeclarationSyntax method)
{
    var model = compilation.GetSemanticModel(method.SyntaxTree);
    return method.DescendantNodes().OfType<ExpressionSyntax>()
        .Any(expression => model.GetConversion(expression).IsMethodGroup);
}

static BaseMethodDeclarationSyntax EnclosingMethod(SyntaxTree tree, TextSpan span) =>
    tree.GetRoot().FindNode(span).AncestorsAndSelf().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault();

static bool StableClosures(Compilation original, BaseMethodDeclarationSyntax before,
    Compilation edited, BaseMethodDeclarationSyntax after)
{
    static IEnumerable<SyntaxNode> Closures(SyntaxNode method) =>
        method.DescendantNodes().Where(n =>
            n is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or QueryExpressionSyntax);
    var oldClosures = Closures(before).ToArray();
    var newClosures = Closures(after).ToArray();
    if (oldClosures.Length != newClosures.Length)
        return false;
    for (var i = 0; i < oldClosures.Length; i++)
    {
        if (oldClosures[i] is not LambdaExpressionSyntax prior ||
            newClosures[i] is not LambdaExpressionSyntax next || !prior.IsEquivalentTo(next))
            return false;
        var left = original.GetSemanticModel(prior.SyntaxTree);
        var right = edited.GetSemanticModel(next.SyntaxTree);
        if (left.AnalyzeDataFlow(prior) is not { Succeeded: true, Captured.IsEmpty: true } ||
            right.AnalyzeDataFlow(next) is not { Succeeded: true, Captured.IsEmpty: true } ||
            left.GetTypeInfo(prior).ConvertedType is not { TypeKind: TypeKind.Delegate } originalDelegate ||
            right.GetTypeInfo(next).ConvertedType is not { TypeKind: TypeKind.Delegate } editedDelegate ||
            originalDelegate.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) !=
                editedDelegate.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
            return false;
    }
    return true;
}

sealed class Loader : IAnalyzerAssemblyLoader
{
    public void AddDependencyLocation(string path) { }
    public Assembly LoadFromPath(string path) => AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
}
