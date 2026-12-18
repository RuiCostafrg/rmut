using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Rmut.Cli;

// Reuse immutable SDK inputs only inside a single disposable compile-only
// snapshot. Audit mode always leaves outputs and diagnostics to the SDK.
internal sealed class IncrementalCompiler
{
    private readonly string[] arguments;
    private readonly CSharpCommandLineArguments command;
    private readonly ImmutableArray<DiagnosticAnalyzer> analyzers;
    private readonly AnalyzerOptions options;
    private readonly bool allowBodyRejection;
    private CSharpCompilation compilation;
    private GeneratorDriver driver;
    // The disposable compiler handles requests serially. Only copied reference
    // bytes escape a request. Discard oversized buffers before the next edit.
    private MemoryStream implementation = new();
    private MemoryStream metadata = new();

    private static MemoryStream ResetBuffer(ref MemoryStream buffer)
    {
        if (buffer.Capacity > 1024 * 1024)
        {
            buffer.Dispose();
            buffer = new MemoryStream();
        }
        buffer.SetLength(0);
        return buffer;
    }
    private readonly (string Path, string Text)[] configFiles;

    // Owned by one disposable compiler client. Only the emission allowlist
    // admits inputs here, never a project output or a downstream reference.
    internal sealed class SdkReferences
    {
        private readonly Dictionary<(string, MetadataReferenceProperties), PortableExecutableReference> files = new();

        public PortableExecutableReference Resolve(string path, MetadataReferenceProperties properties)
        {
            if (!files.TryGetValue((path, properties), out var reference))
                files.Add((path, properties), reference = MetadataReference.CreateFromFile(path, properties));
            return reference;
        }
    }

    public IncrementalCompiler(string directory, string[] arguments, SdkReferences? sdk = null)
    {
        this.arguments = arguments;
        command = CSharpCommandLineParser.Default.Parse(arguments, directory, null, null);
        if (command.Errors.Any(d => d.Severity == DiagnosticSeverity.Error) ||
            command.OutputRefFilePath is null || command.AdditionalFiles.Length != 0 ||
            command.CompilationOptions.OutputKind != OutputKind.DynamicallyLinkedLibrary)
            throw new InvalidDataException("Unsupported compiler audit inputs.");

        configFiles = command.AnalyzerConfigPaths.Select(path => (Path: path, Text: File.ReadAllText(path))).ToArray();
        var configs = AnalyzerConfigSet.Create(configFiles.Select(file =>
            AnalyzerConfig.Parse(file.Text, file.Path)).ToArray(), out var diagnostics);
        if (!diagnostics.IsEmpty)
            throw new InvalidDataException("Cannot resolve analyzer configuration.");
        var provider = new OptionsProvider(configs, command.SourceFiles.Select(file => file.Path));
        options = new AnalyzerOptions([], provider);
        var paths = command.AnalyzerReferences.Select(a => Path.GetFullPath(a.FilePath, directory)).ToArray();
        AssemblyLoadContext.Default.Resolving += (context, name) =>
            paths.FirstOrDefault(p => Path.GetFileNameWithoutExtension(p) == name.Name) is { } path
                ? context.LoadFromAssemblyPath(path) : null;
        var loader = new Loader();
        var references = paths.Select(p => new AnalyzerFileReference(p, loader)).ToArray();
        foreach (var reference in references)
            reference.AnalyzerLoadFailed += (_, e) => throw new InvalidDataException(e.Message);
        // The SDK oracle still runs every analyzer. Only omit warning-only SDK
        // analyzers in the candidate when configuration cannot promote them.
        var all = command.CompilationOptions.GeneralDiagnosticOption == ReportDiagnostic.Error ||
            configFiles.Any(file => file.Text.Contains("error", StringComparison.OrdinalIgnoreCase));
        allowBodyRejection = !all && !arguments.Contains("/warnaserror+:0436");
        analyzers = references.SelectMany(r => r.GetAnalyzers(LanguageNames.CSharp))
            .Where(a => all || MayReportError(a, command.CompilationOptions)).ToImmutableArray();
        var generators = references.SelectMany(r => r.GetGenerators(LanguageNames.CSharp));
        driver = CSharpGeneratorDriver.Create(generators, parseOptions: command.ParseOptions, optionsProvider: provider);
        var trees = command.SourceFiles.Select(f => CSharpSyntaxTree.ParseText(Read(f.Path), command.ParseOptions, f.Path));
        var metadata = command.MetadataReferences.Select(r =>
        {
            var path = Path.GetFullPath(r.Reference, directory);
            return sdk?.Resolve(path, r.Properties) ?? MetadataReference.CreateFromFile(path, r.Properties);
        });
        compilation = CSharpCompilation.Create(command.CompilationName, trees, metadata,
            command.CompilationOptions.WithSyntaxTreeOptionsProvider(new TreeOptions(provider)));
    }

