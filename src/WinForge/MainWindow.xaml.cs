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
    private readonly BuildPreflightService _buildPreflightService = new();
    private readonly AppxDependencyAnalyzer _appxDependencyAnalyzer = new();
    private readonly IsoVerificationService _isoVerificationService;
    private readonly HyperVTestService _hyperVTestService;
    private readonly OfflineAppxCleanupService _offlineAppxCleanupService;
    private readonly WindowsSetupAnswerFileService _answerFileService = new();
    private readonly GitHubUpdateService _updateService = new();
    private HyperVTestSession? _hyperVTestSession;
    private string? _hyperVTestIsoPath;
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

    private List<ProvisionedAppxPackage> _provisionedAppxPackages = [];
    private List<WindowsOptionalFeature> _optionalFeatures = [];
    private List<WindowsServicedPackage> _servicedPackages = [];

    private string? _projectFilePath;
    private string? _sourceInstallImagePath;
    private List<WindowsImageInfo> _availableImages = [];
    private ImageWorkspace? _workspace;
    private bool _busy;
    private bool _isRefreshing;
    private bool _updateLaunchPending;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_Loaded;
        UpdateThemeButton();
        var build = GitHubUpdateService.CurrentBuild;
        var buildLabel = build.DisplayBuild;
        SidebarVersionText.Text = $"ВЕРСИЯ {buildLabel}";
        FooterVersionText.Text = $"WinForge {buildLabel} • Windows x64";
        UpdateStatusText.Text = $"Текущая версия: {buildLabel}";

        _dismService = new DismService(_commandRunner);
        _isoService = new IsoService(_commandRunner);
        _workspaceService = new ImageWorkspaceService(_isoService, _dismService);
        _customizationService = new ImageCustomizationService(_dismService, _commandRunner);
        _isoBuilderService = new IsoBuilderService(_commandRunner);
        _offlineRegistryService = new OfflineRegistryService(_commandRunner);
        _isoVerificationService = new IsoVerificationService(_commandRunner);
        _hyperVTestService = new HyperVTestService(_commandRunner);
        _offlineAppxCleanupService = new OfflineAppxCleanupService(_commandRunner);

        InstallerPackagesGrid.ItemsSource = _profile.InstallerPackages;
        RefreshUi();
        UpdateWorkspaceUi();
        UpdateHyperVTestUi();
        Log("WinForge запущен. Исходные образы защищены: редактирование выполняется в отдельной рабочей копии.");
    }

    private void ThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        App.CycleTheme();
        UpdateThemeButton();
    }

    private void UpdateThemeButton()
    {
        ThemeToggleButton.Content = App.ThemePreference switch
        {
            "light" => "☀",
            "dark" => "☾",
            _ => "◐"
        };
        ThemeToggleButton.ToolTip = $"{App.GetThemeLabel()} — откройте «Внешний вид», чтобы выбрать режим";

        ThemeCurrentText.Text = $"Сейчас: {App.GetThemeLabel()}";
        UpdateThemeOption(ThemeLightButton, App.ThemePreference == "light");
        UpdateThemeOption(ThemeDarkButton, App.ThemePreference == "dark");
        UpdateThemeOption(ThemeSystemButton, App.ThemePreference == "system");
    }

    private void UpdateThemeOption(Button button, bool selected)
    {
        button.Content = selected ? "✓ Используется" : "Выбрать";
        button.Style = (Style)FindResource(selected ? "PrimaryButton" : "SecondaryButton");
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var arguments = Environment.GetCommandLineArgs();
        if (arguments.Contains("--update-complete", StringComparer.OrdinalIgnoreCase))
        {
            UpdateStatusText.Text = $"Обновлено до {GitHubUpdateService.CurrentBuild.DisplayBuild}";
            MessageBox.Show(this, "WinForge успешно обновлён и перезапущен.",
                "Обновление завершено", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else if (arguments.Contains("--update-failed", StringComparer.OrdinalIgnoreCase))
        {
            UpdateStatusText.Text = "Обновление не удалось; предыдущая версия восстановлена.";
            var logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WinForge", "Updater", "last-update.log");
            MessageBox.Show(this,
                $"Не удалось установить обновление. Предыдущая версия должна быть восстановлена.\n\nЖурнал: {logPath}",
                "Ошибка обновления", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void CheckForUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _updateLaunchPending) return;
        if (_workspace?.IsMounted == true)
        {
            MessageBox.Show(this,
                "Перед обновлением сохраните или отмените текущее монтирование WIM. Это позволит закрыть WinForge без риска прервать обслуживание образа.",
                "Сначала завершите обслуживание WIM", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var currentExecutable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExecutable) ||
            !string.Equals(Path.GetFileName(currentExecutable), "WinForge.exe", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "Не удалось определить путь запущенного WinForge.exe.",
                "Автообновление недоступно", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        SetBusy(true);
        var progress = new Progress<string>(message => UpdateStatusText.Text = message);
        try
        {
            var update = await _updateService.CheckForUpdatesAsync(progress);
            if (!update.IsUpdateAvailable)
            {
                UpdateStatusText.Text = $"Установлена последняя сборка: {update.CurrentBuild.DisplayBuild}";
                Log($"Обновления не найдены. Установлена последняя сборка {update.CurrentBuild.DisplayBuild}.");
                return;
            }

            UpdateStatusText.Text = $"Доступна сборка {update.LatestBuild.DisplayBuild}";
            var answer = MessageBox.Show(this,
                $"Доступна новая сборка WinForge {update.LatestBuild.DisplayBuild}.\n\n" +
                $"Установленная сборка: {update.CurrentBuild.DisplayBuild}\n" +
                $"Размер архива: {FormatBytes(update.DownloadSize)}\n\n" +
                "WinForge скачает архив, проверит SHA-256, закроется, заменит WinForge.exe и запустится снова. " +
                "Перед запуском обновления убедитесь, что все операции с WIM завершены. Продолжить?",
                "Доступно обновление WinForge", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                UpdateStatusText.Text = $"Доступна сборка {update.LatestBuild.DisplayBuild}";
                return;
            }

            var prepared = await _updateService.DownloadAndPrepareAsync(update, progress);
            _updateService.StartInstaller(prepared, currentExecutable, Environment.ProcessId,
                update.LatestBuild.DisplayVersion);

            _updateLaunchPending = true;
            UpdateStatusText.Text = "Обновление подготовлено. Перезапускаю WinForge...";
            Log($"Запущен безопасный установщик обновления {update.LatestBuild.DisplayBuild}.");
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = "Не удалось выполнить обновление.";
            Log($"Ошибка автообновления: {ex.Message}");
            MessageBox.Show(this, ex.Message, "WinForge — ошибка обновления",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (!_updateLaunchPending) SetBusy(false);
        }
    }

    private void ShowPage(string page, string title, string subtitle, Button activeButton)
    {
        DashboardPage.Visibility = Visibility.Collapsed;
        IsoPage.Visibility = Visibility.Collapsed;
        PersonalizationPage.Visibility = Visibility.Collapsed;
        TweaksPage.Visibility = Visibility.Collapsed;
        AppsPage.Visibility = Visibility.Collapsed;
        BuildPage.Visibility = Visibility.Collapsed;
        AppearancePage.Visibility = Visibility.Collapsed;

        switch (page)
        {
            case "iso": IsoPage.Visibility = Visibility.Visible; break;
            case "personalization": PersonalizationPage.Visibility = Visibility.Visible; break;
            case "tweaks": TweaksPage.Visibility = Visibility.Visible; break;
            case "apps": AppsPage.Visibility = Visibility.Visible; break;
            case "build": BuildPage.Visibility = Visibility.Visible; break;
            case "appearance": AppearancePage.Visibility = Visibility.Visible; break;
            default: DashboardPage.Visibility = Visibility.Visible; break;
        }

        HeaderTitle.Text = title;
        HeaderSubtitle.Text = subtitle;

        foreach (var button in new[] { NavDashboard, NavIso, NavPersonalization, NavTweaks, NavApps, NavBuild, NavAppearance })
        {
            button.Background = System.Windows.Media.Brushes.Transparent;
            button.Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush");
        }

        activeButton.Background = (System.Windows.Media.Brush)FindResource("AccentSoftBrush");
        activeButton.Foreground = (System.Windows.Media.Brush)FindResource("ActiveNavForegroundBrush");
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

    private void NavAppearance_Click(object sender, RoutedEventArgs e) =>
        ShowPage("appearance", "Внешний вид", "Настройки оформления самого приложения WinForge", NavAppearance);

    private void ThemeLight_Click(object sender, RoutedEventArgs e) => SetAppearanceTheme("light");

    private void ThemeDark_Click(object sender, RoutedEventArgs e) => SetAppearanceTheme("dark");

    private void ThemeSystem_Click(object sender, RoutedEventArgs e) => SetAppearanceTheme("system");

    private void SetAppearanceTheme(string theme)
    {
        App.SetThemePreference(theme);
        UpdateThemeButton();
    }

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
            _provisionedAppxPackages = [];
            _optionalFeatures = [];
            ProvisionedAppxGrid.ItemsSource = null;
            OptionalFeaturesGrid.ItemsSource = null;
            AppxPackagesSummary.Text = "Выполните сканирование, чтобы прочитать Appx-пакеты этого образа.";
            OptionalFeaturesSummary.Text = "Выполните сканирование, чтобы прочитать компоненты Windows.";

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
            $"Интегрировать в выбранный образ {_profile.Drivers.Count} источников драйверов (INF-файлы и/или папки)?\n\nДля папок DISM выполнит рекурсивный поиск INF. Изменения попадут в рабочий WIM и сохранятся только после нажатия «Сохранить WIM».",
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

        var includeAnswerFile = IncludeAnswerFileBox.IsChecked == true;
        int? splitImageFileSizeMb = null;
        if (SplitInstallImageBox.IsChecked == true)
        {
            if (!int.TryParse(SplitImageSizeTextBox.Text,
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsedSplitSize))
            {
                MessageBox.Show(this, "Укажите целый размер части split-WIM в мегабайтах.",
                    "Некорректный размер SWM", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            splitImageFileSizeMb = parsedSplitSize;
        }

        _profile.SetupOptions = ReadSetupOptionsFromUi();
        _profile.IncludeAnswerFile = includeAnswerFile;
        _profile.SplitInstallImageOutput = splitImageFileSizeMb is not null;
        if (splitImageFileSizeMb is not null)
            _profile.SplitImageFileSizeMb = splitImageFileSizeMb.Value;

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

        var preflight = _buildPreflightService.Validate(
            _workspace,
            dialog.FileName,
            includeInstallers ? enabledInstallers : [],
            includeAnswerFile,
            splitImageFileSizeMb);
        DisplayBuildValidation(preflight);
        var blockingIssues = preflight.Where(x => x.IsBlocking).ToList();
        if (blockingIssues.Count > 0)
        {
            MessageBox.Show(this,
                string.Join(Environment.NewLine, blockingIssues.Select(x => "• " + x.Message)),
                "Проверка сборки не пройдена", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var warnings = preflight.Where(x => !x.IsBlocking).ToList();
        if (warnings.Count > 0)
        {
            var warningText = string.Join(Environment.NewLine, warnings.Select(x => "• " + x.Message));
            if (MessageBox.Show(this,
                $"Проверка завершена с замечаниями:\n\n{warningText}\n\nПродолжить сборку?",
                "Предсборочная проверка", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
        }

        await RunBusyAsync(async () =>
        {
            await _answerFileService.ApplyToMediaAsync(
                _workspace.IsoRootPath, includeAnswerFile, _profile.SetupOptions, Log);

            if (includeInstallers)
                await _postInstallService.IntegrateAsync(_workspace, enabledInstallers, Log);
            else
                await _postInstallService.RemoveGeneratedAsync(_workspace, Log);

            await _isoBuilderService.BuildAsync(
                _workspace, dialog.FileName, Log, splitImageFileSizeMb);
            _hyperVTestIsoPath = dialog.FileName;
            HyperVTestIsoPathText.Text = dialog.FileName;
            UpdateHyperVTestUi();
            BuildReadinessText.Text = $"ISO создан: {dialog.FileName}";

            try
            {
                var verification = await _isoVerificationService.VerifyAsync(dialog.FileName, Log);
                BuildValidationText.Text = verification;
                BuildReadinessText.Text = $"ISO создан и прошёл проверку: {dialog.FileName}";
                MessageBox.Show(this, $"Загрузочный ISO создан и проверен:\n{verification}",
                    "Сборка завершена", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception verificationError)
            {
                BuildValidationText.Text = $"ISO создан, но проверка не пройдена: {verificationError.Message}";
                Log($"ISO создан, но его проверка завершилась ошибкой: {verificationError.Message}");
                MessageBox.Show(this,
                    $"ISO создан, но проверка содержимого не пройдена. Сам файл сохранён по указанному пути.\n\n{verificationError.Message}",
                    "Проверка ISO", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        });
    }

    private void ValidateBuild_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace is null)
        {
            MessageBox.Show(this, "Сначала подготовьте рабочую копию установочного ISO.",
                "Нет рабочего проекта", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int? splitSizeForValidation = null;
        if (SplitInstallImageBox.IsChecked == true &&
            int.TryParse(SplitImageSizeTextBox.Text,
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsedSize))
            splitSizeForValidation = parsedSize;

        var issues = _buildPreflightService.Validate(
            _workspace,
            outputIso: null,
            installers: _profile.InstallerPackages.Where(x => x.IsEnabled),
            includeAnswerFile: IncludeAnswerFileBox.IsChecked == true,
            splitImageFileSizeMb: splitSizeForValidation);
        DisplayBuildValidation(issues);

        var blocking = issues.Where(x => x.IsBlocking).ToList();
        var details = issues.Count == 0
            ? "Проверки завершились без замечаний."
            : string.Join(Environment.NewLine, issues.Select(x => (x.IsBlocking ? "ОШИБКА: " : "ИНФО: ") + x.Message));

        MessageBox.Show(this, details,
            blocking.Count == 0 ? "Проверка завершена" : "Найдены проблемы",
            MessageBoxButton.OK,
            blocking.Count == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void DisplayBuildValidation(IReadOnlyList<BuildValidationIssue> issues)
    {
        if (issues.Count == 0)
        {
            BuildValidationText.Text = "Проверка пройдена. Замечаний нет.";
            return;
        }

        var errors = issues.Count(x => x.IsBlocking);
        var lines = issues.Select(x => (x.IsBlocking ? "✖ " : "• ") + x.Message);
        BuildValidationText.Text = $"Ошибок: {errors}; замечаний/информации: {issues.Count - errors}.{Environment.NewLine}"
            + string.Join(Environment.NewLine, lines);
    }

    private void SetupOptions_Changed(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing)
            return;

        _profile.SetupOptions = ReadSetupOptionsFromUi();
        _profile.IncludeAnswerFile = IncludeAnswerFileBox.IsChecked == true;
        SaveIfProjectHasPath();
    }

    private void BuildFormatOptions_Changed(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing)
            return;

        _profile.SplitInstallImageOutput = SplitInstallImageBox.IsChecked == true;
        if (int.TryParse(SplitImageSizeTextBox.Text,
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out var size))
            _profile.SplitImageFileSizeMb = size;

        SaveIfProjectHasPath();
    }

    private WindowsSetupOptions ReadSetupOptionsFromUi() => new()
    {
        UiLanguage = SetupUiLanguageBox.Text.Trim(),
        InputLocale = SetupInputLocaleBox.Text.Trim(),
        SystemLocale = SetupSystemLocaleBox.Text.Trim(),
        UserLocale = SetupUserLocaleBox.Text.Trim(),
        TimeZone = SetupTimeZoneBox.Text.Trim(),
        ComputerName = SetupComputerNameBox.Text.Trim(),
        HideEulaPage = HideEulaPageBox.IsChecked == true,
        HideWirelessSetupInOobe = HideWirelessSetupBox.IsChecked == true
    };

    private async void SaveAnswerFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new SaveFileDialog
            {
                Title = "Сохранить файл автоматической установки Windows",
                Filter = "Файл ответов (*.xml)|*.xml",
                FileName = WindowsSetupAnswerFileService.FileName,
                DefaultExt = ".xml",
                AddExtension = true
            };

            if (dialog.ShowDialog(this) != true)
                return;

            _profile.SetupOptions = ReadSetupOptionsFromUi();
            var path = await _answerFileService.SaveAsync(dialog.FileName, _profile.SetupOptions);
            SaveIfProjectHasPath();
            MessageBox.Show(this, $"Autounattend.xml создан:\n{path}",
                "Файл ответов сохранён", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Не удалось создать Autounattend.xml",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SelectHyperVTestIso_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите готовый ISO для загрузочного теста Hyper-V",
            Filter = "Образы ISO (*.iso)|*.iso",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true) return;
        _hyperVTestIsoPath = dialog.FileName;
        HyperVTestIsoPathText.Text = _hyperVTestIsoPath;
        HyperVTestVmStatusText.Text = "ISO выбран. Проверьте Hyper-V и создайте отдельную тестовую VM.";
        UpdateHyperVTestUi();
    }

    private async void CheckHyperVHost_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(async () =>
        {
            var status = await _hyperVTestService.CheckHostAsync();
            HyperVHostStatusText.Text = $"{status.Summary}{Environment.NewLine}{status.Details}";
            Log($"Проверка Hyper-V: {status.Summary}");
        });
    }

    private async void CreateHyperVTestVm_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_hyperVTestIsoPath) || !File.Exists(_hyperVTestIsoPath))
        {
            MessageBox.Show(this, "Сначала выберите существующий ISO-файл.", "Нет ISO",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var answer = MessageBox.Show(this,
            $"Создать новую отдельную тестовую VM для файла:\n{_hyperVTestIsoPath}\n\nПараметры: Generation 2, Secure Boot, 4 ГБ RAM, 2 vCPU, динамический VHDX до 64 ГБ. Сетевой адаптер будет удалён. VM не запускается автоматически и не удаляет другие VM. Продолжить?",
            "Создание тестовой виртуальной машины", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        await RunBusyAsync(async () =>
        {
            _hyperVTestSession = await _hyperVTestService.CreateTestVmAsync(_hyperVTestIsoPath, Log);
            HyperVTestVmStatusText.Text =
                $"Создана: {_hyperVTestSession.VmName}{Environment.NewLine}" +
                $"Состояние: {_hyperVTestSession.VmState}{Environment.NewLine}" +
                $"VHDX: {_hyperVTestSession.VhdxPath}{Environment.NewLine}" +
                "Сеть отсутствует. Нажмите «Запустить VM и открыть консоль», чтобы начать установку.";
            UpdateHyperVTestUi();
        });
    }

    private async void StartHyperVTestVm_Click(object sender, RoutedEventArgs e)
    {
        if (_hyperVTestSession is null)
        {
            MessageBox.Show(this, "Сначала создайте тестовую VM.", "Нет тестовой VM",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await RunBusyAsync(async () =>
        {
            var summary = await _hyperVTestService.StartTestVmAsync(_hyperVTestSession, Log);
            HyperVTestVmStatusText.Text =
                $"{_hyperVTestSession.VmName}{Environment.NewLine}{summary}{Environment.NewLine}" +
                $"Отчёты будут сохранены в: {_hyperVTestSession.TestDirectory}";
            UpdateHyperVTestUi();
        });
    }

    private async void SaveHyperVTestReport_Click(object sender, RoutedEventArgs e)
    {
        if (_hyperVTestSession is null)
            return;

        var verdict = (HyperVTestVerdictCombo.SelectedItem as ComboBoxItem)?.Content?.ToString()
            ?? "Не проверено";

        await RunBusyAsync(async () =>
        {
            var paths = await _hyperVTestService.SaveReportAsync(
                _hyperVTestSession, verdict, HyperVTestNotesBox.Text);
            HyperVTestVmStatusText.Text =
                $"Отчёт сохранён. Результат: {verdict}{Environment.NewLine}" +
                $"{paths.JsonPath}{Environment.NewLine}{paths.MarkdownPath}";
            Log($"Отчёт Hyper-V тестирования сохранён: {paths.MarkdownPath}");
            MessageBox.Show(this,
                $"Отчёты JSON и Markdown сохранены в папке тестовой VM:\n{_hyperVTestSession.TestDirectory}",
                "Отчёт сохранён", MessageBoxButton.OK, MessageBoxImage.Information);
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
            ApplyPersonalizationButton, ApplyTweaksButton, CommitImageButton, DiscardImageButton,
            RefreshAppxPackagesButton, RemoveAppxPackagesButton,
            RefreshOptionalFeaturesButton, EnableSelectedOptionalFeaturesButton, DisableSelectedOptionalFeaturesButton,
            ValidateBuildButton, BuildIsoButton, VerifyIsoButton,
            CheckHyperVHostButton, SelectHyperVTestIsoButton, CreateHyperVTestVmButton,
            StartHyperVTestVmButton, SaveHyperVTestReportButton,
            SaveAnswerFileButton,
            UpdateCheckButton,
            AddWindowsUpdatePackagesButton, AddWindowsUpdateFolderButton,
            RemoveWindowsUpdatePackagesButton, MoveWindowsUpdatePackageUpButton,
            MoveWindowsUpdatePackageDownButton, ApplyWindowsUpdatePackagesButton,
            RefreshServicedPackagesButton
        };

        foreach (var control in controls)
            control.IsEnabled = !value;

        WindowsUpdatePackagesGrid.IsEnabled = !value;
        ServicedPackagesGrid.IsEnabled = !value;
        UpdateHyperVTestUi();
    }

    private void UpdateHyperVTestUi()
    {
        CheckHyperVHostButton.IsEnabled = !_busy;
        SelectHyperVTestIsoButton.IsEnabled = !_busy;
        CreateHyperVTestVmButton.IsEnabled = !_busy &&
            !string.IsNullOrWhiteSpace(_hyperVTestIsoPath) && File.Exists(_hyperVTestIsoPath);
        StartHyperVTestVmButton.IsEnabled = !_busy && _hyperVTestSession is not null;
        SaveHyperVTestReportButton.IsEnabled = !_busy && _hyperVTestSession is not null;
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
            _provisionedAppxPackages = [];
            ProvisionedAppxGrid.ItemsSource = null;
            AppxPackagesSummary.Text = "Сначала смонтируйте WIM и выполните сканирование.";
            _optionalFeatures = [];
            OptionalFeaturesGrid.ItemsSource = null;
            OptionalFeaturesSummary.Text = "Сначала смонтируйте WIM и выполните сканирование компонентов.";
            _servicedPackages = [];
            ServicedPackagesGrid.ItemsSource = null;
            ServicedPackagesSummary.Text = "Смонтируйте WIM, чтобы прочитать установленные пакеты.";
            RefreshServicedPackagesButton.IsEnabled = false;
            ApplyWindowsUpdatePackagesButton.IsEnabled = false;
            VerifyIsoButton.IsEnabled = !_busy;
            ImageWorkspaceStatusText.Text = "Рабочий образ пока не подготовлен.";
            ImageWorkspacePathText.Text = "Папка проекта появится после монтирования.";
            BuildReadinessText.Text = "Выберите ISO, прочитайте редакции, создайте рабочую копию и сохраните WIM.";
            ApplyDriversButton.IsEnabled = false;
            ApplyPersonalizationButton.IsEnabled = false;
            ApplyTweaksButton.IsEnabled = false;
            RefreshAppxPackagesButton.IsEnabled = false;
            RemoveAppxPackagesButton.IsEnabled = false;
            RefreshOptionalFeaturesButton.IsEnabled = false;
            EnableSelectedOptionalFeaturesButton.IsEnabled = false;
            DisableSelectedOptionalFeaturesButton.IsEnabled = false;
            ValidateBuildButton.IsEnabled = false;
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
            RefreshAppxPackagesButton.IsEnabled = !_busy;
            RemoveAppxPackagesButton.IsEnabled = !_busy && _provisionedAppxPackages.Count > 0;
            RefreshOptionalFeaturesButton.IsEnabled = !_busy;
            EnableSelectedOptionalFeaturesButton.IsEnabled = !_busy && _optionalFeatures.Count > 0;
            DisableSelectedOptionalFeaturesButton.IsEnabled = !_busy && _optionalFeatures.Count > 0;
            RefreshServicedPackagesButton.IsEnabled = !_busy;
            ApplyWindowsUpdatePackagesButton.IsEnabled = !_busy && _profile.UpdatePackages.Any(package => package.IsEnabled);
            ValidateBuildButton.IsEnabled = false;
            VerifyIsoButton.IsEnabled = !_busy;
            CommitImageButton.IsEnabled = !_busy;
            DiscardImageButton.IsEnabled = !_busy;
            BuildIsoButton.IsEnabled = false;
        }
        else
        {
            _provisionedAppxPackages = [];
            ProvisionedAppxGrid.ItemsSource = null;
            AppxPackagesSummary.Text = "Смонтируйте WIM и выполните сканирование Appx.";
            _optionalFeatures = [];
            OptionalFeaturesGrid.ItemsSource = null;
            OptionalFeaturesSummary.Text = "Смонтируйте WIM и выполните сканирование компонентов.";
            _servicedPackages = [];
            ServicedPackagesGrid.ItemsSource = null;
            ServicedPackagesSummary.Text = "Смонтируйте WIM, чтобы прочитать установленные пакеты.";
            RefreshServicedPackagesButton.IsEnabled = false;
            ApplyWindowsUpdatePackagesButton.IsEnabled = false;
            ImageWorkspaceStatusText.Text = $"WIM готов к сборке: {_workspace.SelectedImageName}";
            BuildReadinessText.Text = "Рабочий WIM сохранён. Установите Windows ADK (Deployment Tools), если oscdimg.exe ещё не установлен, и создайте ISO.";
            ApplyDriversButton.IsEnabled = false;
            ApplyPersonalizationButton.IsEnabled = false;
            ApplyTweaksButton.IsEnabled = false;
            RefreshAppxPackagesButton.IsEnabled = false;
            RemoveAppxPackagesButton.IsEnabled = false;
            RefreshOptionalFeaturesButton.IsEnabled = false;
            EnableSelectedOptionalFeaturesButton.IsEnabled = false;
            DisableSelectedOptionalFeaturesButton.IsEnabled = false;
            ValidateBuildButton.IsEnabled = !_busy;
            VerifyIsoButton.IsEnabled = !_busy;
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

    private void AddDriverFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Выберите папку с INF-драйверами"
        };

        if (dialog.ShowDialog(this) != true) return;
        AddUnique(_profile.Drivers, [dialog.FolderName]);
        RefreshUi();
        SaveIfProjectHasPath();
    }

    private void AddWindowsUpdatePackages_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Добавить пакеты Windows Update",
            Filter = "Пакеты Windows Update (*.msu;*.cab)|*.msu;*.cab",
            Multiselect = true, CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;
        var added = 0;
        foreach (var file in dialog.FileNames)
            if (TryAddWindowsUpdatePackage(file)) added++;
        RefreshWindowsUpdatePackagesUi();
        SaveIfProjectHasPath();
        Log($"В очередь Windows Update добавлено файлов: {added}.");
    }

    private void AddWindowsUpdateFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Выберите папку с пакетами CAB/MSU (например, набор checkpoint updates)" };
        if (dialog.ShowDialog(this) != true || !TryAddWindowsUpdatePackage(dialog.FolderName)) return;
        RefreshWindowsUpdatePackagesUi();
        SaveIfProjectHasPath();
        Log($"В очередь добавлен набор обновлений: {dialog.FolderName}");
    }

    private bool TryAddWindowsUpdatePackage(string path)
    {
        try
        {
            var candidate = new WindowsUpdatePackage { FilePath = Path.GetFullPath(path) };
            _ = WindowsUpdatePackagePlanner.CreatePlan(_profile.UpdatePackages.Append(candidate));
            _profile.UpdatePackages.Add(candidate);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Log($"Источник обновления пропущен ({path}): {ex.Message}");
            MessageBox.Show(this, ex.Message, "Пакет Windows Update не добавлен",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void RemoveWindowsUpdatePackages_Click(object sender, RoutedEventArgs e)
    {
        var selected = WindowsUpdatePackagesGrid.SelectedItems.Cast<WindowsUpdatePackage>().ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "Выберите один или несколько источников обновлений.",
                "Ничего не выбрано", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        foreach (var package in selected) _profile.UpdatePackages.Remove(package);
        RefreshWindowsUpdatePackagesUi();
        SaveIfProjectHasPath();
    }

    private void MoveWindowsUpdatePackageUp_Click(object sender, RoutedEventArgs e) => MoveSelectedWindowsUpdatePackage(-1);
    private void MoveWindowsUpdatePackageDown_Click(object sender, RoutedEventArgs e) => MoveSelectedWindowsUpdatePackage(1);

    private void MoveSelectedWindowsUpdatePackage(int offset)
    {
        if (WindowsUpdatePackagesGrid.SelectedItems.Count != 1 ||
            WindowsUpdatePackagesGrid.SelectedItem is not WindowsUpdatePackage selected)
        {
            MessageBox.Show(this, "Для изменения порядка выберите ровно одну строку.",
                "Выберите один источник", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var current = _profile.UpdatePackages.IndexOf(selected);
        var target = current + offset;
        if (current < 0 || target < 0 || target >= _profile.UpdatePackages.Count) return;
        _profile.UpdatePackages.RemoveAt(current);
        _profile.UpdatePackages.Insert(target, selected);
        RefreshWindowsUpdatePackagesUi();
        WindowsUpdatePackagesGrid.SelectedItem = selected;
        SaveIfProjectHasPath();
    }

    private void RefreshWindowsUpdatePackagesUi()
    {
        WindowsUpdatePackagesGrid.ItemsSource = null;
        WindowsUpdatePackagesGrid.ItemsSource = _profile.UpdatePackages;
        var enabled = _profile.UpdatePackages.Count(package => package.IsEnabled);
        UpdatePackagesSummary.Text = _profile.UpdatePackages.Count == 0
            ? "Очередь пуста. Добавьте отдельные CAB/MSU или папку с набором обновлений."
            : $"Источников: {_profile.UpdatePackages.Count}; включено: {enabled}. Порядок строк — порядок обслуживания.";
        RemoveWindowsUpdatePackagesButton.IsEnabled = !_busy && _profile.UpdatePackages.Count > 0;
        MoveWindowsUpdatePackageUpButton.IsEnabled = !_busy && _profile.UpdatePackages.Count > 1;
        MoveWindowsUpdatePackageDownButton.IsEnabled = !_busy && _profile.UpdatePackages.Count > 1;
        ApplyWindowsUpdatePackagesButton.IsEnabled = !_busy && _workspace?.IsMounted == true && enabled > 0;
    }

    private async void ApplyWindowsUpdatePackages_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace?.IsMounted != true)
        {
            MessageBox.Show(this, "Сначала подготовьте и смонтируйте рабочий WIM.",
                "Нет смонтированного образа", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        IReadOnlyList<WindowsUpdatePackagePlanItem> plan;
        try { plan = WindowsUpdatePackagePlanner.CreatePlan(_profile.UpdatePackages); }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Очередь обновлений не прошла проверку",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (plan.Count == 0)
        {
            MessageBox.Show(this, "Нет включённых источников CAB/MSU для интеграции.",
                "Очередь пуста", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var preview = string.Join(Environment.NewLine, plan.Take(12).Select((item, index) =>
            $"{index + 1}. {Path.GetFileName(item.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))} — " +
            (item.IsDirectory ? $"папка, пакетов: {item.PackageCount}" : Path.GetExtension(item.Path).TrimStart('.').ToUpperInvariant())));
        if (plan.Count > 12) preview += $"{Environment.NewLine}… и ещё {plan.Count - 12}";
        var answer = MessageBox.Show(this,
            $"Интегрировать {plan.Count} источников в смонтированный офлайн-образ?\n\n{preview}\n\n" +
            "DISM будет проверять применимость пакетов и WinForge остановит очередь при первой ошибке. " +
            "Полная проверка зависимостей между пакетами не гарантируется. Для checkpoint cumulative updates Windows 11 24H2+ " +
            "добавляйте папку с нужными checkpoint-пакетами и целевым обновлением одной строкой.\n\n" +
            "Изменения попадут в рабочий WIM и сохранятся только после «Сохранить WIM».",
            "Подтвердите обслуживание Windows Update", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        await RunBusyAsync(async () =>
        {
            for (var index = 0; index < plan.Count; index++)
            {
                var item = plan[index];
                Log($"Обновление {index + 1}/{plan.Count}: {Path.GetFileName(item.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}");
                await _dismService.AddOperatingSystemPackageAsync(_workspace.MountPath, item.Path, Log);
            }
            Log("Все источники Windows Update обработаны. Обновляю список пакетов DISM для проверки.");
            await LoadServicedPackagesAsync();
            Log("Очередь Windows Update завершена. Проверьте состояния пакетов, затем сохраните WIM.");
        });
    }

    private async Task LoadServicedPackagesAsync()
    {
        if (_workspace?.IsMounted != true)
            throw new InvalidOperationException("Список пакетов можно читать только из смонтированного WIM.");
        _servicedPackages = (await _dismService.GetServicedPackagesAsync(_workspace.MountPath)).ToList();
        ServicedPackagesGrid.ItemsSource = null;
        ServicedPackagesGrid.ItemsSource = _servicedPackages;
        var installed = _servicedPackages.Count(package => package.IsInstalled);
        ServicedPackagesSummary.Text =
            $"Пакетов DISM: {_servicedPackages.Count}; установлено: {installed}; прочие состояния: {_servicedPackages.Count - installed}.";
    }

    private async void RefreshServicedPackages_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace?.IsMounted != true)
        {
            MessageBox.Show(this, "Сначала смонтируйте рабочий WIM.",
                "Нет смонтированного образа", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await RunBusyAsync(LoadServicedPackagesAsync);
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

    private async Task LoadAppxPackagesAsync()
    {
        if (_workspace?.IsMounted != true)
            throw new InvalidOperationException("Сначала смонтируйте WIM.");

        var provisioned = await _dismService.GetProvisionedAppxPackagesAsync(_workspace.MountPath);
        _provisionedAppxPackages = _appxDependencyAnalyzer
            .Analyze(_workspace.MountPath, provisioned, Log)
            .ToList();

        ProvisionedAppxGrid.ItemsSource = null;
        ProvisionedAppxGrid.ItemsSource = _provisionedAppxPackages;
        var manifests = _provisionedAppxPackages.Count(x => x.ManifestFound);
        var links = _provisionedAppxPackages.Sum(x => x.RequiredBy.Count);
        AppxPackagesSummary.Text = _provisionedAppxPackages.Count == 0
            ? "DISM не обнаружил provisioned Appx-пакеты в этом образе."
            : $"Пакетов: {_provisionedAppxPackages.Count}; manifests: {manifests}; связей зависимостей: {links}. Защищённые пакеты отмечены в таблице.";
        RemoveAppxPackagesButton.IsEnabled = !_busy && _provisionedAppxPackages.Count > 0;
    }

    private async void RefreshAppxPackages_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace?.IsMounted != true)
        {
            MessageBox.Show(this, "Для чтения списка Appx сначала смонтируйте WIM.",
                "Нет смонтированного образа", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await RunBusyAsync(LoadAppxPackagesAsync);
    }

    private async void RemoveSelectedAppxPackages_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace?.IsMounted != true)
        {
            MessageBox.Show(this, "Сначала смонтируйте WIM.", "Нет смонтированного образа",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var selected = _provisionedAppxPackages.Where(x => x.IsSelected).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "Отметьте пакеты, для которых хотите снять предустановку.",
                "Нет выбранных пакетов", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var selectedNames = selected.Select(x => x.PackageName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var blockers = new List<string>();
        foreach (var package in selected)
        {
            if (package.IsProtected)
                blockers.Add($"{package.PackageName}: {package.RemovalAssessment}");

            var remainingDependents = package.RequiredBy
                .Where(name => !selectedNames.Contains(name))
                .ToList();
            if (remainingDependents.Count > 0)
                blockers.Add($"{package.PackageName}: используется неотмеченными пакетами — {string.Join(", ", remainingDependents)}");
        }

        if (blockers.Count > 0)
        {
            MessageBox.Show(this,
                "WinForge заблокировал операцию, чтобы не удалить системные/framework/resource-компоненты или зависимости оставшихся приложений:\n\n"
                + string.Join(Environment.NewLine, blockers.Take(15)),
                "Обнаружены зависимости", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var order = OrderAppxPackagesForRemoval(selected);
        var unknownCount = selected.Count(x => !x.ManifestFound);
        var names = string.Join(Environment.NewLine, order.Take(12).Select(x =>
            $"{x.PackageKind}: {x.FriendlyName}"));
        if (order.Count > 12)
            names += $"{Environment.NewLine}… и ещё {order.Count - 12}";

        var extraWarning = unknownCount > 0
            ? $"{Environment.NewLine}{Environment.NewLine}Внимание: для {unknownCount} пакета(ов) не удалось прочитать manifest. Зависимости могут быть определены не полностью."
            : "";

        var answer = MessageBox.Show(this,
            $"Снять provisioning для {order.Count} Appx-пакетов? Порядок рассчитан так, чтобы сначала обрабатывать приложения, зависящие от других пакетов.\n\n{names}{extraWarning}\n\nДля существующих профилей WinForge дополнительно запишет RunOnce, который удалит выбранные приложения при следующем входе каждого пользователя. Для новых профилей provisioning будет снят через DISM. Сохраните WIM после операции.",
            "Подтвердите снятие Appx provisioning", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        await RunBusyAsync(async () =>
        {
            var succeeded = 0;
            var failed = new List<string>();
            var removedPackageNames = new List<string>();
            foreach (var package in order)
            {
                try
                {
                    await _dismService.RemoveProvisionedAppxPackageAsync(
                        _workspace.MountPath, package.PackageName, Log);
                    if (!_profile.RemovedAppxPackages.Contains(package.PackageName, StringComparer.OrdinalIgnoreCase))
                        _profile.RemovedAppxPackages.Add(package.PackageName);
                    removedPackageNames.Add(package.PackageName);
                    succeeded++;
                }
                catch (Exception ex)
                {
                    failed.Add($"{package.FriendlyName}: {ex.Message}");
                    Log($"Не удалось снять provisioning {package.PackageName}: {ex.Message}");
                }
            }

            OfflineAppxCleanupResult? perUserResult = null;
            string? perUserError = null;
            if (removedPackageNames.Count > 0)
            {
                try
                {
                    perUserResult = await _offlineAppxCleanupService.ScheduleForExistingProfilesAsync(
                        _workspace, removedPackageNames, Log);
                }
                catch (Exception ex)
                {
                    perUserError = ex.Message;
                    Log($"Provisioning снят, но per-user RunOnce не удалось подготовить: {ex.Message}");
                }
            }

            await LoadAppxPackagesAsync();
            var profileSummary = perUserResult is null
                ? (perUserError is null ? "Дополнительные пользовательские профили не найдены." : $"Ошибка подготовки per-user очистки: {perUserError}")
                : $"Per-user очистка запланирована для профилей: {perUserResult.ProfilesScheduled}; пропущено: {perUserResult.ProfilesSkipped.Count}.";
            AppxPackagesSummary.Text =
                $"Снято provisioning: {succeeded}; ошибок: {failed.Count}. {profileSummary} Сохраните WIM, чтобы зафиксировать изменения.";
            SaveIfProjectHasPath();
            Log($"Операция Appx завершена. Успешно: {succeeded}; ошибок: {failed.Count}. {profileSummary}");

            if (failed.Count > 0 || perUserResult?.ProfilesSkipped.Count > 0 || perUserError is not null)
            {
                var details = failed.Take(8).ToList();
                if (perUserError is not null)
                    details.Add($"Per-user очистка: {perUserError}");
                if (perUserResult?.ProfilesSkipped.Count > 0)
                    details.Add("Профили, для которых RunOnce не создан: " + string.Join(", ", perUserResult.ProfilesSkipped));
                MessageBox.Show(this, string.Join(Environment.NewLine, details),
                    "Appx: завершено с замечаниями", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        });
    }

    private static IReadOnlyList<ProvisionedAppxPackage> OrderAppxPackagesForRemoval(
        IReadOnlyList<ProvisionedAppxPackage> selected)
    {
        var selectedByName = selected.ToDictionary(x => x.PackageName, StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<ProvisionedAppxPackage>();

        void Visit(ProvisionedAppxPackage package)
        {
            if (visited.Contains(package.PackageName) || !visiting.Add(package.PackageName))
                return;

            foreach (var dependentName in package.RequiredBy)
            {
                if (selectedByName.TryGetValue(dependentName, out var dependent))
                    Visit(dependent);
            }

            visiting.Remove(package.PackageName);
            if (visited.Add(package.PackageName))
                ordered.Add(package);
        }

        foreach (var package in selected)
            Visit(package);

        return ordered;
    }

    private async Task LoadOptionalFeaturesAsync()
    {
        if (_workspace?.IsMounted != true)
            throw new InvalidOperationException("Сначала смонтируйте WIM.");

        _optionalFeatures = (await _dismService.GetOptionalFeaturesAsync(_workspace.MountPath)).ToList();
        OptionalFeaturesGrid.ItemsSource = null;
        OptionalFeaturesGrid.ItemsSource = _optionalFeatures;
        OptionalFeaturesSummary.Text = $"Найдено компонентов: {_optionalFeatures.Count}; включено: {_optionalFeatures.Count(x => x.IsEnabled)}; отключено: {_optionalFeatures.Count(x => !x.IsEnabled)}.";
        EnableSelectedOptionalFeaturesButton.IsEnabled = !_busy && _optionalFeatures.Count > 0;
        DisableSelectedOptionalFeaturesButton.IsEnabled = !_busy && _optionalFeatures.Count > 0;
        Log($"Список Optional Features загружен: {_optionalFeatures.Count} компонентов.");
    }

    private async void RefreshOptionalFeatures_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace?.IsMounted != true)
        {
            MessageBox.Show(this, "Сначала смонтируйте WIM.", "Нет смонтированного образа",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await RunBusyAsync(LoadOptionalFeaturesAsync);
    }

    private async void EnableSelectedOptionalFeatures_Click(object sender, RoutedEventArgs e) =>
        await ChangeSelectedOptionalFeaturesAsync(enable: true);

    private async void DisableSelectedOptionalFeatures_Click(object sender, RoutedEventArgs e) =>
        await ChangeSelectedOptionalFeaturesAsync(enable: false);

    private async Task ChangeSelectedOptionalFeaturesAsync(bool enable)
    {
        if (_workspace?.IsMounted != true)
        {
            MessageBox.Show(this, "Сначала смонтируйте WIM.", "Нет смонтированного образа",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var selected = _optionalFeatures.Where(x => x.IsSelected && x.IsEnabled != enable).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "Отметьте компоненты, состояние которых нужно изменить.",
                "Нет выбранных компонентов", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var preview = string.Join(Environment.NewLine, selected.Take(14).Select(x => x.Name));
        if (selected.Count > 14)
            preview += $"{Environment.NewLine}… и ещё {selected.Count - 14}";

        var action = enable ? "включить" : "отключить";
        var warning = enable
            ? "Для включения DISM также запросит необходимые родительские компоненты (/All)."
            : "Отключение optional feature может убрать связанную функцию Windows из будущей установки.";

        if (MessageBox.Show(this,
            $"Подтвердите: {action} {selected.Count} компонентов в offline WIM?\n\n{preview}\n\n{warning}",
            "Компоненты Windows", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        await RunBusyAsync(async () =>
        {
            var succeeded = 0;
            var failed = new List<string>();
            foreach (var feature in selected)
            {
                try
                {
                    await _dismService.SetOptionalFeatureAsync(
                        _workspace.MountPath, feature.Name, enable, Log);
                    feature.State = enable ? "Enabled" : "Disabled";
                    feature.IsSelected = false;

                    var list = enable ? _profile.EnabledOptionalFeatures : _profile.DisabledOptionalFeatures;
                    var opposite = enable ? _profile.DisabledOptionalFeatures : _profile.EnabledOptionalFeatures;
                    if (!list.Contains(feature.Name, StringComparer.OrdinalIgnoreCase))
                        list.Add(feature.Name);
                    opposite.RemoveAll(x => x.Equals(feature.Name, StringComparison.OrdinalIgnoreCase));
                    succeeded++;
                }
                catch (Exception ex)
                {
                    failed.Add($"{feature.Name}: {ex.Message}");
                    Log($"Не удалось {action} компонент {feature.Name}: {ex.Message}");
                }
            }

            OptionalFeaturesGrid.ItemsSource = null;
            OptionalFeaturesGrid.ItemsSource = _optionalFeatures;
            OptionalFeaturesSummary.Text = $"Изменено: {succeeded}; ошибок: {failed.Count}. Сохраните WIM для фиксации.";
            SaveIfProjectHasPath();
            Log($"Операция Optional Features завершена. Успешно: {succeeded}; ошибок: {failed.Count}.");

            if (failed.Count > 0)
                MessageBox.Show(this, string.Join(Environment.NewLine, failed.Take(8)),
                    $"Ошибки компонентов ({failed.Count})", MessageBoxButton.OK, MessageBoxImage.Warning);
        });
    }

    private async void VerifyIso_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите готовый ISO для проверки",
            Filter = "Образы ISO (*.iso)|*.iso",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;

        await RunBusyAsync(async () =>
        {
            var summary = await _isoVerificationService.VerifyAsync(dialog.FileName, Log);
            BuildValidationText.Text = summary;
            MessageBox.Show(this, summary, "ISO прошёл проверку",
                MessageBoxButton.OK, MessageBoxImage.Information);
        });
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

    private void CompareProfiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите два профиля WinForge для сравнения",
            Filter = "Проект WinForge (*.wfp.json)|*.wfp.json|Файлы JSON (*.json)|*.json",
            Multiselect = true
        };

        if (dialog.ShowDialog(this) != true) return;
        if (dialog.FileNames.Length != 2)
        {
            MessageBox.Show(this, "Для сравнения выберите ровно два файла профиля.",
                "Нужно два профиля", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            var left = JsonSerializer.Deserialize<ProjectProfile>(File.ReadAllText(dialog.FileNames[0]))
                ?? throw new InvalidDataException("Первый профиль пуст или повреждён.");
            var right = JsonSerializer.Deserialize<ProjectProfile>(File.ReadAllText(dialog.FileNames[1]))
                ?? throw new InvalidDataException("Второй профиль пуст или повреждён.");

            static string PathLabel(string? path) =>
                string.IsNullOrWhiteSpace(path) ? "—" : Path.GetFileName(path);

            static string FileList(IEnumerable<string>? paths) =>
                string.Join(", ", (paths ?? []).Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(Path.GetFileName).OrderBy(x => x, StringComparer.OrdinalIgnoreCase));

            static string DriverList(ProjectProfile profile) =>
                string.Join(", ", (profile.Drivers ?? []).Select(path =>
                    Directory.Exists(path) ? $"{Path.GetFileName(path)} (папка)" : Path.GetFileName(path))
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase));

            static string InstallerList(ProjectProfile profile)
            {
                var packages = profile.InstallerPackages ?? [];
                if (packages.Count == 0)
                    return FileList(profile.Installers);

                return string.Join(", ", packages.Select(x =>
                    $"{Path.GetFileName(x.FilePath)} [{(x.IsEnabled ? "вкл" : "выкл")}] {x.Arguments}".Trim())
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
            }

            static string UpdatePackageList(ProjectProfile profile) =>
                string.Join(", ", (profile.UpdatePackages ?? []).Select(package =>
                    $"{Path.GetFileName(package.FilePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))} [{(package.IsEnabled ? "вкл" : "выкл")}]")
                    .OrderBy(value => value, StringComparer.OrdinalIgnoreCase));

            static string TweakList(ProjectProfile profile)
            {
                var enabled = new List<string>();
                if (profile.ShowFileExtensions) enabled.Add("Расширения файлов");
                if (profile.ShowHiddenFiles) enabled.Add("Скрытые файлы");
                if (profile.DarkMode) enabled.Add("Тёмный режим");
                if (profile.LimitDiagnostics) enabled.Add("Минимальная диагностика");
                if (profile.DisableConsumerFeatures) enabled.Add("Потребительские рекомендации отключены");
                return enabled.Count == 0 ? "Нет" : string.Join(", ", enabled);
            }

            var differences = new List<string>();
            void Compare(string label, string a, string b)
            {
                if (!string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
                    differences.Add($"{label}\n  {Path.GetFileName(dialog.FileNames[0])}: {a}\n  {Path.GetFileName(dialog.FileNames[1])}: {b}");
            }

            Compare("Исходный ISO", PathLabel(left.SourceIso), PathLabel(right.SourceIso));
            Compare("Обои", PathLabel(left.Wallpaper), PathLabel(right.Wallpaper));
            Compare("Шрифты", FileList(left.Fonts), FileList(right.Fonts));
            Compare("Драйверы", DriverList(left), DriverList(right));
            Compare("Установщики", InstallerList(left), InstallerList(right));
            Compare("Пакеты Windows Update", UpdatePackageList(left), UpdatePackageList(right));
            Compare("Удалённые Appx", FileList(left.RemovedAppxPackages), FileList(right.RemovedAppxPackages));
            Compare("Отключённые компоненты", FileList(left.DisabledOptionalFeatures), FileList(right.DisabledOptionalFeatures));
            Compare("Включённые компоненты", FileList(left.EnabledOptionalFeatures), FileList(right.EnabledOptionalFeatures));
            Compare("Системные настройки", TweakList(left), TweakList(right));
            var leftSetup = left.SetupOptions ?? new WindowsSetupOptions();
            var rightSetup = right.SetupOptions ?? new WindowsSetupOptions();
            Compare("Windows Setup / Autounattend",
                $"{leftSetup.UiLanguage};{leftSetup.InputLocale};{leftSetup.SystemLocale};{leftSetup.UserLocale};{leftSetup.TimeZone};{leftSetup.ComputerName};{leftSetup.HideEulaPage};{leftSetup.HideWirelessSetupInOobe}",
                $"{rightSetup.UiLanguage};{rightSetup.InputLocale};{rightSetup.SystemLocale};{rightSetup.UserLocale};{rightSetup.TimeZone};{rightSetup.ComputerName};{rightSetup.HideEulaPage};{rightSetup.HideWirelessSetupInOobe}");
            Compare("Формат выходного образа",
                left.SplitInstallImageOutput ? $"SWM {left.SplitImageFileSizeMb} MB" : "WIM",
                right.SplitInstallImageOutput ? $"SWM {right.SplitImageFileSizeMb} MB" : "WIM");

            var report = differences.Count == 0
                ? "Профили совпадают по сравниваемым параметрам."
                : $"Найдено отличий: {differences.Count}\n\n" + string.Join("\n\n", differences);
            MessageBox.Show(this, report, "Сравнение профилей WinForge",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Не удалось сравнить профили:\n{ex.Message}",
                "Ошибка сравнения", MessageBoxButton.OK, MessageBoxImage.Error);
        }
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
            _provisionedAppxPackages = [];
            _optionalFeatures = [];
            ProvisionedAppxGrid.ItemsSource = null;
            OptionalFeaturesGrid.ItemsSource = null;
            AppxPackagesSummary.Text = "Выполните сканирование, чтобы прочитать Appx-пакеты этого образа.";
            OptionalFeaturesSummary.Text = "Выполните сканирование, чтобы прочитать компоненты Windows.";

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
        _profile.UpdatePackages = source.UpdatePackages ?? [];
        if (_profile.InstallerPackages.Count == 0 && _profile.Installers.Count > 0)
        {
            _profile.InstallerPackages = _profile.Installers
                .Select(path => new InstallerPackage { FilePath = path })
                .ToList();
        }
        _profile.Drivers = source.Drivers ?? [];
        _profile.RemovedAppxPackages = source.RemovedAppxPackages ?? [];
        _profile.DisabledOptionalFeatures = source.DisabledOptionalFeatures ?? [];
        _profile.EnabledOptionalFeatures = source.EnabledOptionalFeatures ?? [];
        _profile.DisableFirewall = source.DisableFirewall;
        _profile.DisableDefender = source.DisableDefender;
        _profile.ShowFileExtensions = source.ShowFileExtensions;
        _profile.ShowHiddenFiles = source.ShowHiddenFiles;
        _profile.DarkMode = source.DarkMode;
        _profile.LimitDiagnostics = source.LimitDiagnostics;
        _profile.RemoveOneDrive = source.RemoveOneDrive;
        _profile.DisableConsumerFeatures = source.DisableConsumerFeatures;
        _profile.SetupOptions = source.SetupOptions ?? new WindowsSetupOptions();
        _profile.IncludeAnswerFile = source.IncludeAnswerFile;
        _profile.SplitInstallImageOutput = source.SplitInstallImageOutput;
        _profile.SplitImageFileSizeMb = source.SplitImageFileSizeMb;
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
                : string.Join(Environment.NewLine, _profile.Drivers.Select(path =>
                    Directory.Exists(path) ? $"{Path.GetFileName(path)} (папка)" : Path.GetFileName(path)));

            DashboardAssetsCount.Text = $"{_profile.Fonts.Count + (_profile.Wallpaper is null ? 0 : 1)} файлов";
            DashboardTweaksCount.Text = $"{CountEnabledTweaks()} включено";

            ShowFileExtensionsBox.IsChecked = _profile.ShowFileExtensions;
            ShowHiddenFilesBox.IsChecked = _profile.ShowHiddenFiles;
            DarkModeBox.IsChecked = _profile.DarkMode;
            LimitDiagnosticsBox.IsChecked = _profile.LimitDiagnostics;
            DisableConsumerFeaturesBox.IsChecked = _profile.DisableConsumerFeatures;

            var setup = _profile.SetupOptions ?? new WindowsSetupOptions();
            SetupUiLanguageBox.Text = setup.UiLanguage;
            SetupInputLocaleBox.Text = setup.InputLocale;
            SetupSystemLocaleBox.Text = setup.SystemLocale;
            SetupUserLocaleBox.Text = setup.UserLocale;
            SetupTimeZoneBox.Text = setup.TimeZone;
            SetupComputerNameBox.Text = setup.ComputerName;
            HideEulaPageBox.IsChecked = setup.HideEulaPage;
            HideWirelessSetupBox.IsChecked = setup.HideWirelessSetupInOobe;
            IncludeAnswerFileBox.IsChecked = _profile.IncludeAnswerFile;
            SplitInstallImageBox.IsChecked = _profile.SplitInstallImageOutput;
            SplitImageSizeTextBox.Text = _profile.SplitImageFileSizeMb.ToString(
                System.Globalization.CultureInfo.InvariantCulture);

            InstallerPackagesGrid.ItemsSource = _profile.InstallerPackages;
            RefreshWindowsUpdatePackagesUi();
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
            $"WinForge {GitHubUpdateService.CurrentBuild.DisplayBuild}\n\nИнструмент для подготовки собственных образов Windows.\n\nПоддерживаются WIM/ESD, рекурсивная интеграция INF-драйверов, анализ Appx-зависимостей и безопасное снятие provisioning, управление optional features, обои, шрифты, офлайн-настройки реестра, автоматическая установка EXE/MSI через $OEM$, сравнение профилей и проверка готового ISO через read-only mount и DISM, запуск ISO в изолированной Hyper-V VM, per-user Appx cleanup, split-WIM и генерация Autounattend.xml.",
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
    public List<WindowsUpdatePackage> UpdatePackages { get; set; } = [];
    public List<string> Drivers { get; set; } = [];
    public List<string> RemovedAppxPackages { get; set; } = [];
    public List<string> DisabledOptionalFeatures { get; set; } = [];
    public List<string> EnabledOptionalFeatures { get; set; } = [];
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
    public WindowsSetupOptions SetupOptions { get; set; } = new();
    public bool IncludeAnswerFile { get; set; }
    public bool SplitInstallImageOutput { get; set; }
    public int SplitImageFileSizeMb { get; set; } = 3800;
    public DateTime LastSavedUtc { get; set; } = DateTime.UtcNow;
}
