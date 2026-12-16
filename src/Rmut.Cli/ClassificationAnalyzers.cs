using System.Security.Cryptography;

namespace Rmut.Cli;

// Only for production compile-only replay. The original, switched and
// downstream builds retain the complete analyzer and generator inventory.
internal static class ClassificationAnalyzers
{
    // SonarAnalyzer.CSharp 10.36.0.15337: 474 C# descriptors, no default
    // errors, generators or suppressors. Unknown binaries must run normally.
    private const string SonarHash = "29D70EB7715C7F13F86F9A0C5E9215A0F104E4AD41B3E4CE6BF278260B2D13BB";

    internal static string[] Select(string directory, string[] arguments, Func<string, bool> sdkAnalyzer) =>
        Select(directory, arguments, sdkAnalyzer, IsVerifiedBinary);

    private static bool IsVerifiedBinary(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)) == SonarHash;
    }

    internal static string[] Select(string directory, string[] arguments, Func<string, bool> sdkAnalyzer,
        Func<string, bool> verifiedBinary)
    {
        try
        {
            string? candidate = null;
            foreach (var argument in arguments)
            {
                if (argument.StartsWith("/features:", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (argument.StartsWith('@') || argument.Contains('"') ||
                    argument.StartsWith('-') || argument.StartsWith("/ruleset", StringComparison.OrdinalIgnoreCase) ||
                    argument.StartsWith("/additionalfile", StringComparison.OrdinalIgnoreCase) ||
                    (argument.StartsWith("/warnaserror", StringComparison.OrdinalIgnoreCase) &&
                     argument is not ("/warnaserror-" or "/warnaserror+:NU1605,SYSLIB0011")))
                    return arguments;

                if (argument.StartsWith("/analyzerconfig:", StringComparison.OrdinalIgnoreCase))
                {
                    var path = Path.GetFullPath(argument["/analyzerconfig:".Length..], directory);
                    if (File.ReadAllText(path).Contains("error", StringComparison.OrdinalIgnoreCase))
                        return arguments;
                }
                else if (argument.StartsWith("/analyzer:", StringComparison.OrdinalIgnoreCase))
                {
                    var path = Path.GetFullPath(argument["/analyzer:".Length..], directory);
                    if (sdkAnalyzer(path))
                        continue;
                    if (candidate is not null || Path.GetFileName(path) != "SonarAnalyzer.CSharp.dll")
                        return arguments;
                    if (!verifiedBinary(path))
                        return arguments;
                    candidate = argument;
                }
                else if (argument.StartsWith("/a:", StringComparison.OrdinalIgnoreCase))
                    return arguments;
            }

            return candidate is null ? arguments : arguments.Where(arg => arg != candidate).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return arguments;
        }
    }
}
