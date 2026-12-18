using System.IO;
using WinForge.Models;

namespace WinForge.Services;

public sealed class IsoBuilderService(CommandRunner runner)
{
    public async Task BuildAsync(
        ImageWorkspace workspace,
        string outputIso,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        if (workspace.IsMounted)
            throw new InvalidOperationException("Сначала сохраните изменения и размонтируйте WIM.");
        if (!Directory.Exists(workspace.IsoRootPath))
            throw new DirectoryNotFoundException("Рабочая папка ISO не найдена.");
        if (!File.Exists(workspace.InstallWimPath))
            throw new FileNotFoundException("В рабочем ISO не найден sources\\install.wim.");

        var oscdimg = FindOscdimg();
        if (oscdimg is null)
            throw new FileNotFoundException(
                "Не найден oscdimg.exe. Установите Windows ADK с компонентом «Deployment Tools» или задайте переменную среды WINFORGE_OSCDIMG.");

        var biosBoot = Path.Combine(workspace.IsoRootPath, "boot", "etfsboot.com");
        var uefiBoot = Path.Combine(workspace.IsoRootPath, "efi", "microsoft", "boot", "efisys.bin");
        if (!File.Exists(biosBoot) || !File.Exists(uefiBoot))
            throw new FileNotFoundException("В исходном установочном носителе не найдены BIOS/UEFI загрузочные файлы.");

        var fullOutput = Path.GetFullPath(outputIso);
        if (!string.IsNullOrWhiteSpace(workspace.SourceIsoPath) &&
            string.Equals(fullOutput, Path.GetFullPath(workspace.SourceIsoPath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Нельзя перезаписывать исходный ISO. Выберите другой файл назначения.");

        var fullWorkspace = Path.GetFullPath(workspace.IsoRootPath) + Path.DirectorySeparatorChar;
        if (fullOutput.StartsWith(fullWorkspace, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Сохраняйте итоговый ISO за пределами рабочей папки исходного установочного носителя.");

        Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
        var temporaryOutput = fullOutput + ".winforge-tmp";
        if (File.Exists(temporaryOutput))
            File.Delete(temporaryOutput);

        var bootData = $"2#p0,e,b{biosBoot}#pEF,e,b{uefiBoot}";
        log?.Invoke("Создание загрузочного ISO (BIOS + UEFI) через oscdimg...");

        try
        {
            var result = await runner.RunAsync(oscdimg,
            [
                "-m",
                "-o",
                "-u2",
                "-udfver102",
                "-lWINFORGE",
                $"-bootdata:{bootData}",
                workspace.IsoRootPath,
                temporaryOutput
            ], cancellationToken: cancellationToken);

            result.EnsureSuccess("Создание ISO через oscdimg");
            if (!File.Exists(temporaryOutput))
                throw new InvalidOperationException("oscdimg завершился без ошибки, но выходной ISO не найден.");

            File.Move(temporaryOutput, fullOutput, overwrite: true);
            log?.Invoke($"ISO успешно создан: {fullOutput} ({new FileInfo(fullOutput).Length:N0} байт)");
        }
        catch
        {
            if (File.Exists(temporaryOutput))
                File.Delete(temporaryOutput);
            throw;
        }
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

        foreach (var root in roots.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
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