    private static bool MayReportError(DiagnosticAnalyzer analyzer, CSharpCompilationOptions options)
    {
        if (analyzer is DiagnosticSuppressor || analyzer.GetType().Assembly.GetName().Name is not
            ("Microsoft.CodeAnalysis.CSharp.NetAnalyzers" or "Microsoft.CodeAnalysis.NetAnalyzers"))
            return true;
        var rules = analyzer.SupportedDiagnostics;
        return rules.IsDefaultOrEmpty || rules.Any(rule => rule.DefaultSeverity == DiagnosticSeverity.Error ||
            options.SpecificDiagnosticOptions.TryGetValue(rule.Id, out var severity) && severity == ReportDiagnostic.Error);
    }

    private static SourceText Read(string path)
    {
        using var stream = File.OpenRead(path);
        return SourceText.From(stream, Encoding.UTF8);
    }

    // Only the pinned SDK reference pack and analyzers qualify. Other arguments,
    // generators producing extra trees, and non-source failures go through csc.
    public static bool SupportsEmission(string directory, string[] arguments, string compilerDirectory)
    {
        var sdk = Directory.GetParent(compilerDirectory)!.Parent!;
        if (sdk.Name != "10.0.404" || !arguments.Contains("/target:library") ||
            !arguments.Contains("/deterministic+") || !arguments.Contains("/debug:portable") ||
            arguments.Count(a => a.StartsWith("/out:", StringComparison.Ordinal)) != 1 ||
            arguments.Count(a => a.StartsWith("/refout:", StringComparison.Ordinal)) != 1)
            return false;
        var pack = Path.Combine(sdk.Parent!.Parent!.FullName, "packs", "Microsoft.NETCore.App.Ref", "10.0.15");
        var analyzers = Path.Combine(sdk.FullName, "Sdks", "Microsoft.NET.Sdk", "analyzers");
        foreach (var arg in arguments)
        {
            // The shared MSBuild compiler includes /noconfig. This parser
            // already receives the complete arguments without a default rsp.
            if (arg is "/noconfig" or "/unsafe-" or "/checked-" or "/fullpaths" or "/nostdlib+" or "/errorreport:prompt"
                or "/warn:10" or "/highentropyva+" or "/debug+" or "/debug:portable" or "/filealign:512"
                or "/optimize-" or "/target:library" or "/warnaserror-" or "/utf8output" or "/deterministic+"
                or "/langversion:11" or "/features:strict" or "/warnaserror+:NU1605,SYSLIB0011"
                or "/warnaserror+:0436" or "/features:\"InterceptorsNamespaces=;Microsoft.Extensions.Validation.Generated\"")
                continue;
            if (arg.StartsWith('@') || arg.StartsWith('-') || arg.Contains('"')) return false;
            var colon = arg.IndexOf(':');
            if (colon < 0)
            {
                if (!arg.EndsWith(".cs", StringComparison.Ordinal) ||
                    !Workspace.Contains(directory, Path.GetFullPath(arg, directory))) return false;
                continue;
            }
            var value = arg[(colon + 1)..];
            if (arg[..colon] is "/define" or "/nowarn" or "/analyzerconfig") continue;
            var path = Path.GetFullPath(value, directory);
            if (!(arg[..colon] switch
            {
                "/out" or "/refout" => Workspace.Contains(Path.Combine(directory, "obj"), path),
                "/reference" => Path.GetDirectoryName(path) == Path.Combine(pack, "ref", "net10.0"),
                "/analyzer" => Path.GetDirectoryName(path) == analyzers ||
                    Path.GetDirectoryName(path) == Path.Combine(pack, "analyzers", "dotnet", "cs"),
                _ => false
            })) return false;
        }
        return true;
    }

