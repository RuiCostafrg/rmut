using System.Reflection.Metadata;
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

    /// <summary>Names the assemblies that a file refers to.</summary>
    public static string[] References(string path)
    {
        using var stream = File.OpenRead(path);
        using var image = new PEReader(stream);
        if (!image.HasMetadata)
            return [];
        var metadata = image.GetMetadataReader();
        return [.. metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))];
    }

    public static bool UsesType(string path, string space, string name)
    {
        using var stream = File.OpenRead(path);
        using var image = new PEReader(stream);
        var metadata = image.GetMetadataReader();
        return metadata.TypeReferences.Select(metadata.GetTypeReference).Any(type =>
            metadata.GetString(type.Name) == name && metadata.GetString(type.Namespace) == space);
    }

    public static string? FindUnsafe(string path)
    {
        using var stream = File.OpenRead(path);
        using var image = new PEReader(stream);
        if (!image.HasMetadata)
            return null;

        var metadata = image.GetMetadataReader();
        if ((image.PEHeaders.CorHeader!.Flags & CorFlags.ILOnly) == 0 && image.PEHeaders.CorHeader.ManagedNativeHeaderDirectory.Size == 0)
            return $"{Path.GetFileName(path)} contains native code";

        foreach (var handle in metadata.MemberReferences)
        {
            var member = metadata.GetMemberReference(handle);
            if (member.Parent.Kind != HandleKind.TypeReference)
                continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
            var typeName = $"{metadata.GetString(type.Namespace)}.{metadata.GetString(type.Name)}";
            var memberName = metadata.GetString(member.Name);
            if (Unsafe.TryGetValue(typeName, out var members) && (members[0] == "*" || members.Contains(memberName)))
                return $"{Path.GetFileName(path)} uses {typeName}.{memberName}";
        }

        return null;
    }
}
