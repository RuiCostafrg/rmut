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
        var others = new List<ProjectCompiler>();
        Send(Guarded(Open));
        while (compiler is not null && Console.ReadLine() is { } line)
        {
            if (line.StartsWith(CopiesRequest.Prefix, StringComparison.Ordinal))
                Send(others.Count != 0 ? new CopiesReply("The project is built for several target frameworks.", []) : compiler.CompileCopies(JsonSerializer.Deserialize<CopiesRequest>(line.AsSpan(CopiesRequest.Prefix.Length))!));
            else
                Send(Guarded(() => Compile(JsonSerializer.Deserialize<CompileRequest>(line)!)));
        }

        Reply Open()
        {
            if (ProjectCompiler.Open(open, out var tested) is { } reason)
                return new Reply(CompileStatus.Unsupported, reason);
            foreach (var arguments in open.OtherTargets ?? [])
            {
                if (ProjectCompiler.Open(open with { Arguments = arguments }, out var other) is { } refusal)
                    return new Reply(CompileStatus.Unsupported, $"Another target framework: {refusal}");
                others.Add(other!);
            }
            compiler = tested;
            // The hash covers one target framework, and a mutant must compile for all of them.
            return new Reply(CompileStatus.Emitted, Declarations: open.Declarations && others.Count == 0 ? tested!.HashDeclarations() : null);
        }

        Reply Compile(CompileRequest request)
        {
            var reply = compiler!.Compile(request);
            for (var i = 0; i < others.Count && reply.Status == CompileStatus.Emitted; i++)
                reply = others[i].Compile(request with
                {
                    Assembly = CompileRequest.ForTarget(request.Assembly, i + 1),
                    Symbols = CompileRequest.ForTarget(request.Symbols, i + 1)
                });
            return reply;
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
