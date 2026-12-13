using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Rmut.Cli;

// Only between isolated compiler requests. A test run or an unexpected tree
// always requires a new copy. The immutable snapshot is never linked or moved.
internal sealed class CompileReset
{
    private readonly Dictionary<string, Entry> files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UnixFileMode> directories = new(StringComparer.Ordinal);
    private sealed record Entry(string Original, long Length, DateTime Written, UnixFileMode Mode, byte[] Hash);

    // Linux statx has the same 256-byte layout on all supported Linux ABIs.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Stat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Statx(int directory, string path, int flags, uint mask, out Stat stat);

    private static bool IsPrivateFile(string path)
    {
        const int currentDirectory = -100, noFollow = 0x100;
        const uint typeModeAndLinkCount = 0x07;
        const ushort typeMask = 0xF000, regularFile = 0x8000;
        return Statx(currentDirectory, path, noFollow, typeModeAndLinkCount, out var stat) == 0 &&
            (stat.Mask & typeModeAndLinkCount) == typeModeAndLinkCount &&
            (stat.Mode & typeMask) == regularFile && stat.Links == 1;
    }

    private static byte[] Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }

    public CompileReset(string snapshot, CancellationToken cancellation)
    {
        foreach (var item in new DirectoryInfo(snapshot).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            cancellation.ThrowIfCancellationRequested();
            var name = Path.GetRelativePath(snapshot, item.FullName);
            if (item is FileInfo file)
                files.Add(name, new Entry(file.FullName, file.Length, file.LastWriteTimeUtc,
                    file.UnixFileMode, Digest(file.FullName)));
            else
                directories.Add(name, item.UnixFileMode);
        }
    }

    public bool TryRestore(string root, CancellationToken cancellation)
    {
        var changed = new HashSet<string>(files.Keys, StringComparer.Ordinal);
        var seen = 0;
        bool Visit(DirectoryInfo directory)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                cancellation.ThrowIfCancellationRequested();
                var name = Path.GetRelativePath(root, item.FullName);
                if (item is DirectoryInfo child)
                {
                    if (!directories.TryGetValue(name, out var mode) || child.UnixFileMode != mode || !Visit(child))
                        return false;
                    seen++;
                    continue;
                }
                if (!files.TryGetValue(name, out var expected) || !IsPrivateFile(item.FullName))
                    return false;
                var file = (FileInfo)item;
                if (file.Length == expected.Length && file.LastWriteTimeUtc == expected.Written &&
                    file.UnixFileMode == expected.Mode && expected.Hash.AsSpan().SequenceEqual(Digest(file.FullName)))
                    changed.Remove(name);
            }
            return true;
        }

        if (!Visit(new DirectoryInfo(root)) || seen != directories.Count)
            return false;
        foreach (var name in changed)
        {
            cancellation.ThrowIfCancellationRequested();
            var target = Path.Combine(root, name);
            File.Delete(target);
            File.Copy(files[name].Original, target);
        }
        return true;
    }
}
