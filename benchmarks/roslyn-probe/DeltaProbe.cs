using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;

// A sibling delta per edit. Never apply the patch or advance the generation.
sealed class DeltaProbe : IDisposable
{
    private readonly Compilation original;
    private readonly ModuleMetadata module;
    private readonly EmitBaseline baseline;
    private int accepted, rejected, fallback;
    private long bytes;

    public DeltaProbe(Compilation original)
    {
        this.original = original;
        using var image = new MemoryStream();
        using var pdb = new MemoryStream();
        if (!original.Emit(image, pdb).Success)
            throw new InvalidDataException("Cannot create the delta baseline.");
        module = ModuleMetadata.CreateFromImage(image.ToArray());
        baseline = EmitBaseline.CreateInitialBaseline(original, module, _ => default, _ => default, true);
    }

    public string[] Check(Compilation edited, BaseMethodDeclarationSyntax before, BaseMethodDeclarationSyntax after)
    {
        var oldSymbol = original.GetSemanticModel(before.SyntaxTree).GetDeclaredSymbol(before);
        var newSymbol = edited.GetSemanticModel(after.SyntaxTree).GetDeclaredSymbol(after);
        if (oldSymbol is null || newSymbol is null)
        {
            fallback++;
            return null;
        }
        var update = new SemanticEdit(SemanticEditKind.Update, oldSymbol, newSymbol, syntaxMap: null,
            runtimeRudeEdit: null, instrumentation: default);
        using var metadata = new MemoryStream();
        using var code = new MemoryStream();
        using var symbols = new MemoryStream();
        var result = edited.EmitDifference(baseline, [update], _ => false, metadata, code, symbols, default);
        var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (result.Success && result.UpdatedMethods.Length != 0 && code.Length > 0)
        {
            accepted++;
            bytes += code.Length;
            return [];
        }
        if (!result.Success && errors.Length > 0 && errors.All(d => d.Location.SourceTree == after.SyntaxTree &&
            after.Span.Contains(d.Location.SourceSpan) && d.Id.StartsWith("CS", StringComparison.Ordinal)))
        {
            rejected++;
            return errors.Select(d => d.Id).Distinct().Order().ToArray();
        }
        fallback++;
        return null;
    }

    public void VerifyInventory()
    {
        Console.WriteLine($"Delta emitted {accepted}, rejected {rejected}, unsupported {fallback}, IL bytes {bytes}");
        if ((accepted, rejected, fallback) != (182, 55, 0))
            throw new InvalidDataException("Unexpected delta inventory.");
    }

    public void Dispose() => module.Dispose();
}
