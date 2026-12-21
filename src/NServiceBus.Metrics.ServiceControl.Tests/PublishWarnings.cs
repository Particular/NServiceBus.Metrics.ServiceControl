#nullable enable

namespace NServiceBus.Metrics.ServiceControl.Tests;

using System;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;

static partial class PublishWarnings
{
    public static void AssertNoWarnings(string output) =>
        Assert.That(FindWarnings(output), Is.Empty, "The publish emitted IL warnings.");

    // The referenced Core alpha does not contain https://github.com/Particular/NServiceBus/pull/8115, which fixes IL2057.
    public static string[] FindWarnings(string output) =>
        [.. Find(output, WarningCode()).Where(line => !(CoreWarning().IsMatch(line) && WarningCode().Match(line).Groups["code"].Value == "IL2057"))];

    public static void AssertNoComponentWarnings(string output) =>
        Assert.That(FindComponentWarnings(output), Is.Empty, "NServiceBus.Metrics.ServiceControl emitted trim or Native AOT warnings.");

    public static string[] FindComponentWarnings(string output) => Find(output, ComponentWarning());

    public static string[] FindConsumerWarnings(string output, string[] projectDirectories, params string[] warningCodes) =>
        [.. Lines(output).Where(line =>
        {
            var file = WarningFilePath().Match(line);
            var warning = WarningCode().Match(line);
            return file.Success && warning.Success && warningCodes.Contains(warning.Groups["code"].Value, StringComparer.OrdinalIgnoreCase)
                && projectDirectories.Any(directory => IsInDirectory(file.Groups["path"].Value, directory));
        }).Distinct()];

    static bool IsInDirectory(string path, string directory)
    {
        var comparison = directory.Contains('\\') ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return NormalizePath(path).StartsWith(NormalizePath(directory).TrimEnd('/') + "/", comparison);
    }

    static string[] Find(string output, Regex warning) => [.. Lines(output).Where(line => warning.IsMatch(line)).Distinct()];

    static string[] Lines(string output) => output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

    // On macOS the compiler can resolve the /var symlink in a temporary project path.
    static string NormalizePath(string path) =>
        path.StartsWith("/private/var/", StringComparison.Ordinal) ? path["/private".Length..] : path.Replace('\\', '/');

    [GeneratedRegex(@"warning (?<code>IL\d{4}):", RegexOptions.IgnoreCase)]
    private static partial Regex WarningCode();

    [GeneratedRegex(@"^\s*(?<path>.+?)\(\d+(,\d+)*\): ")]
    private static partial Regex WarningFilePath();

    // ILLink can report a Core member without a source location or attribute it to a source package.
    [GeneratedRegex("""
        (?:
            (?:\bNServiceBus\.Core(?:[/\\]|\.dll\b)|fastexpressioncompiler\.internal\.src|particular\.licensing\.sources)
            .*? warning\s IL[23]\d{3}:
          | ^\s* (?:NServiceBus\.(?!Metrics)|FastExpressionCompiler\.|Particular\.Licensing\.) .*? :\s*
            (?:(?:Trim|AOT)\s analysis\s)? warning\s IL[23]\d{3}:
          | warning\s IL[23]\d{3}: \s* (?:(?:Method|Field|Type)\s+'?)?
            (?:NServiceBus\.(?!Metrics)|FastExpressionCompiler\.|Particular\.Licensing\.|Assembly\s 'NServiceBus\.Core')
        )
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex CoreWarning();

    // ILLink can report a component member without a source location; the component's public extensions live in the NServiceBus namespace.
    [GeneratedRegex("""
        (?:
            (?:[/\\]src[/\\]NServiceBus\.Metrics\.ServiceControl[/\\]|\bNServiceBus\.Metrics\.ServiceControl\.dll\b)
            .*? warning\s IL[23]\d{3}:
          | ^\s* NServiceBus\.(?:Metrics\.ServiceControl\.|MetricsOptionsExtensions\b) .*? :\s*
            (?:(?:Trim|AOT)\s analysis\s)? warning\s IL[23]\d{3}:
          | warning\s IL[23]\d{3}: \s* (?:(?:Method|Field|Type)\s+'?)?
            (?:NServiceBus\.Metrics\.ServiceControl\.|NServiceBus\.MetricsOptionsExtensions\b|Assembly\s 'NServiceBus\.Metrics\.ServiceControl')
        )
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex ComponentWarning();
}
