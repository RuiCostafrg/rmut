using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using System.Collections.Immutable;
using System.Text;

// A compilation-end rule can inspect an edited body but report on its caller.
sealed class FileAnalysisControl : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor Rule = new("PROBE001", "Forbidden result",
        "Called method returns false", "Probe", DiagnosticSeverity.Error, true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationAction(ctx =>
        {
            var call = ctx.Compilation.SyntaxTrees.Single(t => t.FilePath == "Caller.cs")
                .GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
            var target = ctx.Compilation.GetSemanticModel(call.SyntaxTree).GetSymbolInfo(call).Symbol;
            var method = (MethodDeclarationSyntax)target.DeclaringSyntaxReferences.Single().GetSyntax();
            if (method.ExpressionBody.Expression.IsKind(SyntaxKind.FalseLiteralExpression))
                ctx.ReportDiagnostic(Diagnostic.Create(Rule, call.GetLocation()));
        });
    }

    public static async Task Verify(CSharpCompilation project, CSharpParseOptions options)
    {
        SyntaxTree Body(string value) => CSharpSyntaxTree.ParseText(
            $"class Service {{ public static bool Get() => {value}; }}", options, "Service.cs", Encoding.UTF8);
        var original = Body("true");
        var edited = Body("false");
        var caller = CSharpSyntaxTree.ParseText("class Caller { bool Run() => Service.Get(); }",
            options, "Caller.cs", Encoding.UTF8);
        var before = project.RemoveAllSyntaxTrees().AddSyntaxTrees(original, caller);
        var after = before.ReplaceSyntaxTree(original, edited);
        ImmutableArray<DiagnosticAnalyzer> rules = [new FileAnalysisControl()];
        var local = after.WithAnalyzers(rules);
        if (before.GetDiagnostics().Concat(after.GetDiagnostics()).Any(d => d.Severity == DiagnosticSeverity.Error)
            || !(await before.WithAnalyzers(rules).GetAnalyzerDiagnosticsAsync()).IsEmpty
            || !(await local.GetAnalyzerSyntaxDiagnosticsAsync(edited, default)).IsEmpty
            || !(await local.GetAnalyzerSemanticDiagnosticsAsync(after.GetSemanticModel(edited), null, default)).IsEmpty
            || (await after.WithAnalyzers(rules).GetAnalyzerDiagnosticsAsync()) is not [{ Id: "PROBE001" }])
            throw new InvalidDataException("Unexpected cross-file analyzer control result.");
        Console.WriteLine("Edited-file analysis missed the caller error caught by project analysis.");
    }
}
