using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Stryker.Abstractions;
using Stryker.Abstractions.Options;
using Stryker.Configuration.Options;
using Stryker.Core.Compiling;
using Stryker.Core.InjectedHelpers;
using Stryker.Core.Mutants;
using Stryker.Utilities.Logging;

var (sourceDir, referenceDir, isolatedEditsPath) = (args[0], args[1], args[2]);
ApplicationLogging.LoggerFactory = NullLoggerFactory.Instance;

var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp12, preprocessorSymbols:
[
    "TRACE", "DEBUG", "NET", "NET8_0", "NET8_0_OR_GREATER", "NETCOREAPP",
]);
var trees = Directory.GetFiles(sourceDir, "*.cs", SearchOption.AllDirectories)
    .Where(path => !Path.GetRelativePath(sourceDir, path).Split(Path.DirectorySeparatorChar)
        .Any(part => part is "bin" or "obj"))
    .Order(StringComparer.Ordinal)
    .Append(Path.GetFullPath(Path.Combine(sourceDir, "../CommonAssemblyInfo.cs")))
    .Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), parseOptions, path))
    .ToArray();
var references = Directory.GetFiles(referenceDir, "*.dll")
    .Select(path => MetadataReference.CreateFromFile(path));
var baseline = CSharpCompilation.Create("FluentValidation", trees, references,
    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));

var baselineErrors = GetErrors(baseline, out var baselineSuccess);
Write(new { kind = "baseline", success = baselineSuccess, errors = baselineErrors });
if (!baselineSuccess)
    return 1;

var treesByPath = trees.ToDictionary(
    tree => Path.GetRelativePath(sourceDir, tree.FilePath).Replace(Path.DirectorySeparatorChar, '/'));
var isolatedEdits = JsonSerializer.Deserialize<IsolatedEdit[]>(File.ReadAllText(isolatedEditsPath))!;
foreach (var edit in isolatedEdits)
{
    var tree = treesByPath[edit.File];
    var source = tree.GetText();
    var span = new TextSpan(edit.Offset, edit.Original.Length);
    if (source.ToString(span) != edit.Original)
        throw new InvalidDataException($"Edit {edit.ReferenceId} does not match the source at {edit.File}:{edit.Offset}.");

    var editedSource = source.WithChanges(new TextChange(span, edit.Replacement));
    var editedTree = tree.WithChangedText(editedSource);
    var errors = GetErrors(baseline.ReplaceSyntaxTree(tree, editedTree), out var success);
    Write(new { kind = "isolated", referenceId = edit.ReferenceId, success, errors });
}

var injector = new CodeInjection();
var orchestrator = new CsharpMutantOrchestrator(new MutantPlacer(injector), options: new StrykerOptions
{
    MutationLevel = MutationLevel.Standard,
    OptimizationMode = OptimizationModes.None,
});
var mutants = new Dictionary<int, IMutant>();
var mutatedTrees = new List<SyntaxTree>();
foreach (var original in trees)
{
    mutatedTrees.Add(orchestrator.Mutate(original, baseline.GetSemanticModel(original)));
    foreach (var mutant in orchestrator.GetLatestMutantBatch())
        mutants.Add(mutant.Id, mutant);
}

var compilation = new RollbackCompilation(baseline.RemoveAllSyntaxTrees()
    .AddSyntaxTrees(mutatedTrees.Concat(injector.GetHelpersSyntaxTreesToInject(parseOptions))));
var rolledBack = new HashSet<int>();
var rollback = new CSharpRollbackProcess();
const int maxAttempts = 50;
for (var round = 1; round <= maxAttempts; round++)
{
    using var stream = new MemoryStream();
    var emitted = compilation.Current.Emit(stream);
    var errors = emitted.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
        .Select(diagnostic => diagnostic.ToString()).ToArray();
    Write(new { kind = "round", round, success = emitted.Success, mutantCount = mutants.Count, errors });
    if (emitted.Success)
        return 0;
    if (round == maxAttempts || emitted.Diagnostics.Any(diagnostic =>
        diagnostic.Severity == DiagnosticSeverity.Error && diagnostic.Location == Location.None))
        return 1;

    var mode = round switch
    {
        maxAttempts - 1 => ICSharpRollbackProcess.Mode.LastChance,
        >= maxAttempts - 3 => ICSharpRollbackProcess.Mode.Aggressive,
        _ => ICSharpRollbackProcess.Mode.Normal,
    };
    var ids = rollback.RollbackMutationsInError(compilation, emitted.Diagnostics, mode, diagMode: false);
    if (ids is null)
        return 1;

    foreach (var id in ids.Where(rolledBack.Add))
    {
        var mutation = mutants[id].Mutation;
        var original = mutation.OriginalNode;
        var file = Path.GetRelativePath(sourceDir, original.SyntaxTree.FilePath);
        Write(new
        {
            kind = "rollback", round, id, file = file.Replace(Path.DirectorySeparatorChar, '/'),
            start = original.SpanStart, end = original.Span.End, replacement = mutation.ReplacementNode.ToString(),
            mutator = mutation.DisplayName,
        });
    }
}
return 1;

static string[] GetErrors(CSharpCompilation compilation, out bool success)
{
    using var stream = new MemoryStream();
    var emitted = compilation.Emit(stream);
    success = emitted.Success;
    return emitted.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
        .Select(diagnostic => diagnostic.ToString()).ToArray();
}

static void Write<T>(T record) => Console.WriteLine(JsonSerializer.Serialize(record));

record IsolatedEdit(string ReferenceId, string File, int Offset, string Original, string Replacement);

sealed class RollbackCompilation(CSharpCompilation compilation) : ICompilationContent
{
    public CSharpCompilation Current { get; private set; } = compilation;
    public IEnumerable<SyntaxTree> SyntaxTrees => Current.SyntaxTrees;

    public void ReplaceSyntaxTree(SyntaxTree original, SyntaxTree updated) =>
        Current = Current.ReplaceSyntaxTree(original, updated);
}
