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
            throw new FileNotFoundException("Файл install.wim / install.esd / install.swm не найден.", imageFile);

        var result = await runner.RunAsync(DismPath,
            ["/English", "/Get-WimInfo", $"/WimFile:{imageFile}"],
            cancellationToken: cancellationToken);

        result.EnsureSuccess("Чтение сведений об образе DISM");
        var images = ParseImageInfo(result.StandardOutput, imageFile);

        if (images.Count == 0)
            throw new InvalidDataException(
                "DISM не вернул список редакций. Убедитесь, что install.wim, install.esd или install.swm не повреждён и что все части SWM находятся в одной папке.");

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


    public async Task ApplySplitImageAsync(
        string firstSwmPath,
        string swmFilePattern,
        int index,
        string applyDirectory,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAdministrator();
        if (!File.Exists(firstSwmPath))
            throw new FileNotFoundException("Первый файл install.swm не найден.", firstSwmPath);
        if (index < 1)
            throw new ArgumentOutOfRangeException(nameof(index));
        if (Directory.Exists(applyDirectory) && Directory.EnumerateFileSystemEntries(applyDirectory).Any())
            throw new IOException("Каталог применения SWM должен быть пустым.");

        Directory.CreateDirectory(applyDirectory);
        _ = SplitImageSetInspector.GetParts(Path.GetDirectoryName(firstSwmPath)!);
        log?.Invoke($"Применение разделённого образа SWM (индекс {index})...");
        var result = await runner.RunAsync(DismPath,
        [
            "/Apply-Image",
            $"/ImageFile:{firstSwmPath}",
            $"/SWMFile:{swmFilePattern}",
            $"/Index:{index}",
            $"/ApplyDir:{applyDirectory}",
            "/CheckIntegrity",
            "/Verify"
        ], cancellationToken: cancellationToken);
        result.EnsureSuccess("Применение разделённого SWM-образа");
    }

    public async Task CaptureImageAsync(
        string captureDirectory,
        string destinationWim,
        string imageName,
        string? description = null,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAdministrator();
        if (!Directory.Exists(captureDirectory))
            throw new DirectoryNotFoundException($"Каталог для создания WIM не найден: {captureDirectory}");
        if (string.IsNullOrWhiteSpace(imageName))
            throw new ArgumentException("Для нового WIM требуется имя редакции.", nameof(imageName));

        var fullDestination = Path.GetFullPath(destinationWim);
        Directory.CreateDirectory(Path.GetDirectoryName(fullDestination)!);
        if (File.Exists(fullDestination))
            throw new IOException($"Файл назначения уже существует: {fullDestination}");

        var temporaryWim = Path.Combine(
            Path.GetDirectoryName(fullDestination)!,
            $"{Path.GetFileNameWithoutExtension(fullDestination)}.{Guid.NewGuid():N}.capture.wim");
        try
        {
            log?.Invoke($"Создание редактируемого WIM из выбранной редакции: {imageName}");
            var arguments = new List<string>
            {
                "/Capture-Image",
                $"/ImageFile:{temporaryWim}",
                $"/CaptureDir:{Path.GetFullPath(captureDirectory)}",
                $"/Name:{imageName}",
                "/Compress:max",
                "/CheckIntegrity",
                "/Verify",
                "/EA"
            };
            if (!string.IsNullOrWhiteSpace(description))
                arguments.Add($"/Description:{description}");

            var result = await runner.RunAsync(DismPath, arguments, cancellationToken: cancellationToken);
            result.EnsureSuccess("Создание редактируемого WIM из SWM");
            if (!File.Exists(temporaryWim) || new FileInfo(temporaryWim).Length == 0)
                throw new InvalidOperationException("DISM завершился без ошибки, но итоговый WIM не создан.");

            File.Move(temporaryWim, fullDestination);
            log?.Invoke($"Создан рабочий WIM: {fullDestination}");
        }
        catch
        {
            if (File.Exists(temporaryWim))
                File.Delete(temporaryWim);
            throw;
        }
    }

    public async Task SplitImageAsync(
        string sourceWim,
        string destinationFirstSwm,
        int fileSizeMb,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAdministrator();
        if (!File.Exists(sourceWim))
            throw new FileNotFoundException("Исходный WIM не найден.", sourceWim);
        if (fileSizeMb is < 512 or > 3990)
            throw new ArgumentOutOfRangeException(nameof(fileSizeMb), "Для FAT32 задайте размер части от 512 до 3990 МБ.");

        var destinationDirectory = Path.GetDirectoryName(Path.GetFullPath(destinationFirstSwm))!;
        Directory.CreateDirectory(destinationDirectory);
        if (!Path.GetFileName(destinationFirstSwm).Equals("install.swm", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Имя первого разделённого файла должно быть install.swm.", nameof(destinationFirstSwm));
        if (SplitImageSetInspector.GetPartsIfPresent(destinationDirectory).Count > 0)
            throw new IOException("В целевом каталоге уже есть install*.swm. Существующие части не будут перезаписаны.");

        log?.Invoke($"Разделение install.wim на SWM-части до {fileSizeMb} МБ...");
        var result = await runner.RunAsync(DismPath,
        [
            "/Split-Image",
            $"/ImageFile:{Path.GetFullPath(sourceWim)}",
            $"/SWMFile:{Path.GetFullPath(destinationFirstSwm)}",
            $"/FileSize:{fileSizeMb}",
            "/CheckIntegrity"
        ], cancellationToken: cancellationToken);
        result.EnsureSuccess("Разделение WIM на SWM");
        var parts = SplitImageSetInspector.GetParts(destinationDirectory);
        const long Fat32MaximumFileBytes = 4L * 1024 * 1024 * 1024 - 1;
        var oversizedParts = parts
            .Where(path => new FileInfo(path).Length > Fat32MaximumFileBytes)
            .ToList();
        if (oversizedParts.Count > 0)
        {
            foreach (var part in parts)
            {
                try { File.Delete(part); }
                catch { /* Preserve the original DISM error and report below. */ }
            }
            throw new InvalidDataException(
                "DISM создал часть SWM больше максимального размера FAT32: " +
                string.Join(", ", oversizedParts.Select(path => Path.GetFileName(path))));
        }
        log?.Invoke($"Создано SWM-файлов: {parts.Count}. Все части помещаются в лимит FAT32.");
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

    public async Task AddOperatingSystemPackageAsync(
        string mountDirectory,
        string packagePath,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAdministrator();
        if (!Directory.Exists(mountDirectory))
            throw new DirectoryNotFoundException($"Папка смонтированного образа не найдена: {mountDirectory}");
        var package = WindowsUpdatePackagePlanner.CreatePlan(
            [new WindowsUpdatePackage { FilePath = packagePath }]).Single();
        log?.Invoke(package.IsDirectory
            ? $"Интеграция набора Windows Update ({package.PackageCount} CAB/MSU): {package.Path}"
            : $"Интеграция пакета Windows Update: {Path.GetFileName(package.Path)}");
        var result = await runner.RunAsync(DismPath,
        [
            "/English", $"/Image:{Path.GetFullPath(mountDirectory)}",
            "/Add-Package", $"/PackagePath:{package.Path}", "/NoRestart"
        ], cancellationToken: cancellationToken);
        var displayName = Path.GetFileName(package.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        result.EnsureSuccess($"Интеграция Windows Update: {displayName}");
    }

    public async Task<IReadOnlyList<WindowsServicedPackage>> GetServicedPackagesAsync(
        string mountDirectory,
        CancellationToken cancellationToken = default)
    {
        EnsureAdministrator();
        if (!Directory.Exists(mountDirectory))
            throw new DirectoryNotFoundException($"Папка смонтированного образа не найдена: {mountDirectory}");
        var result = await runner.RunAsync(DismPath,
        [
            "/English", $"/Image:{Path.GetFullPath(mountDirectory)}",
            "/Get-Packages", "/Format:List"
        ], cancellationToken: cancellationToken);
        result.EnsureSuccess("Получение списка установленных пакетов образа");
        return WindowsServicedPackageParser.Parse(result.StandardOutput);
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

        return WindowsOptionalFeatureParser.Parse(result.StandardOutput);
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
        result.EnsureSuccess("Получение списка смонтированных WIM через DISM");

        var normalized = Path.GetFullPath(mountDirectory)
            .TrimEnd(Path.DirectorySeparatorChar);
        return result.StandardOutput.Contains(normalized, StringComparison.OrdinalIgnoreCase);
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

        return ProvisionedAppxPackageParser.Parse(result.StandardOutput);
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

    private static List<WindowsImageInfo> ParseImageInfo(string output, string imageFile)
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
                SizeBytes = size,
                SourceFormat = Path.GetExtension(imageFile).TrimStart('.').ToUpperInvariant()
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
