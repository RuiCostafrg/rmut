using System.Diagnostics; using System.Text.Json;
using Microsoft.CodeAnalysis; using Microsoft.CodeAnalysis.CSharp; using Microsoft.CodeAnalysis.CSharp.Syntax; using Microsoft.CodeAnalysis.Text;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;
// args: rsp projectDir root mutants.json outDir
var sw = Stopwatch.StartNew();
var dir = args[1]; var root = args[2]; var outDir = args[4]; Directory.CreateDirectory(outDir);
var cl = CSharpCommandLineParser.Default.Parse(CommandLineParser.SplitCommandLineIntoArguments(File.ReadAllText(args[0]), false), dir, null);
SyntaxTree Read(string p) { using var s = File.OpenRead(p); return CSharpSyntaxTree.ParseText(SourceText.From(s, cl.Encoding, cl.ChecksumAlgorithm), cl.ParseOptions, p); }
var trees = cl.SourceFiles.Select(f => Read(f.Path)).ToArray();
var refs = cl.MetadataReferences.Select(r => (MetadataReference)MetadataReference.CreateFromFile(r.Reference, r.Properties)).ToArray();
var baseC = CSharpCompilation.Create(cl.CompilationName, trees, refs, cl.CompilationOptions.WithMetadataReferenceResolver(null));
{ using var ms = new MemoryStream(); var r = baseC.Emit(ms); Console.WriteLine($"original ok={r.Success} {sw.ElapsedMilliseconds} ms since start"); }
var mutants = JsonSerializer.Deserialize<M[]>(File.ReadAllText(args[3]))!;
var plan = sw.ElapsedMilliseconds;

// Number of the mutant -> the member it changes and its changed form.
var kinds = new Dictionary<string, List<int>>(); var covered = new Dictionary<int, (string Path, int Member, MemberDeclarationSyntax Changed, int Accessor)>(); var no = new List<string>();
static List<MemberDeclarationSyntax> Members(SyntaxNode n) => n.DescendantNodes().OfType<MemberDeclarationSyntax>().Where(m => m is BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax or BaseFieldDeclarationSyntax or EnumMemberDeclarationSyntax).ToList();
var originals = trees.ToDictionary(t => t.FilePath, t => Members(t.GetRoot()));
for (var k = 1; k <= mutants.Length; k++) {
  var m = mutants[k - 1]; var path = Path.Combine(root, m.path);
  var changed = Members(CSharpSyntaxTree.ParseText(m.src, cl.ParseOptions, path).GetRoot()); var old = originals[path];
  void Kind(string s) { if (!kinds.TryGetValue(s, out var l)) kinds[s] = l = []; l.Add(k); }
  void No(string why) { Kind("NOT COVERED: " + why); no.Add($"{m.path}:{m.line} {m.outcome} {why}: {m.original.ReplaceLineEndings(" ")[..Math.Min(60, m.original.ReplaceLineEndings(" ").Length)]}"); }
  if (changed.Count != old.Count) { No("member list changes"); continue; }
  var at = Enumerable.Range(0, old.Count).Where(i => old[i].ToFullString() != changed[i].ToFullString()).ToArray();
  if (at.Length != 1) { No($"{at.Length} members change"); continue; }
  var (o, c) = (old[at[0]], changed[at[0]]); var accessor = -1;
  static string Shell(BaseMethodDeclarationSyntax b) => b.WithBody(null).WithExpressionBody(null).ToString();
  switch (o, c) {
    case (ConstructorDeclarationSyntax a, ConstructorDeclarationSyntax b):
      if (Shell(a) != Shell(b)) { No("constructor initializer"); continue; }
      Kind(a.Modifiers.Any(SyntaxKind.StaticKeyword) ? "static constructor" : "constructor"); break;
    case (BaseMethodDeclarationSyntax a, BaseMethodDeclarationSyntax b):
      if (Shell(a) != Shell(b)) { No("outside the body"); continue; }
      var text = a is MethodDeclarationSyntax ? "method" : "operator";
      if (a.Modifiers.Any(SyntaxKind.AsyncKeyword)) text += ", async"; if (Yields(a)) text += ", iterator";
      if (a.ParameterList.Parameters.Any(p => p.Modifiers.Any(x => x.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword or SyntaxKind.InKeyword))) text += ", ref/out/in";
      if (a is MethodDeclarationSyntax { TypeParameterList: not null }) text += ", generic";
      if (a.DescendantNodes().Any(n => n is LocalFunctionStatementSyntax)) text += ", local function"; if (a.DescendantNodes().Any(n => n is AnonymousFunctionExpressionSyntax)) text += ", lambda";
      Kind(text); break;
    case (BasePropertyDeclarationSyntax a, BasePropertyDeclarationSyntax b):
      if (a is PropertyDeclarationSyntax { Initializer: { } i1 } && b is PropertyDeclarationSyntax { Initializer: { } i2 } && i1.ToString() != i2.ToString()) { No("property initializer"); continue; }
      if (a is PropertyDeclarationSyntax { ExpressionBody: not null }) { Kind("property, => body"); break; }
      if (a.AccessorList is null) { No("indexer"); continue; }
      accessor = Enumerable.Range(0, a.AccessorList.Accessors.Count).First(i => a.AccessorList.Accessors[i].ToString() != b.AccessorList!.Accessors[i].ToString());
      Kind("accessor " + a.AccessorList.Accessors[accessor].Keyword); break;
    default: No(o is BaseFieldDeclarationSyntax ? "field initializer" : o.Kind().ToString()); continue;
  }
  covered[k] = (path, at[0], c, accessor);
}
foreach (var (s, l) in kinds.OrderByDescending(x => x.Value.Count)) Console.WriteLine($"{l.Count,4} {s}  [{string.Join(", ", l.GroupBy(k => mutants[k - 1].outcome).Select(g => g.Key + " " + g.Count()))}]");
foreach (var s in no) Console.WriteLine("  no " + s);
static bool Yields(SyntaxNode n) => n.DescendantNodes(x => x is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)).Any(x => x is YieldStatementSyntax);
Console.WriteLine($"plan {sw.ElapsedMilliseconds - plan} ms");

