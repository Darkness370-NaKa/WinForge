using System.Globalization;
using System.IO;
using System.Security.Principal;
using System.Text.RegularExpressions;
using WinForge.Models;

namespace WinForge.Services;

public sealed class DismService(CommandRunner runner)
{
    private static string DismPath => Path.Combine(Environment.SystemDirectory, "dism.exe");

    public static bool IsAdministrator
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public static void EnsureAdministrator()
    {
        if (!IsAdministrator)
            throw new InvalidOperationException(
                "Для обслуживания образов Windows нужны права администратора. Закройте WinForge и запустите его через «Запуск от имени администратора».");
    }

    public async Task<IReadOnlyList<WindowsImageInfo>> GetImageInfoAsync(
        string imageFile,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(imageFile))
            throw new FileNotFoundException("Файл install.wim / install.esd не найден.", imageFile);

        var result = await runner.RunAsync(DismPath,
            ["/English", "/Get-WimInfo", $"/WimFile:{imageFile}"],
            cancellationToken: cancellationToken);

        result.EnsureSuccess("Чтение сведений об образе DISM");
        var images = ParseImageInfo(result.StandardOutput);

        if (images.Count == 0)
            throw new InvalidDataException(
                "DISM не вернул список редакций. Убедитесь, что install.wim или install.esd не повреждён.");

