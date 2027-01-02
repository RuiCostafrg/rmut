using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace Rmut.Compiler;

/// <summary>
/// Puts many mutants into one assembly. Each mutated method becomes a private copy next to the original, which calls the
/// copy that an environment variable selects. A constructor holds its mutated bodies itself. Only the kinds of members
/// listed here get a copy, because only those are tested against normal builds.
/// </summary>
internal sealed class MethodCopies(CSharpCompilation original, Dictionary<string, SyntaxTree> trees, string selector,
    bool coverage = false)
{
    private const string Mark = "rmut-mutant";
    private const string MemberMark = "rmut-member";
    private const string Switch = "RmutSwitch";

    // These show a method where it was called from, what it is called or how deep the stack is.
    private static readonly HashSet<string> StackReaders = new(StringComparer.Ordinal)
    {
        "StackTrace", "StackFrame", "GetCurrentMethod", "TargetSite", "GetCallingAssembly",
        "EnsureSufficientExecutionStack", "TryEnsureSufficientExecutionStack"
    };

    private static readonly HashSet<SyntaxKind> SupportedModifiers =
    [
        SyntaxKind.PublicKeyword, SyntaxKind.PrivateKeyword, SyntaxKind.ProtectedKeyword, SyntaxKind.InternalKeyword,
        SyntaxKind.StaticKeyword, SyntaxKind.VirtualKeyword, SyntaxKind.OverrideKeyword, SyntaxKind.SealedKeyword,
        SyntaxKind.NewKeyword, SyntaxKind.ReadOnlyKeyword
    ];

    private sealed record Mutant(string Id, int Number, string Path, int Member, BlockSyntax Body, StatementSyntax? Place);

    private readonly Dictionary<int, Mutant> mutants = [];
    private readonly Dictionary<string, MemberDeclarationSyntax[]> members = new(StringComparer.Ordinal);

    /// <summary>Why a mutant has no copy. All others have one.</summary>
    public Dictionary<string, string> Refused { get; } = new(StringComparer.Ordinal);

    /// <summary>The mutants whose own copy caused a compiler error. Most of them do not compile without a copy either.</summary>
    public HashSet<string> Invalid { get; } = new(StringComparer.Ordinal);

    public int Count => mutants.Count;

    public void Add(string id, string path, SyntaxTree changed)
    {
        if (Plan(id, path, changed) is { } reason)
            Refused[id] = reason;
    }

    private string? Plan(string id, string path, SyntaxTree changed)
    {
        if (!trees.TryGetValue(path, out var tree))
            return "The project does not compile this file.";
        if (!members.TryGetValue(path, out var before))
            members[path] = before = Members(tree);
        var after = Members(changed);
        var (text, changedText) = (tree.ToString(), changed.ToString());
        var span = ChangedSpan(text, changedText);
        var longer = changedText.Length - text.Length;
        // The change must lie within one member, and the parser must read everything else as before.
        var at = Array.FindLastIndex(before, member => member.Span.Contains(span));
        if (at < 0 || before.Length != after.Length)
            return "The change is not inside a method.";
        if (before.Zip(after).Any(pair => pair.First.RawKind != pair.Second.RawKind ||
                Moved(pair.First.FullSpan.Start) != pair.Second.FullSpan.Start || Moved(pair.First.FullSpan.End) != pair.Second.FullSpan.End))
            return "The change is not inside a method.";
        int Moved(int position) => position >= span.End ? position + longer : position;
        if (before[at] is not BaseMethodDeclarationSyntax old || after[at] is not BaseMethodDeclarationSyntax now)
            return "The change is not inside a method.";
        if (Shell(old) != Shell(now))
            return "The change is outside the body of the method.";
        if ((CheckMember(old) ?? CheckBody(old) ?? CheckBody(now)) is { } reason)
            return reason;

        var number = mutants.Count + Refused.Count + 1;
        // Capture the line while the method still belongs to the changed tree. The new block
        // has no parent, so keeping it does not keep the entire file alive for each mutant.
        mutants.Add(number, new Mutant(id, number, path, at, Body(now), PlaceOf(old, now, span, longer)));
        return null;
    }

    /// <summary>
    /// The smallest statement of the original method that must run before the change can matter, or null for the whole
    /// method. Code outside this statement is the same in the mutant.
    /// </summary>
    private static StatementSyntax? PlaceOf(BaseMethodDeclarationSyntax old, BaseMethodDeclarationSyntax now,
        Microsoft.CodeAnalysis.Text.TextSpan span, int longer)
    {
        var place = old.Body?.DescendantNodesAndSelf().OfType<StatementSyntax>().LastOrDefault(statement => statement.Span.Contains(span));
        for (; place is not null && place != old.Body; place = place.Parent!.FirstAncestorOrSelf<StatementSyntax>())
        {
            // The control flow does not pass through a declaration of a function or a constant when the code after it runs.
            // A label before a declaration would need the declaration to stay where it is.
            if (place is LocalFunctionStatementSyntax or LocalDeclarationStatementSyntax { IsConst: true } or LabeledStatementSyntax ||
                (place is LocalDeclarationStatementSyntax && place.Parent is LabeledStatementSyntax))
                continue;
            if (IsSameAround(place))
                return place;
        }
        return null;

        // The parser must have read the changed text as the same kind of statements around the same place.
        bool IsSameAround(StatementSyntax statement)
        {
            var moved = Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(statement.Span.Start, statement.Span.End + longer);
            var after = now.Body?.DescendantNodesAndSelf(node => node.Span.Contains(moved)).OfType<StatementSyntax>()
                .FirstOrDefault(other => other.Span == moved && Depth(other) == Depth(statement));
            return after is not null && statement.Ancestors().TakeWhile(node => node != old).Select(Shape)
                .SequenceEqual(after.Ancestors().TakeWhile(node => node != now).Select(Shape));
        }

        static int Depth(SyntaxNode node) => node.Ancestors().Count();
        static (int, int) Shape(SyntaxNode node) => (node.RawKind, node.ChildNodesAndTokens().Count);
    }

    /// <summary>The number of the place whose code has to run before the mutant can matter, for each mutant with a copy.</summary>
    public Dictionary<string, int> Places { get; } = new(StringComparer.Ordinal);

    /// <summary>The mutants that make a method call itself where the original does not. Most of them never return.</summary>
    public HashSet<string> SelfCalling { get; } = new(StringComparer.Ordinal);

    private static MemberDeclarationSyntax[] Members(SyntaxTree tree) =>
        [.. tree.GetRoot().DescendantNodes().OfType<MemberDeclarationSyntax>()];

    private static string Shell(BaseMethodDeclarationSyntax method) => method.WithBody(null).WithExpressionBody(null).ToString();

    private static Microsoft.CodeAnalysis.Text.TextSpan ChangedSpan(string before, string after)
    {
        var shorter = Math.Min(before.Length, after.Length);
        var start = 0;
        while (start < shorter && before[start] == after[start])
            start++;
        var end = 0;
        while (end < shorter - start && before[^(end + 1)] == after[^(end + 1)])
            end++;
        return Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(start, before.Length - end);
    }

    private static string? CheckMember(BaseMethodDeclarationSyntax method)
    {
        if (method.Parent is not (ClassDeclarationSyntax or StructDeclarationSyntax or RecordDeclarationSyntax))
            return "The type that holds the method is not a class or a struct.";
        if (method is not (MethodDeclarationSyntax or OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax or ConstructorDeclarationSyntax))
            return "This kind of member has no copy.";
        if (method.Modifiers.FirstOrDefault(modifier => !SupportedModifiers.Contains(modifier.Kind())) is var other && other != default)
            return $"The method is {other.Text}.";
        if (method is ConstructorDeclarationSyntax && method.Modifiers.Any(SyntaxKind.StaticKeyword))
            return "The constructor is static.";
        if (method is OperatorDeclarationSyntax { CheckedKeyword.RawKind: not 0 } or ConversionOperatorDeclarationSyntax { CheckedKeyword.RawKind: not 0 })
            return "The operator is checked.";
        if (method is OperatorDeclarationSyntax { ExplicitInterfaceSpecifier: not null } or ConversionOperatorDeclarationSyntax { ExplicitInterfaceSpecifier: not null } ||
            (method is OperatorDeclarationSyntax && !method.Modifiers.Any(SyntaxKind.StaticKeyword)))
            return "This kind of operator has no copy.";
        // The conversions of an async method or an iterator would need more than a copy of the body.
        if (HasYield(method))
            return "The method is an iterator.";
        if (method is MethodDeclarationSyntax { ReturnType: RefTypeSyntax })
            return "The method returns a reference.";
        if (method is MethodDeclarationSyntax { TypeParameterList: not null } generic &&
            (generic.ExplicitInterfaceSpecifier is not null || generic.Modifiers.Any(SyntaxKind.OverrideKeyword)))
            return "The method inherits the constraints of its type parameters.";
        if (method.ParameterList.Parameters.SelectMany(parameter => parameter.Modifiers).Any(modifier => modifier.Kind() is not
                (SyntaxKind.RefKeyword or SyntaxKind.OutKeyword or SyntaxKind.InKeyword or SyntaxKind.ParamsKeyword or SyntaxKind.ThisKeyword)) ||
            method.ParameterList.Parameters.Any(parameter => parameter.Modifiers.Any(SyntaxKind.RefKeyword) && parameter.Modifiers.Count > 1) ||
            method.ParameterList.Parameters.Any(parameter => parameter.Identifier.IsMissing || parameter.Type is null))
            return "The method has a parameter that a copy cannot pass on.";
        // A constructor keeps its attributes. For a method, only the attributes that a copy repeats are fine.
        if (method is not ConstructorDeclarationSyntax && (method.ParameterList.Parameters.Any(parameter => parameter.AttributeLists.Count != 0) ||
            method is MethodDeclarationSyntax { TypeParameterList: { } types } && types.Parameters.Any(type => type.AttributeLists.Count != 0) ||
            method.AttributeLists.Any(list => list.Target is not null || list.Attributes.Any(attribute => !IsRepeated(attribute)))))
            return "The method has an attribute that the copy would lack.";
        return null;
    }

    private static string? CheckBody(BaseMethodDeclarationSyntax method)
    {
        if (method.Body is null && method.ExpressionBody is null)
            return "The method has no body.";
        if (method.WithoutLeadingTrivia().ContainsDirectives)
            return "The method contains a directive such as #if.";
        if (method.ContainsSkippedText || method.GetDiagnostics().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            return "The method cannot be parsed.";
        return method.DescendantTokens().FirstOrDefault(token => token.IsKind(SyntaxKind.IdentifierToken) && StackReaders.Contains(token.ValueText)) is
            { RawKind: not 0 } reader ? $"The method uses {reader.ValueText}." : null;
    }

    private static bool HasYield(SyntaxNode method) => method
        .DescendantNodes(node => node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
        .Any(node => node is YieldStatementSyntax);

    // The attributes that a copy repeats, word for word. Another attribute can have one of these names, so
    // CheckMeaning checks the type. The compiler stores SuppressMessage only for a project that defines
    // CODE_ANALYSIS. Otherwise only analyzers see it, and they have to see it on the copy too.
    private static bool IsRepeated(AttributeSyntax attribute) =>
        attribute.Name.ToString().Split('.')[^1] is "MethodImpl" or "MethodImplAttribute" or "SuppressMessage" or "SuppressMessageAttribute";

    /// <summary>The original project with all copies and the class that reads the environment variable.</summary>
    public CSharpCompilation Build()
    {
        var result = original;
        // Mutants in one statement share their place. A method as a whole is a place too.
        Places.Clear();
        var places = mutants.Values.Where(_ => coverage).GroupBy(mutant => (mutant.Path, mutant.Member, mutant.Place)).ToArray();
        for (var place = 0; place < places.Length; place++)
        {
            foreach (var mutant in places[place])
                Places.Add(mutant.Id, place);
        }
        foreach (var file in mutants.Values.GroupBy(mutant => mutant.Path))
        {
            var tree = trees[file.Key];
            var all = members[file.Key];
            var changed = file.GroupBy(mutant => mutant.Member).ToDictionary(member => all[member.Key], member => member.ToArray());
            var types = changed.Keys.Select(member => (TypeDeclarationSyntax)member.Parent!).Distinct();
            var root = tree.GetRoot().ReplaceNodes(types, (before, now) => Expand(before, now, changed, Places));
            result = result.ReplaceSyntaxTree(tree, CSharpSyntaxTree.Create((CSharpSyntaxNode)root, (CSharpParseOptions)tree.Options,
                tree.FilePath, tree.Encoding ?? Encoding.UTF8));
        }
        var cases = string.Concat(mutants.Values.Select(mutant => $"\"{mutant.Id}\" => {mutant.Number}, "));
        return result.AddSyntaxTrees(CSharpSyntaxTree.ParseText($$"""
            // <auto-generated/>
            internal static class {{Switch}}
            {
                public static readonly int Active =
                    global::System.Environment.GetEnvironmentVariable("{{selector}}") switch { {{cases}}_ => 0 };

                {{(coverage ? Recording(places.Length) : "")}}
            }
            """, (CSharpParseOptions)original.SyntaxTrees[0].Options, $"{Switch}.cs", Encoding.UTF8));
    }

    /// <summary>The part of the class that writes the numbers of the places that a run reaches.</summary>
    private string Recording(int places) => $$"""
        // Each process and each load context writes a file of its own.
        private static readonly string Hits =
            global::System.Environment.GetEnvironmentVariable("{{selector}}{{CopiesRequest.HitsSuffix}}") is { } directory
                ? global::System.IO.Path.Combine(directory, global::System.Guid.NewGuid().ToString("N")) : "";
        private static readonly bool[] Seen = new bool[Hits.Length == 0 ? 0 : {{places}}];

        public static void Hit(int place)
        {
            if (Seen.Length != 0 && !Seen[place])
                Record(place);
        }

        // Owned by this load context. A partial run releases the handle when the context is collected.
        private static global::System.IO.FileStream Output;
        private static int Written;

        private static void Record(int place)
        {
            lock (Seen)
            {
                if (Seen[place])
                    return;
                try
                {
                    // An unlinked file still accepts writes on Unix, but the reader cannot find them.
                    if (Written != 0 && !global::System.IO.File.Exists(Hits))
                    {
                        Output?.Dispose();
                        Output = null;
                        for (var previous = 0; previous < Seen.Length; previous++)
                            if (Seen[previous])
                                Write(previous);
                    }
                    Write(place);
                    if (++Written == Seen.Length)
                        Output?.Dispose();
                }
                catch (global::System.Exception)
                {
                    // Without the record, a mutant that a test reaches would count as one that no test reaches.
                    global::System.Environment.FailFast("Rmut could not record which code the tests reach.");
                }
                Seen[place] = true;
            }
        }

        private static void Write(int place)
        {
            var line = place + "\n";
            // On Windows File.ReadAllText does not share write access with an open recorder.
            if (global::System.IO.Path.DirectorySeparatorChar == '\\')
            {
                global::System.IO.File.AppendAllText(Hits, line);
                return;
            }
            // Disable buffering so even a short run leaves every completed hit visible.
            Output ??= new global::System.IO.FileStream(Hits, global::System.IO.FileMode.CreateNew,
                global::System.IO.FileAccess.Write, global::System.IO.FileShare.Read | global::System.IO.FileShare.Delete, 1);
            var bytes = global::System.Text.Encoding.UTF8.GetBytes(line);
            Output.Write(bytes, 0, bytes.Length);
        }
        """;

    private static TypeDeclarationSyntax Expand(TypeDeclarationSyntax before, TypeDeclarationSyntax now,
        Dictionary<MemberDeclarationSyntax, Mutant[]> changed, Dictionary<string, int> places)
    {
        var expanded = new List<MemberDeclarationSyntax>();
        var moved = false;
        foreach (var (old, member) in before.Members.Zip(now.Members))
        {
            var copies = changed.TryGetValue(old, out var versions) ? Expand((BaseMethodDeclarationSyntax)old, versions, places).ToArray() : [member];
            expanded.Add(moved ? copies[0].WithLeadingTrivia(AtLine(old.GetFirstToken(), copies[0].GetLeadingTrivia())) : copies[0]);
            expanded.AddRange(copies.Skip(1));
            moved = versions is not null;
        }
        now = now.WithMembers(List(expanded));
        var close = now.CloseBraceToken;
        return moved ? now.WithCloseBraceToken(close.WithLeadingTrivia(AtLine(before.CloseBraceToken, close.LeadingTrivia))) : now;
    }

    /// <summary>
    /// The trivia of a token after a line directive that gives the code its original line. Stack traces, debuggers and
    /// methods that ask for the line of their caller then see the same lines as without copies.
    /// </summary>
    private static SyntaxTriviaList AtLine(SyntaxToken original, SyntaxTriviaList trivia)
    {
        var line = original.SyntaxTree!.GetText().Lines.GetLineFromPosition(original.FullSpan.Start).LineNumber + 1;
        return ParseLeadingTrivia($"\n#line {line}\n").AddRange(trivia);
    }

    private static IEnumerable<MemberDeclarationSyntax> Expand(BaseMethodDeclarationSyntax method, Mutant[] versions,
        Dictionary<string, int> places)
    {
        var original = Body(method, [.. versions.Where(version => places.ContainsKey(version.Id))
            .Select(version => (version.Place, places[version.Id])).Distinct()]);
        var member = new SyntaxAnnotation(MemberMark, $"{versions[0].Number}");
        if (method is ConstructorDeclarationSyntax constructor)
        {
            StatementSyntax body = original;
            foreach (var version in versions)
            {
                body = IfStatement(ParseExpression($"global::{Switch}.Active == {version.Number}"),
                    version.Body.WithAdditionalAnnotations(new SyntaxAnnotation(Mark, $"{version.Number}")),
                    ElseClause(Token(SyntaxKind.ElseKeyword).WithTrailingTrivia(Space), body));
            }
            yield return constructor.WithExpressionBody(null).WithSemicolonToken(default).WithBody(Block(body)).WithAdditionalAnnotations(member);
            yield break;
        }

        var cases = string.Join(" ", versions.Select(version => $"case {version.Number}: {Call(method, version.Number)}"));
        var dispatch = ParseStatement($"switch (global::{Switch}.Active) {{ {cases} }} ");
        var dispatched = original.WithStatements(original.Statements.Insert(0, dispatch));
        BaseMethodDeclarationSyntax made = method switch
        {
            MethodDeclarationSyntax ordinary => ordinary.WithExpressionBody(null).WithSemicolonToken(default).WithBody(dispatched),
            OperatorDeclarationSyntax symbol => symbol.WithExpressionBody(null).WithSemicolonToken(default).WithBody(dispatched),
            ConversionOperatorDeclarationSyntax conversion => conversion.WithExpressionBody(null).WithSemicolonToken(default).WithBody(dispatched),
            _ => throw new InvalidOperationException()
        };
        yield return made.WithAdditionalAnnotations(member);
        foreach (var version in versions)
            yield return Copy(method, version);
    }

    private static MethodDeclarationSyntax Copy(BaseMethodDeclarationSyntax method, Mutant version)
    {
        var ordinary = method as MethodDeclarationSyntax;
        var modifiers = method.Modifiers
            .Where(modifier => modifier.Kind() is SyntaxKind.StaticKeyword or SyntaxKind.ReadOnlyKeyword)
            .Select(modifier => Token(modifier.Kind()).WithTrailingTrivia(Space))
            .Prepend(Token(SyntaxKind.PrivateKeyword).WithTrailingTrivia(Space));
        var parameters = method.ParameterList.Parameters.Select(parameter => parameter.WithDefault(null)
            .WithModifiers(TokenList(parameter.Modifiers.Where(modifier => !modifier.IsKind(SyntaxKind.ThisKeyword)))));
        return MethodDeclaration(ReturnType(method).WithoutTrivia().WithTrailingTrivia(Space), CopyName(method, version.Number))
            .WithAttributeLists(List(method.AttributeLists.Select(list => list.WithoutTrivia().WithTrailingTrivia(Space))))
            .WithModifiers(TokenList(modifiers))
            .WithTypeParameterList(ordinary?.TypeParameterList)
            .WithParameterList(method.ParameterList.WithParameters(SeparatedList(parameters, method.ParameterList.Parameters.GetSeparators())))
            .WithConstraintClauses(ordinary?.ConstraintClauses ?? default)
            .WithBody(version.Body)
            .WithAdditionalAnnotations(new SyntaxAnnotation(Mark, $"{version.Number}"));
    }

    private static TypeSyntax ReturnType(BaseMethodDeclarationSyntax method) => method switch
    {
        MethodDeclarationSyntax ordinary => ordinary.ReturnType,
        OperatorDeclarationSyntax symbol => symbol.ReturnType,
        ConversionOperatorDeclarationSyntax conversion => conversion.Type,
        _ => throw new InvalidOperationException()
    };

    private static string CopyName(BaseMethodDeclarationSyntax method, int number) =>
        $"{(method as MethodDeclarationSyntax)?.Identifier.Text ?? "Operator"}__rmut{number}";

    private static bool ReturnsNothing(BaseMethodDeclarationSyntax method) =>
        method is ConstructorDeclarationSyntax || ReturnType(method) is PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.VoidKeyword };

    private static string Call(BaseMethodDeclarationSyntax method, int number)
    {
        var types = (method as MethodDeclarationSyntax)?.TypeParameterList is { } list
            ? $"<{string.Join(", ", list.Parameters.Select(type => type.Identifier.Text))}>" : "";
        var arguments = method.ParameterList.Parameters.Select(parameter =>
            parameter.Modifiers.FirstOrDefault(modifier => modifier.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword or SyntaxKind.InKeyword) is
                { RawKind: not 0 } passing ? $"{passing.Text} {parameter.Identifier.Text}" : parameter.Identifier.Text);
        var call = $"{CopyName(method, number)}{types}({string.Join(", ", arguments)});";
        return ReturnsNothing(method) ? $"{call} return;" : $"return {call}";
    }

    /// <param name="places">The statements whose start is recorded, with their numbers. Null stands for the whole body.</param>
    private static BlockSyntax Body(BaseMethodDeclarationSyntax method, params (StatementSyntax? Statement, int Number)[] places)
    {
        var body = Body(method, method.Body is null ? null : Record(method.Body, places));
        foreach (var place in places.Where(place => place.Statement is null))
            body = body.WithStatements(body.Statements.Insert(0, Hit(place.Number)));
        return body;
    }

    // On the line of the code around it, so that no line number changes.
    private static StatementSyntax Hit(int number) => ParseStatement($"global::{Switch}.Hit({number}); ");

    private static BlockSyntax Record(BlockSyntax body, (StatementSyntax? Statement, int Number)[] places)
    {
        var numbers = places.Where(place => place.Statement is not null).ToDictionary(place => place.Statement!, place => place.Number);
        // From the inside out, because one place can hold another. ReplaceNodes hands over the changed inner nodes.
        return numbers.Count == 0 ? body : (BlockSyntax)new Recorder(numbers).Visit(body);
    }

    private sealed class Recorder(Dictionary<StatementSyntax, int> numbers) : CSharpSyntaxRewriter
    {
        public override SyntaxNode? Visit(SyntaxNode? node)
        {
            var now = base.Visit(node);
            if (node is not StatementSyntax statement || !numbers.TryGetValue(statement, out var number))
                return now;
            // A block records its own start. Any other statement gets a block, unless it is in a list, which the lists below handle.
            return now is BlockSyntax block ? block.WithStatements(block.Statements.Insert(0, Hit(number)))
                : statement.Parent is BlockSyntax or SwitchSectionSyntax ? now
                : Block(Hit(number), (StatementSyntax)now!);
        }

        public override SyntaxList<TNode> VisitList<TNode>(SyntaxList<TNode> list)
        {
            if (list is not SyntaxList<StatementSyntax> statements)
                return base.VisitList(list);
            var result = new List<StatementSyntax>();
            foreach (var statement in statements)
            {
                if (statement is not BlockSyntax && numbers.TryGetValue(statement, out var number))
                    result.Add(Hit(number));
                result.Add((StatementSyntax)Visit(statement)!);
            }
            return (SyntaxList<TNode>)(object)List(result);
        }
    }

    private static BlockSyntax Body(BaseMethodDeclarationSyntax method, BlockSyntax? recorded)
    {
        if (method.Body is { } block)
            return recorded!.WithOpenBraceToken(block.OpenBraceToken.WithLeadingTrivia(AtLine(block.OpenBraceToken, block.OpenBraceToken.LeadingTrivia)));
        var expression = method.ExpressionBody!.Expression;
        var made = Block(expression is ThrowExpressionSyntax thrown ? ThrowStatement(thrown.ThrowKeyword, thrown.Expression, Token(SyntaxKind.SemicolonToken))
            : ReturnsNothing(method) ? ExpressionStatement(expression)
            : ReturnStatement(Token(SyntaxKind.ReturnKeyword).WithTrailingTrivia(Space), expression, Token(SyntaxKind.SemicolonToken)));
        return made.WithOpenBraceToken(made.OpenBraceToken.WithLeadingTrivia(AtLine(expression.GetFirstToken(), default)));
    }

    /// <summary>Drops the copies that caused these errors. Returns the first error that has another cause.</summary>
    public Diagnostic? Drop(IEnumerable<Diagnostic> errors)
    {
        foreach (var error in errors)
        {
            var node = error.Location.SourceTree?.GetRoot().FindNode(error.Location.SourceSpan, getInnermostNodeForTie: true);
            string? Marked(string mark) => node?.AncestorsAndSelf().SelectMany(ancestor => ancestor.GetAnnotations(mark)).FirstOrDefault()?.Data;
            var reason = $"The copy does not compile. {error}";
            if (Marked(Mark) is { } number)
            {
                if (mutants.TryGetValue(int.Parse(number), out var invalid))
                    Invalid.Add(invalid.Id);
                Drop(int.Parse(number), reason);
            }
            // An error can name a whole constructor, whose copies are inside it.
            else if (Marked(MemberMark) is { } first)
            {
                if (mutants.TryGetValue(int.Parse(first), out var mutant))
                    DropMember(mutant.Path, mutant.Member, reason);
            }
            else
                return error;
        }
        return null;
    }

    private void Drop(int number, string reason)
    {
        if (mutants.Remove(number, out var mutant))
            Refused[mutant.Id] = reason;
    }

    /// <summary>
    /// Drops copies whose meaning depends on the name of the method around them. True when there was one. Also finds
    /// <see cref="SelfCalling"/> mutants.
    /// </summary>
    public bool CheckMeaning(CSharpCompilation compilation)
    {
        var before = mutants.Count;
        SelfCalling.Clear();
        foreach (var tree in compilation.SyntaxTrees.Where(tree => mutants.Values.Any(mutant => mutant.Path == tree.FilePath)))
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var copy in tree.GetRoot().GetAnnotatedNodes(Mark))
            {
                var number = int.Parse(copy.GetAnnotations(Mark).Single().Data!);
                if (copy is MethodDeclarationSyntax method && model.GetDeclaredSymbol(method) is { } symbol &&
                    method.AttributeLists.Count != 0 && symbol.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() is not
                        ("System.Runtime.CompilerServices.MethodImplAttribute" or "System.Diagnostics.CodeAnalysis.SuppressMessageAttribute")))
                    Drop(number, "The method has an attribute that the copy would lack.");
                var body = copy as BlockSyntax ?? ((MethodDeclarationSyntax)copy).Body!;
                // A block of a constructor is a part of its operation, and the model finds that part as well.
                if (model.GetOperation(body) is not { } operation || operation.DescendantsAndSelf().Any(SeesItsName))
                    Drop(number, "The method calls one that asks for the name, file or line of its caller.");
                else if (copy is MethodDeclarationSyntax && CallsItself(model, copy, operation) && mutants.TryGetValue(number, out var mutant))
                    SelfCalling.Add(mutant.Id);
            }
        }
        return mutants.Count != before;
    }

    /// <summary>Whether a copy calls the method that it was made from more often than that method calls itself.</summary>
    private static bool CallsItself(SemanticModel model, SyntaxNode copy, IOperation operation)
    {
        var method = (BaseMethodDeclarationSyntax)copy.Parent!.ChildNodes().TakeWhile(node => node != copy).Last(node => node.HasAnnotations(MemberMark));
        var symbol = model.GetDeclaredSymbol(method);
        var calls = Calls(operation);
        return calls > 0 && calls > Calls(model.GetOperation(method.Body!));

        int Calls(IOperation? body) => body?.DescendantsAndSelf().Count(node => SymbolEqualityComparer.Default.Equals(symbol, (node switch
        {
            IInvocationOperation call => call.TargetMethod,
            IBinaryOperation binary => binary.OperatorMethod,
            IUnaryOperation unary => unary.OperatorMethod,
            IConversionOperation conversion => conversion.OperatorMethod,
            _ => null
        })?.OriginalDefinition)) ?? 0;
    }

    private static bool SeesItsName(IOperation operation) =>
        operation is IArgumentOperation { ArgumentKind: ArgumentKind.DefaultValue, Parameter: { } parameter } &&
        parameter.GetAttributes().Any(attribute => attribute.AttributeClass is
        {
            Name: "CallerMemberNameAttribute" or "CallerLineNumberAttribute" or "CallerFilePathAttribute" or "CallerArgumentExpressionAttribute"
        });

    /// <summary>
    /// The original project without the code of one member that has copies, for each of these members and first for all of
    /// them together. When such an assembly still uses the same libraries, no mutant of the member can change them.
    /// </summary>
    public CSharpCompilation WithoutBodies(string? path = null, int member = 0)
    {
        var result = original;
        foreach (var file in mutants.Values.Where(mutant => path is null || (mutant.Path == path && mutant.Member == member)).GroupBy(mutant => mutant.Path))
        {
            var emptied = file.Select(mutant => mutant.Member).Distinct().Select(index => members[file.Key][index]);
            var root = trees[file.Key].GetRoot().ReplaceNodes(emptied, (_, now) => Empty((BaseMethodDeclarationSyntax)now));
            result = result.ReplaceSyntaxTree(trees[file.Key], CSharpSyntaxTree.Create((CSharpSyntaxNode)root,
                (CSharpParseOptions)trees[file.Key].Options, file.Key, Encoding.UTF8));
        }
        return result;
    }

    private static BaseMethodDeclarationSyntax Empty(BaseMethodDeclarationSyntax method)
    {
        var body = Block(ParseStatement("throw null!;"));
        return method switch
        {
            MethodDeclarationSyntax ordinary => ordinary.WithExpressionBody(null).WithSemicolonToken(default).WithBody(body),
            OperatorDeclarationSyntax symbol => symbol.WithExpressionBody(null).WithSemicolonToken(default).WithBody(body),
            ConversionOperatorDeclarationSyntax conversion => conversion.WithExpressionBody(null).WithSemicolonToken(default).WithBody(body),
            ConstructorDeclarationSyntax constructor => constructor.WithExpressionBody(null).WithSemicolonToken(default).WithBody(body),
            _ => method
        };
    }

    public (string Path, int Member)[] MutatedMembers => [.. mutants.Values.Select(mutant => (mutant.Path, mutant.Member)).Distinct()];

    public void DropMember(string path, int member, string reason)
    {
        foreach (var mutant in mutants.Values.Where(mutant => mutant.Path == path && mutant.Member == member).ToArray())
            Drop(mutant.Number, reason);
    }
}
