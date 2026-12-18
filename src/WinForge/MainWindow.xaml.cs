using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using WinForge.Models;
using WinForge.Services;

namespace WinForge;

public partial class MainWindow : Window
{
    private readonly ProjectProfile _profile = new();
    private readonly CommandRunner _commandRunner = new();
    private readonly DismService _dismService;
    private readonly IsoService _isoService;
    private readonly ImageWorkspaceService _workspaceService;
    private readonly ImageCustomizationService _customizationService;
    private readonly IsoBuilderService _isoBuilderService;
    private readonly OfflineRegistryService _offlineRegistryService;
    private readonly PostInstallService _postInstallService = new();
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

    private string? _projectFilePath;
    private string? _sourceInstallImagePath;
    private List<WindowsImageInfo> _availableImages = [];
    private ImageWorkspace? _workspace;
    private bool _busy;
    private bool _isRefreshing;

    public MainWindow()
    {
        InitializeComponent();

        _dismService = new DismService(_commandRunner);
        _isoService = new IsoService(_commandRunner);
        _workspaceService = new ImageWorkspaceService(_isoService, _dismService);
        _customizationService = new ImageCustomizationService(_dismService, _commandRunner);
        _isoBuilderService = new IsoBuilderService(_commandRunner);
        _offlineRegistryService = new OfflineRegistryService(_commandRunner);

        InstallerPackagesGrid.ItemsSource = _profile.InstallerPackages;
        RefreshUi();
        UpdateWorkspaceUi();
        Log("WinForge запущен. Исходные образы защищены: редактирование выполняется в отдельной рабочей копии.");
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
        ShowPage("iso", "ISO и образы", "Просмотр редакций, обслуживание WIM и интеграция драйверов", NavIso);

    private void NavPersonalization_Click(object sender, RoutedEventArgs e) =>
        ShowPage("personalization", "Персонализация", "Обои, шрифты и визуальный стиль будущей системы", NavPersonalization);

    private void NavTweaks_Click(object sender, RoutedEventArgs e) =>
        ShowPage("tweaks", "Системные настройки", "Сохраните желаемые параметры целевого образа", NavTweaks);

    private void NavApps_Click(object sender, RoutedEventArgs e) =>
        ShowPage("apps", "Программы и драйверы", "Подготовьте набор программ и драйверов", NavApps);

    private void NavBuild_Click(object sender, RoutedEventArgs e) =>
        ShowPage("build", "Сборка ISO", "Создание финального установочного образа", NavBuild);

    private void OpenIso_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace?.IsMounted == true)
        {
            MessageBox.Show(this, "Сначала сохраните или отмените текущее монтирование WIM.",
                "Образ занят", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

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
        _sourceInstallImagePath = null;
        _availableImages.Clear();
        AvailableImagesComboBox.ItemsSource = null;
        ImageScanInfoText.Text = "ISO выбран. Нажмите «Прочитать редакции».";
        IsoInfoText.Text = $"Размер: {FormatBytes(file.Length)}";
        RefreshUi();
        SaveIfProjectHasPath();
        Log($"Выбран исходный ISO: {file.FullName}");
    }

    private void ClearIso_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace?.IsMounted == true)
        {
            MessageBox.Show(this, "Нельзя очистить ISO, пока WIM смонтирован.",
                "Образ занят", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _profile.SourceIso = null;
        _sourceInstallImagePath = null;
        _availableImages.Clear();
        AvailableImagesComboBox.ItemsSource = null;
        IsoInfoText.Text = "Поддерживается выбор ISO-файлов Windows.";
        ImageScanInfoText.Text = "Сначала выберите ISO и прочитайте список редакций.";
        RefreshUi();
        SaveIfProjectHasPath();
    }

    private async void ScanIso_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(_profile.SourceIso) || !File.Exists(_profile.SourceIso))
                throw new InvalidOperationException("Сначала выберите существующий ISO-файл.");

