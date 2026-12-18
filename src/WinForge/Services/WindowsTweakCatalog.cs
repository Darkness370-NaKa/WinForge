using WinForge.Models;

namespace WinForge.Services;

public static class WindowsTweakCatalog
{
    public static IReadOnlyList<WindowsTweak> Create(
        bool showFileExtensions,
        bool showHiddenFiles,
        bool darkMode,
        bool limitDiagnostics,
        bool disableConsumerFeatures)
    {
        var tweaks = new List<WindowsTweak>();

        if (showFileExtensions)
        {
            tweaks.Add(new WindowsTweak(
                "show-file-extensions",
                "Показывать расширения файлов",
                "Показывает .txt, .exe и другие расширения в Проводнике.",
                OfflineHive.DefaultUser,
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                "HideFileExt", "REG_DWORD", "0"));
        }

        if (showHiddenFiles)
        {
            tweaks.Add(new WindowsTweak(
                "show-hidden-files",
                "Показывать скрытые файлы",
                "Включает показ скрытых файлов и защищённых системных файлов в Проводнике.",
                OfflineHive.DefaultUser,
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                "Hidden", "REG_DWORD", "1"));

            tweaks.Add(new WindowsTweak(
                "show-super-hidden-files",
                "Показывать защищённые системные файлы",
                "Включает отображение системных файлов, скрытых атрибутом SuperHidden.",
                OfflineHive.DefaultUser,
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                "ShowSuperHidden", "REG_DWORD", "1"));
        }

        if (darkMode)
        {
            tweaks.Add(new WindowsTweak(
                "dark-app-mode",
                "Тёмный режим приложений",
                "Устанавливает тёмную цветовую схему для приложений новых профилей.",
                OfflineHive.DefaultUser,
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", "REG_DWORD", "0"));

            tweaks.Add(new WindowsTweak(
                "dark-system-mode",
                "Тёмный режим Windows",
                "Устанавливает тёмную цветовую схему оболочки Windows для новых профилей.",
                OfflineHive.DefaultUser,
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "SystemUsesLightTheme", "REG_DWORD", "0"));
        }

        if (limitDiagnostics)
        {
            tweaks.Add(new WindowsTweak(
                "required-diagnostics",
                "Минимальный обязательный уровень диагностики",
                "Задаёт уровень Required (1) там, где выбранная редакция Windows поддерживает эту политику.",
                OfflineHive.Software,
                @"Policies\Microsoft\Windows\DataCollection",
                "AllowTelemetry", "REG_DWORD", "1"));
        }

        if (disableConsumerFeatures)
        {
            tweaks.Add(new WindowsTweak(
                "disable-consumer-features",
                "Отключить потребительские рекомендации",
                "Отключает часть автоматически предлагаемого потребительского контента Windows.",
                OfflineHive.Software,
                @"Policies\Microsoft\Windows\CloudContent",
                "DisableWindowsConsumerFeatures", "REG_DWORD", "1"));
        }

        return tweaks;
    }
}
