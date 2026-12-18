using System.IO;
using System.Text;
using System.Text.Json;
using WinForge.Models;

namespace WinForge.Services;

public sealed class OfflineAppxCleanupService(CommandRunner runner)
{
    private const string ScriptName = "WinForgeAppxCleanup.ps1";
    private const string ManifestName = "WinForgeAppxCleanup.json";
    private const string RunOnceValueName = "WinForgeAppxCleanup";
    private const string ScriptMarker = "WinForge generated per-user Appx cleanup script";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private const string CleanupScript = """
# WinForge generated per-user Appx cleanup script
$ErrorActionPreference = 'Continue'
$scriptRoot = Join-Path $env:windir 'Setup\Scripts'
$manifestPath = Join-Path $scriptRoot 'WinForgeAppxCleanup.json'
$logDirectory = Join-Path $env:LOCALAPPDATA 'WinForge'
$logPath = Join-Path $logDirectory 'AppxCleanup.log'
New-Item -ItemType Directory -Force -Path $logDirectory | Out-Null

function Write-WinForgeLog([string]$Message) {
    Add-Content -LiteralPath $logPath -Value "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] $Message" -Encoding UTF8
}

try {
    if (-not (Test-Path -LiteralPath $manifestPath)) {
        Write-WinForgeLog 'Manifest missing; no packages were processed.'
        exit 0
    }

    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $failed = 0

    foreach ($entry in $manifest.Packages) {
        $identityName = [string]$entry.IdentityName
        try {
            $installedPackages = @(Get-AppxPackage | Where-Object { $_.Name -eq $identityName })
            if ($installedPackages.Count -eq 0) {
                Write-WinForgeLog "SKIP: $identityName is not registered for this user."
                continue
            }

            foreach ($installed in $installedPackages) {
                try {
                    Remove-AppxPackage -Package $installed.PackageFullName -ErrorAction Stop
                    Write-WinForgeLog "REMOVED: $($installed.PackageFullName)"
                }
                catch {
                    Write-WinForgeLog "FAILED: $($installed.PackageFullName) - $($_.Exception.Message)"
                    $failed++
                }
            }
        }
        catch {
            Write-WinForgeLog "FAILED: $identityName - $($_.Exception.Message)"
            $failed++
        }
    }

    Write-WinForgeLog "Finished. Failures: $failed"
    if ($failed -gt 0) { exit 1 } else { exit 0 }
}
catch {
    Write-WinForgeLog "FATAL: $($_.Exception.Message)"
    exit 1
}
""";

