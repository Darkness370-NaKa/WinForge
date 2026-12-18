namespace WinForge.Models;

public sealed class WindowsSetupOptions
{
    public string UiLanguage { get; set; } = "ru-RU";
    public string InputLocale { get; set; } = "0419:00000419";
    public string SystemLocale { get; set; } = "ru-RU";
    public string UserLocale { get; set; } = "ru-RU";
    public string TimeZone { get; set; } = "Russian Standard Time";
    public string ComputerName { get; set; } = "";
    public bool HideEulaPage { get; set; }
    public bool HideWirelessSetupInOobe { get; set; }
}
