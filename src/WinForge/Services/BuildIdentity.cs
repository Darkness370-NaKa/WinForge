using System.Reflection;
using System.Text.RegularExpressions;

namespace WinForge.Services;

public sealed record BuildIdentity(Version Version, string? Commit)
{
    private static readonly Regex Pattern = new(
        @"^(?<version>\d+\.\d+\.\d+(?:\.\d+)?)(?:\+(?<commit>[0-9a-fA-F]{7,40}))?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static BuildIdentity Current
    {
        get
        {
            var assembly = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
            var value = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return Parse(value, assembly.GetName().Version ?? new Version(0, 0, 0));
        }
    }

    public static BuildIdentity Parse(string? informationalVersion, Version? fallbackVersion = null)
    {
        var match = Pattern.Match(informationalVersion?.Trim() ?? "");
        if (!match.Success || !Version.TryParse(match.Groups["version"].Value, out var version))
            return new BuildIdentity(fallbackVersion ?? new Version(0, 0, 0), null);

        return new BuildIdentity(version,
            match.Groups["commit"].Success ? match.Groups["commit"].Value.ToLowerInvariant() : null);
    }

    public bool IsNewerThan(BuildIdentity installed)
    {
        var comparison = Version.CompareTo(installed.Version);
        return comparison > 0 ||
               (comparison == 0 && !string.Equals(Commit, installed.Commit, StringComparison.OrdinalIgnoreCase));
    }

    public string DisplayVersion => Version.ToString(3);
    public string DisplayBuild => string.IsNullOrWhiteSpace(Commit)
        ? DisplayVersion
        : $"{DisplayVersion} ({Commit[..Math.Min(7, Commit.Length)]})";
}