    public async Task<OfflineAppxCleanupResult> ScheduleForExistingProfilesAsync(
        ImageWorkspace workspace,
        IEnumerable<string> packageNames,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        if (!workspace.IsMounted || !Directory.Exists(workspace.MountPath))
            throw new InvalidOperationException("Сначала смонтируйте WIM.");
        DismService.EnsureAdministrator();

        var packages = packageNames
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (packages.Count == 0)
            throw new InvalidOperationException("Список Appx-пакетов для per-user удаления пуст.");

        foreach (var package in packages)
        {
            if (package.IndexOf('_') <= 0 ||
                package.Any(char.IsControl) ||
                package.Any(c => !(char.IsLetterOrDigit(c) || c is '.' or '_' or '-')))
                throw new ArgumentException($"Недопустимое полное имя Appx-пакета: {package}");
        }

        var usersRoot = Path.Combine(workspace.MountPath, "Users");
        if (!Directory.Exists(usersRoot))
        {
            log?.Invoke("Каталог Users отсутствует: per-user удаление не планировалось.");
            return new OfflineAppxCleanupResult(0, []);
        }

        var profiles = Directory.EnumerateDirectories(usersRoot, "*", SearchOption.TopDirectoryOnly)
            .Where(path => !IsTemplateProfile(Path.GetFileName(path)))
            .Where(path => File.Exists(Path.Combine(path, "NTUSER.DAT")))
            .ToList();

        if (profiles.Count == 0)
        {
            log?.Invoke("В образе не найдено существующих пользовательских профилей. Для новых профилей достаточно снять provisioning через DISM.");
            return new OfflineAppxCleanupResult(0, []);
        }

        var scriptsDirectory = Path.Combine(workspace.MountPath, "Windows", "Setup", "Scripts");
        Directory.CreateDirectory(scriptsDirectory);
        var scriptPath = Path.Combine(scriptsDirectory, ScriptName);
        var manifestPath = Path.Combine(scriptsDirectory, ManifestName);

        EnsureOwnedOrMissing(scriptPath, ScriptMarker);
        EnsureManifestOwnedOrMissing(manifestPath);

        var manifest = JsonSerializer.Serialize(new
        {
            ManagedBy = "WinForge",
            Packages = packages.Select(package => new
            {
                PackageFullName = package,
                IdentityName = package[..package.IndexOf('_')]
            }).ToList()
        }, JsonOptions);

        await File.WriteAllTextAsync(scriptPath, CleanupScript, new UTF8Encoding(false), cancellationToken);
        await File.WriteAllTextAsync(manifestPath, manifest, new UTF8Encoding(false), cancellationToken);

        var scheduled = 0;
        var skipped = new List<string>();
        var regPath = Path.Combine(Environment.SystemDirectory, "reg.exe");

        foreach (var profile in profiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var profileName = Path.GetFileName(profile);
            var hivePath = Path.Combine(profile, "NTUSER.DAT");
            var hiveName = $"HKU\\WFAppx_{Guid.NewGuid():N}";
            var loaded = false;

            try
            {
                var loadResult = await runner.RunAsync(regPath,
                    ["load", hiveName, hivePath],
                    cancellationToken: cancellationToken);
                loadResult.EnsureSuccess($"Подключение профиля {profileName}");
                loaded = true;

                var runOnceKey = $"{hiveName}\\Software\\Microsoft\\Windows\\CurrentVersion\\RunOnce";
                var existingValue = await runner.RunAsync(regPath,
                    ["query", runOnceKey, "/v", RunOnceValueName],
                    cancellationToken: cancellationToken);
                if (existingValue.ExitCode == 0)
                {
                    skipped.Add(profileName);
                    log?.Invoke($"Пропуск {profileName}: значение RunOnce {RunOnceValueName} уже существует; пользовательские данные не перезаписываются.");
                    continue;
                }

                var command = "\"%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoLogo -NoProfile -ExecutionPolicy Bypass -File \"%SystemRoot%\\Setup\\Scripts\\WinForgeAppxCleanup.ps1\"";
                var addResult = await runner.RunAsync(regPath,
                [
                    "add", runOnceKey,
                    "/v", RunOnceValueName,
                    "/t", "REG_EXPAND_SZ",
                    "/d", command,
                    "/f"
                ], cancellationToken: cancellationToken);
                addResult.EnsureSuccess($"Регистрация per-user удаления для {profileName}");

                scheduled++;
                log?.Invoke($"Запланировано удаление Appx при следующем входе пользователя: {profileName}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                skipped.Add(profileName);
                log?.Invoke($"Предупреждение: per-user удаление не удалось запланировать для {profileName}: {ex.Message}");
            }
            finally
            {
                if (loaded)
                {
                    try
                    {
                        var unloadResult = await runner.RunAsync(regPath, ["unload", hiveName]);
                        unloadResult.EnsureSuccess($"Отключение профиля {profileName}");
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke($"Предупреждение: не удалось отключить офлайн-улей профиля {profileName}: {ex.Message}");
                    }
                }
            }
        }

        log?.Invoke($"Per-user Appx cleanup запланирован для профилей: {scheduled}; пропущено: {skipped.Count}.");
        return new OfflineAppxCleanupResult(scheduled, skipped);
    }

    private static bool IsTemplateProfile(string name) =>
        name.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Default User", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Public", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("All Users", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("defaultuser0", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("WDAGUtilityAccount", StringComparison.OrdinalIgnoreCase);

    private static void EnsureOwnedOrMissing(string path, string marker)
    {
        if (!File.Exists(path))
            return;

        if (!File.ReadLines(path).Take(4)
                .Any(line => line.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            throw new IOException($"Файл {path} уже существует и не помечен как созданный WinForge. Он не будет перезаписан.");
    }

    private static void EnsureManifestOwnedOrMissing(string path)
    {
        if (!File.Exists(path))
            return;

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (!document.RootElement.TryGetProperty("ManagedBy", out var managedBy) ||
                !string.Equals(managedBy.GetString(), "WinForge", StringComparison.Ordinal))
                throw new IOException($"Файл {path} уже существует и не принадлежит WinForge.");
        }
        catch (JsonException ex)
        {
            throw new IOException($"Существующий файл {path} не является корректным WinForge manifest.", ex);
        }
    }
}
