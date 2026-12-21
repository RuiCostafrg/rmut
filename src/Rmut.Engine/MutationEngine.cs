using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Rmut.Engine;

public static class MutationEngine
{
    /// <summary>Discovers single binary operator mutations in source order.</summary>
    public static IEnumerable<Mutant> Discover(string path, string source)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(source);

        var tree = CSharpSyntaxTree.ParseText(source, path: path);
        foreach (var token in tree.GetRoot().DescendantTokens())
        {
            if (token.IsMissing || token.Parent is not BinaryExpressionSyntax expression ||
                token != expression.OperatorToken)
            {
                continue;
            }

            string[] replacements = token.Kind() switch
            {
                SyntaxKind.PlusToken => ["-"],
                SyntaxKind.MinusToken => ["+"],
                SyntaxKind.AsteriskToken => ["/"],
                SyntaxKind.SlashToken => ["*"],
                SyntaxKind.PercentToken => ["*"],
                SyntaxKind.EqualsEqualsToken => ["!="],
                SyntaxKind.ExclamationEqualsToken => ["=="],
                SyntaxKind.LessThanToken => [">", "<="],
                SyntaxKind.LessThanEqualsToken => [">", "<"],
                SyntaxKind.GreaterThanToken => ["<", ">="],
                SyntaxKind.GreaterThanEqualsToken => ["<", ">"],
                SyntaxKind.AmpersandAmpersandToken => ["||"],
                SyntaxKind.BarBarToken => ["&&"],
                _ => []
            };

            if (replacements.Length == 0)
            {
                continue;
            }

            var span = token.Span;
            var line = tree.GetLineSpan(span).StartLinePosition.Line + 1;
            foreach (var replacement in replacements)
            {
                var identity = FormattableString.Invariant($"{span.Start}:{token.Text}:{replacement}:{path}");
                var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));

                // Keep the replacement from merging with a neighboring token into
                // another operator or a comment opener.
                var before = span.Start > 0 && TokensMerge(source[span.Start - 1], replacement[0]) ? " " : "";
                var after = span.End < source.Length && TokensMerge(replacement[^1], source[span.End]) ? " " : "";
                var spelling = before + replacement + after;

                var mutatedSource = string.Concat(source.AsSpan(0, span.Start), spelling, source.AsSpan(span.End));
                yield return new Mutant(id, path, line, token.Text, replacement, mutatedSource);
            }
        }
    }

    private static bool TokensMerge(char left, char right) => right switch
    {
        '=' => left is '+' or '-' or '*' or '/' or '%' or '&' or '|' or '^' or '!' or '=' or '<' or '>',
        '>' => left is '-' or '=',
        '*' => left is '/',
        '+' or '-' or '&' or '|' or '<' or '/' or '?' or ':' or '.' => left == right,
        _ => false
    };
}
