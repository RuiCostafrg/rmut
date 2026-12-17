using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Rmut.Cli;

// Diagnostic only. The normal compiler still produces every file and outcome.
// Compare full emission from immutable Roslyn inputs against the SDK response.
internal sealed class CompilationAudit
{
    private readonly string[] arguments;
    private readonly CSharpCommandLineArguments command;
    private readonly ImmutableArray<DiagnosticAnalyzer> analyzers;
    private readonly AnalyzerOptions options;
    private CSharpCompilation compilation;
    private GeneratorDriver driver;

    public CompilationAudit(string directory, string[] arguments)
    {
        this.arguments = arguments;
        command = CSharpCommandLineParser.Default.Parse(arguments, directory, null, null);
        if (command.Errors.Any(d => d.Severity == DiagnosticSeverity.Error) ||
            command.OutputRefFilePath is null || command.AdditionalFiles.Length != 0 ||
            command.CompilationOptions.OutputKind != OutputKind.DynamicallyLinkedLibrary)
            throw new InvalidDataException("Unsupported compiler audit inputs.");

        var configs = AnalyzerConfigSet.Create(command.AnalyzerConfigPaths.Select(path =>
            AnalyzerConfig.Parse(File.ReadAllText(path), path)).ToArray(), out var diagnostics);
        if (!diagnostics.IsEmpty)
            throw new InvalidDataException("Cannot resolve analyzer configuration.");
        var provider = new OptionsProvider(configs);
        options = new AnalyzerOptions([], provider);
        var paths = command.AnalyzerReferences.Select(a => Path.GetFullPath(a.FilePath, directory)).ToArray();
        AssemblyLoadContext.Default.Resolving += (context, name) =>
            paths.FirstOrDefault(p => Path.GetFileNameWithoutExtension(p) == name.Name) is { } path
                ? context.LoadFromAssemblyPath(path) : null;
        var loader = new Loader();
        var references = paths.Select(p => new AnalyzerFileReference(p, loader)).ToArray();
        foreach (var reference in references)
            reference.AnalyzerLoadFailed += (_, e) => throw new InvalidDataException(e.Message);
        analyzers = references.SelectMany(r => r.GetAnalyzers(LanguageNames.CSharp)).ToImmutableArray();
        var generators = references.SelectMany(r => r.GetGenerators(LanguageNames.CSharp));
        driver = CSharpGeneratorDriver.Create(generators, parseOptions: command.ParseOptions, optionsProvider: provider);
        var trees = command.SourceFiles.Select(f => CSharpSyntaxTree.ParseText(Read(f.Path), command.ParseOptions, f.Path));
        var metadata = command.MetadataReferences.Select(r =>
            MetadataReference.CreateFromFile(Path.GetFullPath(r.Reference, directory), r.Properties));
        compilation = CSharpCompilation.Create(command.CompilationName, trees, metadata,
            command.CompilationOptions.WithSyntaxTreeOptionsProvider(new TreeOptions(configs)));
    }

    private static SourceText Read(string path)
    {
        using var stream = File.OpenRead(path);
        return SourceText.From(stream, Encoding.UTF8);
    }

    public void Verify(string[] current, ProcessResult sdk)
    {
        if (!arguments.SequenceEqual(current))
            throw new InvalidDataException("Compiler audit arguments changed.");
        foreach (var tree in compilation.SyntaxTrees)
        {
            var text = Read(tree.FilePath);
            if (!tree.GetText().ContentEquals(text))
                compilation = compilation.ReplaceSyntaxTree(tree, tree.WithChangedText(text));
        }
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out var messages);
        var reports = analyzers.IsEmpty ? ImmutableArray<Diagnostic>.Empty :
            updated.WithAnalyzers(analyzers, options).GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult();
        using var reference = new MemoryStream();
        using var resources = updated.CreateDefaultWin32Resources(true, false, null, null);
        var emitted = updated.Emit(Stream.Null, win32Resources: resources, metadataPEStream: reference,
            options: command.EmitOptions.WithIncludePrivateMembers(false));
        var ids = emitted.Diagnostics.Concat(reports).Concat(messages)
            .Where(d => d.Severity == DiagnosticSeverity.Error || d.Id is "AD0001" or "CS8784" or "CS8785")
            .Select(d => d.Id).Distinct().Order().ToArray();
        var expected = Regex.Matches(sdk.Diagnostics, @"\berror ([A-Z]+[0-9]+):")
            .Select(m => m.Groups[1].Value).Distinct().Order().ToArray();
        if (!ids.SequenceEqual(expected) || sdk.ExitCode != (ids.Length == 0 ? 0 : 1) ||
            (ids.Length == 0 && (!emitted.Success ||
                !reference.ToArray().AsSpan().SequenceEqual(File.ReadAllBytes(command.OutputRefFilePath!)))))
            throw new InvalidDataException($"Compiler audit mismatch: SDK [{string.Join(',', expected)}], replay [{string.Join(',', ids)}].");
    }

    private sealed class Loader : IAnalyzerAssemblyLoader
    {
        public void AddDependencyLocation(string path) { }
        public Assembly LoadFromPath(string path) => AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
    }

    private sealed class Options(ImmutableDictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override IEnumerable<string> Keys => values.Keys;
        public override bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
    }

    private sealed class OptionsProvider(AnalyzerConfigSet configs) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(configs.GlobalConfigOptions.AnalyzerOptions);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => new Options(configs.GetOptionsForSourcePath(tree.FilePath).AnalyzerOptions);
        public override AnalyzerConfigOptions GetOptions(AdditionalText text) => new Options(configs.GetOptionsForSourcePath(text.Path).AnalyzerOptions);
    }

    private sealed class TreeOptions(AnalyzerConfigSet configs) : SyntaxTreeOptionsProvider
    {
        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken token) =>
            configs.GetOptionsForSourcePath(tree.FilePath).AnalyzerOptions.TryGetValue("generated_code", out var value)
                && bool.TryParse(value, out var generated)
                ? generated ? GeneratedKind.MarkedGenerated : GeneratedKind.NotGenerated
                : GeneratedKind.Unknown;
        public override bool TryGetDiagnosticValue(SyntaxTree tree, string id, CancellationToken token, out ReportDiagnostic value) =>
            configs.GetOptionsForSourcePath(tree.FilePath).TreeOptions.TryGetValue(id, out value);
        public override bool TryGetGlobalDiagnosticValue(string id, CancellationToken token, out ReportDiagnostic value) =>
            configs.GlobalConfigOptions.TreeOptions.TryGetValue(id, out value);
    }
}
