using System.Text.Json;

namespace Rmut.Compiler;

// Program must set up the assembly loading before the runtime prepares a method that uses the compiler.
internal static class Server
{
    public static void Run(OpenRequest open)
    {
        // An analyzer or generator may print, and its text must not end up among the replies.
        var replies = Console.Out;
        Console.SetOut(TextWriter.Null);

        ProjectCompiler? compiler = null;
        Send(Guarded(() => ProjectCompiler.Open(open, out compiler) is { } reason
            ? new Reply(CompileStatus.Unsupported, reason)
            : new Reply(CompileStatus.Emitted, Declarations: open.Declarations ? compiler!.HashDeclarations() : null)));
        while (compiler is not null && Console.ReadLine() is { } line)
        {
            if (line.StartsWith(CopiesRequest.Prefix, StringComparison.Ordinal))
                Send(compiler.CompileCopies(JsonSerializer.Deserialize<CopiesRequest>(line.AsSpan(CopiesRequest.Prefix.Length))!));
            else
                Send(Guarded(() => compiler.Compile(JsonSerializer.Deserialize<CompileRequest>(line)!)));
        }

        void Send<T>(T reply)
        {
            replies.WriteLine(JsonSerializer.Serialize(reply));
            replies.Flush();
        }
    }

    // Whatever goes wrong here, a normal build can still answer.
    private static Reply Guarded(Func<Reply> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex)
        {
            return new Reply(CompileStatus.Unsupported, $"{ex.GetType().Name}: {ex.Message}");
        }
    }
}
