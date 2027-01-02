using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace Rmut.Compiler;

/// <summary>
/// Keeps one project in memory and compiles it again for each changed source file. It accepts a project only when it
/// recognizes every compiler option and when it reproduces, byte by byte, the files that MSBuild wrote.
/// </summary>
internal sealed class ProjectCompiler
{
    // Anything else, such as an icon or a module, keeps the normal build.
    private static readonly HashSet<string> SupportedOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "additionalfile", "analyzer", "analyzerconfig", "checked", "checksumalgorithm", "debug", "define", "delaysign", "deterministic",
        "doc", "embed", "errorreport", "features", "filealign", "fullpaths", "highentropyva", "keyfile", "langversion", "noconfig", "nostdlib",
        "nowarn", "nullable", "optimize", "out", "pathmap", "platform", "preferreduilang", "publicsign", "reference", "refout",
        "resource", "skipanalyzers", "sourcelink", "target", "unsafe", "utf8output", "warn", "warnaserror"
    };

    private const string FailedAnalyzer = "AD0001";

    // These are errors in every .NET project. A copy cannot hide one of them:
    // - NU1605 is about packages.
    // - SYSLIB0011 and CA2252 are about the obsolete or preview APIs that a body uses. A copy uses the same ones, and the
    //   method around it has no attribute that would allow them.
    // - CA1856 looks at [ConstantExpected] on a parameter. A method with an attribute on a parameter gets no copy, and a
    //   constructor keeps its parameters.
    // - SYSLIB1055 to SYSLIB1061 look at [CustomMarshaller] and [NativeMarshalling], the types they name, and the methods
    //   of a marshaller, which they find by fixed names such as ConvertToManaged. They do not look inside methods. A copy
    //   has another name, and the method it belongs to keeps its declaration.
    // - SYSLIB1090 looks at [GeneratedComInterface] and its interface. A method of an interface gets no copy.
    // The analyzers also check the assembly with the copies, so a copy that one of them rejects is left out.
    private static readonly HashSet<string> HarmlessWithCopies = new(StringComparer.OrdinalIgnoreCase)
    {
        "NU1605", "SYSLIB0011", "CA1856", "CA2252", "SYSLIB1055", "SYSLIB1056", "SYSLIB1057", "SYSLIB1058", "SYSLIB1060", "SYSLIB1061", "SYSLIB1090"
    };

    private readonly CSharpCommandLineArguments arguments;
    private readonly CSharpCompilation original;
    private readonly Dictionary<string, SyntaxTree> trees;
    private readonly HashSet<string> frameworkAssemblies;
    private readonly EmitOptions emitOptions;
    private readonly AnalyzerOptions analyzerOptions;
    private readonly ImmutableArray<DiagnosticAnalyzer> analyzers;
    private readonly string? noCopies;
    private GeneratorDriver? generators;
    // Only the generators of .NET are known to notice every change when they start from earlier results.
    private readonly bool keepGeneratorResults;
    private Files expected = new([], [], [], []);
    // The files with the text of mutants whose method copy did not compile.
    private readonly HashSet<string> suspects = new(StringComparer.Ordinal);

    private sealed record Files(byte[] Assembly, byte[] Symbols, byte[] Reference, byte[] Documentation);

    private ProjectCompiler(CSharpCommandLineArguments arguments, CSharpCompilation original, HashSet<string> frameworkAssemblies,
        AnalyzerOptions analyzerOptions, ImmutableArray<DiagnosticAnalyzer> analyzers, GeneratorDriver? generators, bool keepGeneratorResults, string? noCopies)
    {
        this.keepGeneratorResults = keepGeneratorResults;
        this.noCopies = noCopies;
        this.arguments = arguments;
        this.original = original;
        this.frameworkAssemblies = frameworkAssemblies;
        this.analyzerOptions = analyzerOptions;
        this.analyzers = analyzers;
        this.generators = generators;
        trees = original.SyntaxTrees.ToDictionary(tree => tree.FilePath, StringComparer.Ordinal);
        emitOptions = arguments.EmitOptions.WithPdbFilePath(MapPath(SymbolsPath(arguments), arguments.PathMap)).WithIncludePrivateMembers(false);
    }

    /// <summary>Returns the reason why the project keeps its normal build, or null.</summary>
    public static string? Open(OpenRequest request, out ProjectCompiler? compiler)
    {
        compiler = null;
        var loaded = Path.GetDirectoryName(typeof(Compilation).Assembly.Location)!;
        if (Path.GetRelativePath(request.Compiler, loaded) != ".")
            return $"The compiler was loaded from {loaded} and not from the SDK.";
        foreach (var argument in request.Arguments.Where(argument => argument.StartsWith('/')))
        {
            var name = argument[1..].Split(':')[0].TrimEnd('+', '-');
            // On Linux and macOS a source file can start with a slash too.
            if (!SupportedOptions.Contains(name) && !File.Exists(argument))
                return $"The compiler option /{name} is not supported.";
        }

        var arguments = CSharpCommandLineParser.Default.Parse(request.Arguments, request.Directory, null);
        if (arguments.Errors.FirstOrDefault(error => error.Severity == DiagnosticSeverity.Error) is { } invalid)
            return $"The compiler options could not be read: {invalid.GetMessage()}";
        var settings = arguments.CompilationOptions;
        if (settings.OutputKind != OutputKind.DynamicallyLinkedLibrary)
            return "The project is not a library.";
        if (!settings.Deterministic)
            return "The compiler output is not deterministic.";
        if (!arguments.EmitPdb || arguments.EmitOptions.DebugInformationFormat is not (DebugInformationFormat.PortablePdb or DebugInformationFormat.Embedded))
            return "The project does not write portable symbols.";

        var directory = request.Directory;
        var config = AnalyzerConfigSet.Create(arguments.AnalyzerConfigPaths
            .Select(path => AnalyzerConfig.Parse(File.ReadAllText(path), path)).ToList(), out var configProblems);
        if (configProblems.FirstOrDefault(problem => problem.Severity >= DiagnosticSeverity.Warning) is { } configProblem)
            return $"The analyzer configuration has a problem: {configProblem.GetMessage()}";
        var configFiles = new ConfigFiles(config);

        var packs = Path.GetFullPath("../../../../packs", request.Compiler);
        var references = arguments.MetadataReferences
            .Select(reference => MetadataReference.CreateFromFile(Path.GetFullPath(reference.Reference, directory), reference.Properties))
            .ToArray();
        var original = CSharpCompilation.Create(arguments.CompilationName,
            arguments.SourceFiles.Select(file => ReadTree(arguments, file.Path)), references,
            settings.WithSyntaxTreeOptionsProvider(configFiles.Severities)
                .WithAssemblyIdentityComparer(DesktopAssemblyIdentityComparer.Default)
                .WithMetadataReferenceResolver(null)
                .WithStrongNameProvider(new DesktopStrongNameProvider(arguments.KeyFileSearchPaths))
                .WithXmlReferenceResolver(new XmlFileResolver(directory))
                .WithSourceReferenceResolver(new SourceFileResolver([], directory, arguments.PathMap)));

        var additional = arguments.AdditionalFiles.Select(file => (AdditionalText)new AdditionalFile(file.Path,
            Read(arguments, file.Path))).ToImmutableArray();
        var problem = SelectAnalyzers(arguments, configFiles, packs, directory, out var analyzers, out var generators, out var ownGenerators, out var noCopies);
        if (problem is not null)
            return problem;

        var driver = generators.Length == 0 ? null : CSharpGeneratorDriver.Create(generators, additional, arguments.ParseOptions,
            configFiles, new GeneratorDriverOptions(IncrementalGeneratorOutputKind.Host, baseDirectory: arguments.OutputDirectory));
        var framework = references.Where(reference => IsFramework(reference.FilePath!, packs))
            .Select(reference => Path.GetFileNameWithoutExtension(reference.FilePath!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = new ProjectCompiler(arguments, original, framework, new AnalyzerOptions(additional, configFiles),
            analyzers, driver, ownGenerators, noCopies);
        problem = candidate.VerifyOriginal();
        if (problem is null)
            compiler = candidate;
        return problem;
    }

    /// <summary>
    /// Returns the hash of what the original project declares, or null when the project treats a warning as an error.
    /// </summary>
    public string? HashDeclarations()
    {
        if (noCopies is not null)
            return null;
        Compilation compilation = original;
        generators?.RunGeneratorsAndUpdateCompilation(original, out compilation, out _);
        return Declarations.Hash(original.SyntaxTrees, compilation);
    }

    /// <summary>Compiles the unchanged project and compares every file with the one that MSBuild left.</summary>
    private string? VerifyOriginal()
    {
        var reply = Emit(original, out var files, out _);
        if (files is null)
            return $"The original project does not compile in memory. {reply.Detail}";
        foreach (var (name, path, content) in new[]
        {
            ("assembly", Path.Combine(arguments.OutputDirectory, arguments.OutputFileName!), files.Assembly),
            ("symbol file", EmbedsSymbols(arguments) ? null : SymbolsPath(arguments), files.Symbols),
            ("reference assembly", arguments.OutputRefFilePath, files.Reference),
            ("documentation file", arguments.DocumentationPath, files.Documentation)
        })
        {
            if (path is not null && !File.ReadAllBytes(path).AsSpan().SequenceEqual(content))
                return $"The {name} compiled in memory differs from the one that MSBuild built.";
        }
        expected = files;
        return null;
    }

    public Reply Compile(CompileRequest request)
    {
        if (!trees.TryGetValue(request.Source, out var tree))
            return new Reply(CompileStatus.Unsupported, "The project does not compile this file.");
        if (arguments.AdditionalFiles.Any(file => file.Path == request.Source))
            return new Reply(CompileStatus.Unsupported, "Analyzers also read this file.");

        var mutated = ReadTree(arguments, request.Source, request.Content);
        var compilation = original.ReplaceSyntaxTree(tree, mutated);
        if (suspects.Contains(request.Content) && FindErrors(compilation, mutated) is { } rejected)
            return rejected;
        var reply = Emit(compilation, out var files, out _);
        if (files is null)
            return reply;
        // Other projects compile against the reference assembly, or the whole one when the build writes none. It holds everything that they can copy into their own
        // code, such as public constants and default values of parameters.
        if (!files.Reference.AsSpan().SequenceEqual(expected.Reference))
            return new Reply(CompileStatus.Unsupported, "The mutant changes the reference assembly.");
        if (!files.Documentation.AsSpan().SequenceEqual(expected.Documentation))
            return new Reply(CompileStatus.Unsupported, "The mutant changes the documentation file.");
        // MSBuild copies libraries that the assembly uses, so a use that disappears can change the test directory.
        if (!UsedLibraries(files.Assembly).SetEquals(UsedLibraries(expected.Assembly)))
            return new Reply(CompileStatus.Unsupported, "The mutant changes which libraries the assembly uses.");

        Write(files, request.Assembly, request.Symbols);
        return reply;
    }

    private void Write(Files files, string assembly, string symbols)
    {
        File.WriteAllBytes(assembly, files.Assembly);
        if (!EmbedsSymbols(arguments))
            File.WriteAllBytes(symbols, files.Symbols);
    }

    /// <summary>
    /// Looks for errors only in the file with the mutant, which is much faster than compiling the project. The mutant changes
    /// the body of one method, so no other file can have an error. Returns null when the whole project has to be compiled.
    /// </summary>
    private Reply? FindErrors(Compilation compilation, SyntaxTree mutated)
    {
        // Without the code that source generators add, the original would have errors too.
        if (!Generate(ref compilation, out _))
            return null;
        var errors = compilation.GetSemanticModel(mutated).GetDiagnostics().Where(Stops).ToArray();
        return errors.Any(error => error.DefaultSeverity == DiagnosticSeverity.Error) ? Rejection(errors) : null;
    }

    /// <summary>Compiles many mutants into one assembly, each as a copy of the method that it changes.</summary>
    public CopiesReply CompileCopies(CopiesRequest request)
    {
        CopiesReply None(string reason) => new(reason, []);
        if (noCopies is not null)
            return None(noCopies);
        try
        {
            var copies = new MethodCopies(original, trees, request.Selector, request.Coverage);
            foreach (var mutant in request.Mutants)
            {
                if (arguments.AdditionalFiles.Any(file => file.Path == mutant.Source))
                    copies.Refused[mutant.Id] = "Analyzers also read this file.";
                else
                    copies.Add(mutant.Id, mutant.Source, ReadTree(arguments, mutant.Source, mutant.Content));
            }
            var checkedLibraries = false;
            // The compiler reports some errors only when there are no others. Each round leaves out the copies that caused one.
            for (var round = 0; round < 8 && copies.Count != 0; round++)
            {
                var compilation = copies.Build();
                var reply = Emit(compilation, out var files, out var errors);
                if (files is null)
                {
                    if (errors.Length == 0)
                        return None(reply.Detail!);
                    var other = copies.Drop(errors);
                    suspects.UnionWith(request.Mutants.Where(mutant => copies.Invalid.Contains(mutant.Id)).Select(mutant => mutant.Content));
                    if (other is not null)
                        return None($"The project does not compile with copies. {other}");
                    continue;
                }
                var changed = copies.CheckMeaning(compilation);
                if (!checkedLibraries)
                {
                    checkedLibraries = true;
                    changed |= DropThoseThatNeedALibrary(copies);
                }
                if (changed)
                    continue;
                if (!UsedLibraries(files.Assembly).SetEquals(UsedLibraries(expected.Assembly)))
                    return None("The copies change which libraries the assembly uses.");
                Write(files, request.Assembly, request.Symbols);
                return new CopiesReply(null, copies.Refused, copies.Places, [.. copies.SelfCalling]);
            }
            return None(copies.Count == 0 ? "No mutant can have a copy." : "The copies do not compile together.");
        }
        catch (Exception ex)
        {
            return None($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// MSBuild copies only the libraries that the assembly uses. A mutant could remove the last use of one, and a method
    /// copy would hide that. Drops the mutants of each member without which the assembly uses fewer libraries.
    /// </summary>
    private bool DropThoseThatNeedALibrary(MethodCopies copies)
    {
        var used = UsedLibraries(expected.Assembly);
        bool Same(CSharpCompilation compilation) => Emit(compilation, out var files, out _).Status == CompileStatus.Emitted &&
            UsedLibraries(files!.Assembly).SetEquals(used);
        if (used.Count == 0 || Same(copies.WithoutBodies()))
            return false;
        var dropped = false;
        foreach (var (path, member) in copies.MutatedMembers.Where(member => !Same(copies.WithoutBodies(member.Path, member.Member))))
        {
            copies.DropMember(path, member, "The method may hold the only use of a library.");
            dropped = true;
        }
        return dropped;
    }

    private Reply Emit(Compilation compilation, out Files? files, out Diagnostic[] errors)
    {
        files = null;
        errors = [];
        if (!Generate(ref compilation, out var generated))
            return new Reply(CompileStatus.Unsupported, "A source generator reported an error.");

        using var assembly = new MemoryStream();
        using var symbols = new MemoryStream();
        using var reference = new MemoryStream();
        using var documentation = new MemoryStream();
        using var version = compilation.CreateDefaultWin32Resources(versionResource: true, noManifest: true,
            manifestContents: null, iconInIcoFormat: null);
        using var sourceLink = arguments.SourceLink is null ? null : File.OpenRead(arguments.SourceLink);
        var emitted = compilation.Emit(assembly, EmbedsSymbols(arguments) ? null : symbols,
            arguments.DocumentationPath is null ? null : documentation, version, arguments.ManifestResources, emitOptions,
            sourceLinkStream: sourceLink, embeddedTexts: EmbeddedFiles(compilation).Concat(generated), metadataPEStream: reference);
        errors = [.. emitted.Diagnostics.Where(Stops)];
        if (!emitted.Success || errors.Length != 0)
        {
            return Rejection(errors);
        }

        if (analyzers.Length != 0)
        {
            Exception? failure = null;
            var analysis = compilation.WithAnalyzers(analyzers, new CompilationWithAnalyzersOptions(analyzerOptions,
                (exception, _, _) => failure = exception, concurrentAnalysis: true, logAnalyzerExecutionTime: false));
            var found = analysis.GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult();
            if (failure is not null)
                return new Reply(CompileStatus.Unsupported, $"A code analyzer failed: {failure.Message}");
            errors = [.. found.Where(Stops)];
            if (errors.FirstOrDefault() is { } finding)
                return new Reply(CompileStatus.Unsupported, $"A code analyzer reported an error: {finding}");
        }

        files = new Files(assembly.ToArray(), symbols.ToArray(), reference.ToArray(), documentation.ToArray());
        return new Reply(CompileStatus.Emitted);
    }

    /// <summary>The files whose text the project puts into its symbols.</summary>
    private IEnumerable<EmbeddedText> EmbeddedFiles(Compilation compilation)
    {
        if (arguments.EmbeddedFiles.IsEmpty)
            return [];
        var sources = compilation.SyntaxTrees.ToLookup(tree => tree.FilePath, StringComparer.Ordinal);
        return [.. arguments.EmbeddedFiles.Select(file => file.Path).Distinct(StringComparer.Ordinal).Select(path =>
            EmbeddedText.FromSource(path, sources[path].FirstOrDefault()?.GetText() ?? Read(arguments, path)))];
    }

    private static bool EmbedsSymbols(CSharpCommandLineArguments arguments) =>
        arguments.EmitOptions.DebugInformationFormat == DebugInformationFormat.Embedded;

    /// <summary>Adds the code of the source generators. Returns false when one of them reported an error.</summary>
    private bool Generate(ref Compilation compilation, out EmbeddedText[] generated)
    {
        generated = [];
        if (generators is null)
            return true;
        var result = generators.RunGeneratorsAndUpdateCompilation(compilation, out compilation, out var reported);
        // The first run is the original's. Every mutant starts from its cached results.
        if (keepGeneratorResults && expected.Assembly.Length == 0)
            generators = result;
        if (result.GetRunResult().Results.Any(generator => generator.Exception is not null) || reported.Any(Stops))
            return false;
        // Generated files are not on disk, so the compiler puts their text into the symbol file.
        generated = [.. result.GetRunResult().GeneratedTrees.Select(tree => EmbeddedText.FromSource(tree.FilePath, tree.GetText()))];
        return true;
    }

    private static Reply Rejection(Diagnostic[] errors)
    {
        // Project settings decide whether a warning stops the build, so a normal build has to confirm those.
        var certain = errors.Any(error => error.DefaultSeverity == DiagnosticSeverity.Error);
        return new Reply(certain ? CompileStatus.Rejected : CompileStatus.Unsupported,
            string.Join(Environment.NewLine, errors.Select(error => error.ToString())));
    }

    private static bool Stops(Diagnostic diagnostic) =>
        !diagnostic.IsSuppressed && (diagnostic.Severity == DiagnosticSeverity.Error || diagnostic.IsWarningAsError);

    /// <summary>
    /// Finds the analyzers that can stop a build. The others only print warnings, which do not change an outcome.
    /// </summary>
    private static string? SelectAnalyzers(CSharpCommandLineArguments arguments, ConfigFiles config, string packs, string directory,
        out ImmutableArray<DiagnosticAnalyzer> analyzers, out ISourceGenerator[] generators, out bool ownGenerators,
        out string? noCopies)
    {
        string? otherGenerator = null;
        ownGenerators = true;
        noCopies = null;
        analyzers = [];
        generators = [];
        var warningsStop = arguments.CompilationOptions.GeneralDiagnosticOption == ReportDiagnostic.Error;
        bool StopsBuild(ReportDiagnostic severity) => severity is ReportDiagnostic.Error or ReportDiagnostic.Default ||
            (warningsStop && severity == ReportDiagnostic.Warn);

        var raised = config.RaisedRules(arguments.SourceFiles.Select(file => file.Path), StopsBuild);
        var options = arguments.CompilationOptions.SpecificDiagnosticOptions;
        bool CanStop(DiagnosticDescriptor rule) => raised is null || raised.Contains(rule.Id) ||
            (options.TryGetValue(rule.Id, out var severity) && StopsBuild(severity)) ||
            (rule.IsEnabledByDefault && (rule.DefaultSeverity == DiagnosticSeverity.Error ||
                (warningsStop && rule.DefaultSeverity == DiagnosticSeverity.Warning)));

        // An analyzer that fails is a warning too, which any of them can cause.
        var failuresStop = warningsStop || raised is null || raised.Contains(FailedAnalyzer) ||
            (options.TryGetValue(FailedAnalyzer, out var failed) && StopsBuild(failed));

        var loader = new AnalyzerLoader();
        var selected = ImmutableArray.CreateBuilder<DiagnosticAnalyzer>();
        var found = new List<ISourceGenerator>();
        foreach (var path in arguments.AnalyzerReferences.Select(reference => Path.GetFullPath(reference.FilePath, directory)))
        {
            string? failure = null;
            var reference = new AnalyzerFileReference(path, loader);
            reference.AnalyzerLoadFailed += (_, error) =>
            {
                // The compiler also skips a library without analyzers.
                if (error.ErrorCode != AnalyzerLoadFailureEventArgs.FailureErrorCode.NoAnalyzers)
                    failure = error.Message;
            };
            var library = Path.GetFileName(path);
            var added = reference.GetGenerators(LanguageNames.CSharp);
            if (added.Length != 0 && !IsFramework(path, packs))
                otherGenerator = library;
            found.AddRange(added);
            selected.AddRange(reference.GetAnalyzers(LanguageNames.CSharp)
                .Where(analyzer => analyzer is not DiagnosticSuppressor && (failuresStop || analyzer.SupportedDiagnostics.Any(CanStop))));
            if (failure is not null)
                return $"The code analyzer {library} could not be loaded: {failure}";
        }
        analyzers = selected.ToImmutable();
        // The compiler and most analyzers report something else when the code of a method is in a method of another name.
        if (raised is null || warningsStop || raised.Concat(options.Where(option => StopsBuild(option.Value)).Select(option => option.Key))
                .Any(rule => !HarmlessWithCopies.Contains(rule)))
            noCopies = "The project treats a warning as an error.";
        else if (selected.SelectMany(analyzer => analyzer.SupportedDiagnostics).Where(CanStop).Select(rule => rule.Id).Distinct()
                .Where(rule => !HarmlessWithCopies.Contains(rule)).Order().ToArray() is
                { Length: > 0 } rules)
            noCopies = $"These analyzer rules can stop the build: {string.Join(", ", rules)}.";
        // It can copy the code of a method into other methods, and a method copy does not change those.
        if (otherGenerator is not null)
        {
            ownGenerators = false;
            noCopies ??= $"The project uses the source generator {otherGenerator}.";
        }
        generators = [.. found];
        return null;
    }

    private HashSet<string> UsedLibraries(byte[] assembly)
    {
        using var image = new PEReader(new MemoryStream(assembly));
        var metadata = image.GetMetadataReader();
        return metadata.AssemblyReferences
            .Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))
            .Where(name => !frameworkAssemblies.Contains(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>True for files of the framework itself, which the SDK holds or gets as a package.</summary>
    private static bool IsFramework(string path, string packs) =>
        path.StartsWith(packs + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        path.Split('/', '\\').Any(part => part.ToLowerInvariant() is "microsoft.netcore.app.ref" or "microsoft.aspnetcore.app.ref");

    private static string SymbolsPath(CSharpCommandLineArguments arguments) => arguments.PdbPath ??
        Path.Combine(arguments.OutputDirectory, Path.ChangeExtension(arguments.OutputFileName!, ".pdb"));

    /// <summary>Applies /pathmap to the path of the symbol file, which the assembly contains, as the compiler does.</summary>
    private static string MapPath(string path, ImmutableArray<KeyValuePair<string, string>> map)
    {
        foreach (var (from, to) in map)
        {
            if (!path.StartsWith(from, StringComparison.Ordinal))
                continue;
            var mapped = to + path[from.Length..];
            // The compiler keeps one kind of separator when the replacement shows which one it uses.
            return (to.Contains('/'), to.Contains('\\')) switch
            {
                (true, false) => mapped.Replace('\\', '/'),
                (false, true) => mapped.Replace('/', '\\'),
                _ => mapped
            };
        }
        return path;
    }

    private static SourceText Read(CSharpCommandLineArguments arguments, string path)
    {
        using var stream = File.OpenRead(path);
        return SourceText.From(stream, arguments.Encoding, arguments.ChecksumAlgorithm, canBeEmbedded: !arguments.EmbeddedFiles.IsEmpty);
    }

    /// <param name="content">The file that holds the text, when that is not <paramref name="path"/> itself.</param>
    private static SyntaxTree ReadTree(CSharpCommandLineArguments arguments, string path, string? content = null) =>
        CSharpSyntaxTree.ParseText(Read(arguments, content ?? path), arguments.ParseOptions, path);
}
