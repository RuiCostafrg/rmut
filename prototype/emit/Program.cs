using System.Diagnostics; using System.Runtime.Loader; using System.Text; using System.Text.Json;
using Microsoft.CodeAnalysis; using Microsoft.CodeAnalysis.CSharp; using Microsoft.CodeAnalysis.Diagnostics; using Microsoft.CodeAnalysis.Text;
// args: rsp projectDir root mutants.json outDir
var sw = Stopwatch.StartNew();
var dir = args[1]; var root = args[2]; var outDir = args[4]; Directory.CreateDirectory(outDir);
var cl = CSharpCommandLineParser.Default.Parse(CommandLineParser.SplitCommandLineIntoArguments(File.ReadAllText(args[0]), false), dir, null);
SourceText Text(string p) { using var s = File.OpenRead(p); return SourceText.From(s, cl.Encoding, cl.ChecksumAlgorithm, canBeEmbedded: false); }
var trees = cl.SourceFiles.Select(f => CSharpSyntaxTree.ParseText(Text(f.Path), cl.ParseOptions, f.Path)).ToArray();
var cfg = AnalyzerConfigSet.Create(cl.AnalyzerConfigPaths.Select(p => AnalyzerConfig.Parse(File.ReadAllText(p), p)).ToList());
var opt = cl.CompilationOptions.WithSyntaxTreeOptionsProvider(new Opts(cfg)).WithMetadataReferenceResolver(null).WithSourceReferenceResolver(new SourceFileResolver([], dir, cl.PathMap));
var refs = cl.MetadataReferences.Select(r => (MetadataReference)MetadataReference.CreateFromFile(r.Reference, r.Properties)).ToArray();
var loader = new Loader();
var arefs = cl.AnalyzerReferences.Select(a => new AnalyzerFileReference(Path.GetFullPath(a.FilePath, dir), loader)).ToArray();
var gens = arefs.SelectMany(a => a.GetGenerators(LanguageNames.CSharp)).ToArray();
var baseC = CSharpCompilation.Create(cl.CompilationName, trees, refs, opt);
Console.WriteLine($"load {sw.ElapsedMilliseconds} ms; generators {gens.Length}; analyzers {arefs.Length}");
GeneratorDriver driver = CSharpGeneratorDriver.Create(gens, parseOptions: cl.ParseOptions);
var emit = cl.EmitOptions.WithPdbFilePath(Path.Combine(cl.OutputDirectory, Path.ChangeExtension(cl.OutputFileName!, ".pdb")));
(bool ok, byte[] dll, Diagnostic[] errs, double ms, byte[] pdb, byte[] rf) Go(Compilation c) {
  var t = Stopwatch.StartNew(); var d = driver.RunGeneratorsAndUpdateCompilation(c, out var c2, out var gd); driver = d;
  using var pe = new MemoryStream(); using var pdb = new MemoryStream(); using var rf = new MemoryStream();
  using var w32 = c2.CreateDefaultWin32Resources(versionResource: true, noManifest: cl.NoWin32Manifest || !(c2.Options.OutputKind is OutputKind.ConsoleApplication or OutputKind.WindowsApplication), manifestContents: null, iconInIcoFormat: null);
  var r = c2.Emit(pe, pdb, options: emit, metadataPEStream: rf, win32Resources: w32, manifestResources: cl.ManifestResources);
  if (Environment.GetEnvironmentVariable("PDB") is { } q) File.WriteAllBytes(q, pdb.ToArray());
  return (r.Success, pe.ToArray(), r.Diagnostics.Concat(gd).Where(x => x.Severity == DiagnosticSeverity.Error).ToArray(), t.Elapsed.TotalMilliseconds, pdb.ToArray(), rf.ToArray());
}
var b = Go(baseC); Console.WriteLine($"baseline ok={b.ok} {b.ms:F0} ms identical={b.dll.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(cl.OutputDirectory, cl.OutputFileName!)))} size={b.dll.Length}");
File.WriteAllBytes(Path.Combine(outDir, "baseline.dll"), b.dll);
if (args.Length > 5) return;
var ids = trees.ToDictionary(t => t.FilePath); var times = new List<double>(); int agree = 0; var refChanged = new List<string>(); var keep = Environment.GetEnvironmentVariable("KEEP");
if (keep != null) Save("baseline", b.pdb, b.rf);
void Save(string id, byte[] pdb, byte[] rf) { Directory.CreateDirectory(keep!); File.WriteAllBytes(Path.Combine(keep!, id + ".pdb"), pdb); File.WriteAllBytes(Path.Combine(keep!, id + ".ref"), rf); }
 long all = Stopwatch.GetTimestamp();
