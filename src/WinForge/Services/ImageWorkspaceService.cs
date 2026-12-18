using System.IO;
using WinForge.Models;

namespace WinForge.Services;

public sealed class ImageWorkspaceService(IsoService isoService, DismService dismService)
{
    public async Task<ImageWorkspace> PrepareAndMountAsync(
        string sourceIso,
        WindowsImageInfo selectedImage,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        DismService.EnsureAdministrator();

        if (!File.Exists(sourceIso))
            throw new FileNotFoundException("Исходный ISO больше не существует.", sourceIso);

        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WinForge", "Workspaces",
            $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");

        var volumeRoot = Path.GetPathRoot(root)
            ?? throw new InvalidOperationException("Не удалось определить диск для рабочей папки WinForge.");
        var drive = new DriveInfo(volumeRoot);
        var isoBytes = new FileInfo(sourceIso).Length;
        var estimatedRequiredBytes = checked(isoBytes * 2 + 10L * 1024 * 1024 * 1024);
        if (drive.AvailableFreeSpace < estimatedRequiredBytes)
        {
            throw new IOException(
                $"Недостаточно свободного места на диске {volumeRoot}. Доступно: {drive.AvailableFreeSpace / (1024d * 1024 * 1024):0.0} ГБ; рекомендуемый запас: {estimatedRequiredBytes / (1024d * 1024 * 1024):0.0} ГБ.");
        }

        var isoRoot = Path.Combine(root, "ISO");
        var mountPath = Path.Combine(root, "Mount");
        Directory.CreateDirectory(root);

        string? mountedDrive = null;
        try
        {
            log?.Invoke("Подключение исходного ISO...");
            mountedDrive = await isoService.MountIsoAsync(sourceIso, cancellationToken);
            var sourceImage = IsoService.FindInstallImage(mountedDrive);

            log?.Invoke("Создание рабочей копии файлов установочного носителя. Исходный ISO останется без изменений.");
            await IsoService.CopyDirectoryContentsAsync(mountedDrive, isoRoot, log, cancellationToken);

            var stagedSources = Path.Combine(isoRoot, "sources");
            var stagedImage = Path.Combine(stagedSources, "install.wim");
            var isEsd = string.Equals(Path.GetExtension(sourceImage), ".esd", StringComparison.OrdinalIgnoreCase);
            var mountIndex = selectedImage.Index;

            if (isEsd)
            {
                var stagedEsd = Path.Combine(stagedSources, "install.esd");
                log?.Invoke("Конвертация выбранной редакции ESD в редактируемый WIM...");
                await dismService.ExportImageAsync(stagedEsd, selectedImage.Index, stagedImage, log, cancellationToken);
                File.Delete(stagedEsd);
                mountIndex = 1;
            }

            Directory.CreateDirectory(mountPath);
            await dismService.MountImageAsync(stagedImage, mountIndex, mountPath, log, cancellationToken);

            log?.Invoke($"Образ «{selectedImage.Name}» смонтирован. Рабочая копия: {root}");
            return new ImageWorkspace
            {
                RootPath = root,
                SourceIsoPath = Path.GetFullPath(sourceIso),
                SelectedImageName = selectedImage.Name,
                MountIndex = mountIndex,
                IsMounted = true
            };
        }
        catch
        {
            log?.Invoke("Подготовка рабочего образа завершилась ошибкой. Рабочая папка сохранена для диагностики.");
            throw;
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(mountedDrive))
            {
                try
                {
                    await isoService.DismountIsoAsync(sourceIso, CancellationToken.None);
                    log?.Invoke("Исходный ISO отключён.");
                }
                catch (Exception ex)
                {
                    log?.Invoke($"Предупреждение: не удалось отключить ISO автоматически: {ex.Message}");
                }
            }
        }
    }

    public ImageWorkspace Reopen(string rootPath, string sourceIso, string imageName, int mountIndex)
    {
        if (!Directory.Exists(rootPath))
            throw new DirectoryNotFoundException("Рабочая папка проекта не найдена.");

        if (!File.Exists(Path.Combine(rootPath, "ISO", "sources", "install.wim")))
            throw new FileNotFoundException("В рабочей папке не найден sources\\install.wim.");

        return new ImageWorkspace
        {
            RootPath = rootPath,
            SourceIsoPath = sourceIso,
            SelectedImageName = imageName,
            MountIndex = mountIndex,
            IsMounted = false
        };
    }
}
