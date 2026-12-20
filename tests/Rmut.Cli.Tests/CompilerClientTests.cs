using Rmut.Cli;
using Xunit;

namespace Rmut.Cli.Tests;

public sealed class CompilerClientTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("DOTNET_TieredPGO")]
    [InlineData("COMPlus_TieredPGO")]
    public void MemoryTrialHonorsRuntimeOverrides(string? existing)
    {
        var environment = new Dictionary<string, string?>();
        string? Read(string key) => environment.GetValueOrDefault(key);
        Assert.False(CompilerClient.DisableTieredPgo(Read));
        environment["RMUT_MEMORY_EDITS"] = "1";
        if (existing is not null) environment[existing] = "1";
        Assert.Equal(existing is null, CompilerClient.DisableTieredPgo(Read));
    }

    [Fact]
    public async Task AuditedClientReplacesEditedTreesAcrossSuccessAndRejection()
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory("rmut-emission-audit-");
        try
        {
            var timeout = TimeSpan.FromMinutes(2);
            var compiler = await AuditCompilerAsync(directory.FullName, timeout);
            if (compiler is null) return;
            using var client = new CompilerClient(compiler, "unused", localHost: true);
            using var deadline = new CancellationTokenSource(timeout);
            string[] arguments = ["/nologo", "/target:library", "/nostdlib", "/deterministic+",
                "/reference:" + typeof(object).Assembly.Location, "/out:Example.dll", "/refout:Api.dll", "Example.cs"];
            foreach (var member in new[] { "int Value => 1;", "int Value() {}", "long Value => 2;" })
            {
                File.WriteAllText(Path.Combine(directory.FullName, "Example.cs"), "public class Example { public " + member + " }");
                File.Delete(Path.Combine(directory.FullName, "Api.dll"));
                var result = await client.CompileAsync(directory.FullName, arguments, deadline.Token, audit: true);
                Assert.True(result.AuditSeconds > 0);
                Assert.Equal(member.Contains("{}") ? 1 : 0, result.ExitCode);
                if (result.ExitCode == 1) Assert.Contains("CS0161", result.Diagnostics);
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private static async Task<string?> AuditCompilerAsync(string directory, TimeSpan timeout)
    {
        var sdk = await DotnetProcess.RunAsync(directory, timeout, default, "--list-sdks");
        var install = sdk.Output.Split('\n').FirstOrDefault(line => line.StartsWith("10.0.404 [", StringComparison.Ordinal));
        return install is null ? null : Path.Combine(install.Trim()["10.0.404 [".Length..^1],
            "10.0.404", "Roslyn", "bincore", "csc.dll");
    }

    [Fact]
    public async Task IncrementalEmissionMatchesSdkErrorsAndFallsBackForChangedSettings()
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory("rmut-incremental-emit-");
        try
        {
            var timeout = TimeSpan.FromMinutes(2);
            var compiler = await AuditCompilerAsync(directory.FullName, timeout);
            if (compiler is null) return;
            var sdk = Directory.GetParent(compiler)!.Parent!.Parent!;
            var runtime = Path.Combine(sdk.Parent!.Parent!.FullName, "packs", "Microsoft.NETCore.App.Ref",
                "10.0.15", "ref", "net10.0", "System.Runtime.dll");
            var output = directory.CreateSubdirectory("obj").FullName;
            var api = Path.Combine(output, "Api.dll");
            var implementation = Path.Combine(output, "Example.dll");
            var source = Path.Combine(directory.FullName, "Example.cs");
            string[] arguments = ["/target:library", "/nostdlib+", "/deterministic+", "/debug:portable", "/fullpaths",
                "/reference:" + runtime, "/out:" + implementation, "/refout:" + api, "Example.cs"];
            using var client = new CompilerClient(compiler, "unused", localHost: true);
            using var deadline = new CancellationTokenSource(timeout);
            foreach (var member in new[] { "int Value => 1;", "int Value() {}", "int Value(out int n) {}", "long Value => 2;" })
            {
                File.WriteAllText(source, "public class Example { public " + member + " }");
                File.Delete(api);
                File.Delete(implementation);
                var result = await client.CompileAsync(directory.FullName, arguments, deadline.Token, emit: true);
                if (member.Contains("{}"))
                {
                    Assert.True(result.IncrementalEmission);
                    Assert.Equal(1, result.ExitCode);
                    Assert.Contains("CS0161", result.Diagnostics);
                    Assert.Equal(member.Contains("out int"), result.Diagnostics.Contains("CS0177"));
                    Assert.False(File.Exists(api));
                    Assert.False(File.Exists(implementation));
                    var sdkError = await client.CompileAsync(directory.FullName, arguments, deadline.Token);
                    Assert.Equal(1, sdkError.ExitCode);
                    Assert.Equal(sdkError.Diagnostics.Split('\n').Where(line => line.Contains(": error ")).Order(),
                        result.Diagnostics.Split('\n').Order());
                    continue;
                }
                Assert.True(result.IncrementalEmission);
                Assert.Equal(0, result.ExitCode);
                Assert.True(File.Exists(implementation));
                var reference = File.ReadAllBytes(api);
                File.Delete(api);
                var control = await client.CompileAsync(directory.FullName, arguments, deadline.Token);
                Assert.Equal(0, control.ExitCode);
                Assert.Equal(reference, File.ReadAllBytes(api));
            }
            // Switch files after a rejection. The second edit depends on the
            // original Example.Value and must never see the previous edit.
            var other = Path.Combine(directory.FullName, "Other.cs");
            File.WriteAllText(other, "class Other {}");
            string[] inputs = ["/noconfig", .. arguments, "Other.cs"];
            var originalApi = File.ReadAllBytes(api);
            var originalSource = File.ReadAllText(source);
            var bad = await client.CompileAsync(directory.FullName, inputs, deadline.Token, emit: true,
                edit: new CompilerClient.Edit(source, "public class Example { public int Get() {} }"));
            Assert.True(bad.IncrementalEmission);
            Assert.Equal(1, bad.ExitCode);
            Assert.Contains("CS0161", bad.Diagnostics);
            Assert.Null(bad.InMemoryReference);
            var good = await client.CompileAsync(directory.FullName, inputs, deadline.Token, emit: true,
                edit: new CompilerClient.Edit(other, "public class Other { public long Read() => new Example().Value; }"));
            Assert.Equal(1, client.RepeatedPlans);
            Assert.True(good.IncrementalEmission);
            Assert.True(good.Counters is { AllocatedBytes: > 0, JitMs: >= 0, PauseMs: >= 0, AvailableBytes: > 0 });
            Assert.True(good.Timing is { EmitMs: > 0, AnalyzerMs: >= 0, InputMs: >= 0, GeneratorMs: >= 0 });
            Assert.Equal(0, good.ExitCode);
            Assert.NotEmpty(good.InMemoryReference!);
            Assert.NotEqual(originalApi, good.InMemoryReference);
            Assert.Equal(originalApi, File.ReadAllBytes(api));
            Assert.Equal(originalSource, File.ReadAllText(source));
            Assert.Equal("class Other {}", File.ReadAllText(other));
            // Other plans share SDK references but must bind their own source and options.
            var strict = await client.CompileAsync(directory.FullName, [.. inputs, "/warnaserror+:0436"],
                deadline.Token, emit: true, edit: new CompilerClient.Edit(other,
                    "namespace System { public class Object {} } class Other { System.Object value; }"));
            Assert.True(strict.IncrementalEmission);
            Assert.Contains("CS0436", strict.Diagnostics);
            var relaxed = await client.CompileAsync(directory.FullName, inputs, deadline.Token, emit: true,
                edit: new CompilerClient.Edit(other,
                    "namespace System { public class Object {} } class Other { System.Object value; }"));
            Assert.Equal(1, client.RepeatedPlans);
            Assert.True(relaxed.IncrementalEmission);
            Assert.Equal(0, relaxed.ExitCode);
            var unknown = await client.CompileAsync(directory.FullName, inputs, deadline.Token, emit: true,
                edit: new CompilerClient.Edit(Path.Combine(directory.FullName, "Unknown.cs"), "broken"));
            Assert.Equal(-1, unknown.ExitCode);
            Assert.False(unknown.IncrementalEmission);
            Assert.Equal(originalApi, File.ReadAllBytes(api));
            File.Delete(implementation);
            File.Delete(api);
            var materialized = await client.CompileAsync(directory.FullName, inputs, deadline.Token, emit: true,
                edit: new CompilerClient.Edit(other, "public class Other { public long Read() => new Example().Value; }",
                    WriteOutputs: true));
            Assert.True(materialized.IncrementalEmission);
            Assert.Equal(0, materialized.ExitCode);
            Assert.Null(materialized.InMemoryReference);
            Assert.NotEmpty(File.ReadAllBytes(implementation));
            Assert.Equal(good.InMemoryReference, File.ReadAllBytes(api));
            var changedBody = new CompilerClient.Edit(other, "public class Other { public long Read() => 23; }");
            var first = await client.CompileAsync(directory.FullName, inputs, deadline.Token, emit: true, edit: changedBody);
            Assert.Equal(good.InMemoryReference, first.InMemoryReference);
            Assert.Equal(0, client.RepeatedReferences);
            first.InMemoryReference![0] ^= 1;
            var repeated = await client.CompileAsync(directory.FullName, inputs, deadline.Token, emit: true,
                edit: changedBody with { Content = changedBody.Content.Replace("23", "42") });
            Assert.Equal(good.InMemoryReference, repeated.InMemoryReference);
            Assert.Equal(1, client.RepeatedReferences);
            Assert.Equal(good.InMemoryReference!.LongLength, client.ReferenceBytesSaved);
            var different = await client.CompileAsync(directory.FullName, inputs, deadline.Token, emit: true,
                edit: changedBody with { Content = changedBody.Content.Replace("long", "int") });
            Assert.NotEqual(good.InMemoryReference, different.InMemoryReference);
            Assert.Equal(1, client.RepeatedReferences);
            Assert.Equal("class Other {}", File.ReadAllText(other));
            var changed = await client.CompileAsync(directory.FullName, [.. arguments, "/warnaserror+"], deadline.Token, emit: true);
            Assert.False(changed.IncrementalEmission);
            Assert.Equal(0, changed.ExitCode);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PackAnalyzerSelectionPreservesGeneratorErrorsAndPromotedSuggestions(bool promote)
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory("rmut-regex-");
        try
        {
            var timeout = TimeSpan.FromMinutes(2);
            var compiler = await AuditCompilerAsync(directory.FullName, timeout);
            if (compiler is null) return;
            var sdk = Directory.GetParent(compiler)!.Parent!.Parent!;
            var pack = Path.Combine(sdk.Parent!.Parent!.FullName, "packs", "Microsoft.NETCore.App.Ref", "10.0.15");
            var source = Path.Combine(directory.FullName, "Example.cs");
            var config = Path.Combine(directory.FullName, ".editorconfig");
            File.WriteAllText(config, "root = true\n[*.cs]\n" +
                (promote ? "dotnet_diagnostic.SYSLIB1045.severity = error\n" : ""));
            directory.CreateSubdirectory("obj");
            string[] arguments = ["/noconfig", "/target:library", "/nostdlib+", "/deterministic+", "/debug:portable",
                "/out:obj/Example.dll", "/refout:obj/Api.dll", "Example.cs", "/analyzerconfig:" + config,
                "/analyzer:" + Path.Combine(pack, "analyzers", "dotnet", "cs", "System.Text.RegularExpressions.Generator.dll"),
                .. Directory.GetFiles(Path.Combine(pack, "ref", "net10.0"), "*.dll").Select(path => "/reference:" + path)];
            var code = "using System.Text.RegularExpressions; " + (promote
                ? """public class C { public Regex Get() => new Regex("abc"); }"""
                : """public partial class C { [GeneratedRegex("[")] private static partial Regex Get(); }""");
            File.WriteAllText(source, code);
            using var client = new CompilerClient(compiler, "unused", localHost: true);
            using var deadline = new CancellationTokenSource(timeout);
            var control = await client.CompileAsync(directory.FullName, arguments, deadline.Token);
            Assert.Contains(promote ? "SYSLIB1045" : "SYSLIB1042", control.Diagnostics);
            Assert.Equal(1, control.ExitCode);
            var result = await client.CompileAsync(directory.FullName, arguments, deadline.Token,
                emit: true, edit: new CompilerClient.Edit(source, code));
            Assert.Equal(-1, result.ExitCode);
            Assert.Null(result.InMemoryReference);
            var good = await client.CompileAsync(directory.FullName, arguments, deadline.Token,
                emit: true, edit: new CompilerClient.Edit(source, "public class C {}"));
            Assert.True(good.IncrementalEmission);
            Assert.NotEmpty(good.InMemoryReference!);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task EmptyBodyRejectionMatchesFullDiagnosticsAndNeverPredictsSuccess()
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory("rmut-empty-body-");
        try
        {
            var timeout = TimeSpan.FromMinutes(2);
            var compiler = await AuditCompilerAsync(directory.FullName, timeout);
            if (compiler is null) return;
            var sdk = Directory.GetParent(compiler)!.Parent!.Parent!;
            var runtime = Path.Combine(sdk.Parent!.Parent!.FullName, "packs", "Microsoft.NETCore.App.Ref",
                "10.0.15", "ref", "net10.0", "System.Runtime.dll");
            var source = Path.Combine(directory.FullName, "Example.cs");
            const string clean = "class C { int Get() { return 1; } int Try(out int n) { n = 1; return n; } void Set() { Get(); } }";
            File.WriteAllText(source, clean);
            directory.CreateSubdirectory("obj");
            string[] arguments = ["/target:library", "/nostdlib+", "/deterministic+", "/debug:portable",
                "/reference:" + runtime, "/out:obj/Example.dll", "/refout:obj/Api.dll", "Example.cs"];
            using var client = new CompilerClient(compiler, "unused", localHost: true);
            using var deadline = new CancellationTokenSource(timeout);
            Task<ProcessResult> Check(string content, bool early, bool strict = false) =>
                client.CompileAsync(directory.FullName, strict ? [.. arguments, "/warnaserror+:0436"] : arguments,
                    deadline.Token, emit: true, edit: new CompilerClient.Edit(source, content, CheckEmptyBody: early));
            foreach (var body in new[] { "{ return 1; }", "{ n = 1; return n; }" })
            {
                var edit = clean.Replace(body, "{}");
                var full = await Check(edit, false);
                var early = await Check(edit, true);
                Assert.Equal(1, early.ExitCode);
                Assert.True(early.Timing?.BodyRejectionMs > 0);
                Assert.Null(early.InMemoryReference);
                Assert.Contains("CS0161", early.Diagnostics);
                Assert.Equal(body.Contains("n ="), early.Diagnostics.Contains("CS0177"));
                Assert.Equal(full.Diagnostics.Split('\n').Order(), early.Diagnostics.Split('\n').Order());
                Assert.Null((await Check(edit, true, strict: true)).Timing?.BodyRejectionMs);
            }
            var valid = await Check(clean.Replace("{ Get(); }", "{}"), true);
            Assert.Equal(0, valid.ExitCode);
            Assert.NotEmpty(valid.InMemoryReference!);
            Assert.Null(valid.Timing?.BodyRejectionMs);
            var other = await Check(clean.Replace("return 1;", "return missing;"), true);
            Assert.Contains("CS0103", other.Diagnostics);
            Assert.Null(other.Timing?.BodyRejectionMs);
            Assert.Equal(clean, File.ReadAllText(source));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task AttachedAnalyzersRejectPreviewUseAndDoNotLeakBetweenMemoryEdits()
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory("rmut-attached-");
        try
        {
            var timeout = TimeSpan.FromMinutes(2);
            var compiler = await AuditCompilerAsync(directory.FullName, timeout);
            if (compiler is null) return;
            var sdk = Directory.GetParent(compiler)!.Parent!.Parent!;
            var analyzers = Path.Combine(sdk.FullName, "Sdks", "Microsoft.NET.Sdk", "analyzers");
            var references = Path.Combine(sdk.Parent!.Parent!.FullName, "packs", "Microsoft.NETCore.App.Ref",
                "10.0.15", "ref", "net10.0");
            var source = Path.Combine(directory.FullName, "Example.cs");
            const string clean = "public class C { public int Get() => 3; }";
            File.WriteAllText(source, clean);
            var config = Path.Combine(directory.FullName, ".editorconfig");
            File.WriteAllText(config, "root = true\n[Example.cs]\ngenerated_code = false\n");
            directory.CreateSubdirectory("obj");
            string[] arguments = ["/noconfig", "/target:library", "/nostdlib+", "/deterministic+", "/debug:portable",
                "/out:obj/Example.dll", "/refout:obj/Api.dll", "Example.cs", "/analyzerconfig:" + config,
                "/analyzer:" + Path.Combine(analyzers, "Microsoft.CodeAnalysis.CSharp.NetAnalyzers.dll"),
                "/analyzer:" + Path.Combine(analyzers, "Microsoft.CodeAnalysis.NetAnalyzers.dll"),
                .. Directory.GetFiles(references, "*.dll").Select(path => "/reference:" + path)];
            using var client = new CompilerClient(compiler, "unused", localHost: true);
            using var deadline = new CancellationTokenSource(timeout);
            Task<ProcessResult> Compile(string edit) => client.CompileAsync(directory.FullName, arguments,
                deadline.Token, emit: true, edit: new CompilerClient.Edit(source, edit));

            var original = await Compile(clean);
            Assert.True(original.Timing?.Attached);
            Assert.NotEmpty(original.InMemoryReference!);
            var preview = await Compile("[System.Runtime.Versioning.RequiresPreviewFeatures] class Preview {} " +
                "class Consumer { Preview x = new Preview(); }");
            // Analyzer failures require a disk retry. Never accept the emitted bytes.
            Assert.Equal(-1, preview.ExitCode);
            Assert.Null(preview.InMemoryReference);
            var missing = await Compile("public class C { public int Get() {} }");
            Assert.True(missing.Timing?.Attached);
            Assert.Contains("CS0161", missing.Diagnostics);
            var restored = await Compile(clean);
            Assert.True(restored.Timing?.Attached);
            Assert.Equal(original.InMemoryReference, restored.InMemoryReference);
            Assert.Equal(clean, File.ReadAllText(source));
            File.AppendAllText(config, "dotnet_diagnostic.CA1822.severity = error\n");
            var changedRules = await Compile(clean);
            Assert.Equal(-1, changedRules.ExitCode);
            Assert.Null(changedRules.InMemoryReference);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Theory]
    [InlineData("config", "CA1822")]
    [InlineData("command", "CA1822")]
    [InlineData("default", "CA2252")]
    public async Task AuditRetainsAnalyzerErrors(string mode, string expected)
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory("rmut-analyzer-audit-");
        try
        {
            var timeout = TimeSpan.FromMinutes(2);
            var compiler = await AuditCompilerAsync(directory.FullName, timeout);
            if (compiler is null) return;
            var sdk = Directory.GetParent(compiler)!.Parent!.Parent!;
            var analyzers = Path.Combine(sdk.FullName, "Sdks", "Microsoft.NET.Sdk", "analyzers");
            var references = Path.Combine(sdk.Parent!.Parent!.FullName, "packs", "Microsoft.NETCore.App.Ref",
                "10.0.15", "ref", "net10.0");
            var config = Path.Combine(directory.FullName, ".editorconfig");
            File.WriteAllText(config, "root = true\n[*.cs]\n" +
                (mode == "config" ? "dotnet_diagnostic.CA1822.severity = error\n" : ""));
            File.WriteAllText(Path.Combine(directory.FullName, "Example.cs"), mode == "default"
                ? "[System.Runtime.Versioning.RequiresPreviewFeatures] class Preview {} class Consumer { Preview x = new Preview(); }"
                : "public class C { public int Get() => 3; }");
            string[] arguments = ["/nologo", "/target:library", "/nostdlib", "/deterministic+",
                "/out:Example.dll", "/refout:Api.dll", "Example.cs", "/analyzerconfig:" + config,
                "/analyzer:" + Path.Combine(analyzers, "Microsoft.CodeAnalysis.CSharp.NetAnalyzers.dll"),
                "/analyzer:" + Path.Combine(analyzers, "Microsoft.CodeAnalysis.NetAnalyzers.dll"),
                .. Directory.GetFiles(references, "*.dll").Select(path => "/reference:" + path),
                .. mode == "command" ? new[] { "/warnaserror+:CA1822" } : Array.Empty<string>()];
            using var client = new CompilerClient(compiler, "unused", localHost: true);
            using var deadline = new CancellationTokenSource(timeout);
            var result = await client.CompileAsync(directory.FullName, arguments, deadline.Token, audit: true);
            Assert.True(result.AuditSeconds > 0);
            Assert.Equal(1, result.ExitCode);
            Assert.Contains("error " + expected, result.Diagnostics);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Theory]
    [InlineData(null, null, null, false)]
    [InlineData("0", null, null, false)]
    [InlineData("1", null, null, true)]
    [InlineData("1", "0", null, false)]
    [InlineData("1", null, "5", false)]
    public void CompactBuildRequiresOptInAndRespectsRuntimeOverrides(string? enabled, string? dotnet,
        string? legacy, bool expected)
    {
        Assert.Equal(expected, EvaluationSession.ConserveBuildMemory(key => key switch
        {
            "RMUT_COMPACT_INCREMENTAL_BUILD" => enabled,
            "DOTNET_GCConserveMemory" => dotnet,
            "COMPlus_GCConserveMemory" => legacy,
            _ => throw new ArgumentException(key)
        }));
    }

    [Fact]
    public void PrivateHeapLimitsRequireBothExperimentsAndRespectEveryHeapOverride()
    {
        var settings = new Dictionary<string, string>();
        int? Limit(string? phase) => EvaluationSession.PrivateHeapMiB(phase, key => settings.GetValueOrDefault(key));
        settings["RMUT_MEMORY_EDITS"] = "1";
        Assert.Null(Limit("baseline"));
        settings["RMUT_COMPACT_INCREMENTAL_BUILD"] = "1";
        Assert.Equal(128, Limit("baseline"));
        Assert.Equal(64, Limit("switched"));
        Assert.Equal(96, Limit("classification"));
        Assert.Null(Limit(null));
        foreach (var prefix in new[] { "DOTNET_", "COMPlus_" })
            foreach (var heap in new[] { "", "SOH", "LOH", "POH" })
                foreach (var unit in new[] { "", "Percent" })
                {
                    var key = prefix + "GCHeapHardLimit" + heap + unit;
                    settings[key] = "1";
                    Assert.Null(Limit("baseline"));
                    Assert.Null(Limit("switched"));
                    Assert.Null(Limit("classification"));
                    settings.Remove(key);
                }
        settings.Remove("RMUT_MEMORY_EDITS");
        Assert.Null(Limit("switched"));
    }

    [Fact]
    public void ProbeHandoffRequiresTheSameSdkAndOriginalInputs()
    {
        var root = Directory.CreateTempSubdirectory("rmut-handoff-");
        try
        {
            CompilerServer Server(string version) => new(Path.Combine(root.FullName, version, "Roslyn", "bincore", "VBCSCompiler.dll"));
            var project = Path.Combine(root.FullName, "Subject.csproj");
            File.WriteAllText(project, "<Project />");
            var before = FreshBuildSnapshot.Fingerprint(root.FullName, default);
            var baseline = Server("10.0.404");
            Assert.True(baseline.CanReuseForProbes(Server("10.0.404"), before, root.FullName, default));
            Assert.False(baseline.CanReuseForProbes(Server("10.0.403"), before, root.FullName, default));
            File.WriteAllText(project, "<Project Sdk='Microsoft.NET.Sdk' />");
            Assert.False(baseline.CanReuseForProbes(Server("10.0.404"), before, root.FullName, default));
            Assert.Throws<OperationCanceledException>(() =>
                baseline.CanReuseForProbes(Server("10.0.404"), before, root.FullName, new CancellationToken(true)));
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public async Task SharedReplayCanRestartAfterEarlyShutdown()
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory("rmut-restart-");
        try
        {
            var timeout = TimeSpan.FromMinutes(2);
            await using var server = await CompilerServer.TryCreateAsync(directory.FullName, timeout, default);
            Assert.NotNull(server);
            string[] arguments = ["/nologo", "/target:library", "/out:Example.dll", "/nostdlib",
                "/reference:" + typeof(object).Assembly.Location, "Example.cs"];
            foreach (var member in new[] { "public int Read() => 1;", "public int Read() {}" })
            {
                File.WriteAllText(Path.Combine(directory.FullName, "Example.cs"), $"public class Example {{ {member} }}");
                var built = await server.ReplayAsync(directory.FullName, timeout, default, arguments);
                Assert.Equal(member.EndsWith(';') ? 0 : 1, built.ExitCode);
                if (built.ExitCode != 0) Assert.Contains("CS0161", built.Diagnostics);
                await server.ShutdownAsync();
                Assert.False(server.LocalHost);
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task MissingCompilerReportsChildErrorBeforeFallback()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var directory = Directory.CreateTempSubdirectory("rmut-missing-compiler-");
        try
        {
            // The test SDK directory deliberately contains no csc.dll.
            var server = new CompilerServer(Path.Combine(directory.FullName, "VBCSCompiler.dll"));
            var result = await server.ClassifyAsync(directory.FullName, TimeSpan.FromMinutes(1),
                CancellationToken.None, [], rejectFrameworkTypeConflicts: false);
            Assert.Equal(-1, result.ExitCode);
            Assert.Contains("csc.dll", server.ClientFailure);
            Assert.Equal(server.ClientFailure, result.Error);
            Assert.Equal(0, server.ClientResponses);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RechecksReplacedReferencesWithIdenticalTimestamps(bool localHost)
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory("rmut-replaced-reference-");
        try
        {
            var timeout = TimeSpan.FromMinutes(2);
            await using var server = await CompilerServer.TryCreateAsync(directory.FullName, timeout, default);
            Assert.NotNull(server);
            if (localHost && !await server.TryUseLocalHostAsync()) return;

            var input = Path.Combine(directory.FullName, "Library.cs");
            var reference = Path.Combine(directory.FullName, "Library.dll");
            File.WriteAllText(Path.Combine(directory.FullName, "Consumer.cs"),
                "class Consumer { int Read() => Library.Value; }");
            string[] common = ["/nologo", "/target:library", "/nostdlib", "/reference:" + typeof(object).Assembly.Location];
            foreach (var member in new[] { "Value", "Other", "Value" })
            {
                File.Delete(reference);
                File.WriteAllText(input, $"public class Library {{ public static int {member} => 1; }}");
                var built = await server.ClassifyAsync(directory.FullName, timeout, default,
                    [.. common, "/out:Library.dll", "Library.cs"], false);
                Assert.Equal(0, built.ExitCode);
                // Simulate three writes in a single filesystem clock tick. Each
                // request starts from the same older baseline in the snapshot.
                File.SetLastWriteTimeUtc(reference, DateTime.UnixEpoch.AddDays(20000));
                Assert.True(server.PrepareReplacedReference(reference, DateTime.UnixEpoch.AddDays(19999)));
                var check = await server.ClassifyAsync(directory.FullName, timeout, default,
                    [.. common, "/out:Consumer.dll", "/reference:" + reference, "Consumer.cs"], false);
                Assert.Equal(member == "Value" ? 0 : 1, check.ExitCode);
                if (member == "Other") Assert.Contains("CS0117", check.Diagnostics);
            }
            Assert.Equal(6, server.ClientResponses);
            Assert.Null(server.ClientFailure);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReopensReplacedWorkspaceAndKeepsDiagnosticsSeparate(bool localHost)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var directory = Directory.CreateTempSubdirectory("rmut-client-test-").FullName;
        try
        {
            var timeout = TimeSpan.FromMinutes(2);
            await using var server = await CompilerServer.TryCreateAsync(directory, timeout, CancellationToken.None);
            Assert.NotNull(server);
            if (localHost && !await server.TryUseLocalHostAsync())
            {
                Assert.False(server.LocalHost);
                Assert.False(server.IsSdkDirectory(Path.Combine(
                    Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? "/usr/share/dotnet", "sdk", "10.0.404")));
                return;
            }
            Assert.Equal(localHost, server.LocalHost);
            string[] arguments = ["/nologo", "/target:library", "/out:Example.dll", "/nostdlib",
                "/reference:" + typeof(object).Assembly.Location, "Example.cs"];
            foreach (var body in new[] { "return 1;", "", "return 2;" })
            {
                Directory.Delete(directory, recursive: true);
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, "Example.cs"), $"public class Example {{ public int Value() {{ {body} }} }}");
                var result = await server.ClassifyAsync(directory, timeout, CancellationToken.None, arguments,
                    rejectFrameworkTypeConflicts: body.Length == 0);
                Assert.Equal(body.Length == 0 ? 1 : 0, result.ExitCode);
                Assert.Equal(body.Length != 0, File.Exists(Path.Combine(directory, "Example.dll")));
                if (body.Length == 0)
                    Assert.Contains("CS0161", result.Diagnostics);
                else
                    Assert.DoesNotContain("CS0161", result.Diagnostics);
            }
            Assert.Null(server.ClientFailure);
            if (!localHost)
            {
                await server.ReleaseClientAsync();
                File.Delete(Path.Combine(directory, "Example.dll"));
                var restarted = await server.ClassifyAsync(directory, timeout, default, arguments, false);
                Assert.Equal(0, restarted.ExitCode);
                Assert.True(File.Exists(Path.Combine(directory, "Example.dll")));
            }
            var failure = await server.ClassifyAsync(Path.Combine(directory, "missing-workspace"), timeout,
                CancellationToken.None, arguments, rejectFrameworkTypeConflicts: false);
            Assert.Equal(-1, failure.ExitCode);
            Assert.Contains("DirectoryNotFoundException", failure.Error);
            Assert.Equal(localHost ? 3 : 4, server.ClientResponses);
            Assert.Equal(localHost ? 1 : 2, server.ClientStarts);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