        return images;
    }

    public async Task ExportImageAsync(
        string sourceFile,
        int sourceIndex,
        string destinationWim,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationWim)!);
        if (File.Exists(destinationWim))
            File.Delete(destinationWim);

        log?.Invoke($"Экспорт редакции #{sourceIndex} в рабочий WIM...");
        var result = await runner.RunAsync(DismPath,
        [
            "/Export-Image",
            $"/SourceImageFile:{sourceFile}",
            $"/SourceIndex:{sourceIndex}",
            $"/DestinationImageFile:{destinationWim}",
            "/Compress:max",
            "/CheckIntegrity"
        ], cancellationToken: cancellationToken);

        result.EnsureSuccess("Экспорт ESD/WIM в рабочий WIM");
    }

    public async Task MountImageAsync(
        string wimFile,
        int index,
        string mountDirectory,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAdministrator();
        Directory.CreateDirectory(mountDirectory);

        log?.Invoke($"Монтирование образа (индекс {index}) через DISM...");
        var result = await runner.RunAsync(DismPath,
        [
            "/Mount-Image",
            $"/ImageFile:{wimFile}",
            $"/Index:{index}",
            $"/MountDir:{mountDirectory}",
            "/CheckIntegrity"
        ], cancellationToken: cancellationToken);

        result.EnsureSuccess("Монтирование образа Windows");
    }

    public async Task AddDriverAsync(
        string mountDirectory,
        string driverPath,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAdministrator();

        var isDirectory = Directory.Exists(driverPath);
        if (!isDirectory &&
            (!File.Exists(driverPath) || !string.Equals(Path.GetExtension(driverPath), ".inf", StringComparison.OrdinalIgnoreCase)))
            throw new FileNotFoundException("Выберите существующую папку драйверов или INF-файл.", driverPath);

        if (isDirectory && !Directory.EnumerateFiles(driverPath, "*.inf", SearchOption.AllDirectories).Any())
            throw new InvalidDataException($"В папке не найдены INF-драйверы: {driverPath}");

        var displayName = isDirectory ? Path.GetFileName(driverPath) : Path.GetFileName(driverPath);
        log?.Invoke(isDirectory
            ? $"Рекурсивная интеграция INF-драйверов из папки: {driverPath}"
            : $"Интеграция драйвера: {displayName}");

        var arguments = new List<string>
        {
            $"/Image:{mountDirectory}",
            "/Add-Driver",
            $"/Driver:{driverPath}"
        };
        if (isDirectory)
            arguments.Add("/Recurse");

        var result = await runner.RunAsync(DismPath, arguments, cancellationToken: cancellationToken);
        result.EnsureSuccess($"Интеграция драйверов {displayName}");
    }

    public async Task<IReadOnlyList<ProvisionedAppxPackage>> GetProvisionedAppxPackagesAsync(
        string mountDirectory,
        CancellationToken cancellationToken = default)
    {
        EnsureAdministrator();
        if (!Directory.Exists(mountDirectory))
            throw new DirectoryNotFoundException($"Папка смонтированного образа не найдена: {mountDirectory}");

        var result = await runner.RunAsync(DismPath,
            ["/English", $"/Image:{mountDirectory}", "/Get-ProvisionedAppxPackages"],
            cancellationToken: cancellationToken);
        result.EnsureSuccess("Получение списка предустановленных Appx-пакетов");

        return ParseProvisionedAppxPackages(result.StandardOutput);
    }

    public async Task RemoveProvisionedAppxPackageAsync(
        string mountDirectory,
        string packageName,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAdministrator();
        if (!Directory.Exists(mountDirectory))
            throw new DirectoryNotFoundException($"Папка смонтированного образа не найдена: {mountDirectory}");
        if (string.IsNullOrWhiteSpace(packageName) || packageName.Any(char.IsControl))
            throw new ArgumentException("Некорректное имя Appx-пакета.", nameof(packageName));

        log?.Invoke($"Удаление предустановленного Appx-пакета: {packageName}");
        var result = await runner.RunAsync(DismPath,
        [
            "/English",
            $"/Image:{mountDirectory}",
            "/Remove-ProvisionedAppxPackage",
            $"/PackageName:{packageName}"
        ], cancellationToken: cancellationToken);
        result.EnsureSuccess($"Удаление Appx-пакета {packageName}");
    }

    private static IReadOnlyList<ProvisionedAppxPackage> ParseProvisionedAppxPackages(string output)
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

    public async Task<IReadOnlyList<WindowsOptionalFeature>> GetOptionalFeaturesAsync(
        string mountDirectory,
        CancellationToken cancellationToken = default)
    {
        EnsureAdministrator();
        if (!Directory.Exists(mountDirectory))
            throw new DirectoryNotFoundException($"Папка смонтированного образа не найдена: {mountDirectory}");

        var result = await runner.RunAsync(DismPath,
            ["/English", $"/Image:{mountDirectory}", "/Get-Features"],
            cancellationToken: cancellationToken);
        result.EnsureSuccess("Получение списка дополнительных компонентов Windows");

        return ParseOptionalFeatures(result.StandardOutput);
    }

    public async Task SetOptionalFeatureAsync(
        string mountDirectory,
        string featureName,
        bool enable,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAdministrator();
        if (!Directory.Exists(mountDirectory))
            throw new DirectoryNotFoundException($"Папка смонтированного образа не найдена: {mountDirectory}");
        if (string.IsNullOrWhiteSpace(featureName) ||
            !Regex.IsMatch(featureName, @"^[A-Za-z0-9._-]+$"))
            throw new ArgumentException("Некорректное имя компонента Windows.", nameof(featureName));

        var arguments = new List<string>
        {
            "/English",
            $"/Image:{mountDirectory}",
            enable ? "/Enable-Feature" : "/Disable-Feature",
            $"/FeatureName:{featureName}",
            "/NoRestart"
        };
        if (enable)
            arguments.Add("/All");

        log?.Invoke(enable
            ? $"Включение компонента Windows: {featureName}"
            : $"Отключение компонента Windows: {featureName}");

        var result = await runner.RunAsync(DismPath, arguments, cancellationToken: cancellationToken);
        result.EnsureSuccess($"{(enable ? "Включение" : "Отключение")} компонента {featureName}");
    }

    public static IReadOnlyList<WindowsOptionalFeature> ParseOptionalFeatures(string output)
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

            features.Add(new WindowsOptionalFeature
            {
                Name = name,
                State = ReadField(block, "State") ?? "Unknown"
            });
        }

        return features
            .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.First())
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task UnmountImageAsync(
        string mountDirectory,
        bool commit,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAdministrator();
        log?.Invoke(commit
            ? "Сохранение изменений и размонтирование образа..."
            : "Отмена изменений и размонтирование образа...");

        var arguments = new List<string>
        {
            "/Unmount-Image",
            $"/MountDir:{mountDirectory}",
            commit ? "/Commit" : "/Discard"
        };

        if (commit)
            arguments.Add("/CheckIntegrity");

        var result = await runner.RunAsync(DismPath, arguments, cancellationToken: cancellationToken);
        result.EnsureSuccess(commit ? "Сохранение WIM" : "Отмена изменений WIM");
    }

    public async Task<bool> IsImageMountedAsync(
        string mountDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(mountDirectory))
            return false;

        var result = await runner.RunAsync(DismPath,
            ["/English", "/Get-MountedWimInfo"],
            cancellationToken: cancellationToken);

        if (result.ExitCode != 0)
            return false;

        var normalized = Path.GetFullPath(mountDirectory).TrimEnd(Path.DirectorySeparatorChar);
        return result.StandardOutput.Contains(normalized, StringComparison.OrdinalIgnoreCase);
    }

    private static List<WindowsImageInfo> ParseImageInfo(string output)
    {
        var matches = Regex.Matches(output,
            @"(?im)^\s*Index\s*:\s*(\d+)\s*$");

        var images = new List<WindowsImageInfo>();
        for (var i = 0; i < matches.Count; i++)
        {
            var start = matches[i].Index;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : output.Length;
            var block = output[start..end];

            var index = int.Parse(matches[i].Groups[1].Value, CultureInfo.InvariantCulture);
            var name = ReadField(block, "Name") ?? $"Windows Image {index}";
            var description = ReadField(block, "Description") ?? "";
            var sizeText = ReadField(block, "Size");
            long? size = null;

            if (!string.IsNullOrWhiteSpace(sizeText))
            {
                var sizeMatch = Regex.Match(sizeText, @"[\d,]+");
                if (sizeMatch.Success && long.TryParse(sizeMatch.Value.Replace(",", ""),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                    size = parsed;
            }

            images.Add(new WindowsImageInfo
            {
                Index = index,
                Name = name,
                Description = description,
                SizeBytes = size
            });
        }

        return images;
    }

    private static string? ReadField(string block, string field)
    {
        var match = Regex.Match(block, $@"(?im)^\s*{Regex.Escape(field)}\s*:\s*(.*?)\s*$");
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }
}
