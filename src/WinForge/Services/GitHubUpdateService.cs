using System.IO;
using System.Net.Http;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinForge.Services;

public sealed record UpdateCheckResult(
    BuildIdentity CurrentBuild,
    BuildIdentity LatestBuild,
    Uri ReleasePage,
    Uri DownloadUri,
    long DownloadSize,
    string Sha256,
    string ReleaseNotes)
{
    public bool IsUpdateAvailable => LatestBuild.IsNewerThan(CurrentBuild);
}

public sealed record PreparedUpdate(string DirectoryPath, string ExecutablePath, string ScriptPath);

public sealed class GitHubUpdateService
{
    private const string ApiUrl = "https://api.github.com/repos/Darkness370-NaKa/WinForge/releases/tags/nightly";
    private const string AssetName = "WinForge-win-x64.zip";
    private const long MaximumArchiveSize = 512L * 1024 * 1024;
    private static readonly HttpClient Client = CreateClient();
    private static readonly Regex VersionLine = new(
        @"(?im)^\s*WinForge version:\s*(?<v>\d+\.\d+\.\d+(?:\.\d+)?)\s*$");
    private static readonly Regex CommitLine = new(
        @"(?im)^\s*Commit:\s*(?<c>[0-9a-f]{7,40})\s*$");

    public static BuildIdentity CurrentBuild => BuildIdentity.Current;

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(IProgress<string>? progress = null)
    {
        progress?.Report("Проверяю GitHub Releases...");
        using var request = new HttpRequestMessage(HttpMethod.Get, ApiUrl);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            var detail = body.Length > 400 ? body[..400] : body;
            throw new HttpRequestException($"GitHub вернул HTTP {(int)response.StatusCode}: {detail}", null, response.StatusCode);
        }

        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        if (!string.Equals(GetString(root, "tag_name"), "nightly", StringComparison.Ordinal))
            throw new InvalidDataException("GitHub вернул неожиданный канал обновления.");

        var notes = GetString(root, "body");
        var versionMatch = VersionLine.Match(notes);
        var commitMatch = CommitLine.Match(notes);
        if (!versionMatch.Success || !commitMatch.Success ||
            !Version.TryParse(versionMatch.Groups["v"].Value, out var latestVersion))
            throw new InvalidDataException("В опубликованном релизе отсутствуют корректные метаданные версии/commit.");

        var latestBuild = new BuildIdentity(latestVersion, commitMatch.Groups["c"].Value.ToLowerInvariant());
        var releasePage = TrustedUri(GetString(root, "html_url"));
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("В релизе отсутствует список файлов.");

        JsonElement selected = default;
        var found = false;
        foreach (var asset in assets.EnumerateArray())
        {
            if (GetString(asset, "name") != AssetName) continue;
            selected = asset;
            found = true;
            break;
        }
        if (!found) throw new InvalidDataException($"В релизе нет файла {AssetName}.");

        var size = selected.GetProperty("size").GetInt64();
        if (size <= 0 || size > MaximumArchiveSize)
            throw new InvalidDataException("Недопустимый размер архива обновления.");

        var digest = GetString(selected, "digest");
        if (!digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ||
            !Regex.IsMatch(digest[7..], "^[0-9a-fA-F]{64}$"))
            throw new InvalidDataException("GitHub не предоставил корректную SHA-256 архива.");

