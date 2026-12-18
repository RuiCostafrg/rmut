using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

// Diagnostic only. Pack at most one edit per method into a compilation.
// Never interpret a successful combined build as an isolated reference digest.
static class Lanes
{
    private sealed record Candidate(int Index, SyntaxTree Tree, BaseMethodDeclarationSyntax Method, TextChange Change);

    public static async Task<Dictionary<int, string[]>> Run(JsonElement cases, CSharpCompilation baseline,
        GeneratorDriver driver, System.Collections.Immutable.ImmutableArray<DiagnosticAnalyzer> analyzers,
        PhaseMetrics metrics, Func<BaseMethodDeclarationSyntax, Compilation, BaseMethodDeclarationSyntax, bool> stable,
        Func<Compilation, Task<bool>> verifyEmission = null)
    {
        var result = new Dictionary<int, string[]>();
        var candidates = new List<Candidate>();
        int index = 0;
        foreach (var item in cases.EnumerateArray())
        {
            var id = index++;
            var path = Path.GetFullPath("source/" + item.GetProperty("path").GetString());
            var tree = baseline.SyntaxTrees.Single(t => t.FilePath == path);
            var original = item.GetProperty("original").GetString();
            var span = new TextSpan(item.GetProperty("offset").GetInt32(), original.Length);
            if (tree.GetText().ToString(span) != original) throw new InvalidDataException(path);
            var method = Enclosing(tree, span);
            if (method is null) continue;
            var change = new TextChange(span, item.GetProperty("replacement").GetString());
            candidates.Add(new(id, tree, method, change));
        }
        var groups = candidates.GroupBy(c => (c.Tree, c.Method.SpanStart))
            .SelectMany(group => group.Select((edit, round) => (edit, round)))
            .GroupBy(pair => pair.round, pair => pair.edit).ToArray();
        int emitted = 0, discarded = 0;
        foreach (var group in groups)
        {
            metrics.Start();
            var input = baseline;
            var owners = new Dictionary<(SyntaxTree, int), (Candidate Edit, BaseMethodDeclarationSyntax Body)>();
            foreach (var file in group.GroupBy(c => c.Tree))
            {
                var edits = file.OrderBy(c => c.Change.Span.Start).ToArray();
                var tree = file.Key.WithChangedText(file.Key.GetText().WithChanges(edits.Select(c => c.Change)));
                if (!file.Key.IsEquivalentTo(tree, topLevel: true)) continue;
                input = input.ReplaceSyntaxTree(file.Key, tree);
                int delta = 0;
                foreach (var edit in edits)
                {
                    var span = new TextSpan(edit.Change.Span.Start + delta, edit.Change.NewText.Length);
                    var method = Enclosing(tree, span);
                    if (method?.SpanStart == edit.Method.SpanStart + delta)
                        owners.Add((tree, method.SpanStart), (edit, method));
                    delta += span.Length - edit.Change.Span.Length;
                }
            }
            metrics.Mark("lane syntax");
            driver.RunGeneratorsAndUpdateCompilation(input, out var compiled, out var messages);
            metrics.Mark("lane generators");
            if (messages.Length != 0 || compiled.SyntaxTrees.Count() != input.SyntaxTrees.Length) continue;
            var analysis = compiled.WithAnalyzers(analyzers);
            var diagnostics = await analysis.GetAllDiagnosticsAsync();
            metrics.Mark("lane diagnostics");
            var failures = owners.Keys.ToDictionary(key => key, _ => new SortedSet<string>(StringComparer.Ordinal));
            bool valid = true;
            foreach (var diagnostic in diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error ||
                         d.Id is "AD0001" or "CS8784" or "CS8785"))
            {
                var tree = diagnostic.Location.SourceTree;
                if (tree is null || Enclosing(tree, diagnostic.Location.SourceSpan) is not { } method ||
                    !failures.TryGetValue((tree, method.SpanStart), out var errors))
                {
                    valid = false;
                    break;
                }
                errors.Add(diagnostic.Id);
            }
            if (!valid) continue;
            var successes = new List<Candidate>();
            foreach (var (key, owner) in owners)
            {
                if (failures[key].Count > 0)
                    result.Add(owner.Edit.Index, failures[key].ToArray());
                else if (stable(owner.Edit.Method, compiled, owner.Body))
                    successes.Add(owner.Edit);
            }
            metrics.Mark("lane eligibility");
            if (verifyEmission is not null && successes.Count > 0)
            {
                // Rebuild from generation zero without any rejected or unstable edit.
                // Require a real implementation and an exact baseline reference.
                var retry = baseline;
                foreach (var file in successes.GroupBy(c => c.Tree))
                {
                    var text = file.Key.GetText().WithChanges(file.OrderBy(c => c.Change.Span.Start).Select(c => c.Change));
                    retry = retry.ReplaceSyntaxTree(file.Key, file.Key.WithChangedText(text));
                }
                driver.RunGeneratorsAndUpdateCompilation(retry, out var output, out var reports);
                var accepted = reports.IsEmpty && output.SyntaxTrees.Count() == baseline.SyntaxTrees.Length
                    && await verifyEmission(output);
                metrics.Mark("lane code generation");
                if (!accepted)
                {
                    discarded += successes.Count;
                    continue;
                }
                emitted += successes.Count;
            }
            foreach (var success in successes)
                result.Add(success.Index, []);
        }
        if (verifyEmission is not null)
        {
            Console.WriteLine($"Lane emission covered {emitted} edits, discarded {discarded}");
            if ((groups.Length, emitted, discarded) != (14, 157, 0))
                throw new InvalidDataException("Unexpected lane emission inventory.");
        }
        Console.WriteLine($"Lanes {groups.Length}, assigned {result.Count} of {index} cases");
        return result;
    }

    private static BaseMethodDeclarationSyntax Enclosing(SyntaxTree tree, TextSpan span) =>
        tree.GetRoot().FindNode(span).AncestorsAndSelf().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault();
}
