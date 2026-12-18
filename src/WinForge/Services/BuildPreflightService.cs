using System.IO;
using WinForge.Models;

namespace WinForge.Services;

public sealed class BuildPreflightService
{
    private const string GeneratedSetupCompleteMarker = "WinForge generated SetupComplete entry point";

    public IReadOnlyList<BuildValidationIssue> Validate(
        ImageWorkspace workspace,
        string? outputIso,
        IEnumerable<InstallerPackage> installers)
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
            Error("В sources не найден install.wim. Сборка ожидает сохранённый WIM.");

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
        else
            issues.Add(new BuildValidationIssue($"Найден oscdimg: {oscdimg}", false));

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
