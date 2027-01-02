namespace Rmut.Compiler;

/// <summary>
/// The first line on standard input. <paramref name="Compiler"/> is the directory with the compiler that built the
/// project, and <paramref name="Arguments"/> are the ones that MSBuild gave it. The reply has the hash of the declarations
/// if <paramref name="Declarations"/> asks for it. <paramref name="OtherTargets"/> are the arguments of the same project for
/// other target frameworks, when the build compiled it more than once.
/// </summary>
public sealed record OpenRequest(string Compiler, string Directory, string[] Arguments, bool Declarations = false,
    string[][]? OtherTargets = null);

/// <summary>
/// Every later line. Compiles the project with <paramref name="Content"/> in place of one source file. The files for other
/// target frameworks get the names that <see cref="ForTarget"/> returns. Nothing is written to <paramref name="Symbols"/>
/// when the assembly holds its own symbols.
/// </summary>
public sealed record CompileRequest(string Source, string Content, string Assembly, string Symbols)
{
    /// <param name="target">0 for the tested target framework, or the position in the other ones plus 1.</param>
    public static string ForTarget(string path, int target) => target == 0 ? path : $"{path}.{target}";
}

/// <param name="Content">A file with the mutated text of <paramref name="Source"/>.</param>
public sealed record MutantSource(string Id, string Source, string Content);

/// <summary>
/// Compiles the project once with a copy of each mutated method. The environment variable <paramref name="Selector"/>
/// selects the mutant with that ID, and the original code runs without it. With <paramref name="Coverage"/>, the original
/// code can also record which places it reaches.
/// </summary>
public sealed record CopiesRequest(MutantSource[] Mutants, string Selector, string Assembly, string Symbols,
    bool Coverage = false)
{
    /// <summary>Stands before the request on its line.</summary>
    public const string Prefix = "copies ";

    /// <summary>
    /// Ends the name of a second environment variable, which starts with the selector. It names a directory, and each process
    /// writes the numbers of the places there that it reaches.
    /// </summary>
    public const string HitsSuffix = "_HITS";
}

/// <param name="Refusal">Why no assembly was written.</param>
/// <param name="Refused">The mutants without a copy, with the reason. All others have one.</param>
/// <param name="Places">
/// The number of a place in the original code for each mutant with a copy. A run that never reaches the place gives the same
/// result with the mutant.
/// </param>
/// <param name="SelfCalling">The mutants with a copy that make a method call itself where the original does not.</param>
public sealed record CopiesReply(string? Refusal, Dictionary<string, string> Refused, Dictionary<string, int>? Places = null,
    string[]? SelfCalling = null);

public enum CompileStatus
{
    /// <summary>The assembly and its symbols were written.</summary>
    Emitted,

    /// <summary>The C# compiler rejects the source, whatever the project's settings are.</summary>
    Rejected,

    /// <summary>A normal build has to decide.</summary>
    Unsupported
}

/// <summary>Answers each request with one line on standard output.</summary>
/// <param name="Declarations">
/// The hash of what the project declares, or null when they were not asked for or are not enough to tell which mutants compile.
/// </param>
public sealed record Reply(CompileStatus Status, string? Detail = null, string? Declarations = null);
