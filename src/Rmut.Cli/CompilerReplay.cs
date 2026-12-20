using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Rmut.Cli;

internal sealed class CompilerReplay : IDisposable
{
    private readonly DirectoryInfo capture = Directory.CreateTempSubdirectory("rmut-compiler-plan-");
    private readonly string project;
    private readonly string framework;
    private readonly string testAssembly;
    private readonly string projectContents;

    private CompilerReplay(string project, string framework, string testAssembly, string? freshTestProject = null, bool trimWarnings = false)
    {
        this.project = project;
        this.framework = framework;
        this.testAssembly = testAssembly;
        projectContents = File.ReadAllText(project);
        var target = new XElement("Project",
            new XElement("Target", new XAttribute("Name", "RmutCaptureCompilerPlan"),
                new XAttribute("AfterTargets", "CoreCompile"),
                new XAttribute("Condition", "'$(MSBuildProjectFullPath)' == '$(RmutCaptureProject)'"),
                new XElement("WriteLinesToFile", new XAttribute("File", "$(RmutCapturePath)"),
                    new XAttribute("Lines", "@(CscCommandLineArgs)"), new XAttribute("Overwrite", "true")),
                new XElement("WriteLinesToFile", new XAttribute("File", "$(RmutCaptureImports)"),
                    new XAttribute("Lines", "$(MSBuildToolsVersion);$(MSBuildExtensionsPath);$(MSBuildUserExtensionsPath)"),
                    new XAttribute("Overwrite", "true")),
                new XElement("WriteLinesToFile", new XAttribute("File", "$(RmutCaptureDiscovery)"),
                    new XAttribute("Lines", "$(TargetFileName);$(MSBuildBinPath);$(DOTNET_HOST_PATH);$(NETCoreSdkRuntimeIdentifier);@(Compile->'%(FullPath)')"),
                    new XAttribute("Overwrite", "true"))));
        if (freshTestProject is not null)
        {
            target.Element("Target")!.Add(new XElement("WriteLinesToFile",
                new XAttribute("File", ProductionTargetPath), new XAttribute("Lines", "$(TargetPath)"),
                new XAttribute("Overwrite", "true")));
            target.Element("Target")!.Add(new XElement("WriteLinesToFile",
                new XAttribute("File", IntermediatePath), new XAttribute("Lines", "@(IntermediateAssembly->'%(FullPath)')"),
                new XAttribute("Overwrite", "true")));
            target.Add(new XElement("Target", new XAttribute("Name", "RmutCaptureTestReferences"),
                new XAttribute("AfterTargets", "CoreCompile"),
                new XAttribute("Condition", "'$(MSBuildProjectFullPath)' == '$(RmutCaptureTestProject)'"),
                new XElement("WriteLinesToFile", new XAttribute("File", TestPropertiesPath),
                    new XAttribute("Lines", "$(MSBuildSDKsPath);$(ProjectAssetsFile);$(TargetPath)"),
                    new XAttribute("Overwrite", "true")),
                new XElement("WriteLinesToFile", new XAttribute("File", TestPlanPath),
                    new XAttribute("Lines", "@(CscCommandLineArgs)"), new XAttribute("Overwrite", "true")),
                new XElement("WriteLinesToFile", new XAttribute("File", TestIntermediatePath),
                    new XAttribute("Lines", "@(IntermediateAssembly->'%(FullPath)')"), new XAttribute("Overwrite", "true")),
                new XElement("WriteLinesToFile", new XAttribute("File", TestDirectoryPath),
                    new XAttribute("Lines", "$(TargetDir)"), new XAttribute("Overwrite", "true")),
                new XElement("WriteLinesToFile", new XAttribute("File", Path.Combine(capture.FullName, "test-references.txt")),
                    new XAttribute("Lines", "@(ReferencePathWithRefAssemblies->'%(FullPath)')"),
                    new XAttribute("Overwrite", "true"))));
            FreshTestProject = freshTestProject;
            TrimWarnings = trimWarnings;
            if (trimWarnings)
            {
                var filter = XElement.Parse($"""
                    <Target Name="RmutCheckWarningAnalyzer" BeforeTargets="CoreCompile"
                            Condition="('$(MSBuildProjectFullPath)' == '$(RmutCaptureProject)' Or '$(MSBuildProjectFullPath)' == '$(RmutCaptureTestProject)') And ('$(MSBuildWarningsAsErrors)' == '' Or '$(MSBuildWarningsAsErrors)' == ';NU1605')">
                      <ItemGroup>
                        <RmutCandidate Include="@(Analyzer)" Condition="'%(Filename)%(Extension)' == 'SonarAnalyzer.CSharp.dll'" />
                      </ItemGroup>
                      <GetFileHash Files="@(RmutCandidate)" Algorithm="SHA256">
                        <Output TaskParameter="Items" ItemName="RmutChecked" />
                      </GetFileHash>
                      <ItemGroup>
                        <RmutOmitted Include="@(RmutChecked)" Condition="'%(RmutChecked.FileHash)' == '{ClassificationAnalyzers.SonarHash}'" />
                        <Analyzer Remove="@(RmutOmitted)" />
                      </ItemGroup>
                    </Target>
                    """);
                foreach (var (property, path) in new[] { ("RmutCaptureProject", PlanPath), ("RmutCaptureTestProject", TestPlanPath) })
                    filter.Add(new XElement("WriteLinesToFile",
                        new XAttribute("Condition", $"'$(MSBuildProjectFullPath)' == '$({property})'"),
                        new XAttribute("File", path + ".omitted"),
                        new XAttribute("Lines", "@(RmutOmitted->'%(FullPath)')")));
                target.Add(filter);
            }
        }
        try
        {
            target.Save(Path.Combine(capture.FullName, "capture.targets"));
        }
        catch
        {
            capture.Delete(recursive: true);
            throw;
        }
    }

