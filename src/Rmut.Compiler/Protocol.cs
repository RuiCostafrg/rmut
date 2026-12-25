namespace Rmut.Compiler;

/// <summary>
/// The first line on standard input. <paramref name="Compiler"/> is the directory with the compiler that built the
/// project, and <paramref name="Arguments"/> are the ones that MSBuild gave it.
/// </summary>
public sealed record OpenRequest(string Compiler, string Directory, string[] Arguments);

/// <summary>Every later line. Compiles the project with <paramref name="Content"/> in place of one source file.</summary>
public sealed record CompileRequest(string Source, string Content, string Assembly, string Symbols);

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
public sealed record Reply(CompileStatus Status, string? Detail = null);