    // Only the removed method body may change. Ask Roslyn for its complete
    // diagnostics including out parameters. Never infer success from this.
    private Diagnostic[]? EmptyBodyErrors(Compilation updated, CompilerClient.Edit edit)
    {
        var before = compilation.SyntaxTrees.Single(t => t.FilePath == edit.Path);
        var original = before.GetText().ToString();
        if (edit.Content.Length >= original.Length) return null;
        var start = 0;
        while (start < edit.Content.Length && original[start] == edit.Content[start]) start++;
        if (start == 0 || start == edit.Content.Length || edit.Content[start - 1] != '{' ||
            edit.Content[start] != '}' || !original.AsSpan(original.Length - edit.Content.Length + start)
                .SequenceEqual(edit.Content.AsSpan(start))) return null;
        var originalBlock = before.GetRoot().FindToken(start - 1).Parent as BlockSyntax;
        if (originalBlock?.Parent is not BaseMethodDeclarationSyntax ||
            originalBlock.Span.End != original.Length - edit.Content.Length + start + 1 ||
            originalBlock.ContainsDirectives) return null;
        var tree = updated.SyntaxTrees.Single(t => t.FilePath == edit.Path);
        if (tree.GetRoot().FindToken(start - 1).Parent is not BlockSyntax { Parent: BaseMethodDeclarationSyntax method } ||
            !before.IsEquivalentTo(tree, topLevel: true)) return null;
        var errors = updated.GetSemanticModel(tree).GetDiagnostics(method.Span)
            .Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        return errors.Any(d => d.Id == "CS0161") && errors.All(d => d.Id is "CS0161" or "CS0177")
            ? errors : null;
    }