    internal bool TrimWarnings { get; }

    internal bool VerifyWarningPlans(CompilerServer server)
    {
        try
        {
            // Recover both original compiler plans before allowing a test or a replay.
            // Any ambiguity discards the entire private build.
            foreach (var (plan, directory) in new[] { (PlanPath, Path.GetDirectoryName(project)!),
                         (TestPlanPath, Path.GetDirectoryName(FreshTestProject!)!) })
            {
                if (File.ReadAllLines(plan + ".omitted") is not [var path] || !Path.IsPathFullyQualified(path))
                    return false;
                var args = File.ReadAllLines(plan);
                string[] full = [.. args, "/analyzer:" + path];
                var filtered = plan == PlanPath
                    ? ClassificationAnalyzers.Select(directory, full, server.IsSdkAnalyzer)
                    : ClassificationAnalyzers.SelectDownstream(directory, full, server.IsSdkAnalyzer);
                if (!filtered.SequenceEqual(args))
                    return false;
                File.WriteAllLines(plan, full);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private string PlanPath => Path.Combine(capture.FullName, "arguments.txt");

    private string ImportsPath => Path.Combine(capture.FullName, "imports.txt");

    private string DiscoveryPath => Path.Combine(capture.FullName, "discovery.txt");

    private string? FreshTestProject { get; }
    private string IntermediatePath => Path.Combine(capture.FullName, "intermediate.txt");
    private string ProductionTargetPath => Path.Combine(capture.FullName, "production-target.txt");
    private string TestPropertiesPath => Path.Combine(capture.FullName, "test-properties.txt");
    private string TestPlanPath => Path.Combine(capture.FullName, "test-arguments.txt");
    private string TestIntermediatePath => Path.Combine(capture.FullName, "test-intermediate.txt");
    private string TestDirectoryPath => Path.Combine(capture.FullName, "test-directory.txt");

    public (string Intermediate, string Target)? ReadFreshOutputs()
    {
        if (File.Exists(IntermediatePath) && File.Exists(TestDirectoryPath) &&
            File.ReadAllLines(IntermediatePath) is [var intermediate] &&
            File.ReadAllLines(TestDirectoryPath) is [var target] &&
            Path.IsPathFullyQualified(intermediate) && Path.IsPathFullyQualified(target))
            return (intermediate, target);
        return null;
    }

    public string[] CaptureArguments => ["-p:ProvideCommandLineArgs=true",
        $"-p:CustomAfterMicrosoftCommonTargets={Path.Combine(capture.FullName, "capture.targets")}",
        $"-p:RmutCaptureProject={project}", $"-p:RmutCapturePath={PlanPath}", $"-p:RmutCaptureImports={ImportsPath}",
        $"-p:RmutCaptureDiscovery={DiscoveryPath}",
        .. (FreshTestProject is { } test ? new[] { $"-p:RmutCaptureTestProject={test}" } : [])];

    public static CompilerReplay CaptureFreshBuild(string project, string testProject, bool trimWarnings = false) =>
        new(project, "", "", testProject, trimWarnings);

    public async Task<FreshCompilation?> ReadFreshCompilationAsync(CompilerServer server, string intermediate,
        CancellationToken cancellation)
    {
        if (!File.Exists(PlanPath) || !await HasSupportedImportsAsync(server, cancellation))
            return null;

        var directory = Path.GetDirectoryName(project)!;
        var arguments = await File.ReadAllLinesAsync(PlanPath, cancellation);
        var reference = Path.Combine(Path.GetDirectoryName(intermediate)!, "refint", Path.GetFileName(intermediate));
        if (!HasOutput(arguments, "/out:", directory, intermediate) ||
            !HasOutput(arguments, "/refout:", directory, reference) || !File.Exists(reference) ||
            HasUnsupportedOutputs(arguments))
            return null;

        var publicReference = Path.Combine(Path.GetDirectoryName(intermediate)!, "ref", Path.GetFileName(intermediate));
        var testReferences = Path.Combine(capture.FullName, "test-references.txt");
        if (!File.Exists(DiscoveryPath) || !File.Exists(testReferences) || !File.Exists(publicReference))
            return null;
        var discovery = await File.ReadAllLinesAsync(DiscoveryPath, cancellation);
        var references = await File.ReadAllLinesAsync(testReferences, cancellation);
        var referenceBytes = File.ReadAllBytes(reference);
        if (discovery.Length < 5 || !server.IsSdkDirectory(discovery[1]) ||
            !references.Contains(publicReference, StringComparer.Ordinal) ||
            references.Any(path => Workspace.Contains(directory, path) && path != publicReference) ||
            !referenceBytes.AsSpan().SequenceEqual(File.ReadAllBytes(publicReference)))
            return null;

        return new FreshCompilation(directory, intermediate, reference, referenceBytes, arguments,
            discovery.Skip(4).ToHashSet(StringComparer.Ordinal), ReadDownstream(publicReference));
    }

    private static bool HasUnsupportedOutputs(IEnumerable<string> arguments) =>
        arguments.Any(arg => arg.StartsWith('@') ||
            new[] { "/generatedfilesout:", "/doc:", "/errorlog:", "/pdb:" }
                .Any(prefix => arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));

    private DownstreamCompilation? ReadDownstream(string publicReference)
    {
        if (FreshTestProject is null || !File.Exists(TestPlanPath) || !File.Exists(TestIntermediatePath) ||
            File.ReadAllLines(TestIntermediatePath) is not [var assembly] || !Path.IsPathFullyQualified(assembly))
            return null;

        var directory = Path.GetDirectoryName(FreshTestProject)!;
        var reference = Path.Combine(Path.GetDirectoryName(assembly)!, "refint", Path.GetFileName(assembly));
        var arguments = File.ReadAllLines(TestPlanPath);
        if (!Workspace.Contains(Path.Combine(directory, "obj"), assembly) ||
            !HasOutput(arguments, "/out:", directory, assembly) ||
            !HasOutput(arguments, "/refout:", directory, reference) ||
            !File.Exists(assembly) || !File.Exists(reference) ||
            arguments.Count(arg => arg.StartsWith("/reference:", StringComparison.OrdinalIgnoreCase) &&
                arg["/reference:".Length..].Trim('"') == publicReference) != 1 ||
            HasUnsupportedOutputs(arguments))
            return null;

        return new DownstreamCompilation(directory, publicReference, assembly, reference,
            File.ReadAllBytes(reference), arguments);
    }

    internal sealed record DownstreamCompilation(string Directory, string ProductionReference, string Assembly,
        string Reference, byte[] BaselineReference, string[] Arguments)
    {
        // Linked sources or additional files could expose the edit directly to tests.
        internal bool CanReuseFor(HashSet<string> productionSources) =>
            !Arguments.Any(arg => arg.StartsWith("/additionalfile:", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith('-') || (arg.Trim('"').EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                    productionSources.Contains(Path.GetFullPath(arg.Trim('"'), Directory))));

        public async Task<bool> VerifyAsync(CompilerServer server, byte[] changedReference,
            TimeSpan timeout, CancellationToken cancellation)
        {
            // Operate only in the disposable snapshot. Recompile tests with their original
            // analyzers and generators, requiring both fresh outputs and the same test API.
            File.Delete(Assembly);
            File.Delete(Reference);
            var originalTime = File.GetLastWriteTimeUtc(ProductionReference);
            File.Delete(ProductionReference);
            await File.WriteAllBytesAsync(ProductionReference, changedReference, cancellation);
            if (!server.PrepareReplacedReference(ProductionReference, originalTime))
                return false;
            var build = await server.ClassifyAsync(Directory, timeout, cancellation, Arguments,
                rejectFrameworkTypeConflicts: false);
            return build.ExitCode == 0 && !build.TimedOut && File.Exists(Assembly) && File.Exists(Reference) &&
                changedReference.AsSpan().SequenceEqual(File.ReadAllBytes(ProductionReference)) &&
                BaselineReference.AsSpan().SequenceEqual(File.ReadAllBytes(Reference));
        }
    }

    internal sealed record FreshCompilation(string Directory, string Assembly, string Reference, byte[] BaselineReference,
        string[] Arguments, HashSet<string> Sources, DownstreamCompilation? Downstream)
    {
        // A plan belongs to one restored snapshot. Keep only the last successful
        // downstream input, after the caller has revalidated the dependencies.
        private byte[]? verifiedReference;

        internal bool MatchesVerifiedReference(byte[] current) =>
            verifiedReference is not null && verifiedReference.AsSpan().SequenceEqual(current);

        internal void RememberVerifiedReference(byte[] reference) => verifiedReference = reference;

        public async Task<(RunResult? Result, byte[]? VerifiedReference, bool ReusedReference)> ClassifyAsync(CompilerServer server, string source, TimeSpan timeout,
            CancellationToken cancellation, bool rejectFrameworkTypeConflicts, bool checkDownstream, string? content = null)
        {
            if (!Sources.Contains(source))
                return (null, null, false);

            if (content is not null && !checkDownstream)
            {
                var memory = await server.ClassifyAsync(Directory, timeout, cancellation, Arguments,
                    rejectFrameworkTypeConflicts, production: true, edit: new CompilerClient.Edit(source, content));
                if (!memory.TimedOut && memory.IncrementalEmission)
                {
                    if (memory.ExitCode == 0 && memory.InMemoryReference is { Length: > 0 } bytes &&
                        BaselineReference.AsSpan().SequenceEqual(bytes))
                        return (new RunResult(Outcome.Passed), null, false);
                    if (memory.ExitCode == 1 && memory.InMemoryReference is null && ReportsSourceErrors(memory.Diagnostics, source))
                        return (new RunResult(Outcome.BuildFailed, memory.Diagnostics), null, false);
                }
                return (null, null, false);
            }
            File.Delete(Reference);
            var edit = content is null ? null : new CompilerClient.Edit(source, content, WriteOutputs: true);
            var build = await server.ClassifyAsync(Directory, timeout, cancellation, Arguments,
                rejectFrameworkTypeConflicts, production: true, edit: edit);
            if (build.TimedOut || (edit is not null && !build.IncrementalEmission))
                return (null, null, false);

            var emittedAssembly = File.Exists(Assembly);
            var emittedReference = File.Exists(Reference);
            if (build.ExitCode == 0 && emittedAssembly && emittedReference)
            {
                // Seed the immutable compiler with pristine files, then expose the
                // exact edit to downstream linked sources and generators.
                if (content is not null)
                    await File.WriteAllTextAsync(source, content, cancellation);
                var current = File.ReadAllBytes(Reference);
                if (BaselineReference.AsSpan().SequenceEqual(current))
                    return (new RunResult(Outcome.Passed), null, false);
                if (checkDownstream && Downstream is not null)
                {
                    if (server.LocalHost && MatchesVerifiedReference(current) && Downstream.CanReuseFor(Sources))
                        return (new RunResult(Outcome.Passed), null, true);
                    if (await Downstream.VerifyAsync(server, current, timeout, cancellation))
                        return (new RunResult(Outcome.Passed), current, false);
                }
            }

            // A source error in the production compile prevents the test project from building.
            // Missing inputs, tool failures, and unfamiliar diagnostics need the full build.
            if (build.ExitCode == 1 && !emittedAssembly && !emittedReference &&
                ReportsSourceErrors(build.Diagnostics, source))
                return (new RunResult(Outcome.BuildFailed, build.Diagnostics), null, false);

            return (null, null, false);
        }

        private bool ReportsSourceErrors(string diagnostics, string source)
        {
            var errors = diagnostics.Split('\n').Where(line => line.StartsWith("error ", StringComparison.Ordinal)
                || line.Contains(": error ", StringComparison.Ordinal)).ToArray();
            if (errors.Length == 0)
                return false;

            var absolute = Regex.Escape(source);
            var relative = Regex.Escape(Path.GetRelativePath(Directory, source));
            return errors.All(line => Regex.IsMatch(line,
                $@"\A(?:{absolute}|{relative})\([0-9]+,[0-9]+\): error CS[0-9]+:"));
        }
    }

    public static CompilerReplay? TryCreate(string project, string testProject, string testAssembly, CompilerServer server, out string? rejection)
    {
        rejection = "Project settings are outside the supported compiler replay scope.";
        string[] overrides = ["CustomAfterMicrosoftCommonTargets", "CustomBeforeMicrosoftCommonTargets",
            "CustomBeforeMicrosoftCommonProps", "CustomAfterMicrosoftCommonProps",
            "CustomBeforeDirectoryBuildProps", "CustomAfterDirectoryBuildProps",
            "CustomBeforeDirectoryBuildTargets", "CustomAfterDirectoryBuildTargets",
            "DirectoryBuildPropsPath", "DirectoryBuildTargetsPath",
            "MSBuildUserExtensionsPath", "MSBuildProjectExtensionsPath", "CscToolPath", "CscToolExe"];
        var ambientOverride = overrides.FirstOrDefault(name => Environment.GetEnvironmentVariable(name) is not null)
            ?? server.FindSdkEnvironmentOverride();
        if (ambientOverride is not null)
        {
            rejection = $"MSBuild environment override {ambientOverride}.";
            return null;
        }
        if (new[] { project, testProject, testAssembly }.Any(path => path.IndexOfAny([';', '\'', '$', '%']) >= 0))
            return null;

        try
        {
            if (server.HasSdkCommonTargetsHook() || HasBuildOverrides(project) || HasBuildOverrides(testProject))
            {
                rejection = "The workspace or SDK defines custom build imports.";
                return null;
            }

            var production = XDocument.Load(project).Root;
            var tests = XDocument.Load(testProject).Root;
            if (!IsSimpleSdkProject(production) || !IsSimpleSdkProject(tests) ||
                production.Elements().Any(element => element.Name != "PropertyGroup"))
                return null;

            var framework = Framework(production);
            if (framework is null || framework != Framework(tests) ||
                !System.Text.RegularExpressions.Regex.IsMatch(framework, @"\Anet[0-9]+\.[0-9]+\z"))
                return null;

            var items = tests.Elements("ItemGroup").SelectMany(group => group.Elements()).ToArray();
            var references = items.Where(item => item.Name == "ProjectReference").ToArray();
            if (references.Length != 1 || references[0].HasElements || references[0].Attributes().Count() != 1 ||
                (string?)references[0].Attribute("Include") is not { } include ||
                !Path.GetFullPath(include.Replace('\\', Path.DirectorySeparatorChar),
                    Path.GetDirectoryName(testProject)!).Equals(project, StringComparison.Ordinal))
                return null;

            foreach (var item in items.Where(item => item != references[0]))
            {
                if (item.Name != "PackageReference" || item.HasElements ||
                    (string?)item.Attribute("Include") is not ("Microsoft.NET.Test.Sdk" or "xunit" or "xunit.runner.visualstudio") ||
                    (string?)item.Attribute("Version") is not { } version || !Version.TryParse(version, out _) ||
                    item.Attributes().Any(attribute => attribute.Name.LocalName is not ("Include" or "Version" or "PrivateAssets")))
                    return null;
            }

            if (Path.GetFileNameWithoutExtension(project).Equals(
                Path.GetFileNameWithoutExtension(testProject), StringComparison.OrdinalIgnoreCase))
                return null;

            var expectedTest = Path.Combine(Path.GetDirectoryName(testProject)!, "bin", "Debug", framework,
                Path.GetFileNameWithoutExtension(testProject) + ".dll");
            if (expectedTest != testAssembly)
                return null;
            rejection = null;
            return new CompilerReplay(project, framework, testAssembly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
        {
            return null;
        }
    }

    private static bool IsSimpleSdkProject([NotNullWhen(true)] XElement? project) =>
        project?.Name == "Project" && (string?)project.Attribute("Sdk") == "Microsoft.NET.Sdk" &&
        project.Attributes().Count() == 1 &&
        project.Elements().All(group => !group.HasAttributes && (group.Name == "ItemGroup" ||
            (group.Name == "PropertyGroup" && group.Elements().All(property =>
                !property.HasAttributes && !property.HasElements &&
                property.Name.LocalName is "TargetFramework" or "IsTestProject" or "IsPackable"))));

    private static string? Framework(XElement project)
    {
        var frameworks = project.Elements("PropertyGroup").Elements("TargetFramework").ToArray();
        return frameworks.Length == 1 ? frameworks[0].Value : null;
    }

    private static bool HasBuildOverrides(string project)
    {
        string[] overrides = ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props",
            "Directory.Build.rsp", "MSBuild.rsp", "global.json"];
        for (var directory = Path.GetDirectoryName(project); directory is not null; directory = Path.GetDirectoryName(directory))
        {
            if (overrides.Any(file => File.Exists(Path.Combine(directory, file))))
                return true;
        }

        return false;
    }

    public string? Rejection { get; private set; }

    internal sealed record Discovery(string Target, string Sdk, string Host, string Rid, string[] Sources);

    internal sealed record Evaluation(Discovery Discovery, string SdkPath, string Assets, string Test, string Production)
    {
        internal static Evaluation? Validate(Discovery discovery, string project, string testProject,
            string[] properties, string[] targets)
        {
            if (properties is not [var sdk, var assets, var test] || targets is not [var production] ||
                !properties.Concat(targets).All(Path.IsPathFullyQualified) ||
                !Directory.Exists(sdk) || !File.Exists(assets) || !File.Exists(test) || !File.Exists(production) ||
                Path.TrimEndingDirectorySeparator(sdk) != Path.Combine(Path.TrimEndingDirectorySeparator(discovery.Sdk), "Sdks") ||
                assets != Path.Combine(Path.GetDirectoryName(testProject)!, "obj", "project.assets.json") ||
                !Workspace.Contains(Path.Combine(Path.GetDirectoryName(testProject)!, "bin"), test) ||
                !Workspace.Contains(Path.Combine(Path.GetDirectoryName(project)!, "bin"), production) ||
                Path.GetFileName(production) != discovery.Target)
                return null;
            return new Evaluation(discovery, sdk, assets, test, production);
        }
    }

    internal async Task<Evaluation?> ReadBaselineEvaluationAsync(CompilerServer server, string workspace,
        CancellationToken cancellation)
    {
        if (FreshTestProject is null || !File.Exists(TestPropertiesPath) || !File.Exists(ProductionTargetPath) ||
            FreshBuildSnapshot.UnsupportedInputs(workspace, project, FreshTestProject) is not null ||
            await ReadDiscoveryAsync(server, cancellation) is not { } discovery)
            return null;
        return Evaluation.Validate(discovery, project, FreshTestProject, File.ReadAllLines(TestPropertiesPath),
            File.ReadAllLines(ProductionTargetPath));
    }

    public Task<Discovery?> TryDiscoverAsync(CompilerServer server, CancellationToken cancellation) =>
        HasBuildOverrides(project) ? Task.FromResult<Discovery?>(null) : ReadDiscoveryAsync(server, cancellation);

    private async Task<Discovery?> ReadDiscoveryAsync(CompilerServer server, CancellationToken cancellation)
    {
        try
        {
            if (!File.Exists(DiscoveryPath) || !await HasSupportedImportsAsync(server, cancellation) ||
                File.ReadAllText(project) != projectContents)
                return null;

            var entries = await File.ReadAllLinesAsync(DiscoveryPath, cancellation);
            if (entries.Length < 5 || !server.IsSdkDirectory(entries[1]) ||
                !Path.IsPathFullyQualified(entries[2]) || !File.Exists(entries[2]))
                return null;

            // Check the captured authored items against the intact private project
            // after baseline tests. Ambiguous default globs go through MSBuild.
            var directory = Path.GetDirectoryName(project)!;
            bool Authored(string path) => Workspace.Contains(directory, path) &&
                !Workspace.Contains(Path.Combine(directory, "obj"), path) &&
                !Workspace.Contains(Path.Combine(directory, "bin"), path) &&
                Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase);
            if (entries.Skip(4).Any(path => !Path.IsPathFullyQualified(path) || !Workspace.Contains(directory, path)))
                return null;
            var paths = entries.Skip(4).Where(Authored).Distinct().Order(StringComparer.Ordinal).ToArray();
            var actual = new List<string>();
            var pending = new Stack<DirectoryInfo>();
            pending.Push(new DirectoryInfo(directory));
            while (pending.TryPop(out var current))
            {
                foreach (var entry in current.EnumerateFileSystemInfos())
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (entry is DirectoryInfo && current.FullName == directory && entry.Name is "bin" or "obj")
                        continue;
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        return null;
                    if (entry is DirectoryInfo child)
                        pending.Push(child);
                    else if (Authored(entry.FullName))
                        actual.Add(entry.FullName);
                }
            }
            actual.Sort(StringComparer.Ordinal);
            if (paths.Length == 0 || !paths.SequenceEqual(actual, StringComparer.Ordinal))
                return null;

            return new Discovery(entries[0], entries[1], entries[2], entries[3], paths);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private async Task<bool> HasSupportedImportsAsync(CompilerServer server, CancellationToken cancellation)
    {
        if (!File.Exists(ImportsPath))
            return false;
        var imports = await File.ReadAllLinesAsync(ImportsPath, cancellation);
        return imports.Length == 3 && Path.GetFileName(imports[0]) == imports[0] &&
            imports.Skip(1).Select(path => path.Replace('\\', Path.DirectorySeparatorChar))
                .All(path => Path.IsPathFullyQualified(path) && !HasWildcardImports(path, imports[0], server.IsSdkDirectory(path)));
    }

    public async Task<bool?> TryBuildAsync(CompilerServer server, TimeSpan timeout, CancellationToken cancellation)
    {
        Rejection = "The SDK did not write a compiler plan.";
        if (!File.Exists(PlanPath) || !File.Exists(ImportsPath))
            return null;
        Rejection = "The SDK import paths are unsupported or contain custom imports.";
        if (!await HasSupportedImportsAsync(server, cancellation))
            return null;

        var directory = Path.GetDirectoryName(project)!;
        var stem = Path.GetFileNameWithoutExtension(project);
        var intermediate = Path.Combine(directory, "obj", "Debug", framework);
        var assembly = Path.Combine(intermediate, stem + ".dll");
        var reference = Path.Combine(intermediate, "refint", stem + ".dll");
        var symbols = Path.ChangeExtension(assembly, ".pdb");
        var testDirectory = Path.GetDirectoryName(testAssembly)!;
        var destination = Path.Combine(testDirectory, stem + ".dll");
        Rejection = "The captured compiler inputs or outputs are outside the supported layout.";
        var arguments = await File.ReadAllLinesAsync(PlanPath, cancellation);
        if (HasUnsupportedOutputs(arguments) ||
            arguments.Where(arg => arg.StartsWith("/analyzer:", StringComparison.OrdinalIgnoreCase))
                .Any(arg => !server.IsSdkAnalyzer(Path.GetFullPath(arg["/analyzer:".Length..].Trim('"'), directory))) ||
            !HasOutput(arguments, "/out:", directory, assembly) || !HasOutput(arguments, "/refout:", directory, reference) ||
            !File.Exists(reference) || !File.Exists(assembly) || !File.Exists(symbols) ||
            !File.Exists(testAssembly) || !File.Exists(destination))
            return null;

        var originalReference = await File.ReadAllBytesAsync(reference, cancellation);
        var target = Path.Combine(directory, "bin", "Debug", framework, stem + ".dll");
        Rejection = await ReplayProductionAsync(server, directory, arguments, assembly, reference,
            originalReference, target, destination, timeout, cancellation);
        return Rejection is null;
    }

    internal static async Task<string?> ReplayProductionAsync(CompilerServer server, string directory,
        string[] arguments, string assembly, string reference, byte[] originalReference,
        string target, string destination, TimeSpan timeout, CancellationToken cancellation,
        bool stagedClient = false)
    {
        var symbols = Path.ChangeExtension(assembly, ".pdb");
        File.Delete(assembly);
        File.Delete(reference);
        File.Delete(symbols);
        var compilation = stagedClient
            ? await server.ClassifyAsync(directory, timeout, cancellation, arguments,
                rejectFrameworkTypeConflicts: true, production: true)
            : await server.ReplayAsync(directory, timeout, cancellation, arguments);
        if (compilation.TimedOut || compilation.ExitCode != 0 ||
            !File.Exists(assembly) || !File.Exists(reference) || !File.Exists(symbols))
            return "Compiler replay failed to produce the expected outputs.";
        var newReference = await File.ReadAllBytesAsync(reference, cancellation);
        if (!originalReference.AsSpan().SequenceEqual(newReference))
            return "Compiler replay changed the production reference assembly.";

        foreach (var output in new[] { destination, target })
        {
            File.Copy(assembly, output, overwrite: true);
            File.Copy(symbols, Path.ChangeExtension(output, ".pdb"), overwrite: true);
        }
        return null;
    }

    private static bool HasWildcardImports(string root, string toolsVersion, bool sdkDirectory)
    {
        var version = Path.Combine(root, toolsVersion);
        string[] locations = [Path.Combine(version, "Microsoft.Common.targets"),
            Path.Combine(version, "Imports", "Microsoft.Common.props")];
        var standardSdkImports = Path.Combine(locations[0], "ImportAfter");
        return locations.SelectMany(location => new[] { Path.Combine(location, "ImportBefore"),
                Path.Combine(location, "ImportAfter") })
            .Where(Directory.Exists)
            .SelectMany(directory => Directory.EnumerateFiles(directory))
            .Any(file => !sdkDirectory || Path.GetDirectoryName(file) != standardSdkImports ||
                Path.GetFileName(file) is not ("Microsoft.TestPlatform.ImportAfter.targets" or "Microsoft.NET.Build.Extensions.targets"));
    }

    private static bool HasOutput(string[] arguments, string prefix, string directory, string expected)
    {
        var matches = arguments.Where(argument => argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 && Path.GetFullPath(matches[0][prefix.Length..].Trim('"'), directory) == expected;
    }

    public void Dispose() => capture.Delete(recursive: true);
}
