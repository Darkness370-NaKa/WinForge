using System.IO;
using System.Windows.Media;
using WinForge.Models;

namespace WinForge.Services;

public sealed class ImageCustomizationService(DismService dismService, CommandRunner runner)
{
    public async Task AddDriversAsync(
        ImageWorkspace workspace,
        IEnumerable<string> infFiles,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        EnsureMounted(workspace);
        DismService.EnsureAdministrator();

        var drivers = infFiles
            .Where(path => Directory.Exists(path) ||
                (File.Exists(path) && string.Equals(Path.GetExtension(path), ".inf", StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (drivers.Count == 0)
            throw new InvalidOperationException("В проекте нет доступных INF-файлов или папок драйверов.");

        foreach (var driverSource in drivers)
            await dismService.AddDriverAsync(workspace.MountPath, driverSource, log, cancellationToken);

        log?.Invoke($"Готово: обработано источников драйверов — {drivers.Count}.");
    }

    public async Task ApplyPersonalizationAsync(
        ImageWorkspace workspace,
        string? wallpaper,
        IEnumerable<string> fontFiles,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        EnsureMounted(workspace);
        DismService.EnsureAdministrator();

        var windowsDirectory = Path.Combine(workspace.MountPath, "Windows");
        if (!Directory.Exists(windowsDirectory))
            throw new DirectoryNotFoundException("В смонтированном образе не найден каталог Windows.");

        if (!string.IsNullOrWhiteSpace(wallpaper))
        {
            if (!File.Exists(wallpaper))
                throw new FileNotFoundException("Файл обоев из профиля не найден.", wallpaper);

            var targetDirectory = Path.Combine(windowsDirectory, "Web", "Wallpaper", "WinForge");
            Directory.CreateDirectory(targetDirectory);
            var fileName = Path.GetFileName(wallpaper);
            var targetFile = GetUniqueTargetPath(targetDirectory, fileName);
            File.Copy(wallpaper, targetFile, overwrite: false);
            log?.Invoke($"Обои скопированы: {targetFile}");

            await SetDefaultWallpaperAsync(workspace.MountPath, Path.GetFileName(targetFile), log, cancellationToken);
        }

        var fonts = fontFiles.Where(File.Exists)
            .Where(x => new[] { ".ttf", ".otf" }.Contains(Path.GetExtension(x), StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (fonts.Count > 0)
            await InstallFontsAsync(workspace.MountPath, fonts, log, cancellationToken);

        if (string.IsNullOrWhiteSpace(wallpaper) && fonts.Count == 0)
            log?.Invoke("В профиле нет обоев или шрифтов для интеграции.");
    }

    private async Task InstallFontsAsync(
        string mountPath,
        IReadOnlyList<string> fonts,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        var fontsDirectory = Path.Combine(mountPath, "Windows", "Fonts");
        Directory.CreateDirectory(fontsDirectory);

        var softwareHive = Path.Combine(mountPath, "Windows", "System32", "Config", "SOFTWARE");
        if (!File.Exists(softwareHive))
            throw new FileNotFoundException("Не найден офлайн-реестр SOFTWARE целевого образа.", softwareHive);

        var hiveName = $"HKLM\\WFSoftware_{Guid.NewGuid():N}";
        var registryLoaded = false;

        try
        {
            await RunRegAsync(["load", hiveName, softwareHive], cancellationToken);
            registryLoaded = true;

            foreach (var font in fonts)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var fileName = Path.GetFileName(font);
                var target = GetUniqueTargetPath(fontsDirectory, fileName);
                File.Copy(font, target, overwrite: false);

                var family = GetFontFamily(font);
                var face = GetFontFace(font);
                var displayName = string.IsNullOrWhiteSpace(face) ||
                                  face.Equals("Regular", StringComparison.OrdinalIgnoreCase)
                    ? family
                    : $"{family} {face}";
                var format = Path.GetExtension(font).Equals(".otf", StringComparison.OrdinalIgnoreCase)
                    ? "OpenType"
                    : "TrueType";
                var valueName = $"{displayName} ({format})";
                var key = $"{hiveName}\\Microsoft\\Windows NT\\CurrentVersion\\Fonts";

                await RunRegAsync(["add", key, "/v", valueName, "/t", "REG_SZ", "/d", Path.GetFileName(target), "/f"],
                    cancellationToken);
                log?.Invoke($"Шрифт установлен в образ: {valueName}");
            }
        }
        finally
        {
            if (registryLoaded)
                await TryUnloadHiveAsync(hiveName, log);
        }
    }

    private async Task SetDefaultWallpaperAsync(
        string mountPath,
        string wallpaperFileName,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        var defaultUserHive = Path.Combine(mountPath, "Users", "Default", "NTUSER.DAT");
        if (!File.Exists(defaultUserHive))
        {
            log?.Invoke("Файл профиля Default не найден: обои скопированы, но не назначены фоном по умолчанию.");
            return;
        }

        var hiveName = $"HKU\\WFDefault_{Guid.NewGuid():N}";
        var registryLoaded = false;

        try
        {
            await RunRegAsync(["load", hiveName, defaultUserHive], cancellationToken);
            registryLoaded = true;

            var desktopKey = $"{hiveName}\\Control Panel\\Desktop";
            var wallpaperPath = Path.Combine("C:\\Windows\\Web\\Wallpaper\\WinForge", wallpaperFileName);

            await RunRegAsync(["add", desktopKey, "/v", "WallPaper", "/t", "REG_SZ", "/d", wallpaperPath, "/f"],
                cancellationToken);
            await RunRegAsync(["add", desktopKey, "/v", "WallpaperStyle", "/t", "REG_SZ", "/d", "10", "/f"],
                cancellationToken);
            await RunRegAsync(["add", desktopKey, "/v", "TileWallpaper", "/t", "REG_SZ", "/d", "0", "/f"],
                cancellationToken);

            log?.Invoke("Фоновый рисунок задан для профиля Default.");
        }
        finally
        {
            if (registryLoaded)
                await TryUnloadHiveAsync(hiveName, log);
        }
    }

    private async Task RunRegAsync(IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        var regPath = Path.Combine(Environment.SystemDirectory, "reg.exe");
        var result = await runner.RunAsync(regPath, arguments, cancellationToken: cancellationToken);
        result.EnsureSuccess("Изменение офлайн-реестра");
    }

    private async Task TryUnloadHiveAsync(string hiveName, Action<string>? log)
    {
        try
        {
            var regPath = Path.Combine(Environment.SystemDirectory, "reg.exe");
            var result = await runner.RunAsync(regPath, ["unload", hiveName]);
            result.EnsureSuccess("Отключение офлайн-улья реестра");
        }
        catch (Exception ex)
        {
            // Do not hide the original integration error, but report a possibly still-loaded hive.
            log?.Invoke($"Предупреждение: не удалось отключить {hiveName}: {ex.Message}");
        }
    }

    private static string GetUniqueTargetPath(string directory, string fileName)
    {
        var target = Path.Combine(directory, fileName);
        if (!File.Exists(target))
            return target;

        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        return Path.Combine(directory, $"{name}_{Guid.NewGuid().ToString("N")[..8]}{extension}");
    }

    private static string GetFontFamily(string fontPath)
    {
        try
        {
            var glyph = new GlyphTypeface(new Uri(Path.GetFullPath(fontPath)));
            return glyph.Win32FamilyNames.Values.FirstOrDefault()
                   ?? Path.GetFileNameWithoutExtension(fontPath);
        }
        catch
        {
            return Path.GetFileNameWithoutExtension(fontPath);
        }
    }

    private static string GetFontFace(string fontPath)
    {
        try
        {
            var glyph = new GlyphTypeface(new Uri(Path.GetFullPath(fontPath)));
            return glyph.Win32FaceNames.Values.FirstOrDefault() ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static void EnsureMounted(ImageWorkspace workspace)
    {
        if (!workspace.IsMounted || !Directory.Exists(workspace.MountPath))
            throw new InvalidOperationException("Сначала смонтируйте образ Windows в разделе «ISO и образы».");
    }
}