const string Mark = "mutant";
StatementSyntax S(string s) => ParseStatement(s, options: cl.ParseOptions);
BlockSyntax Body(BlockSyntax? block, ArrowExpressionClauseSyntax? arrow, bool isVoid) => block ?? Block(arrow!.Expression is ThrowExpressionSyntax t
  ? ThrowStatement(t.Expression) : isVoid ? ExpressionStatement(arrow.Expression) : ReturnStatement(arrow.Expression.WithLeadingTrivia(Space)));
SyntaxTokenList Keep(SyntaxTokenList l, bool async) => TokenList(l.Where(x => x.Kind() is SyntaxKind.StaticKeyword or SyntaxKind.UnsafeKeyword or SyntaxKind.ReadOnlyKeyword || async && x.IsKind(SyntaxKind.AsyncKeyword)).Select(x => x.WithTrailingTrivia(Space)).Prepend(Token(SyntaxKind.PrivateKeyword).WithTrailingTrivia(Space)));
ParameterListSyntax Plain(ParameterListSyntax l) => l.WithParameters(SeparatedList(l.Parameters.Select(p => p.WithDefault(null).WithAttributeLists(default).WithModifiers(TokenList(p.Modifiers.Where(x => !x.IsKind(SyntaxKind.ThisKeyword)))))));
string Args(ParameterListSyntax l) => string.Join(", ", l.Parameters.Select(p => { var by = p.Modifiers.FirstOrDefault(x => x.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword or SyntaxKind.InKeyword); return (by == default ? "" : by.Text + " ") + p.Identifier.Text; }));

