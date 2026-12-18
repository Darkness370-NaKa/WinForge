using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace WinForge;

public partial class MainWindow : Window
{
    private readonly ProjectProfile _profile = new();
    private string? _projectFilePath;
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

    public MainWindow()
    {
        InitializeComponent();
        RefreshUi();
    }

    private void ShowPage(string page, string title, string subtitle, Button activeButton)
    {
        DashboardPage.Visibility = Visibility.Collapsed;
        IsoPage.Visibility = Visibility.Collapsed;
        PersonalizationPage.Visibility = Visibility.Collapsed;
        TweaksPage.Visibility = Visibility.Collapsed;
        AppsPage.Visibility = Visibility.Collapsed;
        BuildPage.Visibility = Visibility.Collapsed;

        switch (page)
        {
            case "iso": IsoPage.Visibility = Visibility.Visible; break;
            case "personalization": PersonalizationPage.Visibility = Visibility.Visible; break;
            case "tweaks": TweaksPage.Visibility = Visibility.Visible; break;
            case "apps": AppsPage.Visibility = Visibility.Visible; break;
            case "build": BuildPage.Visibility = Visibility.Visible; break;
            default: DashboardPage.Visibility = Visibility.Visible; break;
        }

        HeaderTitle.Text = title;
        HeaderSubtitle.Text = subtitle;

        foreach (var button in new[] { NavDashboard, NavIso, NavPersonalization, NavTweaks, NavApps, NavBuild })
        {
            button.Background = System.Windows.Media.Brushes.Transparent;
            button.Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush");
        }

        activeButton.Background = (System.Windows.Media.Brush)FindResource("AccentSoftBrush");
        activeButton.Foreground = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(79, 70, 229));
    }

    private void NavDashboard_Click(object sender, RoutedEventArgs e) =>
        ShowPage("dashboard", "Обзор", "Подготовим основу вашей Windows-сборки", NavDashboard);

    private void NavIso_Click(object sender, RoutedEventArgs e) =>
        ShowPage("iso", "ISO и образы", "Выберите исходный установочный образ Windows", NavIso);

    private void NavPersonalization_Click(object sender, RoutedEventArgs e) =>
        ShowPage("personalization", "Персонализация", "Обои, шрифты и визуальный стиль будущей системы", NavPersonalization);

    private void NavTweaks_Click(object sender, RoutedEventArgs e) =>
        ShowPage("tweaks", "Системные настройки", "Сохраните желаемые параметры целевого образа", NavTweaks);

    private void NavApps_Click(object sender, RoutedEventArgs e) =>
        ShowPage("apps", "Программы и драйверы", "Подготовьте набор программ и драйверов", NavApps);

    private void NavBuild_Click(object sender, RoutedEventArgs e) =>
        ShowPage("build", "Сборка ISO", "Проверка проекта и создание загрузочного образа", NavBuild);

    private void OpenIso_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите ISO-образ Windows",
            Filter = "Образы ISO (*.iso)|*.iso",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true) return;

        var file = new FileInfo(dialog.FileName);
        _profile.SourceIso = file.FullName;
        IsoInfoText.Text = $"Размер: {FormatBytes(file.Length)}";
        RefreshUi();
        SaveIfProjectHasPath();
    }

    private void ClearIso_Click(object sender, RoutedEventArgs e)
    {
        _profile.SourceIso = null;
        IsoInfoText.Text = "Поддерживается выбор ISO-файлов Windows.";
        RefreshUi();
        SaveIfProjectHasPath();
    }

    private void ChooseWallpaper_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите обои",
            Filter = "Изображения (*.jpg;*.jpeg;*.png;*.bmp)|*.jpg;*.jpeg;*.png;*.bmp",
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true) return;
        _profile.Wallpaper = dialog.FileName;
        RefreshUi();
        SaveIfProjectHasPath();
    }

    private void AddFonts_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Добавить шрифты",
            Filter = "Шрифты (*.ttf;*.otf)|*.ttf;*.otf",
            Multiselect = true
        };

        if (dialog.ShowDialog(this) != true) return;
        AddUnique(_profile.Fonts, dialog.FileNames);
        RefreshUi();
        SaveIfProjectHasPath();
    }

    private void AddInstallers_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Добавить установщики программ",
            Filter = "Установщики (*.exe;*.msi)|*.exe;*.msi",
            Multiselect = true
        };

        if (dialog.ShowDialog(this) != true) return;
        AddUnique(_profile.Installers, dialog.FileNames);
        RefreshUi();
        SaveIfProjectHasPath();
    }

    private void AddDrivers_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Добавить INF-драйверы",
            Filter = "Файлы драйверов (*.inf)|*.inf",
            Multiselect = true
        };

        if (dialog.ShowDialog(this) != true) return;
        AddUnique(_profile.Drivers, dialog.FileNames);
        RefreshUi();
        SaveIfProjectHasPath();
    }

    private static void AddUnique(List<string> target, IEnumerable<string> values)
    {
        foreach (var value in values)
        {
            if (!target.Contains(value, StringComparer.OrdinalIgnoreCase))
                target.Add(value);
        }
    }

    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox checkBox || checkBox.Tag is not string key) return;

        var value = checkBox.IsChecked == true;
        switch (key)
        {
            case "DisableFirewall": _profile.DisableFirewall = value; break;
            case "DisableDefender": _profile.DisableDefender = value; break;
            case "LimitDiagnostics": _profile.LimitDiagnostics = value; break;
            case "RemoveOneDrive": _profile.RemoveOneDrive = value; break;
            case "DisableConsumerFeatures": _profile.DisableConsumerFeatures = value; break;
        }

        RefreshUi();
        SaveIfProjectHasPath();
    }

    private void CreateProject_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Создать профиль WinForge",
            Filter = "Проект WinForge (*.wfp.json)|*.wfp.json",
            FileName = "My-Windows-Project.wfp.json",
            DefaultExt = ".wfp.json",
            AddExtension = true
        };

        if (dialog.ShowDialog(this) != true) return;
        _projectFilePath = dialog.FileName;
        _profile.Name = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(dialog.FileName));
        SaveProjectToDisk();
    }

    private void SaveProject_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_projectFilePath))
        {
            CreateProject_Click(sender, e);
            return;
        }

        SaveProjectToDisk();
    }

    private void SaveIfProjectHasPath()
    {
        if (!string.IsNullOrWhiteSpace(_projectFilePath))
            SaveProjectToDisk(showConfirmation: false);
    }

    private void SaveProjectToDisk(bool showConfirmation = true)
    {
        try
        {
            _profile.LastSavedUtc = DateTime.UtcNow;
            var json = JsonSerializer.Serialize(_profile, _jsonOptions);
            File.WriteAllText(_projectFilePath!, json);
            if (showConfirmation)
                MessageBox.Show(this, "Профиль проекта сохранён.", "WinForge",
                    MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Не удалось сохранить проект:\n{ex.Message}", "Ошибка сохранения",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenProject_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Открыть профиль WinForge",
            Filter = "Проект WinForge (*.wfp.json)|*.wfp.json|Файлы JSON (*.json)|*.json",
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true) return;

        try
        {
            var json = File.ReadAllText(dialog.FileName);
            var loaded = JsonSerializer.Deserialize<ProjectProfile>(json);
            if (loaded is null) throw new InvalidDataException("Файл проекта пуст или имеет неверный формат.");

            CopyProfile(loaded);
            _projectFilePath = dialog.FileName;
            RefreshUi();
            MessageBox.Show(this, "Проект открыт.", "WinForge",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Не удалось открыть проект:\n{ex.Message}", "Ошибка открытия",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CopyProfile(ProjectProfile source)
    {
        _profile.Name = source.Name;
        _profile.SourceIso = source.SourceIso;
        _profile.Wallpaper = source.Wallpaper;
        _profile.Fonts = source.Fonts ?? new();
        _profile.Installers = source.Installers ?? new();
        _profile.Drivers = source.Drivers ?? new();
        _profile.DisableFirewall = source.DisableFirewall;
        _profile.DisableDefender = source.DisableDefender;
        _profile.LimitDiagnostics = source.LimitDiagnostics;
        _profile.RemoveOneDrive = source.RemoveOneDrive;
        _profile.DisableConsumerFeatures = source.DisableConsumerFeatures;
        _profile.LastSavedUtc = source.LastSavedUtc;
    }

    private void RefreshUi()
    {
        var isoName = string.IsNullOrWhiteSpace(_profile.SourceIso)
            ? "Не выбран"
            : Path.GetFileName(_profile.SourceIso);

        DashboardIsoStatus.Text = isoName;
        IsoPathText.Text = _profile.SourceIso ?? "Файл ещё не выбран";
        WallpaperPathText.Text = _profile.Wallpaper ?? "Обои не выбраны";

        FontsListText.Text = _profile.Fonts.Count == 0
            ? "Пока нет добавленных шрифтов"
            : string.Join(Environment.NewLine, _profile.Fonts.Select(Path.GetFileName));

        InstallersListText.Text = _profile.Installers.Count == 0
            ? "Установщики ещё не добавлены"
            : string.Join(Environment.NewLine, _profile.Installers.Select(Path.GetFileName));

        DriversListText.Text = _profile.Drivers.Count == 0
            ? "Драйверы ещё не добавлены"
            : string.Join(Environment.NewLine, _profile.Drivers.Select(Path.GetFileName));

        DashboardAssetsCount.Text = $"{_profile.Fonts.Count + (_profile.Wallpaper is null ? 0 : 1)} файлов";
        DashboardTweaksCount.Text = $"{CountEnabledTweaks()} включено";

        SetCheckBox("DisableFirewall", _profile.DisableFirewall);
        SetCheckBox("DisableDefender", _profile.DisableDefender);
        SetCheckBox("LimitDiagnostics", _profile.LimitDiagnostics);
        SetCheckBox("RemoveOneDrive", _profile.RemoveOneDrive);
        SetCheckBox("DisableConsumerFeatures", _profile.DisableConsumerFeatures);
    }

    private void SetCheckBox(string tag, bool value)
    {
        var checkBox = FindCheckBox(TweaksPage, tag);
        if (checkBox is not null) checkBox.IsChecked = value;
    }

    private static CheckBox? FindCheckBox(DependencyObject parent, string tag)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is CheckBox checkBox && string.Equals(checkBox.Tag as string, tag, StringComparison.Ordinal))
                return checkBox;

            var nested = FindCheckBox(child, tag);
            if (nested is not null) return nested;
        }
        return null;
    }

    private int CountEnabledTweaks() =>
        new[] { _profile.DisableFirewall, _profile.DisableDefender, _profile.LimitDiagnostics,
            _profile.RemoveOneDrive, _profile.DisableConsumerFeatures }.Count(x => x);

    private static string FormatBytes(long bytes)
    {
        string[] units = ["Б", "КБ", "МБ", "ГБ", "ТБ"];
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return $"{size:0.##} {units[unit]}";
    }

    private void About_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(this,
            "WinForge 0.1.0\n\nРабочее пространство для создания профилей кастомизации Windows.\n\nНа этой стадии файлы и параметры сохраняются в проект, но исходный ISO и текущая система не изменяются.",
            "О WinForge", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}

public sealed class ProjectProfile
{
    public string Name { get; set; } = "Новый проект";
    public string? SourceIso { get; set; }
    public string? Wallpaper { get; set; }
    public List<string> Fonts { get; set; } = new();
    public List<string> Installers { get; set; } = new();
    public List<string> Drivers { get; set; } = new();
    public bool DisableFirewall { get; set; }
    public bool DisableDefender { get; set; }
    public bool LimitDiagnostics { get; set; }
    public bool RemoveOneDrive { get; set; }
    public bool DisableConsumerFeatures { get; set; }
    public DateTime LastSavedUtc { get; set; } = DateTime.UtcNow;
}
