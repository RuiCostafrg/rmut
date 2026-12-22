using System.Reflection;
using System.Reflection.Emit;
using Xunit;

namespace Rmut.TestHost.Tests;

public sealed class ProjectScanTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("rmut-scan-");

    [Theory]
    [InlineData(typeof(AppContext), nameof(AppContext.SetSwitch), "uses System.AppContext.SetSwitch")]
    [InlineData(typeof(Assembly), nameof(Assembly.LoadFrom), "uses System.Reflection.Assembly.LoadFrom")]
    [InlineData(typeof(Math), nameof(Math.Max), null)]
    public void FindsCallsThatChangeTheProcess(Type type, string method, string? expected)
    {
        var path = Emit("Project", code => code.Emit(OpCodes.Call, type.GetMethods().First(member => member.Name == method)));

        Assert.Equal(expected is null ? null : $"Project.dll {expected}", ProjectScan.FindUnsafe(path));
    }

    public void Dispose() => directory.Delete(recursive: true);

    private string Emit(string name, Action<ILGenerator> define)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        var type = assembly.DefineDynamicModule(name).DefineType("Code", TypeAttributes.Public);
        var code = type.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static).GetILGenerator();
        define(code);
        code.Emit(OpCodes.Ret);
        type.CreateType();
        var path = Path.Combine(directory.FullName, $"{name}.dll");
        assembly.Save(path);
        return path;
    }
}