    private (Diagnostic[] Errors, byte[] Reference, bool Success, bool Generated, EmissionTiming Timing) Emit(string[] current, Stream assembly, CompilerClient.Edit? edit = null)
    {
        if (!arguments.SequenceEqual(current))
            throw new InvalidDataException("Compiler audit arguments changed.");
        var started = Stopwatch.GetTimestamp();
        var input = compilation;
        if (edit is not null)
        {
            // Always branch from the untouched project. A prior edit must not
            // affect another method or file in this request.
            var tree = input.SyntaxTrees.Single(t => t.FilePath == edit.Path);
            input = input.ReplaceSyntaxTree(tree, tree.WithChangedText(SourceText.From(edit.Content, Encoding.UTF8)));
        }
        else
        {
            foreach (var tree in compilation.SyntaxTrees)
            {
                var text = Read(tree.FilePath);
                if (!tree.GetText().ContentEquals(text))
                    input = input.ReplaceSyntaxTree(tree, tree.WithChangedText(text));
            }
            compilation = input;
        }
        var generatorsStarted = Stopwatch.GetTimestamp();
        driver = driver.RunGeneratorsAndUpdateCompilation(input, out var updated, out var messages);
        var analyzersStarted = Stopwatch.GetTimestamp();
        if (allowBodyRejection && edit is { WriteOutputs: false, CheckEmptyBody: true } && messages.IsEmpty &&
            updated.SyntaxTrees.Count() == compilation.SyntaxTrees.Length &&
            EmptyBodyErrors(updated, edit) is { } rejection)
            return (rejection, [], false, false, new EmissionTiming(
                Stopwatch.GetElapsedTime(started, generatorsStarted).TotalMilliseconds,
                Stopwatch.GetElapsedTime(generatorsStarted, analyzersStarted).TotalMilliseconds,
                0, 0, false, Stopwatch.GetElapsedTime(analyzersStarted).TotalMilliseconds));
        // The opt-in in-memory path never executes the emitted implementation.
        using var attached = edit is not null && !analyzers.IsEmpty
            ? new AttachedAnalyzers(updated, analyzers, options) : null;
        if (attached is not null) updated = attached.Compilation;
        var reports = analyzers.IsEmpty || attached is not null ? ImmutableArray<Diagnostic>.Empty :
            updated.WithAnalyzers(analyzers, options).GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult();
        var emitStarted = Stopwatch.GetTimestamp();
        var reference = ResetBuffer(ref metadata);
        using var resources = updated.CreateDefaultWin32Resources(true, false, null, null);
        var emitted = updated.Emit(assembly, pdbStream: command.EmitPdb ? Stream.Null : null, win32Resources: resources, metadataPEStream: reference,
            options: command.EmitOptions.WithIncludePrivateMembers(false));
        var emitFinished = Stopwatch.GetTimestamp();
        if (attached is not null) reports = attached.Finish();
        // With an attached driver, emission includes overlapping analyzer work.
        // AnalyzerMs counts only setup and the remaining wait after emission.
        var timing = new EmissionTiming(
            Stopwatch.GetElapsedTime(started, generatorsStarted).TotalMilliseconds,
            Stopwatch.GetElapsedTime(generatorsStarted, analyzersStarted).TotalMilliseconds,
            Stopwatch.GetElapsedTime(analyzersStarted, emitStarted).TotalMilliseconds +
                Stopwatch.GetElapsedTime(emitFinished).TotalMilliseconds,
            Stopwatch.GetElapsedTime(emitStarted, emitFinished).TotalMilliseconds, attached is not null);
        var errors = emitted.Diagnostics.Concat(reports).Concat(messages)
            .Where(d => d.Severity == DiagnosticSeverity.Error || d.Id is "AD0001" or "CS8784" or "CS8785")
            .ToArray();
        return (errors, reference.ToArray(), emitted.Success, updated.SyntaxTrees.Count() != compilation.SyntaxTrees.Length, timing);
    }

    public ProcessResult? TryEmit(string[] current, CompilerClient.Edit? edit = null)
    {
        if (!arguments.SequenceEqual(current) ||
            configFiles.Any(file => File.ReadAllText(file.Path) != file.Text)) return null;
        var assembly = ResetBuffer(ref implementation);
        if (edit is not null && !compilation.SyntaxTrees.Any(t => t.FilePath == edit.Path))
            return null;
        var (errors, reference, success, generated, timing) = Emit(current, assembly, edit);
        if (generated) return null;
        var output = Path.Combine(command.OutputDirectory!, command.OutputFileName!);
        if (!success && errors.Length > 0 && (edit is not null || (!File.Exists(output) && !File.Exists(command.OutputRefFilePath))) &&
            errors.All(d => d.Severity == DiagnosticSeverity.Error && d.Location.IsInSource &&
                d.Id.StartsWith("CS", StringComparison.Ordinal) && d.Id is not ("CS8784" or "CS8785")))
        {
            // Keep every diagnostic. Rust distinguishes a missing return alone
            // from one accompanied by e.g. an unassigned out parameter.
            var diagnostics = string.Join(Environment.NewLine, errors.Select(d => d.ToString()));
            return new ProcessResult(1, diagnostics, "") { Timing = timing, IncrementalEmission = true };
        }
        if (!success || errors.Length != 0 || assembly.Length == 0 || reference.Length == 0)
            return null;
        if (edit is { WriteOutputs: false })
            return new ProcessResult(0, "", "") { Timing = timing, IncrementalEmission = true, InMemoryReference = reference };
        File.WriteAllBytes(output, assembly.GetBuffer().AsSpan(0, checked((int)assembly.Length)));
        File.WriteAllBytes(command.OutputRefFilePath!, reference);
        return new ProcessResult(0, "", "") { Timing = timing, IncrementalEmission = true };
    }

