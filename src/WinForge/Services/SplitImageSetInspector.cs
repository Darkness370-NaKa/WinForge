using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace WinForge.Services;

public static partial class SplitImageSetInspector
{
    public static IReadOnlyList<string> GetParts(string sourcesDirectory, string baseName = "install")
    {
        if (!Directory.Exists(sourcesDirectory))
            throw new DirectoryNotFoundException($"Каталог sources не найден: {sourcesDirectory}");

        var parts = GetPartsIfPresent(sourcesDirectory, baseName);
        if (parts.Count == 0)
            throw new FileNotFoundException(
                $"Не найден первый файл {baseName}.swm.",
                Path.Combine(sourcesDirectory, $"{baseName}.swm"));
        return parts;
    }

    public static IReadOnlyList<string> GetPartsIfPresent(string sourcesDirectory, string baseName = "install")
    {
        if (!Directory.Exists(sourcesDirectory))
            return [];

        var pattern = new Regex(
            $"^{Regex.Escape(baseName)}(?<number>[0-9]*)\\.swm$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        var parts = new List<(int Number, string Path)>();
        foreach (var path in Directory.EnumerateFiles(sourcesDirectory, "*.swm", SearchOption.TopDirectoryOnly))
        {
            var match = pattern.Match(Path.GetFileName(path));
            if (!match.Success)
                continue;

            var numberText = match.Groups["number"].Value;
            var number = string.IsNullOrEmpty(numberText)
                ? 1
                : int.Parse(numberText, CultureInfo.InvariantCulture);

            if (number < 1)
                throw new InvalidDataException($"Недопустимый номер части SWM: {Path.GetFileName(path)}");
            if (new FileInfo(path).Length == 0)
                throw new InvalidDataException($"Файл SWM пуст: {Path.GetFileName(path)}");

            parts.Add((number, path));
        }

        if (parts.Count == 0)
            return [];

        var ordered = parts.OrderBy(x => x.Number).ToList();
        if (ordered[0].Number != 1)
            throw new InvalidDataException($"Набор SWM неполный: отсутствует {baseName}.swm.");

        for (var index = 0; index < ordered.Count; index++)
        {
            var expected = index + 1;
            if (ordered[index].Number != expected)
                throw new InvalidDataException(
                    $"Набор SWM неполный: ожидался файл {baseName}{expected}.swm, найден {Path.GetFileName(ordered[index].Path)}.");
        }

        return ordered.Select(x => x.Path).ToList();
    }

    public static string GetWildcardPath(string sourcesDirectory, string baseName = "install") =>
        Path.Combine(sourcesDirectory, $"{baseName}*.swm");
}