            DismService.EnsureAdministrator();
            Log("Подключаем ISO для чтения списка редакций...");
            var drive = await _isoService.MountIsoAsync(_profile.SourceIso);

            try
            {
                _sourceInstallImagePath = IsoService.FindInstallImage(drive);
                Log($"Найден образ: {Path.GetFileName(_sourceInstallImagePath)}");
                var images = await _dismService.GetImageInfoAsync(_sourceInstallImagePath);

                _availableImages = images.ToList();
                AvailableImagesComboBox.ItemsSource = _availableImages;
                AvailableImagesComboBox.SelectedIndex = 0;
                ImageScanInfoText.Text = $"Найдено редакций: {_availableImages.Count}. Выберите нужную редакцию и подготовьте рабочую копию.";
                IsoInfoText.Text = $"Образ установки: {Path.GetFileName(_sourceInstallImagePath)} · редакций: {_availableImages.Count}";
                Log($"DISM прочитал редакции: {_availableImages.Count}");
            }
            finally
            {
                await _isoService.DismountIsoAsync(_profile.SourceIso);
                Log("ISO отключён после чтения сведений.");
            }
        });
    }

    private async void PrepareWorkspace_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(_profile.SourceIso))
                throw new InvalidOperationException("Сначала выберите ISO-файл.");
            if (!File.Exists(_profile.SourceIso))
                throw new FileNotFoundException("Исходный ISO не найден.", _profile.SourceIso);
            if (AvailableImagesComboBox.SelectedItem is not WindowsImageInfo selected)
                throw new InvalidOperationException("Сначала прочитайте редакции ISO и выберите одну из них.");

            DismService.EnsureAdministrator();
            if (_workspace?.IsMounted == true)
                throw new InvalidOperationException("Другой образ уже смонтирован. Сначала сохраните или отмените его.");

            _workspace = await _workspaceService.PrepareAndMountAsync(
                _profile.SourceIso, selected, Log);

            _profile.WorkspacePath = _workspace.RootPath;
            _profile.WorkspaceImageName = _workspace.SelectedImageName;
            _profile.WorkspaceImageIndex = _workspace.MountIndex;
            SaveIfProjectHasPath();
            UpdateWorkspaceUi();
            Log("Рабочий образ готов к обслуживанию.");
        });
    }

    private async void ApplyDrivers_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace?.IsMounted != true)
        {
            MessageBox.Show(this, "Сначала подготовьте и смонтируйте рабочий образ.",
                "Нет смонтированного образа", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_profile.Drivers.Count == 0)
        {
            MessageBox.Show(this, "Сначала добавьте INF-драйверы в разделе «Программы и драйверы».",
                "Нет драйверов", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var answer = MessageBox.Show(this,
            $"Интегрировать в выбранный образ {_profile.Drivers.Count} INF-драйвер(ов)?\n\nИзменения попадут в рабочий WIM и сохранятся только после нажатия «Сохранить WIM».",
            "Подтвердите интеграцию драйверов", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        await RunBusyAsync(async () =>
        {
            await _customizationService.AddDriversAsync(_workspace, _profile.Drivers, Log);
            Log("Интеграция драйверов завершена.");
        });
    }

    private async void ApplyPersonalization_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace?.IsMounted != true)
        {
            MessageBox.Show(this, "Сначала подготовьте и смонтируйте рабочий образ.",
                "Нет смонтированного образа", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var hasWallpaper = !string.IsNullOrWhiteSpace(_profile.Wallpaper);
        if (!hasWallpaper && _profile.Fonts.Count == 0)
        {
            MessageBox.Show(this, "Добавьте обои или шрифты в разделе «Персонализация».",
                "Нет файлов оформления", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var answer = MessageBox.Show(this,
            "Скопировать обои и шрифты в смонтированный образ Windows и зарегистрировать их в офлайн-реестре?\n\nБудет изменена только рабочая копия образа.",
            "Подтвердите персонализацию", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        await RunBusyAsync(async () =>
        {
            await _customizationService.ApplyPersonalizationAsync(
                _workspace, _profile.Wallpaper, _profile.Fonts, Log);
            Log("Персонализация добавлена в рабочий образ.");
        });
    }

    private async void CommitImage_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace?.IsMounted != true)
        {
            MessageBox.Show(this, "Сейчас нет смонтированного WIM для сохранения.",
                "Нет активного образа", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var answer = MessageBox.Show(this,
            "Сохранить все изменения в рабочий install.wim и размонтировать образ?\n\nПосле сохранения отменить изменения этой сессии будет нельзя.",
            "Сохранить изменения WIM", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        await RunBusyAsync(async () =>
        {
            await _dismService.UnmountImageAsync(_workspace.MountPath, commit: true, log: Log);
            _workspace.IsMounted = false;
            SaveIfProjectHasPath();
            UpdateWorkspaceUi();
            Log("WIM сохранён. Теперь можно создать установочный ISO.");
        });
    }

    private async void DiscardImage_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace?.IsMounted != true)
        {
            MessageBox.Show(this, "Сейчас нет смонтированного WIM.",
                "Нет активного образа", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var answer = MessageBox.Show(this,
            "Отменить все изменения текущего монтирования?\n\nДрайверы, обои и шрифты, добавленные с момента последнего сохранения WIM, будут потеряны.",
            "Отменить изменения", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        await RunBusyAsync(async () =>
        {
            await _dismService.UnmountImageAsync(_workspace.MountPath, commit: false, log: Log);
            _workspace.IsMounted = false;
            UpdateWorkspaceUi();
            Log("Текущие несохранённые изменения WIM отменены.");
        });
    }

    private async void BuildIso_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace is null)
        {
            MessageBox.Show(this, "Сначала подготовьте рабочую копию образа.",
                "Нет рабочего проекта", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_workspace.IsMounted)
        {
            MessageBox.Show(this, "Перед созданием ISO сначала сохраните или отмените WIM.",
                "WIM ещё смонтирован", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Сохранить готовый ISO",
            Filter = "Образ ISO (*.iso)|*.iso",
            FileName = "WinForge-Windows.iso",
            DefaultExt = ".iso",
            AddExtension = true
        };

        if (dialog.ShowDialog(this) != true) return;

        var enabledInstallers = _profile.InstallerPackages.Where(x => x.IsEnabled).ToList();
        var includeInstallers = false;
        if (enabledInstallers.Count > 0)
        {
            var answer = MessageBox.Show(this,
                $"Добавить в установочный носитель {enabledInstallers.Count} установщик(ов)? Они будут скопированы в $OEM$ и запущены SetupComplete.cmd после установки Windows.",
                "Автоматическая установка программ", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Cancel) return;
            includeInstallers = answer == MessageBoxResult.Yes;
        }

        await RunBusyAsync(async () =>
        {
            if (includeInstallers)
                await _postInstallService.IntegrateAsync(_workspace, enabledInstallers, Log);
            else
                await _postInstallService.RemoveGeneratedAsync(_workspace, Log);

            await _isoBuilderService.BuildAsync(_workspace, dialog.FileName, Log);
            BuildReadinessText.Text = $"Готово: {dialog.FileName}";
            MessageBox.Show(this, $"Загрузочный ISO создан:\n{dialog.FileName}",
                "Сборка завершена", MessageBoxButton.OK, MessageBoxImage.Information);
        });
    }

    private async Task RunBusyAsync(Func<Task> operation)
    {
        if (_busy) return;
        SetBusy(true);

        try
        {
            await operation();
        }
        catch (OperationCanceledException)
        {
            Log("Операция отменена.");
        }
        catch (Exception ex)
        {
            Log($"ОШИБКА: {ex.Message}");
            MessageBox.Show(this, ex.Message, "WinForge — ошибка операции",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            UpdateWorkspaceUi();
        }
    }

    private void SetBusy(bool value)
    {
        _busy = value;
        var controls = new Button[]
        {
            ScanIsoButton, PrepareWorkspaceButton, ApplyDriversButton,
            ApplyPersonalizationButton, ApplyTweaksButton, CommitImageButton, DiscardImageButton, BuildIsoButton
        };

        foreach (var control in controls)
            control.IsEnabled = !value;
    }

    private void Log(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => Log(message));
            return;
        }

        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        OperationLogList.Items.Insert(0, line);
        while (OperationLogList.Items.Count > 250)
            OperationLogList.Items.RemoveAt(OperationLogList.Items.Count - 1);
    }

    private void UpdateWorkspaceUi()
    {
        if (_workspace is null)
        {
            ImageWorkspaceStatusText.Text = "Рабочий образ пока не подготовлен.";
            ImageWorkspacePathText.Text = "Папка проекта появится после монтирования.";
            BuildReadinessText.Text = "Выберите ISO, прочитайте редакции, создайте рабочую копию и сохраните WIM.";
            ApplyDriversButton.IsEnabled = false;
            ApplyPersonalizationButton.IsEnabled = false;
            ApplyTweaksButton.IsEnabled = false;
            CommitImageButton.IsEnabled = false;
            DiscardImageButton.IsEnabled = false;
            BuildIsoButton.IsEnabled = false;
            return;
        }

        ImageWorkspacePathText.Text = _workspace.RootPath;
        if (_workspace.IsMounted)
        {
            ImageWorkspaceStatusText.Text = $"Смонтирован: {_workspace.SelectedImageName}";
            BuildReadinessText.Text = "Образ сейчас смонтирован. Сохраните или отмените изменения перед созданием ISO.";
            ApplyDriversButton.IsEnabled = !_busy;
            ApplyPersonalizationButton.IsEnabled = !_busy;
            ApplyTweaksButton.IsEnabled = !_busy;
            CommitImageButton.IsEnabled = !_busy;
            DiscardImageButton.IsEnabled = !_busy;
            BuildIsoButton.IsEnabled = false;
        }
        else
        {
            ImageWorkspaceStatusText.Text = $"WIM готов к сборке: {_workspace.SelectedImageName}";
            BuildReadinessText.Text = "Рабочий WIM сохранён. Установите Windows ADK (Deployment Tools), если oscdimg.exe ещё не установлен, и создайте ISO.";
            ApplyDriversButton.IsEnabled = false;
            ApplyPersonalizationButton.IsEnabled = false;
            ApplyTweaksButton.IsEnabled = false;
            CommitImageButton.IsEnabled = false;
            DiscardImageButton.IsEnabled = false;
            BuildIsoButton.IsEnabled = !_busy;
        }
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
        foreach (var file in dialog.FileNames)
        {
            if (_profile.InstallerPackages.Any(x => string.Equals(x.FilePath, file, StringComparison.OrdinalIgnoreCase)))
                continue;

            _profile.InstallerPackages.Add(new InstallerPackage
            {
                FilePath = file,
                Arguments = ""
            });
            AddUnique(_profile.Installers, [file]);
        }

        InstallerPackagesGrid.ItemsSource = null;
        InstallerPackagesGrid.ItemsSource = _profile.InstallerPackages;
        RefreshUi();
        SaveIfProjectHasPath();
    }

    private void RemoveInstallers_Click(object sender, RoutedEventArgs e)
    {
        var selected = InstallerPackagesGrid.SelectedItems.Cast<InstallerPackage>().ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "Выберите одну или несколько строк в списке установщиков.",
                "Ничего не выбрано", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        foreach (var package in selected)
        {
            _profile.InstallerPackages.Remove(package);
            _profile.Installers.RemoveAll(x => string.Equals(x, package.FilePath, StringComparison.OrdinalIgnoreCase));
        }

        InstallerPackagesGrid.ItemsSource = null;
        InstallerPackagesGrid.ItemsSource = _profile.InstallerPackages;
        RefreshUi();
        SaveIfProjectHasPath();
    }

    private void InstallerPackagesGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            InstallerPackagesGrid.CommitEdit(DataGridEditingUnit.Row, true);
            SaveIfProjectHasPath();
        }), System.Windows.Threading.DispatcherPriority.Background);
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
        if (_isRefreshing || sender is not CheckBox checkBox || checkBox.Tag is not string key)
            return;

        var value = checkBox.IsChecked == true;
        switch (key)
        {
            case "ShowFileExtensions": _profile.ShowFileExtensions = value; break;
            case "ShowHiddenFiles": _profile.ShowHiddenFiles = value; break;
            case "DarkMode": _profile.DarkMode = value; break;
            case "LimitDiagnostics": _profile.LimitDiagnostics = value; break;
            case "DisableConsumerFeatures": _profile.DisableConsumerFeatures = value; break;
        }

        RefreshUi();
        SaveIfProjectHasPath();
    }

    private async void ApplyTweaks_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace?.IsMounted != true)
        {
            MessageBox.Show(this, "Сначала подготовьте и смонтируйте рабочий WIM.",
                "Нет смонтированного образа", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var selectedTweaks = WindowsTweakCatalog.Create(
            _profile.ShowFileExtensions,
            _profile.ShowHiddenFiles,
            _profile.DarkMode,
            _profile.LimitDiagnostics,
            _profile.DisableConsumerFeatures);

        if (selectedTweaks.Count == 0)
        {
            MessageBox.Show(this, "Выберите хотя бы одну настройку.",
                "Нет выбранных параметров", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var answer = MessageBox.Show(this,
            $"Применить к офлайн-образу {selectedTweaks.Count} параметров реестра?\n\nИзменения затронут профиль Default и/или улей SOFTWARE выбранной рабочей копии. Текущая Windows не изменяется.",
            "Подтвердите системные настройки", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        await RunBusyAsync(async () =>
        {
            await _offlineRegistryService.ApplyAsync(_workspace, selectedTweaks, Log);
            Log("Системные настройки сохранены в смонтированном образе. Нажмите «Сохранить WIM», чтобы зафиксировать изменения.");
        });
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

    private async void OpenProject_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace?.IsMounted == true)
        {
            MessageBox.Show(this, "Сначала сохраните или отмените текущее монтирование WIM, затем открывайте другой проект.",
                "WIM ещё смонтирован", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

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
            if (loaded is null)
                throw new InvalidDataException("Файл проекта пуст или имеет неверный формат.");

            CopyProfile(loaded);
            _projectFilePath = dialog.FileName;
            _workspace = null;

            if (!string.IsNullOrWhiteSpace(_profile.WorkspacePath) && Directory.Exists(_profile.WorkspacePath))
            {
                try
                {
                    _workspace = _workspaceService.Reopen(
                        _profile.WorkspacePath,
                        _profile.SourceIso ?? "",
                        _profile.WorkspaceImageName ?? "Windows image",
                        _profile.WorkspaceImageIndex ?? 1);

                    _workspace.IsMounted = await _dismService.IsImageMountedAsync(_workspace.MountPath);
                    Log(_workspace.IsMounted
                        ? "Восстановлено подключение к ранее смонтированному WIM."
                        : "Найдена сохранённая рабочая папка WIM.");
                }
                catch (Exception ex)
                {
                    Log($"Рабочую папку проекта восстановить не удалось: {ex.Message}");
                    _workspace = null;
                }
            }

            RefreshUi();
            UpdateWorkspaceUi();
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
        _profile.Fonts = source.Fonts ?? [];
        _profile.Installers = source.Installers ?? [];
        _profile.InstallerPackages = source.InstallerPackages ?? [];
        if (_profile.InstallerPackages.Count == 0 && _profile.Installers.Count > 0)
        {
            _profile.InstallerPackages = _profile.Installers
                .Select(path => new InstallerPackage { FilePath = path })
                .ToList();
        }
        _profile.Drivers = source.Drivers ?? [];
        _profile.DisableFirewall = source.DisableFirewall;
        _profile.DisableDefender = source.DisableDefender;
        _profile.ShowFileExtensions = source.ShowFileExtensions;
        _profile.ShowHiddenFiles = source.ShowHiddenFiles;
        _profile.DarkMode = source.DarkMode;
        _profile.LimitDiagnostics = source.LimitDiagnostics;
        _profile.RemoveOneDrive = source.RemoveOneDrive;
        _profile.DisableConsumerFeatures = source.DisableConsumerFeatures;
        _profile.WorkspacePath = source.WorkspacePath;
        _profile.WorkspaceImageName = source.WorkspaceImageName;
        _profile.WorkspaceImageIndex = source.WorkspaceImageIndex;
        _profile.LastSavedUtc = source.LastSavedUtc;
    }

    private void RefreshUi()
    {
        _isRefreshing = true;
        try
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

            InstallersListText.Text = _profile.InstallerPackages.Count == 0
                ? "Установщики ещё не добавлены"
                : $"Добавлено: {_profile.InstallerPackages.Count}; включено: {_profile.InstallerPackages.Count(x => x.IsEnabled)}";

            DriversListText.Text = _profile.Drivers.Count == 0
                ? "Драйверы ещё не добавлены"
                : string.Join(Environment.NewLine, _profile.Drivers.Select(Path.GetFileName));

            DashboardAssetsCount.Text = $"{_profile.Fonts.Count + (_profile.Wallpaper is null ? 0 : 1)} файлов";
            DashboardTweaksCount.Text = $"{CountEnabledTweaks()} включено";

            ShowFileExtensionsBox.IsChecked = _profile.ShowFileExtensions;
            ShowHiddenFilesBox.IsChecked = _profile.ShowHiddenFiles;
            DarkModeBox.IsChecked = _profile.DarkMode;
            LimitDiagnosticsBox.IsChecked = _profile.LimitDiagnostics;
            DisableConsumerFeaturesBox.IsChecked = _profile.DisableConsumerFeatures;
            InstallerPackagesGrid.ItemsSource = _profile.InstallerPackages;
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private int CountEnabledTweaks() =>
        new[] { _profile.ShowFileExtensions, _profile.ShowHiddenFiles, _profile.DarkMode,
            _profile.LimitDiagnostics, _profile.DisableConsumerFeatures }.Count(x => x);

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
            "WinForge 0.2.0\n\nИнструмент для подготовки собственных образов Windows.\n\nПоддерживаются чтение редакций WIM/ESD, подготовка рабочей копии ISO, монтирование и обслуживание WIM, интеграция INF-драйверов, обоев и шрифтов, а также создание загрузочного ISO при наличии Windows ADK.",
            "О WinForge", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_workspace?.IsMounted != true)
            return;

        var answer = MessageBox.Show(this,
            "Сейчас смонтирован WIM. Если закрыть WinForge, образ останется смонтированным в DISM. Его можно восстановить, снова открыв проект, но безопаснее сначала сохранить или отменить изменения. Всё равно закрыть?",
            "WIM ещё смонтирован", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        e.Cancel = answer != MessageBoxResult.Yes;
    }
}

public sealed class ProjectProfile
{
    public string Name { get; set; } = "Новый проект";
    public string? SourceIso { get; set; }
    public string? Wallpaper { get; set; }
    public List<string> Fonts { get; set; } = [];
    public List<string> Installers { get; set; } = [];
    public List<InstallerPackage> InstallerPackages { get; set; } = [];
    public List<string> Drivers { get; set; } = [];
    public string? WorkspacePath { get; set; }
    public string? WorkspaceImageName { get; set; }
    public int? WorkspaceImageIndex { get; set; }
    public bool DisableFirewall { get; set; }
    public bool DisableDefender { get; set; }
    public bool ShowFileExtensions { get; set; }
    public bool ShowHiddenFiles { get; set; }
    public bool DarkMode { get; set; }
    public bool LimitDiagnostics { get; set; }
    public bool RemoveOneDrive { get; set; }
    public bool DisableConsumerFeatures { get; set; }
    public DateTime LastSavedUtc { get; set; } = DateTime.UtcNow;
}
