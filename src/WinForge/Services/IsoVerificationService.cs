using System.IO;

namespace WinForge.Services;

public sealed class IsoVerificationService(CommandRunner runner)
{
    public async Task<string> VerifyAsync(
        string isoPath,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        DismService.EnsureAdministrator();
        if (!File.Exists(isoPath))
            throw new FileNotFoundException("Готовый ISO не найден.", isoPath);
        if (!Path.GetExtension(isoPath).Equals(".iso", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Для проверки выберите файл ISO.");

        var fullPath = Path.GetFullPath(isoPath);
        var powershell = Path.Combine(
            Environment.SystemDirectory,
            "WindowsPowerShell", "v1.0", "powershell.exe");

        if (!File.Exists(powershell))
            throw new FileNotFoundException("Windows PowerShell не найден.", powershell);

        var escapedPath = fullPath.Replace("'", "''");
        var dismPath = Path.Combine(Environment.SystemDirectory, "dism.exe").Replace("'", "''");
        var script = $@"
$ErrorActionPreference = 'Stop'
$imagePath = '{escapedPath}'
$dismPath = '{dismPath}'
$mounted = $false
try {{
    Write-Output 'Mounting ISO read-only for verification...'
    $null = Mount-DiskImage -ImagePath $imagePath -PassThru -Access ReadOnly -ErrorAction Stop
    $mounted = $true

    $disk = Get-DiskImage -ImagePath $imagePath -ErrorAction Stop | Get-Disk
    $partition = $disk | Get-Partition | Where-Object {{ $_.DriveLetter }} | Select-Object -First 1
    if ($null -eq $partition) {{ throw 'Windows did not assign a drive letter to the ISO.' }}
    $root = ""$($partition.DriveLetter):\""

    $requiredFiles = @(
        'sources\install.wim',
        'sources\boot.wim',
        'boot\etfsboot.com',
        'efi\microsoft\boot\efisys.bin'
    )

    foreach ($relativePath in $requiredFiles) {{
        $candidate = Join-Path $root $relativePath
        if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {{
            throw ""Required file is missing: $relativePath""
        }}
        if ((Get-Item -LiteralPath $candidate).Length -le 0) {{
            throw ""Required file is empty: $relativePath""
        }}
        Write-Output ""Found: $relativePath""
    }}

    foreach ($relativePath in @('sources\install.wim', 'sources\boot.wim')) {{
        $imageFile = Join-Path $root $relativePath
        Write-Output ""Checking WIM metadata: $relativePath""
        & $dismPath /English /Get-WimInfo ""/WimFile:$imageFile"" | Out-String | Write-Output
        if ($LASTEXITCODE -ne 0) {{
            throw ""DISM failed to read $relativePath (exit code $LASTEXITCODE).""
        }}
    }}

    Write-Output 'ISO structure and WIM metadata: PASS'
}}
finally {{
    if ($mounted) {{
        Dismount-DiskImage -ImagePath $imagePath -ErrorAction SilentlyContinue | Out-Null
    }}
}}";

        log?.Invoke($"Проверка ISO: {fullPath}");
        var result = await runner.RunAsync(powershell,
        [
            "-NoLogo", "-NoProfile", "-NonInteractive",
            "-ExecutionPolicy", "Bypass",
            "-Command", script
        ], cancellationToken: cancellationToken);

        log?.Invoke(result.CombinedOutput);
        result.EnsureSuccess("Проверка готового ISO");

        var file = new FileInfo(fullPath);
        var hash = await ComputeSha256Async(fullPath, cancellationToken);
        var summary = $"ISO прошёл проверку структуры и чтения WIM. Размер: {file.Length:N0} байт. SHA-256: {hash}";
        log?.Invoke(summary);
        return summary;
    }

    private static async Task<string> ComputeSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash);
    }
}
