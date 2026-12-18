using System.IO;
using WinForge.Models;
namespace WinForge.Services;
public sealed record WindowsUpdatePackagePlanItem(string Path, bool IsDirectory, int PackageCount);
public static class WindowsUpdatePackagePlanner
{
    public static IReadOnlyList<WindowsUpdatePackagePlanItem> CreatePlan(IEnumerable<WindowsUpdatePackage>? packages)
    {
        var enabled = (packages ?? []).Where(x => x is not null && x.IsEnabled).ToList();
        var plan = new List<WindowsUpdatePackagePlanItem>();
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var payloads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in enabled)
        {
            if (string.IsNullOrWhiteSpace(package.FilePath))
                throw new InvalidDataException("В очереди обновлений есть элемент без пути к CAB/MSU.");
            var fullPath = Path.GetFullPath(package.FilePath);
            if (!sources.Add(fullPath))
                throw new InvalidDataException($"Один и тот же источник обновления добавлен несколько раз: {fullPath}");
            if (File.Exists(fullPath))
            {
                if (!IsSupportedPackage(fullPath))
                    throw new InvalidDataException($"Поддерживаются только файлы .msu и .cab: {fullPath}");
                if (!payloads.Add(fullPath))
                    throw new InvalidDataException($"Пакет уже входит в другой элемент очереди: {fullPath}");
                plan.Add(new WindowsUpdatePackagePlanItem(fullPath, false, 1));
                continue;
            }
            if (!Directory.Exists(fullPath))
                throw new FileNotFoundException($"Файл или папка обновления не найдены: {fullPath}", fullPath);
            var members = EnumeratePackages(fullPath);
            if (members.Count == 0)
                throw new InvalidDataException($"В папке не найдены CAB/MSU пакеты (включая вложенные каталоги): {fullPath}");
            foreach (var member in members)
                if (!payloads.Add(member))
                    throw new InvalidDataException($"Пакет {member} уже включён в другой источник очереди. Не добавляйте одновременно папку и отдельные файлы из неё.");
            // Keep the folder intact as one DISM operation for checkpoint cumulative updates.
            plan.Add(new WindowsUpdatePackagePlanItem(fullPath, true, members.Count));
        }
        return plan;
    }
    public static bool IsSupportedPackage(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".cab", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".msu", StringComparison.OrdinalIgnoreCase);
    }
    private static IReadOnlyList<string> EnumeratePackages(string directory)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        return Directory.EnumerateFiles(directory, "*", options)
            .Where(IsSupportedPackage).Select(Path.GetFullPath)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
