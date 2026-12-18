using System.IO;
using WinForge.Models;

namespace WinForge.Services;

public sealed class IsoBuilderService(CommandRunner runner)
{
    public async Task BuildAsync(
        ImageWorkspace workspace,
        string outputIso,
        Action<string>? log = null,
        int? splitImageFileSizeMb = null,
        CancellationToken cancellationToken = default)
    {
        if (workspace.IsMounted)
            throw new InvalidOperationException("Сначала сохраните изменения и размонтируйте WIM.");
        if (!Directory.Exists(workspace.IsoRootPath))
            throw new DirectoryNotFoundException("Рабочая папка ISO не найдена.");
        if (!File.Exists(workspace.InstallWimPath))
            throw new FileNotFoundException("В рабочем ISO не найден sources\\install.wim.");

        if (splitImageFileSizeMb is int requestedSplitSize && (requestedSplitSize < 512 || requestedSplitSize > 3990))
            throw new ArgumentOutOfRangeException(nameof(splitImageFileSizeMb), "Для FAT32 задайте размер части от 512 до 3990 МБ.");

        var oscdimg = FindOscdimg();
        if (oscdimg is null)
            throw new FileNotFoundException(
                "Не найден oscdimg.exe. Установите Windows ADK с компонентом «Deployment Tools» или задайте переменную среды WINFORGE_OSCDIMG.");

        var fullOutput = Path.GetFullPath(outputIso);
        if (!string.IsNullOrWhiteSpace(workspace.SourceIsoPath) &&
            string.Equals(fullOutput, Path.GetFullPath(workspace.SourceIsoPath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Нельзя перезаписывать исходный ISO. Выберите другой файл назначения.");

        var fullWorkspace = Path.GetFullPath(workspace.IsoRootPath)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (fullOutput.StartsWith(fullWorkspace, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Сохраняйте итоговый ISO за пределами рабочей папки исходного установочного носителя.");

        var temporaryOutput = Path.Combine(
            Path.GetDirectoryName(fullOutput)!,
            $"{Path.GetFileNameWithoutExtension(fullOutput)}.{Guid.NewGuid():N}.winforge-tmp.iso");
        string? stagingRoot = null;
        string buildSourceRoot = workspace.IsoRootPath;

        try
        {
            if (splitImageFileSizeMb is not null)
            {
                var sourceBytes = CalculateDirectorySize(workspace.IsoRootPath);
                var sourceWimBytes = new FileInfo(workspace.InstallWimPath).Length;
                var volumeRoot = Path.GetPathRoot(workspace.RootPath)
                    ?? throw new InvalidOperationException("Не удалось определить диск рабочей папки.");
                var drive = new DriveInfo(volumeRoot);
                // A staging copy and the split output coexist until the temporary ISO is built.
                var requiredBytes = checked(sourceBytes + sourceWimBytes + 2L * 1024 * 1024 * 1024);
                if (drive.AvailableFreeSpace < requiredBytes)
                    throw new IOException(
                        $"Для подготовки split-WIM требуется дополнительно примерно {requiredBytes / (1024d * 1024 * 1024):0.0} ГБ. На диске доступно {drive.AvailableFreeSpace / (1024d * 1024 * 1024):0.0} ГБ.");

                stagingRoot = Path.Combine(workspace.RootPath, $"Build-{Guid.NewGuid():N}");
                buildSourceRoot = Path.Combine(stagingRoot, "ISO");
                log?.Invoke("Подготовка изолированной копии установочного носителя для split-WIM...");
                await IsoService.CopyDirectoryContentsAsync(workspace.IsoRootPath, buildSourceRoot, log, cancellationToken);

                var stagedSources = Path.Combine(buildSourceRoot, "sources");
                var stagedWim = Path.Combine(stagedSources, "install.wim");
                var stagedSwm = Path.Combine(stagedSources, "install.swm");

                var dismService = new DismService(runner);
                await dismService.SplitImageAsync(
                    stagedWim,
                    stagedSwm,
                    splitImageFileSizeMb.Value,
                    log,
                    cancellationToken);
                File.Delete(stagedWim);

                log?.Invoke("Рабочий install.wim не изменён. В тестовый носитель добавлен полный набор install*.swm.");
            }

            var biosBoot = Path.Combine(buildSourceRoot, "boot", "etfsboot.com");
            var uefiBoot = Path.Combine(buildSourceRoot, "efi", "microsoft", "boot", "efisys.bin");
            if (!File.Exists(biosBoot) || !File.Exists(uefiBoot))
                throw new FileNotFoundException("В установочном носителе не найдены BIOS/UEFI загрузочные файлы.");

            Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
            var bootData = $"2#p0,e,b{biosBoot}#pEF,e,b{uefiBoot}";
            log?.Invoke(splitImageFileSizeMb is null
                ? "Создание загрузочного ISO (BIOS + UEFI) через oscdimg..."
                : "Создание загрузочного ISO (BIOS + UEFI) с разделённым install.swm...");

            var result = await runner.RunAsync(oscdimg,
            [
                "-m",
                "-o",
                "-u2",
                "-udfver102",
                "-lWINFORGE",
                $"-bootdata:{bootData}",
                buildSourceRoot,
                temporaryOutput
            ], cancellationToken: cancellationToken);

            result.EnsureSuccess("Создание ISO через oscdimg");
            if (!File.Exists(temporaryOutput) || new FileInfo(temporaryOutput).Length == 0)
                throw new InvalidOperationException("oscdimg завершился без ошибки, но выходной ISO не найден.");

            File.Move(temporaryOutput, fullOutput, overwrite: true);
            log?.Invoke($"ISO успешно создан: {fullOutput} ({new FileInfo(fullOutput).Length:N0} байт)");
        }
        finally
        {
            if (File.Exists(temporaryOutput))
                File.Delete(temporaryOutput);

            if (!string.IsNullOrWhiteSpace(stagingRoot) && Directory.Exists(stagingRoot))
            {
                try
                {
                    Directory.Delete(stagingRoot, recursive: true);
                }
                catch (Exception ex)
                {
                    log?.Invoke($"Предупреждение: временная папка split-WIM не удалена: {ex.Message}");
                }
            }
        }
    }

    private static long CalculateDirectorySize(string path)
    {
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            total = checked(total + new FileInfo(file).Length);
        return total;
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
