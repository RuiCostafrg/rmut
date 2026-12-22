using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Rmut.TestHost;

/// <summary>
/// Finds code that can change process-wide state which the host can neither restore nor observe.
/// Such a project must run each mutant in a fresh process.
/// </summary>
internal static class ProjectScan
{
    private static readonly Dictionary<string, string[]> Unsafe = new()
    {
        ["System.AppContext"] = ["SetSwitch", "SetData"],
        ["System.AppDomain"] = ["SetData"],
        ["System.ComponentModel.TypeDescriptor"] =
            ["AddAttributes", "AddProvider", "AddProviderTransparent", "AddEditorTable", "RemoveProvider"],
        ["System.Diagnostics.Process"] = ["set_PriorityClass", "set_ProcessorAffinity"],
        ["System.Net.Http.HttpClient"] = ["set_DefaultProxy"],
        ["System.Net.ServicePointManager"] = ["*"],
        ["System.Net.WebRequest"] = ["RegisterPrefix", "set_DefaultWebProxy", "set_DefaultCachePolicy"],
        ["System.Runtime.GCSettings"] = ["set_LatencyMode", "set_LargeObjectHeapCompactionMode"],
        ["System.Runtime.InteropServices.NativeLibrary"] = ["*"],
        ["System.Runtime.InteropServices.PosixSignalRegistration"] = ["*"],
        ["System.Runtime.Loader.AssemblyLoadContext"] = ["get_Default"],
        ["System.Text.Encoding"] = ["RegisterProvider"],
        ["System.Text.RegularExpressions.Regex"] = ["set_CacheSize"],
        // These load into the default context, which never unloads.
        ["System.Reflection.Assembly"] = ["LoadFrom", "UnsafeLoadFrom"]
    };

    public static string? FindUnsafe(string testAssembly)
    {
        foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(testAssembly)!, "*.dll").Order(StringComparer.Ordinal))
        {
            if (FrameworkContext.IsFramework(Path.GetFileNameWithoutExtension(path)) || IsToolOnly(path))
                continue;
            if (FindUnsafeInFile(path) is { } reason)
                return $"{Path.GetFileName(path)} {reason}";
        }

        return null;
    }

    // Packages for test runs copy these next to the tests, but only the VSTest processes load them.
    private static bool IsToolOnly(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return name.Equals("testhost", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("testadapter", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("nunit.engine", StringComparison.OrdinalIgnoreCase) ||
            name is "testcentric.engine.metadata" or "Microsoft.ApplicationInsights";
    }

    private static string? FindUnsafeInFile(string path)
    {
        using var stream = File.OpenRead(path);
        using var image = new PEReader(stream);
        if (!image.HasMetadata)
            return null;

        var metadata = image.GetMetadataReader();
        if (metadata.GetTableRowCount(TableIndex.ImplMap) != 0)
            return "calls native code";
        if ((image.PEHeaders.CorHeader!.Flags & CorFlags.ILOnly) == 0 && image.PEHeaders.CorHeader.ManagedNativeHeaderDirectory.Size == 0)
            return "contains native code";

        foreach (var handle in metadata.MemberReferences)
        {
            var member = metadata.GetMemberReference(handle);
            if (member.Parent.Kind != HandleKind.TypeReference)
                continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
            var typeName = $"{metadata.GetString(type.Namespace)}.{metadata.GetString(type.Name)}";
            var memberName = metadata.GetString(member.Name);
            if (Unsafe.TryGetValue(typeName, out var members) && (members[0] == "*" || members.Contains(memberName)))
                return $"uses {typeName}.{memberName}";
        }

        return null;
    }
}
