using System.Security.Cryptography;

namespace Rmut.Cli;

// Compile-only replay. Original and switched builds retain every analyzer.
internal static class ClassificationAnalyzers
{
    // SonarAnalyzer.CSharp 10.36.0.15337: 474 C# descriptors, no default
    // errors, generators or suppressors. Unknown binaries must run normally.
    private const string SonarHash = "29D70EB7715C7F13F86F9A0C5E9215A0F104E4AD41B3E4CE6BF278260B2D13BB";

    internal static string[] Select(string directory, string[] arguments, Func<string, bool> sdkAnalyzer) =>
        Select(directory, arguments, sdkAnalyzer, IsVerifiedBinary);

    // Keep xUnit 1.18 analyzers in the test compilation. Only these known
    // binaries may accompany the verified Sonar analyzer outside the SDK.
    internal static string[] SelectDownstream(string directory, string[] arguments, Func<string, bool> sdkAnalyzer) =>
        Select(directory, arguments, path => sdkAnalyzer(path) || KnownXunit(path), IsVerifiedBinary);

    private static bool KnownXunit(string path)
    {
        var expected = Path.GetFileName(path) switch
        {
            "xunit.analyzers.dll" => "745A1E796A537E8623E1E472744CE67F36143FC80B1399509627217C2A1819E4",
            "xunit.analyzers.fixes.dll" => "012FC73B9981445B57CC1A4B5DFEE578489A71885E5550C4848B7E20E6C58E60",
            _ => null
        };
        if (expected is null) return false;
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)) == expected;
    }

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