        var download = TrustedUri(GetString(selected, "browser_download_url"));
        var result = new UpdateCheckResult(CurrentBuild, latestBuild, releasePage, download, size,
            digest[7..].ToLowerInvariant(), notes);
        progress?.Report(result.IsUpdateAvailable
            ? $"Найдена сборка {latestBuild.DisplayBuild}."
            : $"Установлена последняя сборка {result.CurrentBuild.DisplayBuild}.");
        return result;
    }

    public async Task<PreparedUpdate> DownloadAndPrepareAsync(
        UpdateCheckResult update, IProgress<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (!update.IsUpdateAvailable) throw new InvalidOperationException("Новая сборка не найдена.");

        var root = Path.Combine(Path.GetTempPath(), $"WinForge.Update.{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var archivePath = Path.Combine(root, AssetName);
            progress?.Report("Скачиваю архив обновления...");
            using (var response = await Client.GetAsync(
                update.DownloadUri, HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is long length && length != update.DownloadSize)
                    throw new InvalidDataException("Размер скачанного архива не совпадает с GitHub.");

                await using var input = await response.Content.ReadAsStreamAsync();
                await using var output = new FileStream(archivePath, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous);
                var buffer = new byte[128 * 1024];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer)) > 0)
                {
                    total += read;
                    if (total > update.DownloadSize || total > MaximumArchiveSize)
                        throw new InvalidDataException("Архив превышает ожидаемый размер.");
                    await output.WriteAsync(buffer.AsMemory(0, read));
                    progress?.Report($"Скачивание обновления: {Math.Clamp((int)(total * 100 / update.DownloadSize), 0, 100)}%");
                }
                if (total != update.DownloadSize)
                    throw new InvalidDataException("Архив скачан не полностью.");
            }

            progress?.Report("Проверяю SHA-256 архива...");
            await using (var stream = File.OpenRead(archivePath))
            {
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
                if (!string.Equals(hash, update.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new CryptographicException("SHA-256 архива не совпадает с GitHub. Установка отменена.");
            }

            progress?.Report("Проверяю WinForge.exe и метаданные сборки...");
            var staged = Path.Combine(root, "WinForge.exe");
            await ExtractVerifiedExecutableAsync(archivePath, staged, update.LatestBuild);

            var script = Path.Combine(root, "Install-Update.ps1");
            await File.WriteAllTextAsync(script, InstallerScript, new UTF8Encoding(false));
            File.Delete(archivePath);
            progress?.Report("Архив проверен. Обновление подготовлено.");
            return new PreparedUpdate(root, staged, script);
        }
        catch
        {
            TryDeleteDirectory(root);
            throw;
        }
    }

    public void StartInstaller(PreparedUpdate update, string targetExecutable, int processId, string newVersion)
    {
        var target = Path.GetFullPath(targetExecutable);
        if (!string.Equals(Path.GetFileName(target), "WinForge.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Обновлятор может заменять только WinForge.exe.");
        if (!File.Exists(target) || !File.Exists(update.ExecutablePath) || !File.Exists(update.ScriptPath))
            throw new FileNotFoundException("Не найдены файлы для установки обновления.");

        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershell))
            throw new FileNotFoundException("В Windows не найден Windows PowerShell.", powershell);

        var info = new ProcessStartInfo
        {
            FileName = powershell, UseShellExecute = false, CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", update.ScriptPath,
                     "-ProcessId", processId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     "-TargetExe", target, "-StagedExe", update.ExecutablePath, "-UpdateRoot", update.DirectoryPath,
                     "-NewVersion", newVersion })
            info.ArgumentList.Add(arg);

        using var process = Process.Start(info) ??
            throw new InvalidOperationException("Не удалось запустить помощник обновления.");
    }

    private static async Task ExtractVerifiedExecutableAsync(string archivePath, string stagedPath, BuildIdentity expected)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var exe = archive.Entries.Where(x => x.FullName.Equals("WinForge.exe", StringComparison.OrdinalIgnoreCase)).ToList();
        var readme = archive.Entries.Where(x => x.FullName.Equals("PORTABLE-README.txt", StringComparison.OrdinalIgnoreCase)).ToList();
        if (exe.Count != 1 || readme.Count != 1)
            throw new InvalidDataException("В корне portable-архива должен быть один WinForge.exe и PORTABLE-README.txt.");
        if (exe[0].Length < 1024 * 1024 || exe[0].Length > MaximumArchiveSize)
            throw new InvalidDataException("Размер WinForge.exe в архиве некорректен.");

        string metadata;
        await using (var input = readme[0].Open())
        using (var reader = new StreamReader(input, Encoding.UTF8, true))
            metadata = await reader.ReadToEndAsync();

        var versionMatch = Regex.Match(metadata, @"(?im)^\s*Current version:\s*(?<v>\d+\.\d+\.\d+(?:\.\d+)?)\s*$");
        var commitMatch = Regex.Match(metadata, @"(?im)^\s*Build commit:\s*(?<c>[0-9a-f]{7,40})\s*$");
        if (!versionMatch.Success || !commitMatch.Success ||
            !Version.TryParse(versionMatch.Groups["v"].Value, out var version) ||
            version != expected.Version ||
            !string.Equals(commitMatch.Groups["c"].Value, expected.Commit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Метаданные внутри архива не совпадают с GitHub Release.");

        await using (var source = exe[0].Open())
        await using (var destination = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 128 * 1024, FileOptions.Asynchronous))
            await source.CopyToAsync(destination, 128 * 1024);

        await using var executable = File.OpenRead(stagedPath);
        if (executable.ReadByte() != 0x4D || executable.ReadByte() != 0x5A)
            throw new InvalidDataException("Файл обновления не является Windows executable.");
    }

    private static Uri TrustedUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            !uri.AbsolutePath.StartsWith("/Darkness370-NaKa/WinForge/", StringComparison.Ordinal))
            throw new InvalidDataException("GitHub вернул недоверенную ссылку обновления.");
        return uri;
    }

    private static string GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WinForge-Updater/1.0");
        return client;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }

    private const string InstallerScript = """
param(
    [int]$ProcessId,
    [string]$TargetExe,
    [string]$StagedExe,
    [string]$UpdateRoot,
    [string]$NewVersion
)
$ErrorActionPreference = 'Stop'
$logDirectory = Join-Path $env:LOCALAPPDATA 'WinForge\Updater'
$logPath = Join-Path $logDirectory 'last-update.log'
$backupPath = "$TargetExe.winforge-backup"
$newPath = "$TargetExe.winforge-new"
$backupCreated = $false
$startedProcess = $null
function Write-UpdateLog([string]$Message) {
    try {
        New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
        Add-Content -LiteralPath $logPath -Value "[$(Get-Date -Format o)] $Message" -Encoding UTF8
    } catch { }
}
try {
    Write-UpdateLog "Waiting for WinForge process $ProcessId."
    $deadline = (Get-Date).AddMinutes(30)
    while ((Get-Date) -lt $deadline) {
        if ($null -eq (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)) { break }
        Start-Sleep -Milliseconds 500
    }
    if ($null -ne (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)) {
        throw 'WinForge did not close within 30 minutes.'
    }
    if (!(Test-Path -LiteralPath $TargetExe -PathType Leaf)) { throw 'Target executable not found.' }
    if (!(Test-Path -LiteralPath $StagedExe -PathType Leaf)) { throw 'Staged executable not found.' }

    Copy-Item -LiteralPath $StagedExe -Destination $newPath -Force
    $stream = [System.IO.File]::OpenRead($newPath)
    try {
        if ($stream.ReadByte() -ne 0x4D -or $stream.ReadByte() -ne 0x5A) { throw 'Invalid PE signature.' }
    } finally { $stream.Dispose() }

    if (Test-Path -LiteralPath $backupPath) {
        $backupPath = "$TargetExe.winforge-backup-$([guid]::NewGuid().ToString('N'))"
    }
    Move-Item -LiteralPath $TargetExe -Destination $backupPath
    $backupCreated = $true
    try {
        Move-Item -LiteralPath $newPath -Destination $TargetExe
        if (!(Test-Path -LiteralPath $TargetExe -PathType Leaf)) { throw 'Replacement executable missing.' }
    } catch {
        if ($backupCreated -and (Test-Path -LiteralPath $backupPath)) {
            Move-Item -LiteralPath $backupPath -Destination $TargetExe -Force
            $backupCreated = $false
        }
        throw
    }

    Write-UpdateLog "Starting WinForge $NewVersion and verifying startup."
    $startedProcess = Start-Process -FilePath $TargetExe -ArgumentList '--update-complete' -PassThru
    if ($null -eq $startedProcess) { throw 'Windows did not return the updated WinForge process.' }

    # Keep the previous executable until the replacement has stayed alive through startup.
    $startupDeadline = (Get-Date).AddSeconds(20)
    do {
        Start-Sleep -Milliseconds 500
        $startedProcess.Refresh()
        if ($startedProcess.HasExited) {
            throw "Updated WinForge exited during startup (exit code $($startedProcess.ExitCode))."
        }
    } while ((Get-Date) -lt $startupDeadline)

    Start-Sleep -Seconds 3
    $startedProcess.Refresh()
    if ($startedProcess.HasExited) {
        throw "Updated WinForge exited immediately after startup (exit code $($startedProcess.ExitCode))."
    }

    if ($backupCreated -and (Test-Path -LiteralPath $backupPath)) {
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction SilentlyContinue
    }
    Write-UpdateLog "Update to $NewVersion completed; replacement process remained alive."
} catch {
    Write-UpdateLog "UPDATE FAILED: $($_.Exception.Message)"
    if ($null -ne $startedProcess) {
        try {
            $startedProcess.Refresh()
            if (-not $startedProcess.HasExited) {
                Stop-Process -Id $startedProcess.Id -Force -ErrorAction SilentlyContinue
                Wait-Process -Id $startedProcess.Id -Timeout 10 -ErrorAction SilentlyContinue
            }
        } catch { }
    }
    if ($backupCreated -and (Test-Path -LiteralPath $backupPath)) {
        try {
            if (Test-Path -LiteralPath $TargetExe) { Remove-Item -LiteralPath $TargetExe -Force }
            Move-Item -LiteralPath $backupPath -Destination $TargetExe -Force
            Write-UpdateLog 'Previous executable restored.'
        } catch { Write-UpdateLog "ROLLBACK FAILED: $($_.Exception.Message)" }
    }
    if (Test-Path -LiteralPath $TargetExe -PathType Leaf) {
        try { Start-Process -FilePath $TargetExe -ArgumentList '--update-failed' | Out-Null } catch { }
    }
} finally {
    Start-Sleep -Seconds 1
    try { Remove-Item -LiteralPath $UpdateRoot -Recurse -Force -ErrorAction SilentlyContinue } catch { }
}
""";
}
