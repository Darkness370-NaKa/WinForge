using System.IO;
using WinForge.Models;

namespace WinForge.Services;

public sealed class OfflineRegistryService(CommandRunner runner)
{
    public async Task ApplyAsync(
        ImageWorkspace workspace,
        IEnumerable<WindowsTweak> tweaks,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        if (!workspace.IsMounted || !Directory.Exists(workspace.MountPath))
            throw new InvalidOperationException("Сначала смонтируйте образ Windows.");
        DismService.EnsureAdministrator();

        var selected = tweaks.ToList();
        if (selected.Count == 0)
            throw new InvalidOperationException("Не выбрано ни одной системной настройки.");

        var softwareHivePath = Path.Combine(workspace.MountPath, "Windows", "System32", "Config", "SOFTWARE");
        var defaultUserHivePath = Path.Combine(workspace.MountPath, "Users", "Default", "NTUSER.DAT");

        var needsSoftware = selected.Any(x => x.Hive == OfflineHive.Software);
        var needsDefaultUser = selected.Any(x => x.Hive == OfflineHive.DefaultUser);

        if (needsSoftware && !File.Exists(softwareHivePath))
            throw new FileNotFoundException("Не найден офлайн-улей SOFTWARE.", softwareHivePath);
        if (needsDefaultUser && !File.Exists(defaultUserHivePath))
            throw new FileNotFoundException("Не найден профиль Default (NTUSER.DAT).", defaultUserHivePath);

        var softwareName = $"HKLM\\WFSoftware_{Guid.NewGuid():N}";
        var userName = $"HKU\\WFDefault_{Guid.NewGuid():N}";
        var softwareLoaded = false;
        var userLoaded = false;

        try
        {
            if (needsSoftware)
            {
                await RunRegAsync(["load", softwareName, softwareHivePath], cancellationToken);
                softwareLoaded = true;
            }

            if (needsDefaultUser)
            {
                await RunRegAsync(["load", userName, defaultUserHivePath], cancellationToken);
                userLoaded = true;
            }

            foreach (var tweak in selected)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var hiveName = tweak.Hive == OfflineHive.Software ? softwareName : userName;
                var key = $"{hiveName}\\{tweak.SubKey}";
                await RunRegAsync(
                    ["add", key, "/v", tweak.ValueName, "/t", tweak.ValueType, "/d", tweak.ValueData, "/f"],
                    cancellationToken);

                log?.Invoke($"Применено: {tweak.Name}");
            }

            log?.Invoke($"Применено параметров офлайн-реестра: {selected.Count}.");
        }
        finally
        {
            if (userLoaded)
                await TryUnloadHiveAsync(userName, log);
            if (softwareLoaded)
                await TryUnloadHiveAsync(softwareName, log);
        }
    }

    private async Task RunRegAsync(IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        var regPath = Path.Combine(Environment.SystemDirectory, "reg.exe");
        var result = await runner.RunAsync(regPath, arguments, cancellationToken: cancellationToken);
        result.EnsureSuccess("Изменение офлайн-реестра");
    }

    private async Task TryUnloadHiveAsync(string hiveName, Action<string>? log)
    {
        try
        {
            var regPath = Path.Combine(Environment.SystemDirectory, "reg.exe");
            var result = await runner.RunAsync(regPath, ["unload", hiveName]);
            result.EnsureSuccess("Отключение офлайн-улья реестра");
        }
        catch (Exception ex)
        {
            log?.Invoke($"Предупреждение: не удалось отключить {hiveName}: {ex.Message}");
        }
    }
}
