using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;

namespace Rmut.Compiler;

/// <summary>
/// Describes everything that the code of one file can use from the other files of the project. While this stays the same,
/// the compiler accepts or rejects a mutant of an unchanged file as it did before.
/// </summary>
internal static class Declarations
{
    /// <summary>Returns a hash, or null when the project does not compile.</summary>
    /// <param name="authored">The files of the project.</param>
    /// <param name="compilation">The project with its generated files too.</param>
    public static string? Hash(IEnumerable<SyntaxTree> authored, Compilation compilation)
    {
        // What the compiler produces for each declaration, private ones too: types, signatures, constants and attributes.
        using var metadata = new MemoryStream();
        if (!compilation.Emit(metadata, options: new EmitOptions(metadataOnly: true, includePrivateMembers: true)).Success)
            return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(metadata.ToArray());
        // An assembly does not show global usings or a partial method without a body, for example. The source does.
        foreach (var tree in authored)
        {
            foreach (var part in tree.GetRoot().DescendantNodesAndTokens(node => !IsBody(node)))
            {
                if (part.IsToken || IsBody(part.AsNode()!))
                    hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(part.IsToken ? part.AsToken().Text : "{}")));
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static bool IsBody(SyntaxNode node) => node is BlockSyntax or ArrowExpressionClauseSyntax &&
        node.Parent is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or BasePropertyDeclarationSyntax;
}
