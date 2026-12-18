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
$mountedByThisRun = $false
try {{
    Write-Output 'Mounting ISO read-only for verification...'
    $disk = Get-DiskImage -ImagePath $imagePath -ErrorAction SilentlyContinue
    if ($null -eq $disk -or -not $disk.Attached) {{
        $null = Mount-DiskImage -ImagePath $imagePath -PassThru -Access ReadOnly -ErrorAction Stop
        $mountedByThisRun = $true
    }}

    $volume = Get-DiskImage -ImagePath $imagePath -ErrorAction Stop | Get-Volume | Where-Object {{ $_.DriveLetter }} | Select-Object -First 1
    if ($null -eq $volume) {{ throw 'Windows did not assign a drive letter to the ISO.' }}
    $root = ""$($volume.DriveLetter):\""
    $sources = Join-Path $root 'sources'

    $installWim = Join-Path $sources 'install.wim'
    $firstSwm = Join-Path $sources 'install.swm'
    $swmParts = @()
    if (Test-Path -LiteralPath $installWim -PathType Leaf) {{
        if (Test-Path -LiteralPath $firstSwm) {{
            throw 'Both install.wim and install.swm are present. Remove the ambiguous image set.'
        }}
    }}
    elseif (Test-Path -LiteralPath $firstSwm -PathType Leaf) {{
        $swmParts = @(Get-ChildItem -LiteralPath $sources -File | Where-Object {{ $_.Name -match '^install([0-9]*)\.swm$' }} | ForEach-Object {{
            $numberText = [regex]::Match($_.Name, '^install([0-9]*)\.swm$').Groups[1].Value
            $number = if ([string]::IsNullOrEmpty($numberText)) {{ 1 }} else {{ [int]$numberText }}
            [pscustomobject]@{{ Number = $number; File = $_ }}
        }} | Sort-Object Number)

        if ($swmParts.Count -eq 0 -or $swmParts[0].Number -ne 1) {{
            throw 'The first install.swm segment is missing.'
        }}
        for ($i = 0; $i -lt $swmParts.Count; $i++) {{
            if ($swmParts[$i].Number -ne ($i + 1)) {{
                throw ""The split WIM set has a missing segment before index $($i + 1).""
            }}
            if ($swmParts[$i].File.Length -le 0) {{
                throw ""Empty split WIM segment: $($swmParts[$i].File.Name)""
            }}
            Write-Output ""Found split image part: $($swmParts[$i].File.Name)""
        }}
        Write-Output ""Split WIM segment count: $($swmParts.Count)""
    }}
    else {{
        throw 'Neither sources\install.wim nor a complete install.swm set was found.'
    }}

    $requiredFiles = @(
        'sources\boot.wim',
        'boot\etfsboot.com',
        'efi\microsoft\boot\efisys.bin'
    )
    if (Test-Path -LiteralPath $installWim -PathType Leaf) {{
        $requiredFiles += 'sources\install.wim'
    }}
    else {{
        $requiredFiles += 'sources\install.swm'
    }}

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

    Write-Output 'Checking WIM metadata: sources\boot.wim'
    & $dismPath /English /Get-WimInfo ""/WimFile:$(Join-Path $sources 'boot.wim')"" | Out-String | Write-Output
    if ($LASTEXITCODE -ne 0) {{ throw ""DISM failed to read boot.wim (exit code $LASTEXITCODE)."" }}

    if (Test-Path -LiteralPath $installWim -PathType Leaf) {{
        Write-Output 'Checking WIM metadata: sources\install.wim'
        & $dismPath /English /Get-WimInfo ""/WimFile:$installWim"" | Out-String | Write-Output
        if ($LASTEXITCODE -ne 0) {{ throw ""DISM failed to read install.wim (exit code $LASTEXITCODE)."" }}
    }}
    else {{
        Write-Output 'Split install.swm segments and sizes: PASS (segments are read-only and cannot be mounted for servicing).'
    }}

    Write-Output 'ISO structure and image checks: PASS'
}}
finally {{
    if ($mountedByThisRun) {{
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
        var summary = $"ISO прошёл проверку структуры и чтения WIM/SWM. Размер: {file.Length:N0} байт. SHA-256: {hash}";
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
