using System.IO;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using WinForge.Models;

namespace WinForge.Services;

public sealed class HyperVTestService(CommandRunner runner)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static string PowerShellPath => Path.Combine(
        Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    public async Task<HyperVHostStatus> CheckHostAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(PowerShellPath))
            throw new FileNotFoundException("Windows PowerShell не найден.", PowerShellPath);

        const string script = """
            $ErrorActionPreference = 'SilentlyContinue'
            $module = Get-Module -ListAvailable -Name Hyper-V | Select-Object -First 1
            $getVm = Get-Command Get-VM -ErrorAction SilentlyContinue
            $vmms = Get-Service -Name vmms -ErrorAction SilentlyContinue
            $computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction SilentlyContinue
            $processor = Get-CimInstance -ClassName Win32_Processor -ErrorAction SilentlyContinue | Select-Object -First 1
            [pscustomobject]@{
                HyperVModuleAvailable = ($null -ne $module)
                GetVmCommandAvailable = ($null -ne $getVm)
                VmmsServiceExists = ($null -ne $vmms)
                VmmsServiceRunning = ($null -ne $vmms -and $vmms.Status -eq 'Running')
                HypervisorPresent = ($null -ne $computer -and [bool]$computer.HypervisorPresent)
                FirmwareVirtualizationEnabled = ($null -ne $processor -and [bool]$processor.VirtualizationFirmwareEnabled)
            } | ConvertTo-Json -Compress
            """;

        var result = await RunPowerShellAsync(script, cancellationToken);
        result.EnsureSuccess("Проверка среды Hyper-V");
        using var document = JsonDocument.Parse(ExtractJsonObject(result.StandardOutput));
        var root = document.RootElement;

        return new HyperVHostStatus
        {
            IsAdministrator = DismService.IsAdministrator,
            HyperVModuleAvailable = ReadBool(root, "HyperVModuleAvailable"),
            GetVmCommandAvailable = ReadBool(root, "GetVmCommandAvailable"),
            VmmsServiceExists = ReadBool(root, "VmmsServiceExists"),
            VmmsServiceRunning = ReadBool(root, "VmmsServiceRunning"),
            HypervisorPresent = ReadBool(root, "HypervisorPresent"),
            FirmwareVirtualizationEnabled = ReadBool(root, "FirmwareVirtualizationEnabled")
        };
    }

    public async Task<HyperVTestSession> CreateTestVmAsync(
        string isoPath,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        var host = await CheckHostAsync(cancellationToken);
        if (!host.IsReady)
            throw new InvalidOperationException($"{host.Summary}{Environment.NewLine}{host.Details}");

        DismService.EnsureAdministrator();

        var testsRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WinForge", "HyperVTests");
        var instanceId = $"{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..23];
        var plan = HyperVTestPlanner.Create(isoPath, testsRoot, instanceId);

        if (Directory.Exists(plan.VmDirectory) || File.Exists(plan.VhdxPath))
            throw new IOException("Папка тестовой VM уже существует. Выберите новый запуск, чтобы не затронуть существующие данные.");

        Directory.CreateDirectory(plan.VmDirectory);
        log?.Invoke($"Создание изолированной Hyper-V VM: {plan.VmName}");

        var script = string.Join(Environment.NewLine,
        [
            "$ErrorActionPreference = 'Stop'",
            $"$vmName = '{EscapePowerShell(plan.VmName)}'",
            $"$isoPath = '{EscapePowerShell(plan.IsoPath)}'",
            $"$vmDirectory = '{EscapePowerShell(plan.VmDirectory)}'",
            $"$vhdxPath = '{EscapePowerShell(plan.VhdxPath)}'",
            $"$memoryBytes = {plan.MemoryStartupBytes}",
            $"$diskBytes = {plan.VirtualDiskSizeBytes}",
            "$created = $false",
            "try {",
            "    if (Get-VM -Name $vmName -ErrorAction SilentlyContinue) { throw 'A VM with this name already exists. No existing VM was changed.' }",
            "    $null = New-VM -Name $vmName -Generation 2 -MemoryStartupBytes $memoryBytes -NewVHDPath $vhdxPath -NewVHDSizeBytes $diskBytes -Path $vmDirectory -ErrorAction Stop",
            "    $created = $true",
            "    Set-VMProcessor -VMName $vmName -Count 2 -ErrorAction Stop",
            "    Set-VMMemory -VMName $vmName -DynamicMemoryEnabled $false -ErrorAction Stop",
            "    Set-VM -Name $vmName -AutomaticCheckpointsEnabled $false -ErrorAction Stop",
            "    $dvd = Get-VMDvdDrive -VMName $vmName | Select-Object -First 1",
            "    if ($null -eq $dvd) { $dvd = Add-VMDvdDrive -VMName $vmName -Path $isoPath -ErrorAction Stop }",
            "    else { Set-VMDvdDrive -VMName $vmName -ControllerNumber $dvd.ControllerNumber -ControllerLocation $dvd.ControllerLocation -Path $isoPath -ErrorAction Stop; $dvd = Get-VMDvdDrive -VMName $vmName | Where-Object { $_.Path -eq $isoPath } | Select-Object -First 1 }",
            "    if ($null -eq $dvd) { throw 'Failed to attach the ISO to the VM DVD drive.' }",
            "    Set-VMFirmware -VMName $vmName -EnableSecureBoot On -SecureBootTemplate MicrosoftWindows -FirstBootDevice $dvd -ErrorAction Stop",
            "    $adapters = @(Get-VMNetworkAdapter -VMName $vmName)",
            "    if ($adapters.Count -gt 0) { $adapters | Remove-VMNetworkAdapter -Confirm:$false -ErrorAction Stop }",
            "    $vm = Get-VM -Name $vmName -ErrorAction Stop",
            "    [pscustomobject]@{ State = [string]$vm.State; Generation = [int]$vm.Generation } | ConvertTo-Json -Compress",
            "} catch {",
            "    if ($created) { Remove-VM -Name $vmName -Force -ErrorAction SilentlyContinue | Out-Null }",
            "    throw",
            "}"
        ]);

        try
        {
            var result = await RunPowerShellAsync(script, cancellationToken);
            result.EnsureSuccess("Создание тестовой Hyper-V VM");
            using var document = JsonDocument.Parse(ExtractJsonObject(result.StandardOutput));
            var root = document.RootElement;

            var session = new HyperVTestSession
            {
                VmName = plan.VmName,
                IsoPath = plan.IsoPath,
                TestDirectory = plan.VmDirectory,
                VhdxPath = plan.VhdxPath,
                Generation = plan.Generation,
                MemoryStartupBytes = plan.MemoryStartupBytes,
                ProcessorCount = plan.ProcessorCount,
                VirtualDiskSizeBytes = plan.VirtualDiskSizeBytes,
                SecureBootEnabled = plan.SecureBootEnabled,
                NetworkConnected = plan.ConnectNetwork,
                VmState = root.TryGetProperty("State", out var state) ? state.GetString() ?? "Off" : "Off",
                CreatedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow
            };

            await PersistSessionAsync(session, cancellationToken);
            log?.Invoke($"VM создана. Сеть не подключена; ISO назначен первым загрузочным устройством. Папка: {plan.VmDirectory}");
            return session;
        }
        catch
        {
            if (Directory.Exists(plan.VmDirectory))
                Directory.Delete(plan.VmDirectory, recursive: true);
            throw;
        }
    }

    public async Task<string> StartTestVmAsync(
        HyperVTestSession session,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        DismService.EnsureAdministrator();
        ValidateManagedSession(session);

        var script = string.Join(Environment.NewLine,
        [
            "$ErrorActionPreference = 'Stop'",
            $"$vmName = '{EscapePowerShell(session.VmName)}'",
            $"$isoPath = '{EscapePowerShell(session.IsoPath)}'",
            "$vm = Get-VM -Name $vmName -ErrorAction Stop",
            "if ($vm.Generation -ne 2) { throw 'The WinForge test VM is not Generation 2.' }",
            "$adapters = @(Get-VMNetworkAdapter -VMName $vmName)",
            "if ($adapters.Count -gt 0) { throw 'Network adapters were detected. Start was blocked to preserve the offline test environment.' }",
            "$dvd = Get-VMDvdDrive -VMName $vmName | Where-Object { $_.Path -eq $isoPath } | Select-Object -First 1",
            "if ($null -eq $dvd) { throw 'The expected Windows ISO is no longer attached to this VM.' }",
            "if ($vm.State -ne 'Running') { Start-VM -Name $vmName -ErrorAction Stop | Out-Null }",
            "$vm = Get-VM -Name $vmName -ErrorAction Stop",
            "$vmConnect = Join-Path $env:windir 'System32\vmconnect.exe'",
            "if (Test-Path -LiteralPath $vmConnect) { Start-Process -FilePath $vmConnect -ArgumentList @('localhost', $vmName) }",
            "[pscustomobject]@{ State = [string]$vm.State; ConsoleAvailable = (Test-Path -LiteralPath $vmConnect) } | ConvertTo-Json -Compress"
        ]);

        var result = await RunPowerShellAsync(script, cancellationToken);
        result.EnsureSuccess("Запуск тестовой Hyper-V VM");
        using var document = JsonDocument.Parse(ExtractJsonObject(result.StandardOutput));
        var root = document.RootElement;
        session.VmState = root.TryGetProperty("State", out var state) ? state.GetString() ?? "Unknown" : "Unknown";
        session.UpdatedUtc = DateTime.UtcNow;
        await PersistSessionAsync(session, cancellationToken);

        var consoleAvailable = root.TryGetProperty("ConsoleAvailable", out var console) && console.GetBoolean();
        var summary = consoleAvailable
            ? $"VM запущена ({session.VmState}); открыта консоль VMConnect. Завершите установку Windows и зафиксируйте результат вручную."
            : $"VM запущена ({session.VmState}), но vmconnect.exe не найден. Откройте консоль VM через Hyper-V Manager.";
        log?.Invoke(summary);
        return summary;
    }

    public async Task<(string JsonPath, string MarkdownPath)> SaveReportAsync(
        HyperVTestSession session,
        string verdict,
        string? notes,
        CancellationToken cancellationToken = default)
    {
        ValidateManagedSession(session);

        var allowedVerdicts = new[] { "Не проверено", "Успешно", "Неудачно", "Заблокировано" };
        if (!allowedVerdicts.Contains(verdict, StringComparer.Ordinal))
            throw new ArgumentException("Выберите допустимый результат тестирования.", nameof(verdict));

        session.UserVerdict = verdict;
        session.Notes = notes?.Trim() ?? "";
        session.UpdatedUtc = DateTime.UtcNow;

        var jsonPath = Path.Combine(session.TestDirectory, "test-report.json");
        var markdownPath = Path.Combine(session.TestDirectory, "test-report.md");
        var json = JsonSerializer.Serialize(session, JsonOptions);
        var markdown = BuildMarkdownReport(session);

        await File.WriteAllTextAsync(jsonPath, json, new UTF8Encoding(false), cancellationToken);
        await File.WriteAllTextAsync(markdownPath, markdown, new UTF8Encoding(false), cancellationToken);
        await PersistSessionAsync(session, cancellationToken);
        return (jsonPath, markdownPath);
    }

    private static string BuildMarkdownReport(HyperVTestSession session)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# WinForge — отчёт тестирования ISO в Hyper-V");
        builder.AppendLine();
        builder.AppendLine($"- Результат проверки: **{session.UserVerdict}**");
        builder.AppendLine($"- VM: {session.VmName}");
        builder.AppendLine($"- Состояние VM на момент отчёта: {session.VmState}");
        builder.AppendLine($"- ISO: {session.IsoPath}");
        builder.AppendLine($"- Виртуальный диск: {session.VhdxPath}");
        builder.AppendLine($"- Поколение: {session.Generation}");
        builder.AppendLine($"- Память: {session.MemoryStartupBytes / 1024d / 1024d / 1024d:0.#} ГБ");
        builder.AppendLine($"- Процессоры: {session.ProcessorCount}");
        builder.AppendLine($"- Размер VHDX: {session.VirtualDiskSizeBytes / 1024d / 1024d / 1024d:0.#} ГБ (динамически расширяемый)");
        builder.AppendLine($"- Secure Boot: {(session.SecureBootEnabled ? "включён" : "отключён")}");
        builder.AppendLine($"- Сетевой адаптер: {(session.NetworkConnected ? "подключён" : "отсутствует")}");
        builder.AppendLine($"- Создано UTC: {session.CreatedUtc:O}");
        builder.AppendLine($"- Отчёт обновлён UTC: {session.UpdatedUtc:O}");
        builder.AppendLine();
        builder.AppendLine("## Примечания оператора");
        builder.AppendLine();
        builder.AppendLine(string.IsNullOrWhiteSpace(session.Notes) ? "Не указаны." : session.Notes);
        builder.AppendLine();
        builder.AppendLine("> WinForge создаёт и запускает тестовую VM, но не подтверждает автоматически прохождение OOBE, вход в Windows или работоспособность драйверов. Статус выставляет оператор после проверки консоли VM.");
        return builder.ToString();
    }

    private async Task PersistSessionAsync(HyperVTestSession session, CancellationToken cancellationToken)
    {
        var path = Path.Combine(session.TestDirectory, "session.json");
        var json = JsonSerializer.Serialize(session, JsonOptions);
        await File.WriteAllTextAsync(path, json, new UTF8Encoding(false), cancellationToken);
    }

    private static void ValidateManagedSession(HyperVTestSession session)
    {
        if (string.IsNullOrWhiteSpace(session.VmName) ||
            !session.VmName.StartsWith("WinForge-Test-", StringComparison.Ordinal))
            throw new InvalidOperationException("Сессия не принадлежит тестовому пространству WinForge.");

        var root = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WinForge", "HyperVTests"));
        var expectedPrefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var directory = Path.GetFullPath(session.TestDirectory);
        if (!directory.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Папка тестовой VM находится вне управляемого каталога WinForge.");

        var expectedVhdx = Path.Combine(directory, $"{session.VmName}.vhdx");
        if (!string.Equals(Path.GetFullPath(session.VhdxPath), expectedVhdx, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Путь виртуального диска не совпадает с ожидаемым путём тестовой VM.");
    }

    private async Task<CommandResult> RunPowerShellAsync(string script, CancellationToken cancellationToken)
    {
        if (!File.Exists(PowerShellPath))
            throw new FileNotFoundException("Windows PowerShell не найден.", PowerShellPath);

        return await runner.RunAsync(
            PowerShellPath,
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script],
            cancellationToken: cancellationToken);
    }

    private static bool ReadBool(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.True;

    private static string ExtractJsonObject(string output)
    {
        var text = output.Trim();
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
            throw new InvalidDataException($"PowerShell не вернул ожидаемый JSON. Вывод: {text}");

        return text[start..(end + 1)];
    }

    private static string EscapePowerShell(string value) => value.Replace("'", "''");
}