foreach (var m in JsonSerializer.Deserialize<M[]>(File.ReadAllText(args[3]))!) {
  var p = Path.Combine(root, m.path); var old = ids[p];
  var t0 = Stopwatch.StartNew(); var bytes = Encoding.UTF8.GetBytes(m.src);
  var tree = CSharpSyntaxTree.ParseText(SourceText.From(bytes, bytes.Length, cl.Encoding, cl.ChecksumAlgorithm), cl.ParseOptions, p);
  var r = Go(baseC.ReplaceSyntaxTree(old, tree)); times.Add(t0.Elapsed.TotalMilliseconds);
  var expect = m.outcome != "buildFailed"; if (r.ok == expect) agree++; else Console.WriteLine($"DIFF {m.path}:{m.line} real={m.outcome} memory ok={r.ok} {string.Join(',', r.errs.Select(e => e.Id))}");
  if (r.ok && !r.rf.AsSpan().SequenceEqual(b.rf)) refChanged.Add($"{m.path}:{m.line} {m.id[..8]}");
  if (r.ok && keep != null) Save(m.id, r.pdb, r.rf);
  if (r.ok) { var to = Path.Combine(outDir, m.id + ".dll"); File.WriteAllBytes(to + ".tmp", r.dll); File.Move(to + ".tmp", to); }
}
Console.WriteLine($"reference assembly changed by {refChanged.Count}: {string.Join("; ", refChanged)}");
times.Sort(); Console.WriteLine($"mutants {times.Count} agree {agree} wall {Stopwatch.GetElapsedTime(all).TotalSeconds:F1} s median {times[times.Count/2]:F0} p90 {times[times.Count*9/10]:F0} max {times[^1]:F0} ms; peak rss {Process.GetCurrentProcess().PeakWorkingSet64>>20} MiB cpu {Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds:F1} s");
var sev = arefs.SelectMany(a => a.GetAnalyzers(LanguageNames.CSharp)).SelectMany(a => a.SupportedDiagnostics).GroupBy(d => d.Id).Select(g => g.First());
var globalO = cfg.GlobalConfigOptions.TreeOptions;
var e2 = sev.Where(d => d.IsEnabledByDefault && d.DefaultSeverity == DiagnosticSeverity.Error || globalO.TryGetValue(d.Id, out var s) && s == ReportDiagnostic.Error || opt.SpecificDiagnosticOptions.TryGetValue(d.Id, out var s2) && s2 == ReportDiagnostic.Error).Select(d => d.Id).ToArray();
Console.WriteLine($"analyzer rules {sev.Count()}, that can be errors (default/global/options): {string.Join(',', e2)}");
record M(string id, string path, int line, string outcome, string src);
class Opts(AnalyzerConfigSet cfg) : SyntaxTreeOptionsProvider {
  public override GeneratedKind IsGenerated(SyntaxTree t, CancellationToken c) => GeneratedKind.Unknown;
  public override bool TryGetDiagnosticValue(SyntaxTree t, string id, CancellationToken c, out ReportDiagnostic s) => cfg.GetOptionsForSourcePath(t.FilePath).TreeOptions.TryGetValue(id, out s);
  public override bool TryGetGlobalDiagnosticValue(string id, CancellationToken c, out ReportDiagnostic s) => cfg.GlobalConfigOptions.TreeOptions.TryGetValue(id, out s);
}
class Loader : IAnalyzerAssemblyLoader { readonly Dictionary<string,string> d = new();
  public Loader() => AssemblyLoadContext.Default.Resolving += (c, n) => d.TryGetValue(n.Name!, out var p) ? c.LoadFromAssemblyPath(p) : null;
  public void AddDependencyLocation(string p) => d[Path.GetFileNameWithoutExtension(p)] = p; public System.Reflection.Assembly LoadFromPath(string p) => AssemblyLoadContext.Default.LoadFromAssemblyPath(p); }
