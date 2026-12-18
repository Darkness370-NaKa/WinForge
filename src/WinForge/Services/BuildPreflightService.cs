using System.IO;
using WinForge.Models;

namespace WinForge.Services;

public sealed class BuildPreflightService
{
    private const string GeneratedSetupCompleteMarker = "WinForge generated SetupComplete entry point";
    private const string GeneratedAnswerFileMarker = "WinForge generated answer file";

    public IReadOnlyList<BuildValidationIssue> Validate(
        ImageWorkspace workspace,
        string? outputIso,
        IEnumerable<InstallerPackage> installers,
        bool includeAnswerFile = false,
        int? splitImageFileSizeMb = null)
    {
        var issues = new List<BuildValidationIssue>();
        void Error(string message) => issues.Add(new BuildValidationIssue(message, true));
        void Warning(string message) => issues.Add(new BuildValidationIssue(message, false));

        if (workspace.IsMounted)
            Error("WIM всё ещё смонтирован. Сначала сохраните или отмените изменения.");

        if (!Directory.Exists(workspace.IsoRootPath))
        {
            Error($"Рабочая папка ISO не найдена: {workspace.IsoRootPath}");
            return issues;
        }

        if (!File.Exists(workspace.InstallWimPath))
            Error("В sources не найден install.wim. Рабочая редакция должна быть сохранена в редактируемый WIM.");

        var sourcesDirectory = Path.Combine(workspace.IsoRootPath, "sources");
        if (!File.Exists(Path.Combine(sourcesDirectory, "boot.wim")))
            Error("Не найден sources\\boot.wim — установочная среда Windows отсутствует.");

        var biosBoot = Path.Combine(workspace.IsoRootPath, "boot", "etfsboot.com");
        var uefiBoot = Path.Combine(workspace.IsoRootPath, "efi", "microsoft", "boot", "efisys.bin");
        if (!File.Exists(biosBoot))
            Error("Не найден boot\\etfsboot.com — невозможно создать BIOS-загрузку.");
        if (!File.Exists(uefiBoot))
            Error("Не найден efi\\microsoft\\boot\\efisys.bin — невозможно создать UEFI-загрузку.");

        var oscdimg = FindOscdimg();
        if (oscdimg is null)
            Error("Не найден oscdimg.exe. Установите Windows ADK → Deployment Tools или задайте WINFORGE_OSCDIMG.");

        if (splitImageFileSizeMb is not null)
        {
            if (splitImageFileSizeMb is < 512 or > 3990)
                Error("Размер split-WIM должен быть от 512 до 3990 МБ, чтобы каждая часть помещалась на FAT32.");
            else
            {
                try
                {
                    var bytes = Directory.EnumerateFiles(workspace.IsoRootPath, "*", SearchOption.AllDirectories)
                        .Sum(path => new FileInfo(path).Length);
                    var wimBytes = new FileInfo(workspace.InstallWimPath).Length;
                    var root = Path.GetPathRoot(workspace.RootPath)
                        ?? throw new InvalidOperationException("Не удалось определить диск рабочей папки.");
                    var free = new DriveInfo(root).AvailableFreeSpace;
                    var required = checked(bytes + wimBytes + 2L * 1024 * 1024 * 1024);
                    if (free < required)
                        Error($"Для временной копии ISO и разделения WIM требуется примерно {required / (1024d * 1024 * 1024):0.0} ГБ; доступно {free / (1024d * 1024 * 1024):0.0} ГБ.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
                {
                    Error($"Не удалось проверить место для split-WIM: {ex.Message}");
                }
            }
        }

        var answerFilePath = Path.Combine(workspace.IsoRootPath, WindowsSetupAnswerFileService.FileName);
        if (File.Exists(answerFilePath))
        {
            try
            {
                var generated = File.ReadLines(answerFilePath).Take(4)
                    .Any(line => line.Contains(GeneratedAnswerFileMarker, StringComparison.OrdinalIgnoreCase));

                if (includeAnswerFile && !generated)
                    Error("Найден пользовательский Autounattend.xml. WinForge не будет перезаписывать его.");
                else if (!includeAnswerFile && !generated)
                    Warning("Пользовательский Autounattend.xml останется в итоговом ISO и может быть автоматически применён Windows Setup.");
            }
            catch (Exception ex)
            {
                Error($"Не удалось проверить Autounattend.xml: {ex.Message}");
            }
        }

        var enabledInstallers = installers.Where(x => x.IsEnabled).ToList();
        foreach (var installer in enabledInstallers)
        {
            if (string.IsNullOrWhiteSpace(installer.FilePath) || !File.Exists(installer.FilePath))
            {
                Error($"Установщик недоступен: {installer.FilePath}");
                continue;
            }

            var extension = Path.GetExtension(installer.FilePath);
            if (!extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
                !extension.Equals(".msi", StringComparison.OrdinalIgnoreCase))
                Error($"Неподдерживаемый тип установщика: {installer.FilePath}");
            else if (extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
                     string.IsNullOrWhiteSpace(installer.Arguments))
                Warning($"Для EXE не указаны тихие аргументы: {Path.GetFileName(installer.FilePath)}. Установка может показать окно мастера.");
        }

        if (enabledInstallers.Count > 0)
        {
            var setupComplete = Path.Combine(
                sourcesDirectory, "$OEM$", "$$", "Setup", "Scripts", "SetupComplete.cmd");

            if (File.Exists(setupComplete))
            {
                try
                {
                    var existing = File.ReadAllText(setupComplete);
                    if (!existing.Contains(GeneratedSetupCompleteMarker, StringComparison.OrdinalIgnoreCase))
                        Error("Найден пользовательский SetupComplete.cmd. WinForge не будет перезаписывать его; сначала объедините сценарии вручную.");
                }
                catch (Exception ex)
                {
                    Error($"Не удалось проверить SetupComplete.cmd: {ex.Message}");
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(outputIso))
        {
            try
            {
                var fullOutput = Path.GetFullPath(outputIso);
                if (!string.IsNullOrWhiteSpace(workspace.SourceIsoPath) &&
                    string.Equals(fullOutput, Path.GetFullPath(workspace.SourceIsoPath), StringComparison.OrdinalIgnoreCase))
                    Error("Нельзя перезаписывать исходный ISO. Выберите другой файл назначения.");

                var fullWorkspace = Path.GetFullPath(workspace.IsoRootPath)
                    .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (fullOutput.StartsWith(fullWorkspace, StringComparison.OrdinalIgnoreCase))
                    Error("Итоговый ISO должен сохраняться за пределами рабочей папки исходного установочного носителя.");

                if (File.Exists(fullOutput))
                    Warning("Файл назначения уже существует. Он будет заменён только после успешного создания временного ISO.");
            }
            catch (Exception ex)
            {
                Error($"Некорректный путь выходного ISO: {ex.Message}");
            }
        }

        return issues;
    }

    private static string? FindOscdimg()
    {
        var configured = Environment.GetEnvironmentVariable("WINFORGE_OSCDIMG");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return configured;

        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
        };

        foreach (var root in roots.Where(x => !string.IsNullOrWhiteSpace(x))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var candidate = Path.Combine(root,
                "Windows Kits", "10", "Assessment and Deployment Kit",
                "Deployment Tools", "amd64", "Oscdimg", "oscdimg.exe");

            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }
}