IEnumerable<MemberDeclarationSyntax> Expand(MemberDeclarationSyntax o, List<int> ks) {
  if (o is ConstructorDeclarationSyntax ctor) {
    StatementSyntax rest = Body(ctor.Body, ctor.ExpressionBody, true);
    foreach (var k in ks) { var c = (ConstructorDeclarationSyntax)covered[k].Changed;
      rest = IfStatement(ParseExpression($"global::RmutSwitch.Active == {k}"), Body(c.Body, c.ExpressionBody, true).WithAdditionalAnnotations(new SyntaxAnnotation(Mark, $"{k}")), ElseClause(Token(SyntaxKind.ElseKeyword).WithTrailingTrivia(Space), rest)); }
    yield return ctor.WithExpressionBody(null).WithSemicolonToken(default).WithBody(Block(rest)); yield break;
  }
  if (o is BaseMethodDeclarationSyntax b) {
    var returns = b switch { MethodDeclarationSyntax m => m.ReturnType, OperatorDeclarationSyntax p => p.ReturnType, ConversionOperatorDeclarationSyntax v => v.Type, _ => throw new NotSupportedException(b.Kind().ToString()) };
    var name = b is MethodDeclarationSyntax n ? n.Identifier.Text : "op"; var types = (b as MethodDeclarationSyntax)?.TypeParameterList; var isAsync = b.Modifiers.Any(SyntaxKind.AsyncKeyword);
    var isVoid = returns.ToString() == "void" || isAsync && returns.ToString() is "Task" or "ValueTask"; var callVoid = returns.ToString() == "void";
    var moved = isAsync || Yields(b); var generic = types is null ? "" : "<" + string.Join(", ", types.Parameters.Select(p => p.Identifier.Text)) + ">";
    MemberDeclarationSyntax Copy(BaseMethodDeclarationSyntax c, int k) => MethodDeclaration(returns.WithoutTrivia().WithTrailingTrivia(Space), $"{name}__m{k}").WithModifiers(Keep(b.Modifiers, true)).WithTypeParameterList(types is null ? null : types.WithParameters(SeparatedList(types.Parameters.Select(p => p.WithAttributeLists(default)))))
      .WithParameterList(Plain(b.ParameterList)).WithConstraintClauses((b as MethodDeclarationSyntax)?.ConstraintClauses ?? default).WithBody(Body(c.Body, c.ExpressionBody, isVoid)).WithAdditionalAnnotations(new SyntaxAnnotation(Mark, $"{k}"));
    string Call(int k) => (callVoid ? "" : returns is RefTypeSyntax ? "return ref " : "return ") + $"{name}__m{k}{generic}({Args(b.ParameterList)});" + (callVoid ? " return;" : "");
    var dispatch = Dispatch(ks, Call);
    var body = moved ? Block(dispatch, S("{ " + Call(0) + " }")) : Block(Body(b.Body, b.ExpressionBody, isVoid).Statements.Insert(0, dispatch));
    BaseMethodDeclarationSyntax d = b switch { MethodDeclarationSyntax m => m.WithExpressionBody(null).WithSemicolonToken(default).WithBody(body).WithModifiers(moved ? TokenList(m.Modifiers.Where(x => !x.IsKind(SyntaxKind.AsyncKeyword))) : m.Modifiers),
      OperatorDeclarationSyntax p => p.WithExpressionBody(null).WithSemicolonToken(default).WithBody(body), ConversionOperatorDeclarationSyntax v => v.WithExpressionBody(null).WithSemicolonToken(default).WithBody(body), _ => b };
    yield return d;
    if (moved) yield return Copy(b, 0);
    foreach (var k in ks) yield return Copy((BaseMethodDeclarationSyntax)covered[k].Changed, k);
    yield break;
  }
  var property = (PropertyDeclarationSyntax)o; var made = property; var copies = new List<MemberDeclarationSyntax>();
  if (property.ExpressionBody is { } arrow) {
    made = property.WithExpressionBody(null).WithSemicolonToken(default).WithAccessorList(AccessorList(SingletonList(AccessorDeclaration(SyntaxKind.GetAccessorDeclaration, Block(Body(null, arrow, false).Statements.Insert(0, Dispatch(ks, k => $"return {property.Identifier.Text}_get__m{k}();")))))));
    foreach (var k in ks) copies.Add(Part(property, k, "get", Body(null, ((PropertyDeclarationSyntax)covered[k].Changed).ExpressionBody, false)));
  } else foreach (var group in ks.GroupBy(k => covered[k].Accessor)) {
    var a = property.AccessorList!.Accessors[group.Key]; var get = a.IsKind(SyntaxKind.GetAccessorDeclaration); if (Yields(a)) throw new NotSupportedException("iterator accessor");
    var with = a.WithExpressionBody(null).WithSemicolonToken(default).WithBody(Block(Body(a.Body, a.ExpressionBody, !get).Statements.Insert(0, Dispatch([.. group], k => get ? $"return {property.Identifier.Text}_get__m{k}();" : $"{property.Identifier.Text}_set__m{k}(value); return;"))));
    made = made.WithAccessorList(made.AccessorList!.WithAccessors(made.AccessorList.Accessors.Replace(made.AccessorList.Accessors[group.Key], with)));
    foreach (var k in group) { var c = ((PropertyDeclarationSyntax)covered[k].Changed).AccessorList!.Accessors[group.Key]; copies.Add(Part(property, k, get ? "get" : "set", Body(c.Body, c.ExpressionBody, !get))); }
  }
  yield return made; foreach (var c in copies) yield return c;
}
MemberDeclarationSyntax Part(PropertyDeclarationSyntax p, int k, string what, BlockSyntax body) => MethodDeclaration(what == "get" ? p.Type.WithoutTrivia().WithTrailingTrivia(Space) : ParseTypeName("void "), $"{p.Identifier.Text}_{what}__m{k}").WithModifiers(Keep(p.Modifiers, false))
  .WithParameterList(what == "get" ? ParameterList() : ParameterList(SingletonSeparatedList(Parameter(Identifier("value")).WithType(p.Type.WithoutTrivia().WithTrailingTrivia(Space))))).WithBody(body).WithAdditionalAnnotations(new SyntaxAnnotation(Mark, $"{k}"));
