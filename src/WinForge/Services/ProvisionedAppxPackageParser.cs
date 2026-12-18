using System.Text.RegularExpressions;
using WinForge.Models;

namespace WinForge.Services;

public static class ProvisionedAppxPackageParser
{
    public static IReadOnlyList<ProvisionedAppxPackage> Parse(string output)
    {
        var matches = Regex.Matches(output, @"(?im)^\s*PackageName\s*:\s*(.+?)\s*$");
        var packages = new List<ProvisionedAppxPackage>();

        for (var i = 0; i < matches.Count; i++)
        {
            var start = matches[i].Index;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : output.Length;
            var block = output[start..end];
            var packageName = matches[i].Groups[1].Value.Trim();
            if (string.IsNullOrWhiteSpace(packageName))
                continue;

            packages.Add(new ProvisionedAppxPackage
            {
                PackageName = packageName,
                DisplayName = ReadField(block, "DisplayName") ?? "",
                Version = ReadField(block, "Version") ?? "",
                Architecture = ReadField(block, "Architecture") ?? "",
                ResourceId = ReadField(block, "ResourceId") ?? ""
            });
        }

        return packages
            .GroupBy(x => x.PackageName, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.First())
            .OrderBy(x => x.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? ReadField(string block, string field)
    {
        var match = Regex.Match(block, $@"(?im)^\s*{Regex.Escape(field)}\s*:\s*(.*?)\s*$");
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }
}
