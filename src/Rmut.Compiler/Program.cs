using System.Runtime.Loader;
using System.Text.Json;
using Rmut.Compiler;

if (Console.ReadLine() is not { } first || JsonSerializer.Deserialize<OpenRequest>(first) is not { } open)
{
    Console.Error.WriteLine("Rmut starts this program itself.");
    return 2;
}

// Only the version that built the project produces the same bytes.
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    var path = Path.Combine(open.Compiler, name.Name + ".dll");
    return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
};
Server.Run(open);
return 0;