StatementSyntax Dispatch(List<int> ks, Func<int, string> call) => S("switch (global::RmutSwitch.Active) { " + string.Join(" ", ks.Select(k => $"case {k}: {call(k)}")) + " }");

CSharpCompilation Build() {
  var made = new List<SyntaxTree>();
  foreach (var tree in trees) {
    var groups = covered.Where(c => c.Value.Path == tree.FilePath).GroupBy(c => c.Value.Member).ToDictionary(g => originals[tree.FilePath][g.Key], g => g.Select(c => c.Key).ToList());
    if (groups.Count == 0) { made.Add(tree); continue; }
    var r = tree.GetRoot(); var types = groups.Keys.Select(m => (TypeDeclarationSyntax)m.Parent!).Distinct();
    r = r.ReplaceNodes(types, (old, now) => now.WithMembers(List(old.Members.Zip(now.Members).SelectMany(p => groups.TryGetValue(p.First, out var ks) ? Expand(p.First, ks) : [p.Second]))));
    made.Add(CSharpSyntaxTree.Create((CSharpSyntaxNode)r, cl.ParseOptions, tree.FilePath, System.Text.Encoding.UTF8));
  }
  var ids = string.Join(" ", covered.Keys.Select(k => $"\"{mutants[k - 1].id}\" => {k},"));
  made.Add(CSharpSyntaxTree.ParseText("internal static class RmutSwitch { public static readonly int Active = global::System.Environment.GetEnvironmentVariable(\"RMUT_M\") switch { " + ids + " _ => 0 }; }", cl.ParseOptions, "RmutSwitch.cs", System.Text.Encoding.UTF8));
  return baseC.RemoveAllSyntaxTrees().AddSyntaxTrees(made);
}
var removed = new List<int>(); var total = covered.Count;
for (var round = 1; ; round++) {
  var t = Stopwatch.StartNew(); var c = Build(); var built = t.ElapsedMilliseconds; using var pe = new MemoryStream(); using var pdb = new MemoryStream();
  var r = c.Emit(pe, pdb, options: cl.EmitOptions); var errors = r.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
  Console.WriteLine($"round {round}: ok={r.Success} errors={errors.Length} rewrite {built} ms, all {t.ElapsedMilliseconds} ms, size {pe.Length}");
  if (r.Success) { File.WriteAllBytes(Path.Combine(outDir, "Ardalis.SmartEnum.dll"), pe.ToArray()); File.WriteAllBytes(Path.Combine(outDir, "Ardalis.SmartEnum.pdb"), pdb.ToArray()); break; }
  var bad = new HashSet<int>();
  foreach (var e in errors) {
    var node = e.Location.SourceTree?.GetRoot().FindNode(e.Location.SourceSpan, getInnermostNodeForTie: true); var mark = node?.AncestorsAndSelf().SelectMany(n => n.GetAnnotations(Mark)).FirstOrDefault();
    if (mark is null) { Console.WriteLine($"  outside a copy: {e}"); continue; }
    var k = int.Parse(mark.Data!); if (bad.Add(k) && mutants[Math.Max(k, 1) - 1].outcome != "buildFailed" || k == 0) Console.WriteLine($"  LOST {k} {mutants[Math.Max(k, 1) - 1].path}:{mutants[Math.Max(k, 1) - 1].line} real={mutants[Math.Max(k, 1) - 1].outcome} {e.Id} {e.GetMessage()}"); }
  if (bad.Count == 0 || round == 12) { Console.WriteLine("stuck"); break; }
  foreach (var k in bad) covered.Remove(k); removed.AddRange(bad);
}
var fails = Enumerable.Range(1, mutants.Length).Where(k => mutants[k - 1].outcome == "buildFailed").ToHashSet();
Console.WriteLine($"mutants {mutants.Length}, had a copy {total}, removed after errors {removed.Count} (of those really do not compile {removed.Count(fails.Contains)}), in the assembly {covered.Count}, of those really do not compile {covered.Keys.Count(fails.Contains)}: {string.Join(", ", covered.Keys.Where(fails.Contains).Select(k => mutants[k - 1].path + ":" + mutants[k - 1].line + " " + mutants[k-1].original))}");
File.WriteAllText(Path.Combine(outDir, "ids.txt"), string.Join('\n', covered.Keys.Order().Select(k => mutants[k - 1].id).Prepend("baseline")));
Console.WriteLine($"done {sw.ElapsedMilliseconds} ms, cpu {Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds:F1} s, peak {Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MiB");
record M(string id, string path, int line, string outcome, string src) { public string original { get; init; } = ""; }
