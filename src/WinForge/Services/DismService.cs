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
        string infFile,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAdministrator();
        if (!File.Exists(infFile) || !string.Equals(Path.GetExtension(infFile), ".inf", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("Выбранный файл драйвера INF не найден.", infFile);

        log?.Invoke($"Интеграция драйвера: {Path.GetFileName(infFile)}");
        var result = await runner.RunAsync(DismPath,
        [
            $"/Image:{mountDirectory}",
            "/Add-Driver",
            $"/Driver:{infFile}"
        ], cancellationToken: cancellationToken);

        result.EnsureSuccess($"Интеграция драйвера {Path.GetFileName(infFile)}");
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
