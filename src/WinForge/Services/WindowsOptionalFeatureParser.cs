using System.Text.RegularExpressions;
using WinForge.Models;

namespace WinForge.Services;

public static class WindowsOptionalFeatureParser
{
    public static IReadOnlyList<WindowsOptionalFeature> Parse(string output)
    {
        var matches = Regex.Matches(output, @"(?im)^\s*Feature Name\s*:\s*(.+?)\s*$");
        var features = new List<WindowsOptionalFeature>();

        for (var i = 0; i < matches.Count; i++)
        {
            var start = matches[i].Index;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : output.Length;
            var block = output[start..end];
            var name = matches[i].Groups[1].Value.Trim();
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var stateMatch = Regex.Match(block, @"(?im)^\s*State\s*:\s*(.*?)\s*$");
            features.Add(new WindowsOptionalFeature
            {
                Name = name,
                State = stateMatch.Success ? stateMatch.Groups[1].Value.Trim() : "Unknown"
            });
        }

        return features
            .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.First())
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
