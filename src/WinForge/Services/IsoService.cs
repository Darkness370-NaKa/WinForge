using System.IO;
using System.Text.RegularExpressions;

namespace WinForge.Services;

public sealed class IsoService(CommandRunner runner)
{
    public async Task<string> MountIsoAsync(
        string isoPath,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(isoPath) || !string.Equals(Path.GetExtension(isoPath), ".iso", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("Выбранный ISO-файл не найден.", isoPath);

        var escapedPath = EscapePowerShellLiteral(Path.GetFullPath(isoPath));
        var script = "$ErrorActionPreference='Stop'; " +
                     $"$disk=Get-DiskImage -ImagePath '{escapedPath}' -ErrorAction SilentlyContinue; " +
                     $"if ($null -eq $disk -or -not $disk.Attached) {{ $disk=Mount-DiskImage -ImagePath '{escapedPath}' -PassThru -ErrorAction Stop }}; " +
                     "$volume=$disk | Get-Volume | Where-Object { $_.DriveLetter } | Select-Object -First 1; " +
                     "if ($null -eq $volume) { throw 'ISO не получил букву диска.' }; " +
                     "Write-Output ('WFDRIVE=' + $volume.DriveLetter)";

        var result = await runner.RunAsync("powershell.exe",
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script],
            cancellationToken: cancellationToken);

        result.EnsureSuccess("Подключение ISO");
        var match = Regex.Match(result.StandardOutput, @"(?im)^WFDRIVE=([A-Z])\s*$");
        if (!match.Success)
            throw new InvalidOperationException(
                $"Не удалось определить букву подключённого ISO.{Environment.NewLine}{result.CombinedOutput}");

        return $"{match.Groups[1].Value}:\\";
    }

    public async Task DismountIsoAsync(
        string isoPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(isoPath))
            return;

        var escapedPath = EscapePowerShellLiteral(Path.GetFullPath(isoPath));
        var script = "$ErrorActionPreference='Stop'; " +
                     $"$disk=Get-DiskImage -ImagePath '{escapedPath}' -ErrorAction SilentlyContinue; " +
                     "if ($null -ne $disk -and $disk.Attached) { Dismount-DiskImage -ImagePath $disk.ImagePath -ErrorAction Stop }";

        var result = await runner.RunAsync("powershell.exe",
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script],
            cancellationToken: cancellationToken);

        result.EnsureSuccess("Отключение ISO");
    }

    public static string FindInstallImage(string driveRoot)
    {
        var sources = Path.Combine(driveRoot, "sources");
        var wim = Path.Combine(sources, "install.wim");
        var esd = Path.Combine(sources, "install.esd");

        if (File.Exists(wim)) return wim;
        if (File.Exists(esd)) return esd;

        throw new FileNotFoundException(
            "В ISO не найден sources\\install.wim или sources\\install.esd. Образы с разделёнными install.swm пока не поддерживаются.");
    }

    public static async Task CopyDirectoryContentsAsync(
        string sourceRoot,
        string destinationRoot,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(destinationRoot);
        var source = Path.GetFullPath(sourceRoot);
        var destination = Path.GetFullPath(destinationRoot);

        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, directory);
            Directory.CreateDirectory(Path.Combine(destination, relative));
        }

        var files = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToList();
        var copied = 0;

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            await using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
                             bufferSize: 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None,
                             bufferSize: 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await input.CopyToAsync(output, 1024 * 1024, cancellationToken);
            }

            File.SetAttributes(target, FileAttributes.Normal);
            copied++;

            if (copied % 75 == 0)
                log?.Invoke($"Копирование файлов установочного ISO: {copied} из {files.Count}");
        }

        log?.Invoke($"Файлы ISO скопированы: {copied}");
    }

    private static string EscapePowerShellLiteral(string value) => value.Replace("'", "''");
}
