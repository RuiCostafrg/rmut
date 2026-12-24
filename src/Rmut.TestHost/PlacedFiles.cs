using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Rmut.TestHost;

/// <summary>
/// Puts the files of a mutant, or the original ones, into the working copy. The path of an assembly stays the same for
/// every mutant, so this also checks that a run used the file that was put there and not an earlier one.
/// </summary>
internal sealed class PlacedFiles(string root)
{
    // Without the extension, the file name of an assembly is its name.
    private readonly Dictionary<string, Guid> modules = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns the full paths of the files.</summary>
    public string[] Place(Dictionary<string, string> files)
    {
        foreach (var (relative, source) in files)
        {
            var target = Path.Combine(root, relative);
            // An assembly can still be mapped into this process, so give the path a new file instead of writing to the old one.
            var staged = target + ".rmut";
            File.Copy(source, staged, overwrite: true);
            File.Move(staged, target, overwrite: true);
            if (Path.GetExtension(target).Equals(".dll", StringComparison.OrdinalIgnoreCase))
                modules[Path.GetFileNameWithoutExtension(target)] = ReadModule(target);
        }
        return [.. files.Keys.Select(relative => Path.Combine(root, relative))];
    }

    /// <summary>
    /// Names a loaded assembly that is not the one put in place. A run that loads no assembly of that name, from
    /// anywhere, does not depend on it.
    /// </summary>
    public string? FindOther()
    {
        if (modules.Count == 0)
            return null;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!assembly.IsDynamic && assembly.GetName().Name is { } name && modules.TryGetValue(name, out var expected) &&
                assembly.ManifestModule.ModuleVersionId != expected)
                return name;
        }
        return null;
    }

    private static Guid ReadModule(string path)
    {
        using var image = new PEReader(File.OpenRead(path));
        var metadata = image.GetMetadataReader();
        return metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
    }
}
