using System.IO;
using System.Text;
using System.Text.Json;
using WinForge.Models;

namespace WinForge.Services;

public sealed class PostInstallService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private const string SetupCompleteCmd = """
@echo off
rem WinForge generated SetupComplete entry point
setlocal
set "WF_SCRIPT=%SystemRoot%\Setup\Scripts\WinForgeSetupComplete.ps1"
set "WF_LOG=%SystemDrive%\WinForge\Logs\SetupComplete-console.log"
if not exist "%SystemDrive%\WinForge\Logs" mkdir "%SystemDrive%\WinForge\Logs"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%WF_SCRIPT%" >> "%WF_LOG%" 2>&1
exit /b %errorlevel%
""";

    private const string SetupCompletePowerShell = """
# WinForge generated SetupComplete script
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:SystemDrive 'WinForge\Installers'
$manifestPath = Join-Path $root 'manifest.json'
$logDirectory = Join-Path $env:SystemDrive 'WinForge\Logs'
$logPath = Join-Path $logDirectory 'SetupComplete.log'

New-Item -ItemType Directory -Force -Path $logDirectory | Out-Null
function Write-WinForgeLog([string]$Message) {
    $line = "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] $Message"
    Add-Content -LiteralPath $logPath -Value $line -Encoding UTF8
}

try {
    if (-not (Test-Path -LiteralPath $manifestPath)) {
        Write-WinForgeLog "Installer manifest not found. Nothing to install."
        exit 0
    }

    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $failed = 0

    foreach ($item in $manifest.Installers) {
        $installerPath = Join-Path $root ([string]$item.FileName)
        if (-not (Test-Path -LiteralPath $installerPath)) {
            Write-WinForgeLog "MISSING: $($item.FileName)"
            $failed++
            continue
        }

        try {
            Write-WinForgeLog "START: $($item.FileName)"
            if ([string]$item.Type -eq 'MSI') {
                $arguments = '/i "' + $installerPath + '" /qn /norestart'
                if (-not [string]::IsNullOrWhiteSpace([string]$item.Arguments)) {
                    $arguments += ' ' + [string]$item.Arguments
                }
                $process = Start-Process -FilePath "$env:SystemRoot\System32\msiexec.exe" -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
            }
            else {
                $process = Start-Process -FilePath $installerPath -ArgumentList ([string]$item.Arguments) -Wait -PassThru -WindowStyle Hidden
            }

            if ($process.ExitCode -eq 0 -or $process.ExitCode -eq 3010) {
                Write-WinForgeLog "SUCCESS: $($item.FileName), exit code $($process.ExitCode)"
            }
            else {
                Write-WinForgeLog "FAILED: $($item.FileName), exit code $($process.ExitCode)"
                $failed++
            }
        }
        catch {
            Write-WinForgeLog "ERROR: $($item.FileName): $($_.Exception.Message)"
            $failed++
        }
    }

    Write-WinForgeLog "Finished. Failed installers: $failed"
    if ($failed -gt 0) { exit 1 } else { exit 0 }
}
catch {
    Write-WinForgeLog "FATAL: $($_.Exception.Message)"
    exit 1
}
""";

    public Task IntegrateAsync(
        ImageWorkspace workspace,
        IEnumerable<InstallerPackage> packages,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        if (workspace.IsMounted)
            throw new InvalidOperationException("Сначала сохраните WIM и размонтируйте образ перед подготовкой установщиков.");
        if (!Directory.Exists(workspace.IsoRootPath))
            throw new DirectoryNotFoundException("Рабочая копия установочного носителя не найдена.");

        var enabledPackages = packages.Where(x => x.IsEnabled).ToList();
        if (enabledPackages.Count == 0)
        {
            log?.Invoke("Нет включённых установщиков для SetupComplete.");
            return Task.CompletedTask;
        }

        var missing = enabledPackages.Where(x => !File.Exists(x.FilePath)).ToList();
        if (missing.Count > 0)
            throw new FileNotFoundException(
                "Некоторые установщики из профиля не найдены: " +
                string.Join(", ", missing.Select(x => x.FilePath)));

        var sourcesDirectory = Path.Combine(workspace.IsoRootPath, "sources");
        var oemRoot = Path.Combine(sourcesDirectory, "$OEM$");
        var installerTarget = Path.Combine(oemRoot, "$1", "WinForge", "Installers");
        var scriptsTarget = Path.Combine(oemRoot, "$$", "Setup", "Scripts");

        var markerPath = Path.Combine(installerTarget, ".winforge-managed");
        if (Directory.Exists(installerTarget))
        {
            if (!File.Exists(markerPath) && Directory.EnumerateFileSystemEntries(installerTarget).Any())
                throw new IOException($"Папка {installerTarget} уже содержит файлы, но не отмечена как созданная WinForge. Существующие данные не будут удалены.");

            if (File.Exists(markerPath))
            {
                foreach (var file in Directory.EnumerateFiles(installerTarget, "*", SearchOption.AllDirectories))
                    File.Delete(file);
                foreach (var directory in Directory.EnumerateDirectories(installerTarget, "*", SearchOption.AllDirectories)
                             .OrderByDescending(x => x.Length))
                    Directory.Delete(directory, recursive: false);
            }
        }

        Directory.CreateDirectory(installerTarget);
        Directory.CreateDirectory(scriptsTarget);
        File.WriteAllText(markerPath, "Managed by WinForge. Contents may be regenerated.", new UTF8Encoding(false));

        var cmdTarget = Path.Combine(scriptsTarget, "SetupComplete.cmd");
        var psTarget = Path.Combine(scriptsTarget, "WinForgeSetupComplete.ps1");
        EnsureSafeToWriteGeneratedFile(cmdTarget);
        EnsureSafeToWriteGeneratedFile(psTarget);

        var manifestPackages = new List<object>();
        var copied = new List<string>();

        foreach (var package in enabledPackages)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var targetName = GetSafeUniqueFileName(installerTarget, Path.GetFileName(package.FilePath));
            var targetPath = Path.Combine(installerTarget, targetName);
            File.Copy(package.FilePath, targetPath, overwrite: false);

            var type = Path.GetExtension(package.FilePath).Equals(".msi", StringComparison.OrdinalIgnoreCase)
                ? "MSI" : "EXE";

            manifestPackages.Add(new
            {
                FileName = targetName,
                Type = type,
                Arguments = package.Arguments ?? ""
            });

            copied.Add(targetName);
            log?.Invoke($"Подготовлен установщик: {targetName}");
        }

        var manifest = JsonSerializer.Serialize(new { Installers = manifestPackages }, JsonOptions);
        File.WriteAllText(Path.Combine(installerTarget, "manifest.json"), manifest, new UTF8Encoding(false));
        File.WriteAllText(cmdTarget, SetupCompleteCmd, new UTF8Encoding(false));
        File.WriteAllText(psTarget, SetupCompletePowerShell, new UTF8Encoding(false));

        log?.Invoke($"Создан $OEM$ пакет. Установщиков: {copied.Count}. После установки Windows SetupComplete запустит их автоматически.");
        log?.Invoke("Журнал установок в целевой системе: %SystemDrive%\\WinForge\\Logs\\SetupComplete.log");
        return Task.CompletedTask;
    }

    public Task RemoveGeneratedAsync(
        ImageWorkspace workspace,
        Action<string>? log = null)
    {
        if (workspace.IsMounted)
            throw new InvalidOperationException("Сначала сохраните WIM и размонтируйте образ перед удалением SetupComplete.");

        var oemRoot = Path.Combine(workspace.IsoRootPath, "sources", "$OEM$");
        var installerTarget = Path.Combine(oemRoot, "$1", "WinForge", "Installers");
        var scriptsTarget = Path.Combine(oemRoot, string.Concat("$", "$"), "Setup", "Scripts");

        var cmdPath = Path.Combine(scriptsTarget, "SetupComplete.cmd");
        var psPath = Path.Combine(scriptsTarget, "WinForgeSetupComplete.ps1");
        DeleteGeneratedFileIfOwned(cmdPath);
        DeleteGeneratedFileIfOwned(psPath);

        var markerPath = Path.Combine(installerTarget, ".winforge-managed");
        if (File.Exists(markerPath))
        {
            Directory.Delete(installerTarget, recursive: true);
            log?.Invoke("Ранее добавленные WinForge установщики удалены из рабочей копии ISO.");
        }

        return Task.CompletedTask;
    }

    private static void DeleteGeneratedFileIfOwned(string path)
    {
        if (!File.Exists(path))
            return;

        var firstLines = File.ReadLines(path).Take(4).ToList();
        if (firstLines.Any(x => x.Contains("WinForge generated", StringComparison.OrdinalIgnoreCase)))
            File.Delete(path);
    }

    private static void EnsureSafeToWriteGeneratedFile(string path)
    {
        if (!File.Exists(path))
            return;

        var firstLines = File.ReadLines(path).Take(4).ToList();
        if (firstLines.Any(x => x.Contains("WinForge generated", StringComparison.OrdinalIgnoreCase)))
            return;

        if (Path.GetFileName(path).Equals("WinForgeSetupComplete.ps1", StringComparison.OrdinalIgnoreCase) &&
            firstLines.Any(x => x.Contains("WinForge generated", StringComparison.OrdinalIgnoreCase)))
            return;

        throw new IOException(
            $"Файл {path} уже существует и не помечен как созданный WinForge. Он не будет перезаписан.");
    }

    private static string GetSafeUniqueFileName(string directory, string originalName)
    {
        var safeName = Path.GetFileName(originalName);
        var candidate = Path.Combine(directory, safeName);
        if (!File.Exists(candidate))
            return safeName;

        var name = Path.GetFileNameWithoutExtension(safeName);
        var extension = Path.GetExtension(safeName);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        return $"{name}_{suffix}{extension}";
    }
}
