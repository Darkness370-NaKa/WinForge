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
        var isSplitSource = string.Equals(selectedImage.SourceFormat, "SWM", StringComparison.OrdinalIgnoreCase);
        var splitExpansionReserve = isSplitSource
            ? Math.Max(20L * 1024 * 1024 * 1024,
                checked((selectedImage.SizeBytes ?? 30L * 1024 * 1024 * 1024) * 2))
            : 0L;
        var estimatedRequiredBytes = checked(
            isoBytes * 2 + 10L * 1024 * 1024 * 1024 + splitExpansionReserve);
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
            var extension = Path.GetExtension(sourceImage);
            var isEsd = extension.Equals(".esd", StringComparison.OrdinalIgnoreCase);
            var isSwm = extension.Equals(".swm", StringComparison.OrdinalIgnoreCase);
            var mountIndex = selectedImage.Index;

            if (isEsd)
            {
                var stagedEsd = Path.Combine(stagedSources, "install.esd");
                log?.Invoke("Конвертация выбранной редакции ESD в редактируемый WIM...");
                await dismService.ExportImageAsync(stagedEsd, selectedImage.Index, stagedImage, log, cancellationToken);
                File.Delete(stagedEsd);
                mountIndex = 1;
            }
            else if (isSwm)
            {
                var stagedSwm = Path.Combine(stagedSources, "install.swm");
                var parts = SplitImageSetInspector.GetParts(stagedSources);
                log?.Invoke($"Найден разделённый образ SWM: частей {parts.Count}. Для редактирования выбранная редакция будет преобразована в отдельный WIM.");

                var applyDirectory = Path.Combine(root, "SwmApply");
                Directory.CreateDirectory(applyDirectory);
                await dismService.ApplySplitImageAsync(
                    stagedSwm,
                    SplitImageSetInspector.GetWildcardPath(stagedSources),
                    selectedImage.Index,
                    applyDirectory,
                    log,
                    cancellationToken);

                await dismService.CaptureImageAsync(
                    applyDirectory,
                    stagedImage,
                    selectedImage.Name,
                    selectedImage.Description,
                    log,
                    cancellationToken);

                Directory.Delete(applyDirectory, recursive: true);
                foreach (var part in parts)
                    File.Delete(part);

                mountIndex = 1;
                log?.Invoke("Разделённый исходный образ преобразован в редактируемый install.wim; оригинальный ISO не изменён.");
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
            log?.Invoke("Подготовка рабочего образа завершилась ошибкой. Проверяем, не осталось ли частично смонтированного WIM...");
            try
            {
                if (Directory.Exists(mountPath) &&
                    await dismService.IsImageMountedAsync(mountPath, CancellationToken.None))
                {
                    await dismService.UnmountImageAsync(
                        mountPath, commit: false, log, CancellationToken.None);
                    log?.Invoke("Частично смонтированный WIM безопасно отменён через DISM /Discard.");
                }
            }
            catch (Exception cleanupError)
            {
                log?.Invoke($"Предупреждение: не удалось автоматически отменить частичное монтирование: {cleanupError.Message}");
            }

            log?.Invoke("Рабочая папка сохранена для диагностики.");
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
