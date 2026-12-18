using System.IO;
using System.Text.RegularExpressions;

namespace WinForge.Services;

public sealed class IsoService(CommandRunner runner)
{
    private readonly HashSet<string> _mountedByWinForge = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _mountLock = new();

    private static string PowerShellPath => Path.Combine(
        Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    public async Task<string> MountIsoAsync(
        string isoPath,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(isoPath) ||
            !string.Equals(Path.GetExtension(isoPath), ".iso", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("Выбранный ISO-файл не найден.", isoPath);

        var fullPath = Path.GetFullPath(isoPath);
        var escapedPath = EscapePowerShellLiteral(fullPath);
        var script = "$ErrorActionPreference='Stop'; " +
                     $"$path='{escapedPath}'; " +
                     "$disk=Get-DiskImage -ImagePath $path -ErrorAction SilentlyContinue; " +
                     "$owned=$false; " +
                     "if ($null -eq $disk -or -not $disk.Attached) { " +
                     "$disk=Mount-DiskImage -ImagePath $path -PassThru -ErrorAction Stop; $owned=$true }; " +
                     "$volume=$disk | Get-Volume | Where-Object { $_.DriveLetter } | Select-Object -First 1; " +
                     "if ($null -eq $volume) { if ($owned) { Dismount-DiskImage -ImagePath $path -ErrorAction SilentlyContinue | Out-Null }; throw 'ISO не получил букву диска.' }; " +
                     "Write-Output ('WFDRIVE=' + $volume.DriveLetter); " +
                     "Write-Output ('WFOWNED=' + [int]$owned)";

        var result = await runner.RunAsync(PowerShellPath,
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script],
            cancellationToken: cancellationToken);

        result.EnsureSuccess("Подключение ISO");
        var driveMatch = Regex.Match(result.StandardOutput, @"(?im)^WFDRIVE=([A-Z])\s*$");
        if (!driveMatch.Success)
            throw new InvalidOperationException(
                $"Не удалось определить букву подключённого ISO.{Environment.NewLine}{result.CombinedOutput}");

        var ownedMatch = Regex.Match(result.StandardOutput, @"(?im)^WFOWNED=([01])\s*$");
        if (ownedMatch.Success && ownedMatch.Groups[1].Value == "1")
        {
            lock (_mountLock)
                _mountedByWinForge.Add(fullPath);
        }

        return $"{driveMatch.Groups[1].Value}:\\";
    }

    public async Task DismountIsoAsync(
        string isoPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(isoPath))
            return;

        var fullPath = Path.GetFullPath(isoPath);
        lock (_mountLock)
        {
            if (!_mountedByWinForge.Contains(fullPath))
                return; // Do not detach an ISO that was already mounted by the user or another app.
        }

        var escapedPath = EscapePowerShellLiteral(fullPath);
        var script = "$ErrorActionPreference='Stop'; " +
                     $"$path='{escapedPath}'; " +
                     "$disk=Get-DiskImage -ImagePath $path -ErrorAction SilentlyContinue; " +
                     "if ($null -ne $disk -and $disk.Attached) { Dismount-DiskImage -ImagePath $path -ErrorAction Stop }";

        var result = await runner.RunAsync(PowerShellPath,
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script],
            cancellationToken: cancellationToken);

        result.EnsureSuccess("Отключение ISO");
        lock (_mountLock)
            _mountedByWinForge.Remove(fullPath);
    }

    public static string FindInstallImage(string driveRoot)
    {
        var sources = Path.Combine(driveRoot, "sources");
        var wim = Path.Combine(sources, "install.wim");
        var esd = Path.Combine(sources, "install.esd");
        var swm = Path.Combine(sources, "install.swm");

        if (File.Exists(wim)) return wim;
        if (File.Exists(esd)) return esd;
        if (File.Exists(swm))
        {
            _ = SplitImageSetInspector.GetParts(sources);
            return swm;
        }

        throw new FileNotFoundException(
            "В ISO не найден sources\\install.wim, sources\\install.esd или полный набор install.swm/install2.swm/...");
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
        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
            ReturnSpecialDirectories = false
        };

        foreach (var directory in Directory.EnumerateDirectories(source, "*", enumerationOptions))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, directory);
            Directory.CreateDirectory(Path.Combine(destination, relative));
        }

        var files = Directory.EnumerateFiles(source, "*", enumerationOptions).ToList();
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