    public void Verify(string[] current, ProcessResult sdk)
    {
        var (errors, reference, success, _, _) = Emit(current, Stream.Null);
        var ids = errors.Select(d => d.Id).Distinct().Order().ToArray();
        var expected = Regex.Matches(sdk.Diagnostics, @"\berror ([A-Z]+[0-9]+):")
            .Select(m => m.Groups[1].Value).Distinct().Order().ToArray();
        if (!ids.SequenceEqual(expected) || sdk.ExitCode != (ids.Length == 0 ? 0 : 1) ||
            (ids.Length == 0 && (!success ||
                !reference.AsSpan().SequenceEqual(File.ReadAllBytes(command.OutputRefFilePath!)))))
            throw new InvalidDataException($"Compiler audit mismatch: SDK [{string.Join(',', expected)}], replay [{string.Join(',', ids)}].");
    }

    private sealed class Loader : IAnalyzerAssemblyLoader
    {
        public void AddDependencyLocation(string path) { }
        public Assembly LoadFromPath(string path) => AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
    }

    private sealed class Options(AnalyzerConfigOptionsResult result) : AnalyzerConfigOptions
    {
        public override IEnumerable<string> Keys => result.AnalyzerOptions.Keys;
        public override bool TryGetValue(string key, out string value) => result.AnalyzerOptions.TryGetValue(key, out value!);
        public bool TryGetDiagnostic(string id, out ReportDiagnostic value) => result.TreeOptions.TryGetValue(id, out value);
    }

    // Config files are checked against the capture on each emission. Replaced
    // trees keep their original path, so resolve the same rules just once.
    private sealed class OptionsProvider(AnalyzerConfigSet configs, IEnumerable<string> paths) : AnalyzerConfigOptionsProvider
    {
        private readonly Dictionary<string, Options> files = paths.Distinct(StringComparer.Ordinal)
            .ToDictionary(path => path, path => new Options(configs.GetOptionsForSourcePath(path)), StringComparer.Ordinal);

        public Options Resolve(string path) => files.TryGetValue(path, out var existing)
            ? existing : new Options(configs.GetOptionsForSourcePath(path));

        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(configs.GlobalConfigOptions);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => Resolve(tree.FilePath);
        public override AnalyzerConfigOptions GetOptions(AdditionalText text) => Resolve(text.Path);
        public bool TryGetGlobal(string id, out ReportDiagnostic value) =>
            configs.GlobalConfigOptions.TreeOptions.TryGetValue(id, out value);
    }

    private sealed class TreeOptions(OptionsProvider provider) : SyntaxTreeOptionsProvider
    {
        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken token) =>
            provider.GetOptions(tree).TryGetValue("generated_code", out var value)
                && bool.TryParse(value, out var generated)
                ? generated ? GeneratedKind.MarkedGenerated : GeneratedKind.NotGenerated
                : GeneratedKind.Unknown;
        public override bool TryGetDiagnosticValue(SyntaxTree tree, string id, CancellationToken token, out ReportDiagnostic value) =>
            provider.Resolve(tree.FilePath).TryGetDiagnostic(id, out value);
        public override bool TryGetGlobalDiagnosticValue(string id, CancellationToken token, out ReportDiagnostic value) =>
            provider.TryGetGlobal(id, out value);
    }
}
