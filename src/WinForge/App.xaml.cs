using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace WinForge;

public partial class App : Application
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinForge", "settings.json");

    public static string ThemePreference { get; private set; } = "system";
    public static bool IsDarkTheme { get; private set; }

    public App()
    {
        InitializeComponent();
        ThemePreference = LoadThemePreference();
        ApplyTheme();
        SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
    }

    public static void CycleTheme()
    {
        var next = ThemePreference switch
        {
            "system" => "dark",
            "dark" => "light",
            _ => "system"
        };

        SetThemePreference(next);
    }

    public static void SetThemePreference(string preference)
    {
        if (preference is not ("light" or "dark" or "system"))
            throw new ArgumentOutOfRangeException(nameof(preference), "Unknown WinForge theme.");

        if (Current is not App app)
            return;

        ThemePreference = preference;
        app.SaveThemePreference();
        app.ApplyTheme();
    }

    public static string GetThemeLabel() => ThemePreference switch
    {
        "light" => "Светлая тема",
        "dark" => "Тёмная тема",
        _ => "Системная тема"
    };

    private string LoadThemePreference()
    {
        try
        {
            if (!File.Exists(SettingsPath))
                return "system";

            var settings = JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(SettingsPath));
            return settings?.Theme is "light" or "dark" or "system" ? settings.Theme : "system";
        }
        catch
        {
            return "system";
        }
    }

    private void SaveThemePreference()
    {
        try
        {
            var directory = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var settings = new UiSettings { Theme = ThemePreference };
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings));
        }
        catch
        {
            // A read-only profile must not prevent the application from changing its theme.
        }
    }

    private void ApplyTheme()
    {
        IsDarkTheme = ThemePreference == "dark" ||
                      (ThemePreference == "system" && IsWindowsUsingDarkAppsTheme());

        SetBrush("AppBackground", IsDarkTheme ? "#141923" : "#F4F6FA");
        SetBrush("SurfaceBrush", IsDarkTheme ? "#1C2431" : "#FFFFFF");
        SetBrush("SidebarBrush", IsDarkTheme ? "#19212D" : "#FFFFFF");
        SetBrush("SurfaceAltBrush", IsDarkTheme ? "#232D3D" : "#F7F8FC");
        SetBrush("InputBackgroundBrush", IsDarkTheme ? "#202A39" : "#FFFFFF");
        SetBrush("TextBrush", IsDarkTheme ? "#EEF2FA" : "#202638");
        SetBrush("MutedBrush", IsDarkTheme ? "#A0ADC1" : "#737D91");
        SetBrush("BorderBrush", IsDarkTheme ? "#303B4D" : "#E5E9F1");
        SetBrush("AccentBrush", IsDarkTheme ? "#938BFF" : "#4F46E5");
        SetBrush("AccentSoftBrush", IsDarkTheme ? "#302D50" : "#EEF0FF");
        SetBrush("ActiveNavForegroundBrush", IsDarkTheme ? "#B7B0FF" : "#4F46E5");
        SetBrush("SelectedRowBrush", IsDarkTheme ? "#302D50" : "#EEF0FF");
    }

    private void SetBrush(string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        Resources[key] = new SolidColorBrush(color);
    }

    private static bool IsWindowsUsingDarkAppsTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return Convert.ToInt32(key?.GetValue("AppsUseLightTheme") ?? 1) == 0;
        }
        catch
        {
            return false;
        }
    }

    private void SystemEvents_UserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (ThemePreference != "system")
            return;

        Dispatcher.BeginInvoke(new Action(ApplyTheme));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;
        base.OnExit(e);
    }

    public sealed class UiSettings
    {
        public string Theme { get; set; } = "system";
    }
}
