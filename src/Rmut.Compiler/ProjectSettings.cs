using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Rmut.Compiler;

/// <summary>Gives the compiler, the analyzers and the generators the settings from .editorconfig files.</summary>
internal sealed class ConfigFiles(AnalyzerConfigSet set) : AnalyzerConfigOptionsProvider
{
    public SyntaxTreeOptionsProvider Severities { get; } = new TreeSeverities(set);

    public override AnalyzerConfigOptions GlobalOptions { get; } = new Values(set.GlobalConfigOptions.AnalyzerOptions);
    public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => Read(tree.FilePath);
    public override AnalyzerConfigOptions GetOptions(AdditionalText file) => Read(file.Path);

    private Values Read(string path) => new(set.GetOptionsForSourcePath(path).AnalyzerOptions);

    /// <summary>
    /// The rules that some file raises to a severity that can stop a build, or null when a file does that for a whole
    /// group of rules.
    /// </summary>
    public IReadOnlySet<string>? RaisedRules(IEnumerable<string> sources, Func<ReportDiagnostic, bool> stops)
    {
        var rules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var options in sources.Select(set.GetOptionsForSourcePath).Append(set.GlobalConfigOptions))
        {
            if (options.AnalyzerOptions.Any(option =>
                    option.Key.StartsWith("dotnet_analyzer_diagnostic.", StringComparison.OrdinalIgnoreCase) &&
                    option.Value.Trim().ToLowerInvariant() is not ("none" or "silent" or "refactoring" or "suggestion")))
                return null;
            rules.UnionWith(options.TreeOptions.Where(option => stops(option.Value)).Select(option => option.Key));
        }
        return rules;
    }

    private sealed class Values(ImmutableDictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override IEnumerable<string> Keys => values.Keys;
        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
    }

    private sealed class TreeSeverities(AnalyzerConfigSet set) : SyntaxTreeOptionsProvider
    {
        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken cancellation) =>
            set.GetOptionsForSourcePath(tree.FilePath).AnalyzerOptions.TryGetValue("generated_code", out var value) &&
            bool.TryParse(value, out var generated)
                ? generated ? GeneratedKind.MarkedGenerated : GeneratedKind.NotGenerated
                : GeneratedKind.Unknown;

        public override bool TryGetDiagnosticValue(SyntaxTree tree, string id, CancellationToken cancellation, out ReportDiagnostic severity) =>
            set.GetOptionsForSourcePath(tree.FilePath).TreeOptions.TryGetValue(id, out severity);

        public override bool TryGetGlobalDiagnosticValue(string id, CancellationToken cancellation, out ReportDiagnostic severity) =>
            set.GlobalConfigOptions.TreeOptions.TryGetValue(id, out severity);
    }
}

internal sealed class AdditionalFile(string path, SourceText text) : AdditionalText
{
    public override string Path => path;
    public override SourceText GetText(CancellationToken cancellation = default) => text;
}

/// <summary>Loads analyzers from where the compiler loads them. Each directory keeps its own dependencies.</summary>
internal sealed class AnalyzerLoader : IAnalyzerAssemblyLoader
{
    private readonly Dictionary<string, AssemblyLoadContext> contexts = new(StringComparer.Ordinal);

    public void AddDependencyLocation(string fullPath)
    {
    }

    public System.Reflection.Assembly LoadFromPath(string fullPath)
    {
        var directory = Path.GetDirectoryName(fullPath)!;
        if (!contexts.TryGetValue(directory, out var context))
        {
            context = new AssemblyLoadContext(directory);
            // The compiler's own assemblies come first, because the default context can load them.
            context.Resolving += (current, name) => Path.Combine(directory, name.Name + ".dll") is var path &&
                File.Exists(path) ? current.LoadFromAssemblyPath(path) : null;
            contexts.Add(directory, context);
        }
        return context.LoadFromAssemblyPath(fullPath);
    }
}
