using System.Collections;
using System.Text.Json;

namespace Rmut.Cli;

/// <summary>
/// The manifest of <c>--cache-inputs</c>. Everything that reuses an earlier result reads it here, so that they all agree on
/// what counts as an input. Its text is part of every fingerprint, so another manifest never matches an earlier result.
/// </summary>
/// <param name="ExternalInputs">The files and directories outside the workspace that the build or the tests read.</param>
/// <param name="IgnoredVariables">The environment variables that the user says neither the build nor the tests depend on.</param>
internal sealed record CacheInputs(string[] ExternalInputs, string[] IgnoredVariables)
{
    private sealed record Manifest(bool Complete, string[]? ExternalInputs);

    private const string IgnoredField = "ignoredVariables";

    private static readonly StringComparer NameComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // These decide which tools, packages, settings and libraries the build and the tests use, and where they find them.
    private static readonly string[] NeverIgnored = ["PATH", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "XDG_CONFIG_HOME",
        "XDG_DATA_HOME", "TMPDIR", "TEMP", "TMP", "Configuration", "Platform", .. OriginalBuildGuard.ImportOverrides];
    private static readonly string[] NeverIgnoredPrefixes = ["DOTNET_", "MSBUILD", "NUGET_", "RMUT_", "COMPlus_", "CORECLR_",
        "COREHOST_", "VSTEST_", "LD_", "DYLD_", OriginalBuildGuard.Property];

    /// <summary>Returns null when the manifest does not list every input. Throws when it ignores a variable that it may not.</summary>
    public static CacheInputs? Parse(string json) =>
        JsonSerializer.Deserialize<Manifest>(json, JsonSerializerOptions.Web) is { Complete: true, ExternalInputs: { } inputs } &&
        !inputs.Any(string.IsNullOrWhiteSpace)
            ? new(inputs, ReadIgnoredVariables(json)) : null;

    /// <summary>
    /// Returns the variables that the options of a run ignore, so that a mistake in them stops the run at once. Other
    /// problems of the manifest only prevent the reuse of earlier results, which then says so.
    /// </summary>
    public static string[] ReadIgnoredVariables(RunOptions options)
    {
        if ((options.RunRecord?.InputsPath ?? options.OutcomeCache?.InputsPath ?? options.ProjectArtifacts?.InputsPath) is not { } path)
            return [];
        string json;
        try
        {
            json = File.ReadAllText(path);
            using var _ = JsonDocument.Parse(json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
        try
        {
            return ReadIgnoredVariables(json);
        }
        catch (IOException ex)
        {
            throw new IOException($"{path}: {ex.Message}", ex);
        }
    }

    private static string[] ReadIgnoredVariables(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            return [];
        var ignored = new List<string>();
        foreach (var field in document.RootElement.EnumerateObject()
                     .Where(field => field.Name.Equals(IgnoredField, StringComparison.OrdinalIgnoreCase)))
        {
            if (field.Value.ValueKind != JsonValueKind.Array ||
                field.Value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
                throw new IOException($"\"{IgnoredField}\" must be an array of names.");
            foreach (var name in field.Value.EnumerateArray().Select(item => item.GetString()!))
            {
                if (name.Length == 0 || name.Any(character => char.IsWhiteSpace(character) || character is '=' or '*' or '?'))
                    throw new IOException($"\"{IgnoredField}\" has \"{name}\", but it needs the exact name of a variable, without wildcards.");
                if (NeverIgnored.Contains(name, StringComparer.OrdinalIgnoreCase) ||
                    NeverIgnoredPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException($"\"{IgnoredField}\" has {name}, which can change the build or the tests. Rmut never ignores it.");
                ignored.Add(name);
            }
        }
        return [.. ignored.Distinct(NameComparer)];
    }

    /// <summary>The environment variables that count as inputs, in a fixed order.</summary>
    public IEnumerable<(string Name, string Value)> Variables() => Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
        .Select(variable => (Name: (string)variable.Key, Value: (string)variable.Value!))
        .Where(variable => !IgnoredVariables.Contains(variable.Name, NameComparer))
        .OrderBy(variable => variable.Name, StringComparer.Ordinal);
}
