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
var metrics = new PhaseMetrics();
var (errors, digest) = await Classify(updated, diagnostics);
if (errors.Length != 0 || digest != expected)
    throw new InvalidDataException($"Baseline reference mismatch {digest} vs {expected} [{string.Join(',', errors)}]");

async Task<(string[], string)> Classify(Compilation compilation, ImmutableArray<Diagnostic> messages)
{
    metrics.Start();
    var reports = await compilation.WithAnalyzers(analyzers).GetAnalyzerDiagnosticsAsync();
    metrics.Mark("analyzers");
    using var reference = new MemoryStream();
    using var resources = compilation.CreateDefaultWin32Resources(true, false, null, null);
    var result = compilation.Emit(Stream.Null, win32Resources: resources, metadataPEStream: reference,
        options: command.EmitOptions.WithIncludePrivateMembers(false));
    metrics.Mark("emit");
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
// Standalone metadata emission omits compiler-generated implementation
// details. Compare only against a baseline generated the same way.
byte[] MetadataImage(Compilation input)
{
    using var reference = new MemoryStream();
    var result = input.Emit(reference, options: command.EmitOptions
        .WithEmitMetadataOnly(true).WithIncludePrivateMembers(false));
    if (!result.Success || reference.Length == 0) return null;
    return reference.ToArray();
}

bool profileAnalyzers = args is ["--analyzer-cost"];
bool fileAnalysis = args is ["--file-delta"];
if (fileAnalysis)
{
    await FileAnalysisControl.Verify(baseline, command.ParseOptions);
    await FileAnalysisControl.VerifyPreview(baseline, command.ParseOptions, analyzers);
}
bool independent = fileAnalysis || profileAnalyzers || args is ["--delta-reference"];
int controlRejections = 0, comparedFiles = 0;
var registrations = new HashSet<string>();
var callbackTimes = new Dictionary<DiagnosticAnalyzer, TimeSpan>();
var profileOptions = new CompilationWithAnalyzersOptions(new AnalyzerOptions([]), null,
    concurrentAnalysis: true, logAnalyzerExecutionTime: true, reportSuppressedDiagnostics: false);
// Removing a static method-group conversion can remove the compiler's
// synthesized <>O cache even when no anonymous function is present.
var controlHashes = new HashSet<string>();
var metadataHashes = new HashSet<string>();
foreach (var value in new[] { "M", "null" })
{
    var source = "public class DelegateControl { static void M() {} public System.Action Get() { return " + value + "; } }";
    var tree = CSharpSyntaxTree.ParseText(source, command.ParseOptions, "DelegateControl.cs", Encoding.UTF8);
    var test = baseline.AddSyntaxTrees(tree);
    var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Last();
    if (HasMethodGroup(test, method) != (value == "M"))
        throw new InvalidDataException("Incorrect delegate conversion classification.");
    var (ids, hash) = await Classify(test, ImmutableArray<Diagnostic>.Empty);
    if (independent)
    {
        var image = MetadataImage(test) ?? throw new InvalidDataException("Metadata control failed.");
        metadataHashes.Add(Convert.ToHexString(SHA256.HashData(image)));
    }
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
bool laneEmit = args is ["--lane-emit"];
bool lanes = laneEmit || args is ["--lanes"];
if (independent && metadataHashes.Count != 1)
    throw new InvalidDataException("Expected metadata-only emission to miss the method-group cache change.");
bool delta = independent || args is ["--delta"];
bool scoped = delta || lanes || args is ["--method"];
Console.WriteLine(fileAnalysis ? "Isolated deltas with edited-file diagnostics and metadata emission" :
    profileAnalyzers ? "Compiler-only diagnostics and analyzer callback profile" :
    independent ? "Isolated deltas with project analyzers and metadata emission" :
    laneEmit ? "Re-emit successful lanes with reference checks" :
    delta ? "Independent IL deltas with reference predictions" :
    lanes ? "Batched method predictions with isolated fallback" :
    scoped ? "Method diagnostics with predicted unchanged references" : "Full reference emission");
using var process = Process.GetCurrentProcess();
metrics.Reset();
var startCpu = process.TotalProcessorTime;
var timer = Stopwatch.StartNew();
var metadataBaseline = independent ? MetadataImage(updated) ?? throw new InvalidDataException("Metadata baseline failed.") : null;
using var patches = delta ? new DeltaProbe(updated) : null;
if (delta) Console.WriteLine($"Delta setup {timer.Elapsed.TotalSeconds:F2}s");
bool Stable(BaseMethodDeclarationSyntax before, Compilation compiled, BaseMethodDeclarationSyntax after) =>
    StableClosures(updated, before, compiled, after) && !HasMethodGroup(updated, before) && !HasMethodGroup(compiled, after);

async Task<bool> VerifyLane(Compilation candidate)
{
    var reports = await candidate.WithAnalyzers(analyzers).GetAnalyzerDiagnosticsAsync();
    using var reference = new MemoryStream();
    using var image = new MemoryStream();
    using var resources = candidate.CreateDefaultWin32Resources(true, false, null, null);
    var result = candidate.Emit(image, pdbStream: Stream.Null, win32Resources: resources, metadataPEStream: reference,
        options: command.EmitOptions.WithIncludePrivateMembers(false));
    return result.Success && image.Length > 0 &&
        !reports.Any(d => d.Severity == DiagnosticSeverity.Error || d.Id == "AD0001") &&
        Convert.ToHexString(SHA256.HashData(reference.ToArray())) == expected;
}

var predictions = lanes ? await Lanes.Run(cases.RootElement, baseline, driver, analyzers, metrics, Stable,
    laneEmit ? VerifyLane : null) : null;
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
    string[] ids;
    string hash;
    if (predictions is not null && predictions.TryGetValue(count, out var prediction))
    {
        ids = prediction;
        hash = ids.Length == 0 ? expected : null;
        predicted++;
    }
    else
    {
        metrics.Start();
        var edit = tree.WithChangedText(tree.GetText().WithChanges(new TextChange(span, item.GetProperty("replacement").GetString())));
        // Each edit branches from the same unmodified compilation and generator state.
        var sample = baseline.ReplaceSyntaxTree(tree, edit);
        metrics.Mark("syntax");
        driver.RunGeneratorsAndUpdateCompilation(sample, out var compiled, out var messages);
        metrics.Mark("generators");
        string[] localErrors = null;
        if (scoped && !lanes)
        {
            var method = EnclosingMethod(tree, span);
            var replacement = new TextSpan(span.Start, item.GetProperty("replacement").GetString().Length);
            var body = method is null ? null : EnclosingMethod(edit, replacement);
            if (body is not null && body.SpanStart == method.SpanStart && tree.IsEquivalentTo(edit, topLevel: true) &&
                messages.Length == 0 && compiled.SyntaxTrees.Count() == trees.Length)
            {
                if (profileAnalyzers)
                {
                    // Use a sibling compilation so the control never warms the
                    // candidate's semantic models or supplies its diagnostics.
                    var sibling = compiled.Clone();
                    metrics.Mark("control setup");
                    var diagnosticsOnly = sibling.GetDiagnostics();
                    metrics.Mark("compiler diagnostics only");
                    if (diagnosticsOnly.Any(d => d.Severity == DiagnosticSeverity.Error))
                        controlRejections++;
                }
                var model = compiled.GetSemanticModel(edit);
                var analysis = profileAnalyzers ? compiled.WithAnalyzers(analyzers, profileOptions)
                    : compiled.WithAnalyzers(analyzers);
                var reports = fileAnalysis
                    ? (await analysis.GetAnalyzerSyntaxDiagnosticsAsync(edit, default))
                        .AddRange(await analysis.GetAnalyzerSemanticDiagnosticsAsync(model, null, default))
                    : independent ? await analysis.GetAnalyzerDiagnosticsAsync()
                    : await analysis.GetAnalyzerSemanticDiagnosticsAsync(model, body.Span, default);
                if (delta) metrics.Mark(fileAnalysis ? "file analyzers" : independent ? "project analyzers" : "method analyzers");
                if (profileAnalyzers)
                {
                    // Compare after timing the full analysis. Use a fresh driver
                    // so completed project results cannot fill in local results.
                    var local = compiled.Clone();
                    var localAnalysis = local.WithAnalyzers(analyzers);
                    var localReports = (await localAnalysis.GetAnalyzerSyntaxDiagnosticsAsync(edit, default))
                        .AddRange(await localAnalysis.GetAnalyzerSemanticDiagnosticsAsync(local.GetSemanticModel(edit), null, default));
                    static string[] Failures(ImmutableArray<Diagnostic> rows) => rows
                        .Where(d => d.Severity == DiagnosticSeverity.Error || d.Id == "AD0001")
                        .Select(d => d.ToString()).Order(StringComparer.Ordinal).ToArray();
                    if (!Failures(reports).SequenceEqual(Failures(localReports)))
                        throw new InvalidDataException($"File analysis mismatch on case {count}.");
                    comparedFiles++;
                    metrics.Mark("file comparison");
                    foreach (var analyzer in analyzers)
                    {
                        var info = await analysis.GetAnalyzerTelemetryInfoAsync(analyzer, default);
                        registrations.Add($"{analyzer.GetType().Name} " + string.Join(" ",
                            info.GetType().GetProperties().Where(p => p.Name.EndsWith("ActionsCount", StringComparison.Ordinal))
                                .Where(p => p.GetValue(info) is int n && n > 0).Select(p => $"{p.Name}={p.GetValue(info)}").Order()));
                        callbackTimes[analyzer] = callbackTimes.GetValueOrDefault(analyzer) + info.ExecutionTime;
                    }
                    metrics.Mark("telemetry read");
                }
                var compilerErrors = patches is null ? model.GetDiagnostics(body.Span)
                    .Where(d => d.Severity == DiagnosticSeverity.Error || d.Id == "AD0001").Select(d => d.Id).ToArray()
                    : patches.Check(compiled, method, body);
                localErrors = compilerErrors?.Concat(reports
                    .Where(d => d.Severity == DiagnosticSeverity.Error || d.Id == "AD0001")
                    .Select(d => d.Id)).Distinct().Order().ToArray();
                metrics.Mark(delta ? "delta emission" : "method diagnostics");
                if (localErrors?.Length == 0 && !Stable(method, compiled, body))
                    localErrors = null;
                metrics.Mark("eligibility");
                if (independent && localErrors?.Length == 0)
                {
                    var image = MetadataImage(compiled);
                    if (image is null || !image.AsSpan().SequenceEqual(metadataBaseline))
                        localErrors = null;
                    metrics.Mark("metadata-only reference");
                }
            }
        }
        if (localErrors is not null)
        {
            ids = localErrors;
            hash = ids.Length == 0 ? expected : null;
            predicted++;
        }
        else
        {
            var started = timer.Elapsed;
            (ids, hash) = await Classify(compiled, messages);
            fullTime += timer.Elapsed - started;
        }
    }
    if (!ids.SequenceEqual(item.GetProperty("errors").EnumerateArray().Select(i => i.GetString())) ||
        hash != item.GetProperty("digest").GetString())
        throw new InvalidDataException($"Mismatch {item.GetProperty("id")} [{string.Join(',', ids)}] {hash}");
    if (ids.Length > 0) rejected++;
    else if (hash != expected) changed++;
    count++;
}
Console.WriteLine($"Method predictions {predicted}, full compilations {count - predicted}, full time {fullTime.TotalSeconds:F2}s");
if (predicted != (scoped ? 212 : 0))
    throw new InvalidDataException("Unexpected number of method predictions.");
Console.WriteLine($"Cases {count}, rejected {rejected}, changed references {changed}, elapsed {timer.Elapsed.TotalSeconds:F2}s, " +
    $"CPU {(process.TotalProcessorTime - startCpu).TotalSeconds:F2}s, process peak {process.PeakWorkingSet64} bytes");
if ((count, rejected, changed) != (241, 56, 11))
    throw new InvalidDataException("Unexpected case inventory.");

metrics.Print();
if (profileAnalyzers)
{
    Console.WriteLine($"Compiler-only rejections {controlRejections}");
    if (comparedFiles != 237) throw new InvalidDataException("Missing edited-file comparisons.");
    Console.WriteLine($"Matched project and edited-file analyzer errors on {comparedFiles} cases.");
    foreach (var row in registrations.Order()) Console.WriteLine($"Registered actions {row}");
    if (controlRejections != 55) throw new InvalidDataException("Unexpected compiler-only rejection count.");
    if (callbackTimes.Count != analyzers.Length || callbackTimes.Values.All(t => t == TimeSpan.Zero))
        throw new InvalidDataException("Missing analyzer execution times.");
    foreach (var (analyzer, duration) in callbackTimes.OrderByDescending(row => row.Value))
        Console.WriteLine(FormattableString.Invariant($"Analyzer callbacks {duration.TotalMilliseconds:F2} ms {analyzer.GetType().FullName}"));
}
patches?.VerifyInventory();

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
