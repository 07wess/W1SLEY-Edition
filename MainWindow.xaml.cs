using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using MessageBox = System.Windows.MessageBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using Path = System.IO.Path;
using Point = System.Windows.Point;
using RadioButton = System.Windows.Controls.RadioButton;

namespace W1sleyEdition;

public partial class MainWindow : Window
{
    private readonly ActionLogger _logger = new();
    private readonly PowerModeService _powerModes;
    private readonly SystemMonitorService _monitor = new();
    private readonly ProcessOptimizationService _optimizer;
    private readonly StartupManagerService _startup;
    private readonly BenchmarkService _benchmark;
    private readonly DefenderService _defender;
    private readonly SystemHealthService _health = new();
    private readonly AppCleanerService _appCleaner;
    private readonly GameProfileService _gameProfiles;
    private readonly GameDiscoveryService _gameDiscovery = new();
    private readonly CrashDetectorService _crashDetector;
    private readonly UndoService _undo;
    private readonly NetworkOptimizationService _netOpt;
    private readonly MemoryOptimizationService _memOpt;
    private readonly WindowsOptimizationService _winOpt;
    private readonly AppUpdateService _updateService;
    private HotKeyManagerService? _hotkeys;

    private readonly DispatcherTimer _monitorTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _profileTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _updateCheckTimer = new() { Interval = TimeSpan.FromHours(6) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private readonly DispatcherTimer _notificationSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };

    private readonly ObservableCollection<ProcessItem> _processes = [];
    private readonly ObservableCollection<StartupItem> _startupItems = [];
    private readonly ObservableCollection<GameProfile> _profiles = [];
    private readonly ObservableCollection<GameProfile> _dashboardProfiles = [];
    private readonly ObservableCollection<DiscoveredGame> _discoveredGames = [];
    private readonly ObservableCollection<HealthItem> _healthItems = [];
    private readonly ObservableCollection<AppxItem> _apps = [];
    private readonly ObservableCollection<ActionLogEntry> _logs = [];
    private readonly ObservableCollection<CrashEventItem> _crashEvents = [];
    private readonly ObservableCollection<WindowsOptimizeTweakItem> _winTweaks = [];
    private readonly ObservableCollection<AppNotificationRecord> _notificationHistory = [];
    private readonly NotificationHistoryService _notificationHistoryService = new();

    private readonly ICollectionView _processesView;
    private readonly ICollectionView _startupItemsView;
    private readonly ICollectionView _appsView;
    private readonly ICollectionView _winTweaksView;

    private readonly Queue<double> _cpuHistory = new();
    private readonly Queue<double> _ramHistory = new();
    private readonly Queue<double> _gpuHistory = new();
    private const int SparklineCapacity = 30;

    private readonly Forms.NotifyIcon _trayIcon = new();
    private readonly Forms.ContextMenuStrip _trayMenu = new();
    private readonly Forms.ToolStripMenuItem _trayStatusItem = new("Hazır") { Enabled = false };
    private readonly Forms.ToolStripMenuItem _trayProfilesMenu = new("Uygulama Profilleri");
    private readonly Forms.ToolStripMenuItem _trayUpdateItem = new("Güncellemeleri Denetle");
    private static readonly Lazy<System.Media.SoundPlayer?> NotificationSoundPlayer = new(CreateNotificationSoundPlayer);

    private CancellationTokenSource? _benchmarkCancellation;
    private CancellationTokenSource? _securityScanCancellation;
    private CancellationTokenSource? _updateDownloadCancellation;
    private OperationProgressWindow? _benchmarkProgressWindow;
    private OperationProgressWindow? _securityProgressWindow;

    private UpdateCheckResult? _latestUpdate;
    private double? _lastBenchmarkScore;
    private string _winOptCategoryFilter = "All";

    private bool _monitorBusy;
    private bool _profilePollBusy;
    private bool _gameScanBusy;
    private bool _appScanBusy;
    private bool _crashScanBusy;
    private bool _updateCheckBusy;
    private bool _updateDownloadBusy;
    private bool _updateBannerDismissed;
    private bool _loadingHotkeys;
    private bool _loadingUpdateSettings;
    private bool _notificationSoundEnabled = true;
    private bool _isClosing;
    private bool _hasPendingUpdateFailure;
    private System.Windows.Interop.HwndSource? _windowHwndSource;
    private string? _trayNotifiedVersion;
    private DateTimeOffset _lastTemperatureWarning = DateTimeOffset.MinValue;
    private int _unreadNotificationCount;

    public MainWindow()
    {
        InitializeComponent();
        _powerModes = new PowerModeService(_logger);
        _optimizer = new ProcessOptimizationService(_logger);
        _startup = new StartupManagerService(_logger);
        _benchmark = new BenchmarkService(_logger);
        _defender = new DefenderService(_logger);
        _appCleaner = new AppCleanerService(_logger);
        _netOpt = new NetworkOptimizationService(_logger);
        _memOpt = new MemoryOptimizationService(_logger);
        _winOpt = new WindowsOptimizationService(_logger);
        _updateService = new AppUpdateService(_logger);
        _gameProfiles = new GameProfileService(_powerModes, _optimizer, _netOpt, _logger);
        _crashDetector = new CrashDetectorService(_logger);
        _undo = new UndoService(_powerModes, _startup, _netOpt, _logger);

        _processesView = CollectionViewSource.GetDefaultView(_processes);
        _processesView.Filter = FilterProcess;
        ProcessesGrid.ItemsSource = _processesView;

        _startupItemsView = CollectionViewSource.GetDefaultView(_startupItems);
        _startupItemsView.Filter = FilterStartup;
        StartupGrid.ItemsSource = _startupItemsView;
        ProfilesGrid.ItemsSource = _profiles;
        DashboardProfilesList.ItemsSource = _dashboardProfiles;
        DiscoveredGamesList.ItemsSource = _discoveredGames;
        HealthGrid.ItemsSource = _healthItems;

        _appsView = CollectionViewSource.GetDefaultView(_apps);
        _appsView.Filter = FilterApp;
        AppsGrid.ItemsSource = _appsView;

        LogsGrid.ItemsSource = _logs;
        CrashEventsGrid.ItemsSource = _crashEvents;
        NotificationHistoryList.ItemsSource = _notificationHistory;
        LoadNotificationHistory();

        foreach (var tweak in _winOpt.CreateDefaultTweaks()) _winTweaks.Add(tweak);
        _winTweaksView = CollectionViewSource.GetDefaultView(_winTweaks);
        _winTweaksView.Filter = FilterWinTweak;
        WindowsOptimizeGrid.ItemsSource = _winTweaksView;

        ProfileModeCombo.ItemsSource = new[]
        {
            new ModeOption("Agresif Performans — Aggressive", PowerMode.AggressivePerformance),
            new ModeOption("Tam Performans — Enabled", PowerMode.FullPerformance),
            new ModeOption("Kararlı Performans — Efficient Enabled", PowerMode.StablePerformance)
        };
        ProfileModeCombo.SelectedValue = PowerMode.StablePerformance;
        ProfileTypeCombo.ItemsSource = new[]
        {
            new ProfileTypeOption("Oyun", WorkloadProfileType.Game),
            new ProfileTypeOption("Yayın", WorkloadProfileType.Stream),
            new ProfileTypeOption("Tasarım / Render", WorkloadProfileType.Design),
            new ProfileTypeOption("İş / Toplantı", WorkloadProfileType.Work),
            new ProfileTypeOption("Özel", WorkloadProfileType.Custom)
        };
        ProfileTypeCombo.SelectedValue = WorkloadProfileType.Game;
        ProfileDnsCombo.ItemsSource = new[]
        {
            new DnsOption("DNS'i değiştirme", GameDnsMode.Unchanged),
            new DnsOption("Cloudflare — 1.1.1.1", GameDnsMode.Cloudflare),
            new DnsOption("Google — 8.8.8.8", GameDnsMode.Google),
            new DnsOption("Otomatik — DHCP", GameDnsMode.Automatic)
        };
        ProfileDnsCombo.SelectedValue = GameDnsMode.Unchanged;
        ProfileBackgroundUploadLimitCombo.SelectedValue = "3";
        ProfileCs2MaxPingCombo.SelectedValue = "0";
        Cs2MaxPingCombo.SelectedIndex = 1;
        UpdateProfilePolicyUi();

        _logger.EntryWritten += (_, entry) => Dispatcher.BeginInvoke(() =>
        {
            _logs.Insert(0, entry);
            UpdateLogSummary();
        });
        _monitorTimer.Tick += MonitorTimer_Tick;
        _profileTimer.Tick += ProfileTimer_Tick;
        _updateCheckTimer.Tick += async (_, _) => await CheckForUpdatesAsync(userInitiated: false);
        _toastTimer.Tick += (_, _) => DismissToast();
        _notificationSaveTimer.Tick += (_, _) =>
        {
            _notificationSaveTimer.Stop();
            PersistNotificationHistory();
        };
        _gameProfiles.SessionChanged += GameProfiles_SessionChanged;

        try { _trayIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!); }
        catch { _trayIcon.Icon = System.Drawing.SystemIcons.Application; }
        var appVersion = AppUpdateService.CurrentVersionText;
        _trayIcon.Text = $"W1SLEY Edition v{appVersion}";
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTray);
        BuildTrayContextMenu();
        _trayIcon.ContextMenuStrip = _trayMenu;

        Loaded += Window_Loaded;
        SourceInitialized += Window_SourceInitialized;
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            _windowHwndSource = System.Windows.Interop.HwndSource.FromHwnd(handle);
            _windowHwndSource?.AddHook(WindowSystemHook);
        }
        catch { }

        try
        {
            _hotkeys = new HotKeyManagerService(this, _logger);
            _hotkeys.ToggleWindowRequested += () => Dispatcher.Invoke(ToggleWindowState);
            _hotkeys.CleanRamRequested += async () => await CleanRamAsync();
            _hotkeys.GameBoostRequested += async () => await OneClickGameBoostAsync();
            _hotkeys.RegisterAll();
            LoadHotkeysIntoUi();
        }
        catch { }
    }

    private IntPtr WindowSystemHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_QUERYENDSESSION = 0x0011;
        const int WM_ENDSESSION = 0x0016;
        if (msg == WM_QUERYENDSESSION)
        {
            return new IntPtr(1);
        }
        if (msg == WM_ENDSESSION && wParam != IntPtr.Zero)
        {
            _isClosing = true;
        }
        return IntPtr.Zero;
    }

    private static readonly (string Title, string Subtitle, string Section)[] NavigationPages =
    [
        ("Ana Panel", "Sistem performansını anlık izle ve güvenle yönet.", "SİSTEM  /  GENEL DURUM"),
        ("RAM ve İşlemler", "Arka plan yükünü incele, güvenli süreçleri seçerek hafiflet.", "PERFORMANS  /  BELLEK"),
        ("Mini Benchmark", "Seçili güç modunun kısa ve güvenli performans ölçümünü yap.", "PERFORMANS  /  ÖLÇÜM"),
        ("Başlangıç", "Windows ile açılan uygulamaları tek noktadan yönet.", "SİSTEM  /  BAŞLANGIÇ"),
        ("Uygulama Profilleri", "Oyun, yayın, tasarım ve iş uygulamaları için geçici işlem öncelikleri tanımla.", "PERFORMANS  /  UYGULAMA PROFİLLERİ"),
        ("Güvenlik ve Sağlık", "Tehdit, aygıt, disk ve kritik Windows olay kontrollerini çalıştır.", "SİSTEM  /  GÜVENLİK"),
        ("Uygulama Temizleyici", "İsteğe bağlı Windows paketlerini kontrollü biçimde kaldır.", "SİSTEM  /  UYGULAMALAR"),
        ("Log ve Geri Al", "Yapılan değişiklikleri incele ve desteklenen işlemleri geri al.", "SİSTEM  /  İŞLEM GEÇMİŞİ"),
        ("Ağ & DPI Paneli", "Oyun ping, TCP latency ve DNS optimizasyon ayarları.", "AĞ  /  BAĞLANTI"),
        ("Kısayol Ayarları", "Küresel kısayol tuşlarını (Hotkeys) kişiselleştir.", "UYGULAMA  /  KISAYOLLAR"),
        ("Çökme Dedektörü", "Beklenmeyen kapanma, mavi ekran, WHEA ve ekran sürücüsü olaylarını incele.", "SİSTEM  /  TANI"),
        ("Windows Optimize", "Arka planda boşta RAM ve kaynak tüketen gereksiz Windows servislerini ve ayarlarını kapat.", "SİSTEM  /  OPTİMİZASYON"),
        ("Güncelleme Merkezi", "Yeni sürümleri denetle, sürüm notlarını incele ve tek tıkla güncelle.", "UYGULAMA  /  GÜNCELLEMELER")
    ];

    private void NavigationButton_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton item ||
            !int.TryParse(item.Tag?.ToString(), out var index) ||
            index < 0 || index >= NavigationPages.Length ||
            MainTabs is null || PageTitleText is null || PageSubtitleText is null || PageEyebrowText is null) return;

        var previousIndex = MainTabs.SelectedIndex;
        MainTabs.SelectedIndex = index;
        if (previousIndex >= 0 && previousIndex != index) AnimatePageTransition();
        if (index == 0) RenderAllSparklines();
        PageTitleText.Text = NavigationPages[index].Title;
        PageSubtitleText.Text = NavigationPages[index].Subtitle;
        PageEyebrowText.Text = NavigationPages[index].Section;
        UpdateUpdateBannerVisibilityForTab(index);
        if (index == 6 && IsLoaded && _apps.Count == 0) _ = ScanAppsAsync(false);
        if (index == 10 && IsLoaded && _crashEvents.Count == 0) _ = RefreshCrashEventsAsync(false);
        if (index == 11 && IsLoaded) _ = RefreshWinTweaksAsync(false);
    }

    private void UpdateUpdateBannerVisibilityForTab(int tabIndex)
    {
        if (UpdateBanner is null) return;
        if (tabIndex == 12)
        {
            UpdateBanner.Visibility = Visibility.Collapsed;
            return;
        }

        if (_updateDownloadBusy || (_latestUpdate is not null && _latestUpdate.IsUpdateAvailable && !_updateBannerDismissed && !_latestUpdate.IsSkipped))
            UpdateBanner.Visibility = Visibility.Visible;
    }

    private void NavigateToTab(int tabIndex)
    {
        var navButtons = FindVisualChildren<RadioButton>(this)
            .FirstOrDefault(rb => rb.GroupName == "MainNavigation" && rb.Tag?.ToString() == tabIndex.ToString());
        if (navButtons is not null)
            navButtons.IsChecked = true;
        else if (MainTabs is not null && tabIndex >= 0 && tabIndex < MainTabs.Items.Count)
            MainTabs.SelectedIndex = tabIndex;
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) yield return typed;
            foreach (var desc in FindVisualChildren<T>(child)) yield return desc;
        }
    }

    private void GoToUpdatesTab_Click(object sender, RoutedEventArgs e) => NavigateToTab(12);
    private void GoToWinOptimizeTab_Click(object sender, RoutedEventArgs e) => NavigateToTab(11);
    private void GoToNetworkTab_Click(object sender, RoutedEventArgs e) => NavigateToTab(8);
    private void GoToProfilesTab_Click(object sender, RoutedEventArgs e) => NavigateToTab(4);

    private void AnimatePageTransition()
    {
        if (!IsLoaded || !IsVisible || !SystemParameters.ClientAreaAnimation) return;

        var slide = MainTabs.RenderTransform as TranslateTransform;
        if (slide is null)
        {
            slide = new TranslateTransform();
            MainTabs.RenderTransform = slide;
        }

        MainTabs.BeginAnimation(UIElement.OpacityProperty, null);
        slide.BeginAnimation(TranslateTransform.XProperty, null);

        var easing = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(0.88, 1, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = easing
        };
        fade.Completed += (_, _) => MainTabs.BeginAnimation(UIElement.OpacityProperty, null);
        MainTabs.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);

        var movement = new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(190))
        {
            EasingFunction = easing
        };
        movement.Completed += (_, _) => slide.BeginAnimation(TranslateTransform.XProperty, null);
        slide.BeginAnimation(TranslateTransform.XProperty, movement, HandoffBehavior.SnapshotAndReplace);
    }

    private void ToggleWindowState()
    {
        if (IsVisible && WindowState != WindowState.Minimized)
        {
            Hide();
            _trayIcon.Visible = true;
        }
        else
        {
            RestoreFromTray();
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton != System.Windows.Input.MouseButton.Left) return;
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        try { DragMove(); }
        catch (InvalidOperationException) { }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeButton_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (MaximizeWindowButton is null) return;
        MaximizeWindowButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        MaximizeWindowButton.ToolTip = WindowState == WindowState.Maximized ? "Geri yükle" : "Büyüt";
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        DashboardNav.IsChecked = true;
        var appVersion = AppUpdateService.CurrentVersionText;
        AppVersionText.Text = $"v{appVersion}";
        SidebarVersionText.Text = $"v{appVersion} • Doğrulanmış modlar";
        UpdateCurrentVersionText.Text = $"v{appVersion}";

        InitializeUpdateUi();

        SetStatus("Sistem bilgileri yükleniyor…");
        var loadedProfiles = _gameProfiles.Load();
        RefreshDashboardPresetStatus();
        var repairedIcons = false;
        foreach (var profile in loadedProfiles)
        {
            if ((string.IsNullOrWhiteSpace(profile.IconPath) || !File.Exists(profile.IconPath)) && File.Exists(profile.ExecutablePath))
            {
                profile.IconPath = _gameDiscovery.GetIconPath(profile.ExecutablePath);
                repairedIcons = true;
            }
            AddProfile(profile);
        }
        if (repairedIcons) _gameProfiles.Save(_profiles);
        var pendingRiskProfiles = _profiles.Count(profile =>
            profile.Mode == PowerMode.AggressivePerformance && !profile.RiskAcknowledged);
        if (pendingRiskProfiles > 0)
            ProfileStatusText.Text = $"{pendingRiskProfiles} Agresif Performans profili, yeniden onaylanana kadar otomatik uygulanmayacak.";
        RefreshTrayProfiles();
        RefreshProcesses();
        RefreshStartup();
        RefreshLogs();
        await RefreshPowerModeAsync();
        await RecoverStaleNetworkBackupsAsync();
        await RefreshActiveDnsAsync();
        await RefreshCs2PingLimitAsync();
        var pendingCs2Ping = await _netOpt.ApplyPendingCs2PingAsync();
        if (pendingCs2Ping is not null)
        {
            SelectCs2PingLimit(pendingCs2Ping.MaxPingMs);
            ApplyRecommendedCs2PingToProfiles(pendingCs2Ping.MaxPingMs);
            Cs2PingLimitStatusText.Text = $"Ölçülen en yakın POP: {pendingCs2Ping.BestPop.ToUpperInvariant()} • {pendingCs2Ping.BestPingMs} ms. {pendingCs2Ping.MaxPingMs} ms sınırı kaydedildi.";
        }
        await CaptureSystemAsync();
        await Task.Delay(350);
        await CaptureSystemAsync();
        await RefreshCrashEventsAsync(true);
        _monitorTimer.Start();
        _profileTimer.Start();
        _updateCheckTimer.Start();
        _trayIcon.Visible = true;
        SetStatus("Hazır");
        _ = ScanGamesAsync(false);
        _ = RefreshWinTweaksAsync(false);
        ShowPendingUpdateResult();
        ShowReleaseNotesIfUpdated();
        _ = CheckUpdatesOnStartupAsync();
    }

    private void ShowPendingUpdateResult()
    {
        var resultPath = Path.Combine(AppPaths.UpdatesDirectory, "update-result.json");
        if (!File.Exists(resultPath)) return;

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(resultPath));
            var root = document.RootElement;
            var success = root.TryGetProperty("Success", out var successProperty) && successProperty.GetBoolean();
            var targetVersion = root.TryGetProperty("TargetVersion", out var versionProperty) ? versionProperty.GetString() ?? "" : "";
            var message = root.TryGetProperty("Message", out var messageProperty) ? messageProperty.GetString() ?? "" : "";
            var expectedVersion = AppUpdateService.ParseReleaseVersion(targetVersion);
            if (success && expectedVersion is not null && AppUpdateService.CurrentVersion < expectedVersion)
            {
                success = false;
                message = $"Kurulum tamamlandı gibi göründü ancak v{targetVersion} sürümü doğrulanamadı. {message}";
            }

            if (success)
            {
                var detail = string.IsNullOrWhiteSpace(message) ? $"v{targetVersion} başarıyla kuruldu." : message;
                UpdateStatusTitleText.Text = $"Güncelleme tamamlandı: v{targetVersion}";
                UpdateStatusSubtitleText.Text = detail;
                SetStatus($"W1SLEY Edition v{targetVersion} güncellendi");
                ShowToast("Güncelleme tamamlandı", detail, ToastKind.Success);
            }
            else
            {
                _hasPendingUpdateFailure = true;
                var detail = string.IsNullOrWhiteSpace(message) ? "Güncelleme uygulanamadı. Güncelleme merkezinden tekrar deneyebilirsin." : message;
                UpdateStatusTitleText.Text = "Güncelleme tamamlanamadı";
                UpdateStatusSubtitleText.Text = detail;
                SetStatus("Güncelleme tamamlanamadı; ayrıntılar Güncelleme Merkezi'nde");
                ShowToast("Güncelleme tamamlanamadı", detail, ToastKind.Warning);
                ShowThemedDialog(detail, "Güncelleme Tamamlanamadı", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            _hasPendingUpdateFailure = true;
            UpdateStatusTitleText.Text = "Güncelleme sonucu okunamadı";
            UpdateStatusSubtitleText.Text = ex.Message;
            ShowToast("Güncelleme sonucu okunamadı", ex.Message, ToastKind.Warning);
        }
        finally
        {
            try { File.Delete(resultPath); } catch { }
        }
    }

    private void ShowReleaseNotesIfUpdated()
    {
        var settings = _updateService.LoadSettings();
        var currentVersion = AppUpdateService.CurrentVersion;
        var previousVersion = AppUpdateService.ParseReleaseVersion(settings.LastRunVersion);
        var hadCompletedSetup = (System.Windows.Application.Current as App)?.HadCompletedSetupAtLaunch == true;
        var isNewInstalledVersion = hadCompletedSetup &&
            (previousVersion is null || currentVersion > previousVersion);

        if (isNewInstalledVersion)
        {
            var versionText = AppUpdateService.CurrentVersionText;
            var notes = AppUpdateService.GetReleaseNotesForVersion(versionText);
            if (!string.IsNullOrWhiteSpace(notes))
            {
                var releaseNotesWindow = new ReleaseNotesWindow(versionText, notes) { Owner = this };
                releaseNotesWindow.ShowDialog();
            }
        }

        settings.LastRunVersion = AppUpdateService.CurrentVersionText;
        _updateService.SaveSettings(settings);
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_gameProfiles.IsActive)
        {
            if (!_isClosing)
            {
                var answer = ShowThemedDialog("Bir uygulama profili aktif. Tepsiye küçültürsen izleme ve ayarları geri yükleme devam eder. Tepsiye küçültülsün mü?", "W1SLEY Edition", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
                if (answer == MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    MinimizeToTray();
                    return;
                }
                if (answer == MessageBoxResult.Cancel) { e.Cancel = true; return; }
            }
            try { Task.Run(_gameProfiles.StopAsync).GetAwaiter().GetResult(); }
            catch { }
        }
        if (_isClosing)
        {
            _benchmarkProgressWindow?.Finish();
            _securityProgressWindow?.Finish();
            PersistNotificationHistory();
            _windowHwndSource?.RemoveHook(WindowSystemHook);
            _windowHwndSource = null;
            _hotkeys?.Dispose();
            _monitorTimer.Stop();
            _profileTimer.Stop();
            _updateCheckTimer.Stop();
            _toastTimer.Stop();
            _notificationSaveTimer.Stop();
            _benchmarkCancellation?.Cancel();
            _securityScanCancellation?.Cancel();
            _updateDownloadCancellation?.Cancel();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        else
        {
            e.Cancel = true;
            HideToastImmediately();
            Hide();
            _trayIcon.Visible = true;
        }
    }

    #region System Monitoring & Sparklines

    private async void MonitorTimer_Tick(object? sender, EventArgs e) => await CaptureSystemAsync();

    private async Task CaptureSystemAsync()
    {
        if (_monitorBusy) return;
        _monitorBusy = true;
        try
        {
            var snapshot = await _monitor.CaptureAsync();
            SetTelemetryText(CpuUsageText, $"{snapshot.CpuPercent:N0}%");
            CpuMhzText.Text = snapshot.CpuMhz > 0 ? $"Canlı {snapshot.CpuMhz / 1000d:N2} GHz • {snapshot.CpuMhz:N0} MHz" : "Canlı GHz okunamadı";
            SetTelemetryProgress(CpuProgress, snapshot.CpuPercent);

            SetTelemetryText(CpuTempText, snapshot.CpuTemperature is double cpuTemp ? $"{cpuTemp:N0} °C" : "-- °C");
            CpuTempText.Foreground = snapshot.CpuTemperature switch
            {
                >= 90 => (System.Windows.Media.Brush)FindResource("DangerBrush"),
                >= 80 => (System.Windows.Media.Brush)FindResource("WarningBrush"),
                _ => (System.Windows.Media.Brush)FindResource("TextBrush")
            };
            CpuTempSourceText.Text = snapshot.CpuTemperature is null ? snapshot.CpuTemperatureSource : $"CPU • {snapshot.CpuTemperatureSource}";
            CpuTempSourceText.ToolTip = snapshot.CpuTemperatureSource;

            SetTelemetryText(RamUsageText, $"{snapshot.MemoryPercent:N0}%");
            RamDetailText.Text = $"{snapshot.UsedMemoryMb / 1024d:N1} / {snapshot.TotalMemoryMb / 1024d:N1} GB kullanılıyor";
            RamAvailableText.Text = $"{snapshot.AvailableMemoryMb / 1024d:N1} GB kullanılabilir";
            SetTelemetryProgress(RamProgress, snapshot.MemoryPercent);

            GpuNameText.Text = snapshot.GpuName;
            SetTelemetryText(GpuUsageText, snapshot.GpuPercent is int gpu ? $"{gpu}%" : "--%");
            GpuClockText.Text = snapshot.GpuCoreClockMhz is int coreClock ? $"Çekirdek {coreClock:N0} MHz" : "Çekirdek -- MHz";
            GpuVramText.Text = snapshot.GpuMemoryUsedMb is long used && snapshot.GpuMemoryTotalMb is long total
                ? $"VRAM {used / 1024d:N1} / {total / 1024d:N1} GB"
                : "VRAM -- / -- GB";
            SetTelemetryProgress(GpuProgress, snapshot.GpuPercent ?? 0);

            SetTelemetryText(GpuTempText, snapshot.GpuTemperature is int temp ? $"{temp} °C" : "-- °C");
            GpuTempText.Foreground = snapshot.GpuTemperature switch
            {
                >= 85 => (System.Windows.Media.Brush)FindResource("DangerBrush"),
                >= 76 => (System.Windows.Media.Brush)FindResource("WarningBrush"),
                _ => (System.Windows.Media.Brush)FindResource("TextBrush")
            };
            GpuPowerText.Text = snapshot.GpuPowerWatts is double power ? $"GPU {power:N1} W" : "GPU -- W";
            GpuMemoryClockText.Text = snapshot.GpuMemoryClockMhz is int memoryClock ? $"Bellek {memoryClock:N0} MHz" : "Bellek -- MHz";

            PushSparkSample(_cpuHistory, snapshot.CpuPercent);
            PushSparkSample(_ramHistory, snapshot.MemoryPercent);
            PushSparkSample(_gpuHistory, snapshot.GpuPercent ?? 0);
            if (MainTabs.SelectedIndex == 0 && IsVisible)
                RenderAllSparklines();

            CheckTemperatureWarnings(snapshot);

            if (WindowsOptimizationService.AutoRamGuardianEnabled)
            {
                if ((snapshot.MemoryPercent >= 80 || snapshot.AvailableMemoryMb <= 2048) &&
                    (DateTimeOffset.Now - WindowsOptimizationService.LastAutoRamPurge).TotalSeconds >= 60)
                {
                    WindowsOptimizationService.LastAutoRamPurge = DateTimeOffset.Now;
                    _ = Task.Run(() =>
                    {
                        WindowsOptimizationService.PurgeMemoryWorkingSets();
                        _logger.Log("Akıllı RAM Bekçisi", $"RAM kullanımı %{snapshot.MemoryPercent:N0} (Kullanılabilir: {snapshot.AvailableMemoryMb / 1024d:N1} GB) eşiğine ulaştı; sistem çalışma kümeleri ve Standby önbelleği otomatik süpürüldü.", true, null);
                    });
                }
            }
        }
        catch { }
        finally { _monitorBusy = false; }
    }

    private static void PushSparkSample(Queue<double> history, double value)
    {
        history.Enqueue(Math.Clamp(value, 0, 100));
        while (history.Count > SparklineCapacity) history.Dequeue();
    }

    private void SetTelemetryProgress(System.Windows.Controls.ProgressBar bar, double value)
    {
        var target = Math.Clamp(value, bar.Minimum, bar.Maximum);
        var current = bar.Value;
        bar.BeginAnimation(RangeBase.ValueProperty, null);
        bar.Value = target;

        if (!IsLoaded || !IsVisible || MainTabs.SelectedIndex != 0 ||
            !SystemParameters.ClientAreaAnimation || Math.Abs(current - target) < 0.5)
            return;

        var animation = new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        animation.Completed += (_, _) => bar.BeginAnimation(RangeBase.ValueProperty, null);
        bar.BeginAnimation(RangeBase.ValueProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private void SetTelemetryText(TextBlock textBlock, string value)
    {
        if (textBlock.Text == value) return;
        textBlock.Text = value;

        if (!IsLoaded || !IsVisible || MainTabs.SelectedIndex != 0 || !SystemParameters.ClientAreaAnimation)
            return;

        textBlock.BeginAnimation(UIElement.OpacityProperty, null);
        var fade = new DoubleAnimation(0.72, 1, TimeSpan.FromMilliseconds(130))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        fade.Completed += (_, _) => textBlock.BeginAnimation(UIElement.OpacityProperty, null);
        textBlock.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
    }

    private static void PulseCriticalReading(TextBlock textBlock)
    {
        if (!textBlock.IsVisible || !SystemParameters.ClientAreaAnimation) return;
        textBlock.BeginAnimation(UIElement.OpacityProperty, null);
        var pulse = new DoubleAnimation(1, 0.62, TimeSpan.FromMilliseconds(120))
        {
            AutoReverse = true,
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        pulse.Completed += (_, _) => textBlock.BeginAnimation(UIElement.OpacityProperty, null);
        textBlock.BeginAnimation(UIElement.OpacityProperty, pulse, HandoffBehavior.SnapshotAndReplace);
    }

    private void SparkCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RenderAllSparklines();

    private void RenderAllSparklines()
    {
        RenderSparkline(CpuSparkCanvas, CpuSparkLine, CpuSparkArea, _cpuHistory);
        RenderSparkline(RamSparkCanvas, RamSparkLine, RamSparkArea, _ramHistory);
        RenderSparkline(GpuSparkCanvas, GpuSparkLine, GpuSparkArea, _gpuHistory);
    }

    private static void RenderSparkline(Canvas? canvas, Polyline? line, Polygon? area, Queue<double> history)
    {
        if (canvas is null || line is null || area is null) return;
        var width = canvas.ActualWidth;
        var height = canvas.ActualHeight;
        if (width <= 4 || height <= 4 || history.Count == 0) return;

        var samples = history.ToArray();
        var linePoints = new PointCollection();
        var areaPoints = new PointCollection();

        if (samples.Length == 1)
        {
            var y = height - (samples[0] / 100d * (height - 4)) - 2;
            linePoints.Add(new Point(0, y));
            linePoints.Add(new Point(width, y));
            areaPoints.Add(new Point(0, height));
            areaPoints.Add(new Point(0, y));
            areaPoints.Add(new Point(width, y));
            areaPoints.Add(new Point(width, height));
        }
        else
        {
            var stepX = width / (SparklineCapacity - 1);
            var startX = width - (samples.Length - 1) * stepX;

            areaPoints.Add(new Point(startX, height));
            for (var i = 0; i < samples.Length; i++)
            {
                var x = startX + i * stepX;
                var y = height - (samples[i] / 100d * (height - 5)) - 2.5;
                var pt = new Point(x, y);
                linePoints.Add(pt);
                areaPoints.Add(pt);
            }
            areaPoints.Add(new Point(width, height));
        }

        line.Points = linePoints;
        area.Points = areaPoints;
    }

    #endregion

    #region Power Modes

    private async Task RefreshPowerModeAsync()
    {
        var mode = await _powerModes.GetCurrentModeAsync();
        HeaderModeText.Text = PowerModeService.Label(mode);
        CpuModeTargetText.Text = mode switch
        {
            PowerMode.AggressivePerformance => "Aggressive • en hızlı boost tepkisi",
            PowerMode.FullPerformance => "Enabled • dinamik tam boost",
            PowerMode.StablePerformance => "Efficient Enabled • verimlilik odaklı boost",
            _ => "Özel Windows güç ayarı algılandı"
        };
        StatusDot.Fill = mode == PowerMode.AggressivePerformance
            ? (System.Windows.Media.Brush)FindResource("WarningBrush")
            : (System.Windows.Media.Brush)FindResource("SuccessBrush");
        UpdatePowerModeButtons(mode);
        UpdateTrayStatus(mode);
    }

    private void UpdatePowerModeButtons(PowerMode selectedMode)
    {
        var cards = new[]
        {
            (Button: AggressiveModeButton, Badge: AggressiveActiveBadge, Mode: PowerMode.AggressivePerformance,
             SelectedBg: System.Windows.Media.Color.FromRgb(42, 18, 28), SelectedBorder: System.Windows.Media.Color.FromRgb(220, 46, 88)),
            (Button: FullModeButton, Badge: FullActiveBadge, Mode: PowerMode.FullPerformance,
             SelectedBg: System.Windows.Media.Color.FromRgb(38, 19, 28), SelectedBorder: System.Windows.Media.Color.FromRgb(210, 52, 92)),
            (Button: StableModeButton, Badge: StableActiveBadge, Mode: PowerMode.StablePerformance,
             SelectedBg: System.Windows.Media.Color.FromRgb(18, 37, 29), SelectedBorder: System.Windows.Media.Color.FromRgb(63, 208, 143))
        };

        var inactiveBg = System.Windows.Media.Color.FromRgb(18, 21, 29);
        var inactiveBorder = System.Windows.Media.Color.FromRgb(40, 46, 60);

        foreach (var item in cards)
        {
            var selected = item.Mode == selectedMode;
            item.Button.Background = TransitionBrushColor(item.Button.Background, selected ? item.SelectedBg : inactiveBg);
            item.Button.BorderBrush = TransitionBrushColor(item.Button.BorderBrush, selected ? item.SelectedBorder : inactiveBorder);
            item.Button.Opacity = selected ? 1 : 0.88;
            if (item.Badge is not null)
                item.Badge.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static System.Windows.Media.Brush TransitionBrushColor(System.Windows.Media.Brush? current, System.Windows.Media.Color target)
    {
        if (!SystemParameters.ClientAreaAnimation || current is not SolidColorBrush solid)
            return new SolidColorBrush(target);

        var brush = solid.CloneCurrentValue();
        var animation = new ColorAnimation(brush.Color, target, TimeSpan.FromMilliseconds(170))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        animation.Completed += (_, _) =>
        {
            brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            brush.Color = target;
        };
        brush.BeginAnimation(SolidColorBrush.ColorProperty, animation, HandoffBehavior.SnapshotAndReplace);
        return brush;
    }

    private async void AggressiveModeButton_Click(object sender, RoutedEventArgs e)
    {
        var answer = ShowThemedDialog(
            "Agresif Performans işlemciyi boost frekansına daha hızlı taşır; güç tüketimini, sıcaklığı ve fan sesini artırabilir. Bazı BIOS/işlemci kombinasyonlarında kararsızlığa yol açabilir. Devam edilsin mi?",
            "Agresif Performans Onayı", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        await ApplyModeAsync(PowerMode.AggressivePerformance);
    }

    private async void FullModeButton_Click(object sender, RoutedEventArgs e) => await ApplyModeAsync(PowerMode.FullPerformance);
    private async void StableModeButton_Click(object sender, RoutedEventArgs e) => await ApplyModeAsync(PowerMode.StablePerformance);

    private async Task ApplyModeAsync(PowerMode mode)
    {
        SetModeButtons(false);
        SetStatus($"{PowerModeService.Label(mode)} uygulanıyor…");
        try
        {
            await _powerModes.SetModeAsync(mode);
            await RefreshPowerModeAsync();
            SetStatus($"Etkin mod: {PowerModeService.Label(mode)}");
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { SetModeButtons(true); }
    }

    private void SetModeButtons(bool enabled)
    {
        AggressiveModeButton.IsEnabled = enabled;
        FullModeButton.IsEnabled = enabled;
        StableModeButton.IsEnabled = enabled;
    }

    #endregion

    #region Processes & Memory Optimization

    private void RefreshProcesses()
    {
        _processes.Clear();
        foreach (var item in _optimizer.GetProcesses())
        {
            item.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ProcessItem.IsSelected)) UpdateProcessSummary();
            };
            _processes.Add(item);
        }
        _processesView.Refresh();
        OptimizeSummaryText.Text = $"{_processes.Count(item => item.IsSelected)} önerilen arka plan işlemi seçili.";
        UpdateProcessSummary();
        if (_processes.Count > 0) Dispatcher.BeginInvoke(() => ProcessesGrid.ScrollIntoView(_processes[0]), DispatcherPriority.Loaded);
    }

    private bool FilterProcess(object item)
    {
        if (item is not ProcessItem proc) return false;
        var search = ProcessSearchBox?.Text.Trim() ?? "";
        if (search.Length == 0) return true;
        return proc.DisplayName.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
               proc.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
               proc.RecommendationReason.Contains(search, StringComparison.CurrentCultureIgnoreCase);
    }

    private void ProcessSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _processesView?.Refresh();
        UpdateProcessSummary();
    }

    private void UpdateProcessSummary()
    {
        if (ProcessTotalText is null) return;
        var selected = _processes.Where(item => item.IsSelected && !item.IsProtected).ToList();
        var recommended = _processes.Count(item => item.IsRecommended);
        ProcessTotalText.Text = _processes.Count.ToString("N0");
        ProcessRecommendedText.Text = recommended.ToString("N0");
        ProcessSelectedMemoryText.Text = $"{selected.Sum(item => item.MemoryMb):N0} MB";
        ProcessProtectedText.Text = _processes.Count(item => item.IsProtected).ToString("N0");
        ProcessSelectionText.Text = selected.Count == 0
            ? "Şu an kapatılmak üzere seçilmiş süreç yok."
            : $"{selected.Count} süreç seçili • tahmini {selected.Sum(item => item.MemoryMb):N0} MB çalışma belleği kullanıyor";
        if (ProcessVisibleCountText is not null)
            ProcessVisibleCountText.Text = $"{_processesView.Cast<object>().Count()} süreç";
    }

    private void RefreshProcessesButton_Click(object sender, RoutedEventArgs e) => RefreshProcesses();
    private void SelectAllProcessesButton_Click(object sender, RoutedEventArgs e) { foreach (var item in _processes) item.IsSelected = !item.IsProtected; UpdateProcessSummary(); }
    private void ClearProcessSelectionButton_Click(object sender, RoutedEventArgs e) { foreach (var item in _processes) item.IsSelected = false; UpdateProcessSummary(); }

    private async void OptimizeButton_Click(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, QuickOptimizeButton)) RefreshProcesses();
        ProcessesGrid.CommitEdit();
        var selected = _processes.Where(item => item.IsSelected && !item.IsProtected).ToList();
        if (selected.Count > 0)
        {
            var answer = ShowThemedDialog($"W1SLEY {selected.Count} arka plan işlemini kapatacak. Devam edilsin mi?", "Akıllı Hızlandırma", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
        }
        SetStatus("Gereksiz arka plan yükü hafifletiliyor…");
        try
        {
            var result = await _optimizer.OptimizeAsync(selected);
            OptimizeSummaryText.Text = $"{result.Closed} uygulama kapandı • {result.FreedMb} MB RAM kazanıldı";
            SetStatus("Hızlandırma tamamlandı");
            RefreshProcesses();
            await CaptureSystemAsync();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async Task CleanRamAsync(bool force = false)
    {
        if (force)
        {
            var answer = ShowThemedDialog(
                "Zorla RAM temizliği bütün erişilebilir süreçlerin çalışma kümelerini ve Windows standby önbelleğini boşaltır. RAM yüzdesi geçici düşebilir; uygulamalar yeniden belleğe alınırken mikro takılma ve disk sayfalaması oluşabilir. Devam edilsin mi?",
                "Zorla RAM Temizliği", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
        }

        SetStatus(force ? "Çalışma kümeleri ve standby RAM zorla boşaltılıyor…" : "Güvenli RAM bakımı çalışıyor…");
        try
        {
            long freedMb = force
                ? await _memOpt.ForcePurgeWorkingSetsAndStandbyListAsync()
                : await _memOpt.RunSafeMaintenanceAsync();
            RefreshProcesses();
            await CaptureSystemAsync();
            ShowToast(
                force ? "Zorla RAM temizliği tamamlandı" : "Güvenli RAM bakımı tamamlandı",
                force
                    ? $"Ölçülen çalışma kümesi farkı: ~{freedMb:N0} MB"
                    : $"Yalnızca W1SLEY belleği düzenlendi. Ölçülen fark: ~{freedMb:N0} MB",
                ToastKind.Success);
            SetStatus(force ? "Zorla RAM temizliği tamamlandı" : "Güvenli RAM bakımı tamamlandı");
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async Task OneClickGameBoostAsync()
    {
        RefreshProcesses();
        var selected = _processes.Where(item => item.IsSelected && !item.IsProtected).ToList();
        var answer = ShowThemedDialog(
            $"Oyun Modu şunları uygulayacak:\n\n• Tam Performans\n• {selected.Count} önerilen arka plan işlemini kapatma\n• Bütün süreç çalışma kümelerini ve standby RAM'i zorla boşaltma\n\nZorla RAM boşaltma sonrasında önbellek yeniden oluşurken kısa süreli mikro takılma veya sayfalama olabilir. Devam edilsin mi?",
            "Oyun Modu Onayı", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        SetStatus("Oyun Modu Başlatılıyor…");
        try
        {
            await _powerModes.SetModeAsync(PowerMode.FullPerformance);
            var optimization = await _optimizer.OptimizeAsync(selected);
            long forcedFreedMb = await _memOpt.ForcePurgeWorkingSetsAndStandbyListAsync();
            RefreshProcesses();
            await CaptureSystemAsync();
            await RefreshPowerModeAsync();
            ShowToast("Oyun modu etkin", $"Tam Performans • {optimization.Closed} arka plan uygulaması kapatıldı • ölçülen RAM farkı ~{forcedFreedMb:N0} MB", ToastKind.Success);
            SetStatus("Oyun Modu — Tam Performans etkin");
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void OneClickGameBoost_Click(object sender, RoutedEventArgs e) => await OneClickGameBoostAsync();
    private async void CleanRamButton_Click(object sender, RoutedEventArgs e) => await CleanRamAsync();
    private async void ForceCleanRamButton_Click(object sender, RoutedEventArgs e) => await CleanRamAsync(force: true);

    #endregion

    #region Network & Hotkeys

    private async void ApplyNetworkLatency_Click(object sender, RoutedEventArgs e)
    {
        var answer = ShowThemedDialog(
            "Bu ayar TCP bağlantılarını etkiler; CS2 ve çoğu oyunun UDP trafiğinde ping düşüşü sağlamaz. Önceki değerler Geri Al bölümüne kaydedilecek. Uygulansın mı?",
            "TCP Yanıt Ayarı", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        bool ok = await _netOpt.ApplyLatencyOptimizationAsync();
        if (ok)
            ShowToast("TCP ayarı uygulandı", "Önceki değerler geri alma kaydına eklendi. Bu ayar oyun ping'ini düşürme garantisi vermez.", ToastKind.Success);
        else
            ShowError("Ağ ayarları uygulanamadı veya doğrulanamadı.");
    }

    private async Task RefreshCs2PingLimitAsync()
    {
        try
        {
            var current = await _netOpt.GetCs2MaxMatchmakingPingAsync();
            if (current is null)
            {
                Cs2PingLimitStatusText.Text = "CS2 ayar dosyası bulunamadı; oyunu bir kez açtıktan sonra yenile.";
                return;
            }
            Cs2PingLimitStatusText.Text = $"CS2 mevcut eşleştirme sınırı: {current} ms. Değişiklik oyunu kapatıp açınca etkinleşir.";
            foreach (var item in Cs2MaxPingCombo.Items.OfType<ComboBoxItem>())
            {
                if (int.TryParse(item.Tag?.ToString(), out var value) && value == current)
                {
                    Cs2MaxPingCombo.SelectedItem = item;
                    break;
                }
            }
        }
        catch
        {
            Cs2PingLimitStatusText.Text = "CS2 eşleştirme ayarı okunamadı.";
        }
    }

    private async void ApplyCs2PingLimit_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(Cs2MaxPingCombo.SelectedValue?.ToString(), out var maxPing))
        {
            ShowInfo("Önce CS2 için bir ping sınırı seç.");
            return;
        }
        if (await _netOpt.GetCs2MaxMatchmakingPingAsync() == maxPing)
        {
            Cs2PingLimitStatusText.Text = $"CS2 zaten {maxPing} ms sınırını kullanıyor.";
            return;
        }
        var applied = await _netOpt.SetCs2MaxMatchmakingPingAsync(maxPing);
        if (!applied)
        {
            ShowError("CS2 ping sınırı uygulanamadı. Oyun kapalı olmalı ve CS2 ayar dosyası bulunmalı.");
            return;
        }
        Cs2PingLimitStatusText.Text = $"CS2 eşleştirme sınırı {maxPing} ms olarak ayarlandı; önceki değer Geri Al bölümüne kaydedildi.";
        ShowToast("CS2 sunucu sınırı ayarlandı", $"Eşleştirme {maxPing} ms üzerindeki sunucuları aramayacak. Ayar oyunu yeniden açınca etkinleşir.", ToastKind.Success);
    }

    private async void ScanCs2SdrPing_Click(object sender, RoutedEventArgs e)
    {
        Cs2SdrScanButton.IsEnabled = false;
        Cs2SdrScanButton.Content = "CS2 ölçülüyor…";
        Cs2PingLimitStatusText.Text = "CS2, Steam SDR noktalarını ölçmek için başlatılıyor…";
        try
        {
            var result = await _netOpt.MeasureCs2SdrAndQueueLimitAsync();
            Cs2PingLimitStatusText.Text = result.Message;
            if (result.RecommendedMaxPingMs is int limit)
            {
                SelectCs2PingLimit(limit);
                ApplyRecommendedCs2PingToProfiles(limit);
                ShowToast("CS2 ping ölçümü tamamlandı", result.Message, ToastKind.Success);
            }
            else
            {
                ShowToast("CS2 ping ölçümü", result.Message, result.Success ? ToastKind.Success : ToastKind.Info);
            }
        }
        catch (Exception ex)
        {
            Cs2PingLimitStatusText.Text = "CS2 ping ölçümü tamamlanamadı: " + ex.Message;
            ShowError(ex.Message);
        }
        finally
        {
            Cs2SdrScanButton.Content = "Ölç ve otomatik sınırla";
            Cs2SdrScanButton.IsEnabled = true;
        }
    }

    private async void MeasureNetworkPath_Click(object sender, RoutedEventArgs e)
    {
        NetworkPathScanButton.IsEnabled = false;
        NetworkPathScanButton.Content = "Ölçülüyor…";
        NetworkPathStatusText.Text = "Modeme ve genel internet hedefine altı kısa ICMP ölçümü gönderiliyor…";
        try
        {
            var measurement = await _netOpt.MeasureBasicNetworkPathAsync();
            static string FormatEndpoint(NetworkOptimizationService.IcmpEndpointMeasurement endpoint)
            {
                var rtt = endpoint.AverageMs is double average ? $"{average:N0} ms" : "yanıt yok";
                var jitter = endpoint.JitterMs is double spread ? $" • oynama {spread:N0} ms" : "";
                return $"{endpoint.Label}: {rtt}{jitter} • kayıp %{endpoint.PacketLossPercent:N0}";
            }

            var gatewayText = measurement.Gateway is null
                ? "Modem: ağ geçidi bulunamadı"
                : FormatEndpoint(measurement.Gateway);
            NetworkPathStatusText.Text = $"{gatewayText}  |  {FormatEndpoint(measurement.Internet)}";
            ShowToast("Ağ yolu ölçüldü", NetworkPathStatusText.Text, ToastKind.Success);
        }
        catch (Exception ex)
        {
            NetworkPathStatusText.Text = "Ağ ölçümü tamamlanamadı: " + ex.Message;
            ShowError(ex.Message);
        }
        finally
        {
            NetworkPathScanButton.Content = "Bağlantıyı ölç";
            NetworkPathScanButton.IsEnabled = true;
        }
    }

    private void SelectCs2PingLimit(int limit)
    {
        var item = Cs2MaxPingCombo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(option => int.TryParse(option.Tag?.ToString(), out var value) && value == limit);
        if (item is null)
        {
            item = new ComboBoxItem { Content = $"{limit} ms • otomatik", Tag = limit.ToString(CultureInfo.InvariantCulture) };
            Cs2MaxPingCombo.Items.Add(item);
        }
        Cs2MaxPingCombo.SelectedItem = item;
    }

    private void ApplyRecommendedCs2PingToProfiles(int maxPing)
    {
        var changed = false;
        foreach (var profile in _profiles.Where(profile =>
                     string.Equals(Path.GetFileName(profile.ExecutablePath), "cs2.exe", StringComparison.OrdinalIgnoreCase)))
        {
            if (profile.Cs2MaxMatchmakingPing == maxPing) continue;
            profile.Cs2MaxMatchmakingPing = maxPing;
            changed = true;
        }
        if (!changed) return;
        _gameProfiles.Save(_profiles);
        ProfilesGrid.Items.Refresh();
    }

    private async void CloudflareDns_Click(object sender, RoutedEventArgs e)
    {
        SetStatus("Cloudflare DNS (1.1.1.1) uygulanıyor…");
        try
        {
            var ok = await _netOpt.SetDnsAsync("1.1.1.1", "1.0.0.1");
            if (!ok) { ShowError("Cloudflare DNS uygulanamadı veya sonuç doğrulanamadı."); return; }
            await _netOpt.FlushDnsCacheAsync();
            await RefreshActiveDnsAsync();
            SetStatus("Cloudflare DNS doğrulandı");
        }
        finally { await RefreshPowerModeAsync(); }
    }

    private async void GoogleDns_Click(object sender, RoutedEventArgs e)
    {
        SetStatus("Google DNS (8.8.8.8) uygulanıyor…");
        try
        {
            var ok = await _netOpt.SetDnsAsync("8.8.8.8", "8.8.4.4");
            if (!ok) { ShowError("Google DNS uygulanamadı veya sonuç doğrulanamadı."); return; }
            await _netOpt.FlushDnsCacheAsync();
            await RefreshActiveDnsAsync();
            SetStatus("Google DNS doğrulandı");
        }
        finally { await RefreshPowerModeAsync(); }
    }

    private async void ResetDhcpDns_Click(object sender, RoutedEventArgs e) => await DisableDnsInternalAsync();
    private async void DisableDns_Click(object sender, RoutedEventArgs e) => await DisableDnsInternalAsync();

    private async Task DisableDnsInternalAsync()
    {
        SetStatus("Özel DNS kapatılıyor…");
        try
        {
            bool ok = await _netOpt.ResetDnsToDhcpAsync();
            await _netOpt.FlushDnsCacheAsync();
            await RefreshActiveDnsAsync();
            if (ok)
                ShowToast("DNS varsayılana döndürüldü", "DHCP DNS geri yüklendi ve önbellek temizlendi.", ToastKind.Success);
            else
                ShowError("DNS sıfırlama işlemi tamamlanamadı.");
        }
        finally { await RefreshPowerModeAsync(); }
    }

    private async Task RefreshActiveDnsAsync()
    {
        var active = await _netOpt.GetActiveDnsAsync();
        UpdateDnsButtonStyles(active);
    }

    private void UpdateDnsButtonStyles(string mode)
    {
        if (CloudflareDnsBtn is null || GoogleDnsBtn is null || ResetDhcpDnsBtn is null || ActiveDnsStatusText is null) return;

        var accentBrush = (System.Windows.Media.Brush)FindResource("AccentBrush");
        var secBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 28, 36));
        var borderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(49, 54, 68));

        CloudflareDnsBtn.Background = mode == "Cloudflare" ? accentBrush : secBrush;
        CloudflareDnsBtn.BorderBrush = mode == "Cloudflare" ? (System.Windows.Media.Brush)FindResource("AccentBrightBrush") : borderBrush;

        GoogleDnsBtn.Background = mode == "Google" ? accentBrush : secBrush;
        GoogleDnsBtn.BorderBrush = mode == "Google" ? (System.Windows.Media.Brush)FindResource("AccentBrightBrush") : borderBrush;

        ResetDhcpDnsBtn.Background = (mode == "DHCP" || mode == "Otomatik") ? accentBrush : secBrush;
        ResetDhcpDnsBtn.BorderBrush = (mode == "DHCP" || mode == "Otomatik") ? (System.Windows.Media.Brush)FindResource("AccentBrightBrush") : borderBrush;

        ActiveDnsStatusText.Text = mode switch
        {
            "Cloudflare" => "Aktif DNS: Cloudflare (1.1.1.1 / 1.0.0.1)",
            "Google" => "Aktif DNS: Google (8.8.8.8 / 8.8.4.4)",
            "DHCP" or "Otomatik" => "Aktif DNS: Otomatik (DHCP Varsayılan)",
            _ => $"Aktif DNS: Özel ({mode})"
        };

        if (DashboardDnsStatusText is not null)
        {
            DashboardDnsStatusText.Text = mode switch
            {
                "Cloudflare" => "Cloudflare 1.1.1.1",
                "Google" => "Google 8.8.8.8",
                "DHCP" or "Otomatik" => "Otomatik (DHCP)",
                _ => mode
            };
        }
    }

    private async void FlushDns_Click(object sender, RoutedEventArgs e)
    {
        await _netOpt.FlushDnsCacheAsync();
        SetStatus("DNS önbelleği temizlendi.");
    }

    private void LoadHotkeysIntoUi()
    {
        if (_hotkeys is null || ModifierCombo is null) return;
        _loadingHotkeys = true;
        try
        {
            var cfg = _hotkeys.CurrentConfig;
            foreach (ComboBoxItem item in ModifierCombo.Items)
            {
                if (string.Equals(item.Content?.ToString(), cfg.Modifier, StringComparison.OrdinalIgnoreCase))
                {
                    ModifierCombo.SelectedItem = item;
                    break;
                }
            }
            if (ModifierCombo.SelectedItem is null && ModifierCombo.Items.Count > 0)
                ModifierCombo.SelectedIndex = 0;

            ToggleWindowKeyText.Text = cfg.ToggleWindowKey;
            CleanRamKeyText.Text = cfg.CleanRamKey;
            GameBoostKeyText.Text = cfg.GameBoostKey;
        }
        finally
        {
            _loadingHotkeys = false;
        }
        UpdateHotkeyPreviews();
    }

    private void HotkeyInput_Changed(object sender, EventArgs e)
    {
        if (!IsLoaded || _loadingHotkeys) return;
        UpdateHotkeyPreviews();
    }

    private void UpdateHotkeyPreviews()
    {
        if (ModifierCombo is null || HotkeyPreviewToggle is null || HotkeyPreviewClean is null || HotkeyPreviewBoost is null) return;
        var mod = (ModifierCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Alt";
        var w = string.IsNullOrWhiteSpace(ToggleWindowKeyText?.Text) ? "?" : ToggleWindowKeyText.Text.Trim().ToUpper();
        var r = string.IsNullOrWhiteSpace(CleanRamKeyText?.Text) ? "?" : CleanRamKeyText.Text.Trim().ToUpper();
        var b = string.IsNullOrWhiteSpace(GameBoostKeyText?.Text) ? "?" : GameBoostKeyText.Text.Trim().ToUpper();

        HotkeyPreviewToggle.Text = $"{mod} + {w}";
        HotkeyPreviewClean.Text = $"{mod} + {r}";
        HotkeyPreviewBoost.Text = $"{mod} + {b}";
    }

    private void SaveHotkeys_Click(object sender, RoutedEventArgs e)
    {
        if (_hotkeys == null) return;
        var mod = (ModifierCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Alt";
        var config = new HotKeyConfig
        {
            Modifier = mod,
            ToggleWindowKey = ToggleWindowKeyText.Text.Trim().ToUpper(),
            CleanRamKey = CleanRamKeyText.Text.Trim().ToUpper(),
            GameBoostKey = GameBoostKeyText.Text.Trim().ToUpper()
        };
        var saved = _hotkeys.SaveConfig(config);
        UpdateHotkeyPreviews();
        if (saved)
            ShowToast("Kısayollar güncellendi", "Yeni klavye kısayolları kaydedildi.", ToastKind.Success);
        else
            ShowError("Kısayollar kaydedilemedi. Tuşların farklı ve başka bir uygulama tarafından kullanılmıyor olduğundan emin ol.");
    }

    #endregion

    #region Benchmark

    private async void BenchmarkButton_Click(object sender, RoutedEventArgs e) => await RunBenchmarkAsync(15);
    private async void LongBenchmarkButton_Click(object sender, RoutedEventArgs e) => await RunBenchmarkAsync(60);

    private async Task RunBenchmarkAsync(int seconds)
    {
        var currentMode = await _powerModes.GetCurrentModeAsync();
        if (PowerModeService.RequiresWarning(currentMode))
        {
            var answer = ShowThemedDialog(
                $"{PowerModeService.Label(currentMode)} açık. {seconds} saniyelik CPU testi güç tüketimini ve sıcaklığı hızla yükseltebilir. Soğutmanın yeterli olduğundan emin misin?",
                "Agresif Benchmark Onayı", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
        }

        _benchmarkCancellation = new CancellationTokenSource();
        _benchmarkProgressWindow = new OperationProgressWindow(
            seconds > 20 ? "Uzun Mini Benchmark" : "Mini Benchmark",
            "CPU performansı ölçülüyor…",
            "Test boyunca güç tüketimi ve sıcaklık artabilir. İptal isteği testi durdurur.")
        {
            Owner = this
        };
        _benchmarkProgressWindow.CancelRequested += (_, _) => _benchmarkCancellation?.Cancel();
        _benchmarkProgressWindow.Show();
        BenchmarkButton.IsEnabled = false;
        LongBenchmarkButton.IsEnabled = false;
        CancelBenchmarkButton.IsEnabled = true;
        BenchmarkModeText.Text = seconds > 20 ? "UZUN ÖLÇÜM ÇALIŞIYOR" : "HIZLI ÖLÇÜM ÇALIŞIYOR";
        BenchmarkScoreText.Text = "0%";
        BenchmarkResultText.Text = $"{seconds} saniyelik CPU ölçümü başladı.";
        var displayProgress = new Progress<double>(value =>
        {
            BenchmarkProgress.Value = value;
            BenchmarkScoreText.Text = $"{value:N0}%";
            _benchmarkProgressWindow?.Report(value, "CPU performansı ölçülüyor…");
        });
        try
        {
            var result = await _benchmark.RunAsync(seconds, displayProgress, _benchmarkCancellation.Token);
            if (_lastBenchmarkScore is double prev && BenchmarkLastScoreText is not null)
                BenchmarkLastScoreText.Text = $"{prev:N0} K";
            _lastBenchmarkScore = result.Score;
            BenchmarkModeText.Text = "ÖLÇÜM TAMAMLANDI";
            BenchmarkScoreText.Text = $"{result.Score:N0} K";
            BenchmarkResultText.Text = $"işlem/sn • {result.Workers} iş parçacığı • {result.Seconds} saniye tamamlandı";
            ShowToast("Benchmark tamamlandı", $"{result.Score:N0} K işlem/sn • {result.Seconds} saniye • {result.Workers} iş parçacığı", ToastKind.Success);
        }
        catch (OperationCanceledException)
        {
            BenchmarkModeText.Text = "TEST DURDURULDU";
            BenchmarkScoreText.Text = "—";
            BenchmarkResultText.Text = "Ölçüm durduruldu.";
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally
        {
            _benchmarkProgressWindow?.Finish();
            _benchmarkProgressWindow = null;
            BenchmarkButton.IsEnabled = true;
            LongBenchmarkButton.IsEnabled = true;
            CancelBenchmarkButton.IsEnabled = false;
            _benchmarkCancellation?.Dispose();
            _benchmarkCancellation = null;
        }
    }

    private void CancelBenchmarkButton_Click(object sender, RoutedEventArgs e)
    {
        _benchmarkCancellation?.Cancel();
        _benchmarkProgressWindow?.Report(null, "Benchmark durduruluyor…");
    }

    #endregion

    #region Startup & Game Profiles

    private void RefreshStartup()
    {
        _startupItems.Clear();
        foreach (var item in _startup.GetItems()) _startupItems.Add(item);
        _startupItemsView.Refresh();
        UpdateStartupSummary();
        var firstVisible = _startupItemsView.Cast<StartupItem>().FirstOrDefault();
        if (firstVisible is not null) Dispatcher.BeginInvoke(() => StartupGrid.ScrollIntoView(firstVisible), DispatcherPriority.Loaded);
    }

    private void UpdateStartupSummary()
    {
        if (StartupTotalText is null) return;
        StartupTotalText.Text = _startupItems.Count.ToString("N0");
        StartupEnabledText.Text = _startupItems.Count(item => item.IsEnabled).ToString("N0");
        StartupDisabledText.Text = _startupItems.Count(item => !item.IsEnabled).ToString("N0");
        StartupManageableText.Text = _startupItems.Count(item => item.CanToggle).ToString("N0");
        var visibleCount = _startupItemsView.Cast<StartupItem>().Count();
        StartupVisibleCountText.Text = $"{visibleCount:N0} / {_startupItems.Count:N0} kayıt";
        StartupEmptyStatePanel.Visibility = visibleCount == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool FilterStartup(object item)
    {
        if (item is not StartupItem startup) return false;
        if (StartupManageableFilterCheckBox?.IsChecked == true && !startup.CanToggle) return false;
        var search = StartupSearchBox?.Text.Trim() ?? "";
        return search.Length == 0 || startup.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
               startup.Command.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
               startup.Location.Contains(search, StringComparison.CurrentCultureIgnoreCase);
    }

    private void StartupSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _startupItemsView.Refresh();
        UpdateStartupSummary();
    }

    private void StartupManageableFilter_Changed(object sender, RoutedEventArgs e)
    {
        _startupItemsView.Refresh();
        UpdateStartupSummary();
    }

    private void RefreshStartupButton_Click(object sender, RoutedEventArgs e) => RefreshStartup();

    private void StartupGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StartupSelectionText is null) return;
        if (StartupGrid.SelectedItem is not StartupItem item)
        {
            StartupSelectionText.Text = "Bir girdiyi seçerek durumunu inceleyebilir ve yönetebilirsin.";
            StartupToggleButton.IsEnabled = false;
            StartupToggleButton.Content = "Seçili girdiyi yönet";
            return;
        }

        StartupSelectionText.Text = item.CanToggle
            ? $"{item.Name} seçildi • bu kullanıcı girdisi güvenle değiştirilebilir"
            : $"{item.Name} seçildi • Windows girdisi koruma amacıyla salt okunur";
        StartupToggleButton.IsEnabled = item.CanToggle;
        StartupToggleButton.Content = item.IsEnabled ? "Başlangıçtan kaldır" : "Başlangıçta aç";
    }

    private async void ToggleStartupButton_Click(object sender, RoutedEventArgs e)
    {
        if (StartupGrid.SelectedItem is not StartupItem item) { ShowInfo("Önce bir başlangıç girdisi seç."); return; }
        if (!item.CanToggle) { ShowInfo("Bu sistem başlangıç girdisi salt okunur."); return; }
        try
        {
            if (item.IsEnabled) await _startup.DisableAsync(item);
            else await _startup.EnableAsync(item);
            RefreshStartup();
            SetStatus($"{item.Name} başlangıç ayarı değiştirildi");
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void AddProfile(GameProfile profile)
    {
        profile.PropertyChanged += (_, _) =>
        {
            _gameProfiles.Save(_profiles);
            RefreshTrayProfiles();
            RefreshDashboardGameProfiles();
        };
        _profiles.Add(profile);
        RefreshDashboardGameProfiles();
    }

    private void RefreshDashboardGameProfiles()
    {
        if (DashboardProfilesList is null || DashboardProfilesScroll is null || DashboardProfilesRow is null) return;
        _dashboardProfiles.Clear();
        foreach (var profile in _profiles
                     .OrderBy(profile => profile.ProfileType)
                     .ThenBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase))
            _dashboardProfiles.Add(profile);

        var hasProfiles = _dashboardProfiles.Count > 0;
        DashboardProfilesRow.Visibility = hasProfiles ? Visibility.Visible : Visibility.Collapsed;
        DashboardProfilesScroll.Visibility = hasProfiles ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void DashboardProfile_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not GameProfile profile) return;
        await LaunchProfileAsync(profile, minimizeToTray: false);
    }

    private async void DashboardApplyWorkloadPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element ||
            !Enum.TryParse<WorkloadProfileType>(element.Tag?.ToString(), true, out var type)) return;

        if (type == WorkloadProfileType.Custom)
        {
            var customProfile = _profiles
                .Where(profile => profile.ProfileType == WorkloadProfileType.Custom && profile.Enabled && File.Exists(profile.ExecutablePath))
                .OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase)
                .FirstOrDefault();
            if (customProfile is null)
            {
                NavigateToTab(4);
                var savedCustomProfile = _profiles
                    .Where(profile => profile.ProfileType == WorkloadProfileType.Custom)
                    .OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase)
                    .FirstOrDefault();
                if (savedCustomProfile is null)
                    PrepareNewProfile(WorkloadProfileType.Custom, "Özel Profil");
                else
                {
                    ProfilesGrid.SelectedItem = savedCustomProfile;
                    ProfilesGrid.ScrollIntoView(savedCustomProfile);
                }

                SetStatus(savedCustomProfile is null
                    ? "Özel profil oluşturmak için tetikleyici uygulamayı seç"
                    : "Özel profil ayarları açıldı; uygulama yolunu kontrol edip profili etkinleştir");
                _ = Dispatcher.BeginInvoke(new Action(() => ProfilePathBox.Focus()), DispatcherPriority.Input);
                return;
            }

            if (_gameProfiles.HasActivePreset) await _gameProfiles.StopPresetsAsync();
            await LaunchProfileAsync(customProfile, minimizeToTray: false);
            return;
        }

        if (type != WorkloadProfileType.Game) return;

        const string csProcesses = "cs2,csgo";
        const string protectedProcesses = "obs64,obs32,obs-browser-page,Discord,DiscordPTB,voicemeeter,voicemeeterpro,vmix,audiodg,steam,steamwebhelper,vgc,vgtray,faceitclient,EasyAntiCheat";
        var preset = new GameProfile
        {
            Name = "CS Modu",
            ProfileType = WorkloadProfileType.Game,
            UsePriorityPolicy = true,
            PriorityProcesses = csProcesses,
            ProtectedProcesses = protectedProcesses,
            BackgroundProcesses = "OneDrive,Widgets,WidgetService,PhoneExperienceHost",
            Mode = PowerMode.StablePerformance,
            RestoreClosedApps = false
        };

        try
        {
            SetStatus($"{preset.Name} hazırlanıyor…");
            var message = await _gameProfiles.ApplyPresetAsync(preset);
            ProfileStatusText.Text = message;
            RefreshDashboardPresetStatus();
            ShowToast("Akıllı Denge etkin", message, ToastKind.Success);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void DashboardStopWorkloadPreset_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var message = await _gameProfiles.StopPresetsAsync();
            RefreshDashboardPresetStatus();
            ProfileStatusText.Text = message;
            ShowToast("Akıllı Denge durduruldu", message, ToastKind.Info);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void RefreshDashboardPresetStatus()
    {
        if (DashboardPresetStatusText is null || DashboardPresetStopButton is null || DashboardPresetStatusDot is null) return;
        var isActive = _gameProfiles.HasActivePreset;
        DashboardPresetStatusText.Text = isActive ? $"Aktif • {_gameProfiles.ActivePresetName}" : "Hazır mod seç";
        DashboardPresetStatusText.Foreground = isActive
            ? System.Windows.Media.Brushes.LightGreen
            : (System.Windows.Media.Brush)FindResource("MutedBrush");
        DashboardPresetStatusDot.Fill = isActive
            ? System.Windows.Media.Brushes.LightGreen
            : (System.Windows.Media.Brush)FindResource("CyanBrush");
        DashboardPresetStopButton.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ScanGamesAsync(bool userInitiated)
    {
        if (_gameScanBusy) return;
        _gameScanBusy = true;
        ScanGamesButton.IsEnabled = false;
        GameScanStatusText.Text = "Oyunlar taranıyor…";
        try
        {
            var games = await _gameDiscovery.ScanAsync();
            _discoveredGames.Clear();
            foreach (var game in games) _discoveredGames.Add(game);
            GameScanStatusText.Text = games.Count == 0 ? "Oyun bulunamadı." : $"{games.Count} oyun bulundu.";
        }
        catch { }
        finally
        {
            ScanGamesButton.IsEnabled = true;
            _gameScanBusy = false;
        }
    }

    private async void ScanGamesButton_Click(object sender, RoutedEventArgs e) => await ScanGamesAsync(true);
    private void SelectAllGamesButton_Click(object sender, RoutedEventArgs e) { foreach (var game in _discoveredGames) game.IsSelected = true; }

    private void AddSelectedGamesButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = _discoveredGames.Where(game => game.IsSelected).ToList();
        if (selected.Count == 0) return;
        foreach (var game in selected)
        {
            if (_profiles.Any(p => p.ExecutablePath.Equals(game.ExecutablePath, StringComparison.OrdinalIgnoreCase))) continue;
            AddProfile(new GameProfile
            {
                Name = game.Name,
                ExecutablePath = game.ExecutablePath,
                IconPath = game.IconPath,
                ProfileType = WorkloadProfileType.Game,
                UsePriorityPolicy = true,
                PriorityProcesses = Path.GetFileNameWithoutExtension(game.ExecutablePath),
                ProtectedProcesses = "obs64,Discord,RTSS,MSIAfterburner",
                Mode = PowerMode.StablePerformance,
                RiskAcknowledged = true,
                DnsMode = GameDnsMode.Unchanged,
                BackgroundProcesses = "",
                RestoreClosedApps = false
            });
        }
        _gameProfiles.Save(_profiles);
        ProfilesGrid.Items.Refresh();
        RefreshTrayProfiles();
    }

    private void NewProfileButton_Click(object sender, RoutedEventArgs e) => PrepareNewProfile(WorkloadProfileType.Game, "Yeni Profil");

    private void PrepareNewProfile(WorkloadProfileType type, string name)
    {
        ProfilesGrid.SelectedItem = null;
        ProfileNameBox.Text = name;
        ProfilePathBox.Text = "";
        ProfileTypeCombo.SelectedValue = type;
        ProfilePriorityPolicyCheckBox.IsChecked = true;
        ProfilePriorityProcessesBox.Text = "";
        ProfileProtectedProcessesBox.Text = type switch
        {
            WorkloadProfileType.Stream or WorkloadProfileType.Design => "obs64,Discord,Voicemeeter",
            WorkloadProfileType.Work => "ms-teams,msteams,Teams,Zoom,Webex,Discord,Voicemeeter",
            WorkloadProfileType.Custom => "",
            _ => "obs64,Discord,RTSS,MSIAfterburner"
        };
        ProfileBackgroundBox.Text = "";
        ProfileCs2MaxPingCombo.SelectedValue = "0";
        ProfileLimitBackgroundUploadCheckBox.IsChecked = false;
        ProfileBackgroundUploadLimitCombo.SelectedValue = "3";
        ProfileModeCombo.SelectedValue = PowerMode.StablePerformance;
        ProfileDnsCombo.SelectedValue = GameDnsMode.Unchanged;
        ProfileRestoreCheckBox.IsChecked = false;
        SetProfileIcon(null);
        UpdateProfilePolicyUi();
    }

    private void BrowseGameButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Uygulama (*.exe)|*.exe", CheckFileExists = true };
        if (dialog.ShowDialog() == true)
        {
            ProfilePathBox.Text = dialog.FileName;
            if (string.IsNullOrWhiteSpace(ProfileNameBox.Text) || ProfileNameBox.Text == "Yeni Profil")
                ProfileNameBox.Text = Path.GetFileNameWithoutExtension(dialog.FileName);
            SetProfileIcon(_gameDiscovery.GetIconPath(dialog.FileName));
        }
    }

    private void SaveProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(ProfilePathBox.Text)) { ShowInfo("Geçerli bir uygulama .exe dosyası seç."); return; }
        var selectedMode = ProfileModeCombo.SelectedValue is PowerMode mode ? mode : PowerMode.StablePerformance;
        var usePriorityPolicy = ProfilePriorityPolicyCheckBox.IsChecked == true;
        if (!usePriorityPolicy && PowerModeService.RequiresWarning(selectedMode))
        {
            var answer = ShowThemedDialog(
                $"Bu profil tetikleyici uygulama açıldığında otomatik olarak {PowerModeService.Label(selectedMode)} uygulayacak. Güç tüketimi ve sıcaklık artabilir; donanım uyumluluğu kullanıcı sorumluluğundadır. Profil kaydedilsin mi?",
                "Agresif Profil Onayı", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
        }
        var profile = ProfilesGrid.SelectedItem as GameProfile ?? new GameProfile();
        profile.Name = string.IsNullOrWhiteSpace(ProfileNameBox.Text) || ProfileNameBox.Text == "Yeni Profil"
            ? Path.GetFileNameWithoutExtension(ProfilePathBox.Text)
            : ProfileNameBox.Text.Trim();
        profile.ExecutablePath = ProfilePathBox.Text.Trim();
        profile.ProfileType = ProfileTypeCombo.SelectedValue is WorkloadProfileType type ? type : WorkloadProfileType.Game;
        profile.UsePriorityPolicy = usePriorityPolicy;
        profile.PriorityProcesses = string.IsNullOrWhiteSpace(ProfilePriorityProcessesBox.Text)
            ? Path.GetFileNameWithoutExtension(profile.ExecutablePath)
            : ProfilePriorityProcessesBox.Text.Trim();
        profile.ProtectedProcesses = ProfileProtectedProcessesBox.Text.Trim();
        profile.Mode = selectedMode;
        profile.RiskAcknowledged = true;
        profile.DnsMode = ProfileDnsCombo.SelectedValue is GameDnsMode dnsMode ? dnsMode : GameDnsMode.Unchanged;
        profile.IconPath = _gameDiscovery.GetIconPath(profile.ExecutablePath);
        profile.BackgroundProcesses = ProfileBackgroundBox.Text.Trim();
        profile.Cs2MaxMatchmakingPing = int.TryParse(ProfileCs2MaxPingCombo.SelectedValue?.ToString(), out var cs2Ping) ? cs2Ping : 0;
        profile.LimitBackgroundUpload = ProfileLimitBackgroundUploadCheckBox.IsChecked == true;
        profile.BackgroundUploadLimitMbps = int.TryParse(ProfileBackgroundUploadLimitCombo.SelectedValue?.ToString(), out var uploadLimit) ? uploadLimit : 3;
        profile.RestoreClosedApps = ProfileRestoreCheckBox.IsChecked == true;
        if (!_profiles.Contains(profile)) AddProfile(profile);
        _gameProfiles.Save(_profiles);
        ProfilesGrid.Items.Refresh();
        ProfilesGrid.SelectedItem = profile;
        ProfilesGrid.ScrollIntoView(profile);
        SetProfileIcon(profile.IconPath);
        RefreshDashboardGameProfiles();
        RefreshTrayProfiles();
    }

    private void DeleteProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (ProfilesGrid.SelectedItem is not GameProfile profile) return;
        var answer = ShowThemedDialog($"'{profile.Name}' uygulama profili silinsin mi?", "Profili Sil", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        _profiles.Remove(profile);
        _gameProfiles.Save(_profiles);
        RefreshDashboardGameProfiles();
        RefreshTrayProfiles();
        NewProfileButton_Click(sender, e);
    }

    private void ProfilesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProfilesGrid.SelectedItem is not GameProfile profile) return;
        ProfileNameBox.Text = profile.Name;
        ProfileTypeCombo.SelectedValue = profile.ProfileType;
        ProfilePathBox.Text = profile.ExecutablePath;
        ProfilePriorityPolicyCheckBox.IsChecked = profile.UsePriorityPolicy;
        ProfilePriorityProcessesBox.Text = profile.PriorityProcesses;
        ProfileProtectedProcessesBox.Text = profile.ProtectedProcesses;
        ProfileModeCombo.SelectedValue = profile.Mode;
        ProfileDnsCombo.SelectedValue = profile.DnsMode;
        ProfileBackgroundBox.Text = profile.BackgroundProcesses;
        ProfileCs2MaxPingCombo.SelectedValue = profile.Cs2MaxMatchmakingPing.ToString(CultureInfo.InvariantCulture);
        ProfileLimitBackgroundUploadCheckBox.IsChecked = profile.LimitBackgroundUpload;
        ProfileBackgroundUploadLimitCombo.SelectedValue = profile.BackgroundUploadLimitMbps.ToString(CultureInfo.InvariantCulture);
        ProfileRestoreCheckBox.IsChecked = profile.RestoreClosedApps;
        UpdateProfilePolicyUi();
        SetProfileIcon(profile.IconPath);
    }

    private void ProfileTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProfilesGrid?.SelectedItem is not null || ProfileProtectedProcessesBox is null) return;
        var type = ProfileTypeCombo.SelectedValue is WorkloadProfileType selected
            ? selected
            : WorkloadProfileType.Game;
        ProfileProtectedProcessesBox.Text = type switch
        {
            WorkloadProfileType.Stream => "obs64,Discord,Voicemeeter",
            WorkloadProfileType.Design => "obs64,Discord,Voicemeeter",
            WorkloadProfileType.Work => "ms-teams,msteams,Teams,Zoom,Webex,Discord,Voicemeeter",
            WorkloadProfileType.Custom => "",
            _ => "obs64,Discord,RTSS,MSIAfterburner"
        };
    }

    private void ProfilePolicyMode_Changed(object sender, RoutedEventArgs e) => UpdateProfilePolicyUi();

    private void UpdateProfilePolicyUi()
    {
        if (ProfilePriorityPolicyCheckBox is null || PriorityPolicyFieldsPanel is null ||
            LegacyProfileSettingsPanel is null || ProfilePolicyHintText is null ||
            ProfileBackgroundLabelText is null || ProfileBackgroundHintText is null || ProfileBackgroundBox is null ||
            ProfileLimitBackgroundUploadCheckBox is null || ProfileBackgroundUploadLimitCombo is null || ProfileBackgroundUploadHintText is null) return;
        var priorityPolicy = ProfilePriorityPolicyCheckBox.IsChecked == true;
        PriorityPolicyFieldsPanel.Visibility = priorityPolicy ? Visibility.Visible : Visibility.Collapsed;
        LegacyProfileSettingsPanel.Visibility = priorityPolicy ? Visibility.Collapsed : Visibility.Visible;
        ProfilePolicyHintText.Text = priorityPolicy
            ? "Windows CPU işlem önceliği geçici ayarlanır. Koru listesi korunur; Yayın/İş profillerinde korunan uygulama çalışınca ana uygulama Normal'de kalır. GPU ayarları değiştirilmez."
            : "Klasik profil güç/DNS ayarlarını uygular ve listelenen uygulamaları kapatabilir. Eski profillerin davranışı korunur.";
        ProfilePolicyHintText.Foreground = (System.Windows.Media.Brush)FindResource(
            priorityPolicy ? "SuccessBrush" : "WarningBrush");
        ProfileBackgroundLabelText.Text = priorityPolicy
            ? "Arka planda önceliği düşürülecekler"
            : "Profil sırasında kapatılacaklar";
        ProfileBackgroundBox.Tag = priorityPolicy
            ? "İsteğe bağlı: WidgetService, OneDrive"
            : "Eski profil davranışı: Widgets, OneDrive";
        ProfileBackgroundHintText.Text = priorityPolicy
            ? "Yalnızca yazdığın uygulamalar Below Normal olur; sistem süreçleri korunur."
            : "Listelenen işlemler eski profil davranışıyla kapatılır; yeniden açma seçeneği aşağıdadır.";
        ProfileLimitBackgroundUploadCheckBox.Visibility = priorityPolicy ? Visibility.Visible : Visibility.Collapsed;
        ProfileBackgroundUploadLimitCombo.Visibility = priorityPolicy ? Visibility.Visible : Visibility.Collapsed;
        ProfileBackgroundUploadHintText.Visibility = priorityPolicy ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void LaunchProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (ProfilesGrid.SelectedItem is not GameProfile profile) { ShowInfo("Önce başlatılacak uygulama profilini seç."); return; }
        await LaunchProfileAsync(profile, minimizeToTray: true);
    }

    private async Task LaunchProfileAsync(GameProfile profile, bool minimizeToTray)
    {
        if (!profile.UsePriorityPolicy && PowerModeService.RequiresWarning(profile.Mode))
        {
            var answer = ShowThemedDialog(
                $"'{profile.Name}' {PowerModeService.Label(profile.Mode)} kullanacak. Bu mod daha yüksek sıcaklık ve güç tüketimi oluşturabilir. Uygulama şimdi başlatılsın mı?",
                "Agresif Profil", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
        }

        SetStatus($"{profile.Name} hazırlanıyor…");
        try
        {
            var message = await _gameProfiles.LaunchAsync(profile);
            ProfileStatusText.Text = message;
            await RefreshPowerModeAsync();
            await RefreshActiveDnsAsync();
            if (minimizeToTray) MinimizeToTray();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void ProfileTimer_Tick(object? sender, EventArgs e)
    {
        if (_profilePollBusy) return;
        _profilePollBusy = true;
        try
        {
            var pendingPing = await _netOpt.ApplyPendingCs2PingAsync();
            if (pendingPing is not null)
            {
                SelectCs2PingLimit(pendingPing.MaxPingMs);
                ApplyRecommendedCs2PingToProfiles(pendingPing.MaxPingMs);
                Cs2PingLimitStatusText.Text = $"Ölçülen en yakın POP: {pendingPing.BestPop.ToUpperInvariant()} • {pendingPing.BestPingMs} ms. {pendingPing.MaxPingMs} ms sınırı kaydedildi ve sonraki CS2 açılışında kullanılacak.";
                ShowToast("CS2 ping sınırı kaydedildi", Cs2PingLimitStatusText.Text, ToastKind.Success);
            }

            if (!_gameProfiles.IsActive && ProfileMonitoringCheckBox.IsChecked != true) return;
            var message = await _gameProfiles.PollAsync(_profiles);
            if (!string.IsNullOrWhiteSpace(message))
            {
                ProfileStatusText.Text = message;
                SetStatus(message);
                await RefreshPowerModeAsync();
            }
        }
        catch (Exception ex)
        {
            ProfileStatusText.Text = "Uygulama profili uygulanamadı: " + ex.Message;
            SetStatus("Uygulama profili uygulanamadı");
        }
        finally { _profilePollBusy = false; }
    }

    #endregion

    #region Tray Integration

    private void MinimizeToTrayButton_Click(object sender, RoutedEventArgs e) => MinimizeToTray();

    private void MinimizeToTray()
    {
        _trayIcon.Visible = true;
        Hide();
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        _trayIcon.Visible = true;
    }

    private void BuildTrayContextMenu()
    {
        var openItem = new Forms.ToolStripMenuItem("W1SLEY Edition'ı Aç");
        openItem.Click += (_, _) => Dispatcher.BeginInvoke(new Action(RestoreFromTray));

        _trayUpdateItem.Click += (_, _) => Dispatcher.BeginInvoke(new Action(async () =>
        {
            RestoreFromTray();
            NavigateToTab(12);
            if (_latestUpdate is null || !_latestUpdate.IsUpdateAvailable)
                await CheckForUpdatesAsync(userInitiated: true);
        }));

        var powerMenu = new Forms.ToolStripMenuItem("Güç Modu");
        AddTrayModeItem(powerMenu, "Kararlı Performans", PowerMode.StablePerformance);
        AddTrayModeItem(powerMenu, "Tam Performans", PowerMode.FullPerformance);
        AddTrayModeItem(powerMenu, "Agresif Performans", PowerMode.AggressivePerformance);

        var memoryMenu = new Forms.ToolStripMenuItem("RAM Bakımı");
        var safeMemory = new Forms.ToolStripMenuItem("Güvenli Bakım");
        safeMemory.Click += (_, _) => Dispatcher.BeginInvoke(new Action(async () => await CleanRamAsync()));
        var forceMemory = new Forms.ToolStripMenuItem("Zorla Boşalt…");
        forceMemory.Click += (_, _) => Dispatcher.BeginInvoke(new Action(async () => await CleanRamAsync(force: true)));
        memoryMenu.DropDownItems.Add(safeMemory);
        memoryMenu.DropDownItems.Add(forceMemory);

        var exitItem = new Forms.ToolStripMenuItem("Çıkış");
        exitItem.Click += (_, _) => Dispatcher.BeginInvoke(new Action(() => { _isClosing = true; Close(); }));

        _trayMenu.Items.Add(openItem);
        _trayMenu.Items.Add(_trayStatusItem);
        _trayMenu.Items.Add(_trayUpdateItem);
        _trayMenu.Items.Add(new Forms.ToolStripSeparator());
        _trayMenu.Items.Add(powerMenu);
        _trayMenu.Items.Add(memoryMenu);
        _trayMenu.Items.Add(_trayProfilesMenu);
        _trayMenu.Items.Add(new Forms.ToolStripSeparator());
        _trayMenu.Items.Add(exitItem);
        _trayMenu.Opening += (_, _) => RefreshTrayProfiles();
    }

    private void AddTrayModeItem(Forms.ToolStripMenuItem parent, string label, PowerMode mode)
    {
        var item = new Forms.ToolStripMenuItem(label);
        item.Click += (_, _) => Dispatcher.BeginInvoke(new Action(async () => await ApplyTrayModeAsync(mode)));
        parent.DropDownItems.Add(item);
    }

    private async Task ApplyTrayModeAsync(PowerMode mode)
    {
        if (PowerModeService.RequiresWarning(mode))
        {
            var answer = ShowThemedDialog(
                $"{PowerModeService.Label(mode)} güç tüketimini ve sıcaklığı artırabilir; bazı sistemlerde kararsızlık oluşturabilir. Uygulansın mı?",
                "Agresif Performans Onayı", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
        }
        await ApplyModeAsync(mode);
        ShowTrayNotification("Güç modu değişti", PowerModeService.Label(mode), Forms.ToolTipIcon.Info);
    }

    private void RefreshTrayProfiles()
    {
        if (_trayProfilesMenu is null) return;
        _trayProfilesMenu.DropDownItems.Clear();
        var enabledProfiles = _profiles.Where(profile => profile.Enabled && File.Exists(profile.ExecutablePath)).ToList();
        if (enabledProfiles.Count == 0)
        {
            _trayProfilesMenu.DropDownItems.Add(new Forms.ToolStripMenuItem("Başlatılabilir profil yok") { Enabled = false });
            return;
        }
        foreach (var profile in enabledProfiles)
        {
            var item = new Forms.ToolStripMenuItem($"{profile.Name}  •  {profile.ProfileTypeLabel}");
            item.Click += (_, _) => Dispatcher.BeginInvoke(new Action(async () => await LaunchProfileAsync(profile, minimizeToTray: true)));
            _trayProfilesMenu.DropDownItems.Add(item);
        }
    }

    private void UpdateTrayStatus(PowerMode mode)
    {
        _trayStatusItem.Text = _gameProfiles.IsActive
            ? $"Aktif profil: {_gameProfiles.ActiveProfileName}"
            : $"Mod: {PowerModeService.Label(mode)}";
    }

    private void GameProfiles_SessionChanged(object? sender, GameSessionChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            ProfileStatusText.Text = e.Detail;
            RefreshDashboardPresetStatus();
            SetStatus(e.Started ? $"{e.ProfileName} profili etkin" : $"{e.ProfileName} profili tamamlandı");
            _trayStatusItem.Text = e.Started ? $"Aktif profil: {e.ProfileName}" : $"Geri yüklendi: {e.ProfileName}";
            ShowTrayNotification(
                e.Started ? $"{e.ProfileName} profili etkin" : $"{e.ProfileName} profili tamamlandı",
                e.Detail,
                e.Started ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.None);
        }));
    }

    private void ShowTrayNotification(string title, string message, Forms.ToolTipIcon icon, bool recordHistory = true)
    {
        PlayNotificationSound();
        if (recordHistory)
        {
            var kind = icon switch
            {
                Forms.ToolTipIcon.Warning => NotificationKind.Warning,
                Forms.ToolTipIcon.Error => NotificationKind.Error,
                _ => NotificationKind.Info
            };
            AddNotification(title, message, kind);
        }

        _trayIcon.Visible = true;
        _trayIcon.BalloonTipTitle = title.Length > 63 ? title[..63] : title;
        _trayIcon.BalloonTipText = message.Length > 255 ? message[..255] : message;
        _trayIcon.BalloonTipIcon = icon;
        _trayIcon.ShowBalloonTip(5000);
    }

    private void CheckTemperatureWarnings(SystemSnapshot snapshot)
    {
        if (DateTimeOffset.Now - _lastTemperatureWarning < TimeSpan.FromMinutes(10)) return;
        if (snapshot.CpuTemperature is double cpu && cpu >= 95)
        {
            _lastTemperatureWarning = DateTimeOffset.Now;
            PulseCriticalReading(CpuTempText);
            ShowTrayNotification("Kritik CPU sıcaklığı", $"CPU {cpu:N0} °C ölçüldü. Yükü azaltıp soğutmayı kontrol et.", Forms.ToolTipIcon.Warning);
        }
        else if (snapshot.GpuTemperature is int gpu && gpu >= 88)
        {
            _lastTemperatureWarning = DateTimeOffset.Now;
            PulseCriticalReading(GpuTempText);
            ShowTrayNotification("Kritik GPU sıcaklığı", $"GPU {gpu:N0} °C ölçüldü. Yükü azaltıp soğutmayı kontrol et.", Forms.ToolTipIcon.Warning);
        }
    }

    #endregion

    #region Security, Health, Crash, App Cleaner, Logs

    private async void QuickSecurityScanButton_Click(object sender, RoutedEventArgs e) => await RunSecurityScanAsync(false);
    private async void FullSecurityScanButton_Click(object sender, RoutedEventArgs e)
    {
        var answer = ShowThemedDialog("Tam tarama uzun sürebilir ve tarama sırasında CPU/disk kullanımı artabilir. Şimdi başlatılsın mı?", "Tam Güvenlik Taraması", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes) await RunSecurityScanAsync(true);
    }
    private async void CancelSecurityScanButton_Click(object sender, RoutedEventArgs e)
    {
        _securityScanCancellation?.Cancel();
        _securityProgressWindow?.Report(null, "Güvenlik taraması durduruluyor…");
        await _defender.CancelScanAsync();
    }

    private async Task RunSecurityScanAsync(bool fullScan)
    {
        _securityScanCancellation?.Dispose();
        _securityScanCancellation = new CancellationTokenSource();
        QuickSecurityScanButton.IsEnabled = false;
        FullSecurityScanButton.IsEnabled = false;
        CancelSecurityScanButton.IsEnabled = true;
        DefenderProgress.Visibility = Visibility.Visible;
        DefenderResultText.Text = "Tarama çalışıyor…";
        _securityProgressWindow = new OperationProgressWindow(
            fullScan ? "Tam güvenlik taraması" : "Hızlı güvenlik taraması",
            "Windows Defender taraması başlatılıyor…",
            "İşlem sürerken uygulamayı kullanabilirsin. İptal et düğmesi taramayı durdurma isteği gönderir.")
        {
            Owner = this
        };
        _securityProgressWindow.CancelRequested += async (_, _) =>
        {
            _securityScanCancellation?.Cancel();
            try { await _defender.CancelScanAsync(); }
            catch { }
        };
        _securityProgressWindow.Show();
        var scanProgress = new Progress<string>(status => _securityProgressWindow?.Report(null, status));
        try
        {
            _ = await _defender.StartScanAsync(fullScan, _securityScanCancellation.Token, scanProgress);
            DefenderResultText.Text = "Tarama tamamlandı.";
            ShowToast("Güvenlik taraması tamamlandı", "Windows Defender işlemi bitirdi; sonuç kaydı hazır.", ToastKind.Success);
        }
        catch (OperationCanceledException)
        {
            DefenderResultText.Text = "Tarama durduruldu.";
            ShowToast("Güvenlik taraması durduruldu", "İptal isteği Windows Defender'a iletildi.", ToastKind.Warning);
        }
        catch (Exception ex)
        {
            DefenderResultText.Text = "Hata: " + ex.Message;
            ShowToast("Güvenlik taraması başarısız", ex.Message, ToastKind.Error);
        }
        finally
        {
            _securityProgressWindow?.Finish();
            _securityProgressWindow = null;
            QuickSecurityScanButton.IsEnabled = true;
            FullSecurityScanButton.IsEnabled = true;
            CancelSecurityScanButton.IsEnabled = false;
            DefenderProgress.Visibility = Visibility.Collapsed;
            _securityScanCancellation?.Dispose();
            _securityScanCancellation = null;
        }
    }

    private async void HealthButton_Click(object sender, RoutedEventArgs e)
    {
        HealthButton.IsEnabled = false;
        try
        {
            _healthItems.Clear();
            foreach (var item in await _health.ScanAsync()) _healthItems.Add(item);
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { HealthButton.IsEnabled = true; }
    }

    private async void RefreshCrashEventsButton_Click(object sender, RoutedEventArgs e) => await RefreshCrashEventsAsync(false);

    private async Task RefreshCrashEventsAsync(bool notify)
    {
        if (_crashScanBusy) return;
        _crashScanBusy = true;
        if (CrashRefreshButton is not null) CrashRefreshButton.IsEnabled = false;
        try
        {
            var events = await _crashDetector.ScanAsync();
            _crashEvents.Clear();
            foreach (var item in events) _crashEvents.Add(item);
            UpdateCrashSummary();

            if (notify)
            {
                var critical = _crashDetector.GetUnnotifiedCritical(events);
                if (critical is not null)
                {
                    ShowTrayNotification("Çökme Dedektörü", $"{critical.Title} • {critical.TimeLabel} • Mod: {critical.PowerMode}", Forms.ToolTipIcon.Warning);
                    _crashDetector.MarkNotified(critical);
                }
            }
        }
        catch (Exception ex)
        {
            if (CrashStatusText is not null) CrashStatusText.Text = "Olaylar okunamadı: " + ex.Message;
        }
        finally
        {
            if (CrashRefreshButton is not null) CrashRefreshButton.IsEnabled = true;
            _crashScanBusy = false;
        }
    }

    private void UpdateCrashSummary()
    {
        if (CrashTotalText is null) return;
        CrashTotalText.Text = _crashEvents.Count.ToString("N0");
        CrashCriticalText.Text = _crashEvents.Count(item => item.Severity == "Kritik").ToString("N0");
        CrashWheaText.Text = _crashEvents.Count(item => item.Provider.Contains("WHEA", StringComparison.OrdinalIgnoreCase)).ToString("N0");
        var latest = _crashEvents.OrderByDescending(item => item.Timestamp).FirstOrDefault();
        CrashLastText.Text = latest?.TimeLabel ?? "Kayıt yok";
        CrashStatusText.Text = latest is null
            ? "Son 30 günde ilgili çökme veya donanım olayı bulunmadı."
            : $"Son olay: {latest.Title} • {latest.PowerMode}";
    }

    private void OpenEventViewerButton_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("eventvwr.msc") { UseShellExecute = true }); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void ScanAppsButton_Click(object sender, RoutedEventArgs e) => await ScanAppsAsync(true);

    private async Task ScanAppsAsync(bool userInitiated)
    {
        if (_appScanBusy) return;
        _appScanBusy = true;
        ScanAppsButton.IsEnabled = false;
        try
        {
            _apps.Clear();
            foreach (var app in await _appCleaner.ScanAsync())
            {
                app.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(AppxItem.IsSelected)) UpdateAppSummary(); };
                _apps.Add(app);
            }
            _appsView.Refresh();
            UpdateAppSummary();
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { ScanAppsButton.IsEnabled = true; _appScanBusy = false; }
    }

    private bool FilterApp(object item)
    {
        if (item is not AppxItem app) return false;
        var search = AppSearchBox?.Text.Trim() ?? "";
        if (search.Length > 0 && !app.DisplayName.Contains(search, StringComparison.CurrentCultureIgnoreCase) && !app.Name.Contains(search, StringComparison.OrdinalIgnoreCase)) return false;
        if (RemovableOnlyCheckBox?.IsChecked == true && app.IsProtected) return false;
        if (RecommendedOnlyCheckBox?.IsChecked == true && !app.IsRecommended) return false;
        return true;
    }

    private void AppSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _appsView?.Refresh();
        UpdateAppSummary();
    }

    private void AppFilter_Changed(object sender, RoutedEventArgs e)
    {
        _appsView?.Refresh();
        UpdateAppSummary();
    }

    private void UpdateAppSummary()
    {
        if (AppTotalText is null) return;
        AppTotalText.Text = _apps.Count.ToString("N0");
        AppProtectedText.Text = _apps.Count(app => app.IsProtected).ToString("N0");
        AppRemovableText.Text = _apps.Count(app => !app.IsProtected).ToString("N0");
        AppSelectedText.Text = _apps.Count(app => app.IsSelected && !app.IsProtected).ToString("N0");
        if (AppVisibleCountText is not null)
            AppVisibleCountText.Text = $"{_appsView.Cast<object>().Count()} sonuç";
    }

    private void SelectRecommendedAppsButton_Click(object sender, RoutedEventArgs e) { foreach (var app in _apps) app.IsSelected = app.IsRecommended && !app.IsProtected; UpdateAppSummary(); }
    private void SelectAllAppsButton_Click(object sender, RoutedEventArgs e) { foreach (var app in _apps) app.IsSelected = !app.IsProtected; UpdateAppSummary(); }
    private void ClearAppSelectionButton_Click(object sender, RoutedEventArgs e) { foreach (var app in _apps) app.IsSelected = false; UpdateAppSummary(); }

    private async void RemoveAppsButton_Click(object sender, RoutedEventArgs e)
    {
        AppsGrid.CommitEdit();
        var selected = _apps.Where(app => app.IsSelected && !app.IsProtected).ToList();
        if (selected.Count == 0) { ShowInfo("Kaldırılabilir en az bir uygulama seç."); return; }
        var answer = ShowThemedDialog(
            $"{selected.Count} Windows uygulaması mevcut kullanıcı hesabından kaldırılacak. Bu işlem W1SLEY tarafından otomatik geri alınamaz; gerekirse Microsoft Store üzerinden yeniden kurman gerekir. Devam edilsin mi?",
            "Uygulamaları Kaldır", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        RemoveAppsButton.IsEnabled = false;
        try
        {
            var result = await _appCleaner.RemoveAsync(selected);
            await ScanAppsAsync(false);
            var errorText = result.Errors.Count == 0 ? "" : $"\n\nBaşarısız: {result.Errors.Count}\n{string.Join("\n", result.Errors.Take(5))}";
            if (result.Errors.Count == 0)
                ShowToast("Uygulama temizliği tamamlandı", $"Kaldırılan uygulama: {result.Removed}", ToastKind.Success);
            else
                ShowThemedDialog($"Kaldırılan uygulama: {result.Removed}{errorText}", "Uygulama Temizleyici", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { RemoveAppsButton.IsEnabled = true; }
    }

    private void RefreshLogs()
    {
        _logs.Clear();
        foreach (var item in _logger.ReadRecent()) _logs.Add(item);
        UpdateLogSummary();
    }

    private void UpdateLogSummary()
    {
        if (LogTotalText is null) return;
        LogTotalText.Text = _logs.Count.ToString("N0");
        LogSuccessText.Text = _logs.Count(item => item.Success).ToString("N0");
        LogUndoableText.Text = _logs.Count(item => item.CanUndo).ToString("N0");
        LogFreedMemoryText.Text = $"{_logs.Sum(item => item.MemoryFreed ?? 0):N0} MB";
    }

    private void RefreshLogsButton_Click(object sender, RoutedEventArgs e) => RefreshLogs();

    private void LogsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LogSelectionText is null) return;
        LogSelectionText.Text = LogsGrid.SelectedItem is not ActionLogEntry entry ? "Bir işlem seç." : $"{entry.Action} seçildi";
    }

    private async void UndoButton_Click(object sender, RoutedEventArgs e)
    {
        if (LogsGrid.SelectedItem is not ActionLogEntry entry) { ShowInfo("Önce bir log kaydı seç."); return; }
        if (!entry.CanUndo) { ShowInfo("Bu işlem otomatik geri alınamıyor."); return; }
        var answer = ShowThemedDialog($"'{entry.Action}' işlemi önceki ayarına geri döndürülsün mü?", "Geri Alma Onayı", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        try
        {
            await _undo.UndoAsync(entry);
            RefreshLogs();
            RefreshStartup();
            await RefreshPowerModeAsync();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OpenLogsButton_Click(object sender, RoutedEventArgs e)
    {
        AppPaths.EnsureCreated();
        Process.Start(new ProcessStartInfo(AppPaths.LogsDirectory) { UseShellExecute = true });
    }

    private void SetProfileIcon(string? iconPath)
    {
        if (ProfileIconImage is null) return;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = !string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath)
                ? new Uri(Path.GetFullPath(iconPath), UriKind.Absolute)
                : new Uri("pack://application:,,,/Assets/w1sley-logo-256.png", UriKind.Absolute);
            image.EndInit();
            image.Freeze();
            ProfileIconImage.Source = image;
        }
        catch
        {
            ProfileIconImage.Source = new BitmapImage(new Uri("pack://application:,,,/Assets/w1sley-logo-256.png", UriKind.Absolute));
        }
    }

    private async Task RecoverStaleNetworkBackupsAsync()
    {
        if (File.Exists(AppPaths.DpiDnsBackupPath))
        {
            if (await RestoreDnsBackupAsync(AppPaths.DpiDnsBackupPath))
                _logger.Log("DNS kurtarma", "Önceki oturumdan kalan DNS yedeği geri yüklendi.", true, null);
        }
        if (File.Exists(AppPaths.WireSockDnsBackupPath))
        {
            if (await RestoreDnsBackupAsync(AppPaths.WireSockDnsBackupPath))
                _logger.Log("DNS kurtarma", "Önceki oturumdan kalan DNS yedeği geri yüklendi.", true, null);
        }
        await _netOpt.RemoveStaleBackgroundUploadLimitsAsync();
    }

    private async Task<bool> RestoreDnsBackupAsync(string backupPath)
    {
        if (!File.Exists(backupPath)) return true;
        try
        {
            var snapshot = await File.ReadAllTextAsync(backupPath);
            var restored = await _netOpt.RestoreDnsStateAsync(snapshot);
            if (restored) File.Delete(backupPath);
            return restored;
        }
        catch (Exception ex)
        {
            _logger.Log("DNS geri yükleme", ex.Message, false, null);
            return false;
        }
    }

    #endregion

    #region Windows Optimize

    private async Task RefreshWinTweaksAsync(bool showMessage)
    {
        try
        {
            SetStatus("Windows ayarları ve servisleri taranıyor…");
            await _winOpt.RefreshStatusesAsync(_winTweaks);
            var mem = SystemMonitorService.ReadMemory();
            var freeGb = mem.AvailableMb / 1024.0;
            var totalGb = Math.Max(1.0, mem.TotalMb / 1024.0);
            if (WinOptFreeRamText != null)
                WinOptFreeRamText.Text = $"{freeGb:N1} GB ({Math.Round(freeGb / totalGb * 100)}%)";
            var applied = _winTweaks.Count(t => t.IsApplied);
            if (WinOptAppliedCountText != null)
                WinOptAppliedCountText.Text = $"{applied} / {_winTweaks.Count} Aktif";
            if (DashboardWinOptText != null)
                DashboardWinOptText.Text = $"{applied} / {_winTweaks.Count} aktif";
            if (WinOptStatusText != null)
                WinOptStatusText.Text = applied == _winTweaks.Count
                    ? "Tüm optimizasyonlar devrede. Sistem maksimum hafiflikte çalışıyor."
                    : $"{_winTweaks.Count - applied} adet optimize edilebilir arka plan yükü bulundu.";
            UpdateWinOptVisibleCount();
            SetStatus("Windows ayarları güncellendi.");
            if (showMessage) ShowInfo("Windows servisleri ve arka plan ayarları güncellendi.");
        }
        catch (Exception ex)
        {
            if (showMessage) ShowError(ex.Message);
        }
    }

    private bool FilterWinTweak(object item)
    {
        if (item is not WindowsOptimizeTweakItem tweak) return false;
        if (_winOptCategoryFilter != "All" &&
            !tweak.Category.Contains(_winOptCategoryFilter, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var search = WinOptSearchBox?.Text.Trim() ?? "";
        if (search.Length > 0 &&
            !tweak.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase) &&
            !tweak.Description.Contains(search, StringComparison.CurrentCultureIgnoreCase) &&
            !tweak.Category.Contains(search, StringComparison.CurrentCultureIgnoreCase))
        {
            return false;
        }
        return true;
    }

    private void WinOptFilter_Changed(object sender, TextChangedEventArgs e)
    {
        _winTweaksView?.Refresh();
        UpdateWinOptVisibleCount();
    }

    private void WinOptCategory_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton chip) return;
        _winOptCategoryFilter = chip.Tag?.ToString() ?? "All";
        _winTweaksView?.Refresh();
        UpdateWinOptVisibleCount();
    }

    private void UpdateWinOptVisibleCount()
    {
        if (WinOptVisibleCountText is not null && _winTweaksView is not null)
            WinOptVisibleCountText.Text = $"{_winTweaksView.Cast<object>().Count()} ayar";
    }

    private void SelectAllWinTweaks_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _winTweaksView.Cast<WindowsOptimizeTweakItem>()) item.IsSelected = true;
    }

    private void ClearWinTweaks_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _winTweaksView.Cast<WindowsOptimizeTweakItem>()) item.IsSelected = false;
    }

    private async void RefreshWinTweaks_Click(object sender, RoutedEventArgs e) => await RefreshWinTweaksAsync(true);

    private async void ApplyWinTweaks_Click(object sender, RoutedEventArgs e)
    {
        var selectedCount = _winTweaks.Count(t => t.IsSelected);
        if (selectedCount == 0)
        {
            ShowInfo("Lütfen uygulanacak en az bir ayar seçin.");
            return;
        }

        SetStatus("Windows optimize ediliyor ve boşta RAM temizleniyor…");
        try
        {
            var (applied, freedMb) = await _winOpt.ApplyOptimizationsAsync(_winTweaks);
            await RefreshWinTweaksAsync(false);
            RefreshProcesses();
            await CaptureSystemAsync();
            SetStatus($"Optimizasyon tamamlandı! Boşaltılan RAM: {freedMb} MB");
            ShowInfo($"Windows Optimizasyonu Başarılı!\n\n• Uygulanan ayar: {applied} adet\n• Açılan Boşta RAM: {freedMb:N0} MB\n\nArka plandaki gizli yükler sonlandırıldı ve bellek rahatlatıldı.");
        }
        catch (Exception ex)
        {
            ShowError($"Optimizasyon sırasında hata: {ex.Message}");
        }
    }

    private async void RevertWinTweaks_Click(object sender, RoutedEventArgs e)
    {
        var confirm = ShowThemedDialog(
            "Seçili Windows optimizasyonları orijinal varsayılan Windows ayarlarına geri döndürülecek. Devam edilsin mi?",
            "W1SLEY Edition",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        SetStatus("Windows ayarları varsayılana geri yükleniyor…");
        try
        {
            var count = await _winOpt.RevertAllAsync(_winTweaks);
            await RefreshWinTweaksAsync(false);
            SetStatus($"{count} ayar orijinal haline döndürüldü.");
            ShowInfo($"{count} adet Windows ayarı ve servisi orijinal varsayılan ayarlara başarıyla döndürüldü.");
        }
        catch (Exception ex)
        {
            ShowError($"Geri yükleme hatası: {ex.Message}");
        }
    }

    private void AutoRamGuardianCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        WindowsOptimizationService.AutoRamGuardianEnabled = AutoRamGuardianCheck?.IsChecked == true;
        if (DashboardRamGuardianText is not null)
        {
            DashboardRamGuardianText.Text = WindowsOptimizationService.AutoRamGuardianEnabled ? "Aktif (%80)" : "Kapalı";
            DashboardRamGuardianText.Foreground = WindowsOptimizationService.AutoRamGuardianEnabled
                ? (System.Windows.Media.Brush)FindResource("SuccessBrush")
                : (System.Windows.Media.Brush)FindResource("MutedBrush");
        }
        _logger.Log("Akıllı RAM Bekçisi", WindowsOptimizationService.AutoRamGuardianEnabled ? "Otomatik RAM koruması açıldı (Eşik: %80 RAM)." : "Otomatik RAM koruması kapatıldı.", true, null);
    }

    private void RestartExplorer_Click(object sender, RoutedEventArgs e)
    {
        WindowsOptimizationService.RestartExplorer();
        SetStatus("Windows Gezgini yeniden başlatıldı.");
    }

    #endregion

    #region In-App Auto-Updater

    private void InitializeUpdateUi()
    {
        var settings = _updateService.LoadSettings();
        _notificationSoundEnabled = settings.NotificationSoundEnabled;
        _loadingUpdateSettings = true;
        try
        {
            AutoCheckUpdatesToggle.IsChecked = settings.AutoCheckOnStartup;
            TrayUpdateNotifyToggle.IsChecked = settings.ShowTrayNotification;
            NotificationSoundToggle.IsChecked = settings.NotificationSoundEnabled;
        }
        finally
        {
            _loadingUpdateSettings = false;
        }

        var kind = _updateService.DetectInstallKind();
        UpdateInstallModeText.Text = kind == UpdateInstallKind.Installer
            ? "Kurulum Paketi (Setup)"
            : "Taşınabilir Paket (ZIP)";
        UpdateLastCheckText.Text = settings.LastCheckedAt is DateTimeOffset last
            ? last.ToLocalTime().ToString("dd.MM.yyyy HH:mm")
            : "Henüz yapılmadı";
    }

    private async Task CheckUpdatesOnStartupAsync()
    {
        var settings = _updateService.LoadSettings();
        if (!settings.AutoCheckOnStartup)
        {
            UpdateStatusTitleText.Text = "Otomatik güncelleme kontrolü kapalı";
            UpdateStatusSubtitleText.Text = "İstediğin zaman 'Güncellemeleri Denetle' düğmesiyle kontrol edebilirsin.";
            return;
        }

        await Task.Delay(2200);
        if (_isClosing) return;
        await CheckForUpdatesAsync(userInitiated: false);
    }

    private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
        => await CheckForUpdatesAsync(userInitiated: true);

    private async Task CheckForUpdatesAsync(bool userInitiated)
    {
        if (_updateCheckBusy || _updateDownloadBusy) return;
        _updateCheckBusy = true;

        if (CheckUpdatesButton is not null) CheckUpdatesButton.IsEnabled = false;
        if (HeaderUpdateText is not null) HeaderUpdateText.Text = "Denetleniyor…";
        if (userInitiated)
        {
            _hasPendingUpdateFailure = false;
            UpdateStatusTitleText.Text = "Güncellemeler kontrol ediliyor…";
            UpdateStatusSubtitleText.Text = "GitHub Releases üzerinden en son sürüm kontrol ediliyor.";
            SetStatus("Güncellemeler denetleniyor…");
        }

        try
        {
            var result = await _updateService.CheckForUpdatesAsync();
            _latestUpdate = result;
            ApplyUpdateCheckResultToUi(result, userInitiated);

            if (userInitiated && !result.IsUpdateAvailable)
                SetStatus($"W1SLEY Edition güncel (v{result.CurrentVersionText})");
        }
        catch (Exception ex)
        {
            if (HeaderUpdateDot is not null) HeaderUpdateDot.Fill = (System.Windows.Media.Brush)FindResource("MutedBrush");
            if (HeaderUpdateText is not null) HeaderUpdateText.Text = $"v{AppUpdateService.CurrentVersionText}";

            if (userInitiated)
            {
                UpdateStatusTitleText.Text = "Güncelleme sunucusuna erişilemedi";
                UpdateStatusSubtitleText.Text = $"Kontrol başarısız: {ex.Message}";
                SetStatus("Güncelleme kontrolü başarısız oldu");
                ShowError($"Güncellemeler denetlenemedi:\n{ex.Message}");
            }
            else
            {
                UpdateStatusTitleText.Text = $"Mevcut sürüm: v{AppUpdateService.CurrentVersionText}";
                UpdateStatusSubtitleText.Text = "Başlangıç kontrolü ağ bağlantısı nedeniyle tamamlanamadı. Elle yeniden deneyebilirsin.";
            }
        }
        finally
        {
            if (CheckUpdatesButton is not null) CheckUpdatesButton.IsEnabled = true;
            _updateCheckBusy = false;
        }
    }

    private void ApplyUpdateCheckResultToUi(UpdateCheckResult result, bool userInitiated)
    {
        UpdateCurrentVersionText.Text = $"v{result.CurrentVersionText}";
        UpdateLatestVersionText.Text = $"v{result.LatestVersionText}";
        UpdateInstallModeText.Text = result.InstallKindLabel;
        UpdateLastCheckText.Text = result.CheckedAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
        UpdateReleaseHeaderText.Text = $"{result.ReleaseName} Sürüm Notları";
        UpdateReleaseNotesText.Text = result.ReleaseNotes;
        UpdateAssetMetaText.Text = $"{result.AssetFileName} • {result.AssetSizeLabel}" +
                                   (string.IsNullOrWhiteSpace(result.ExpectedSha256) ? "" : " • SHA-256 doğrulamalı");

        if (result.IsUpdateAvailable)
        {
            if (userInitiated || !_hasPendingUpdateFailure)
            {
                UpdateStatusTitleText.Text = $"Yeni sürüm mevcut: v{result.LatestVersionText}";
                UpdateStatusSubtitleText.Text = $"Şu anda v{result.CurrentVersionText} kullanıyorsun. Uygulama içinden v{result.LatestVersionText} sürümüne güvenle geçebilirsin.";
            }
            ApplyUpdateButton.IsEnabled = true;
            SkipVersionButton.IsEnabled = true;

            HeaderUpdateDot.Fill = (System.Windows.Media.Brush)FindResource("AccentBrightBrush");
            HeaderUpdateText.Text = $"v{result.LatestVersionText} Hazır!";
            HeaderUpdatePill.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(45, 19, 29));
            HeaderUpdatePill.BorderBrush = (System.Windows.Media.Brush)FindResource("AccentBrightBrush");

            SidebarUpdateBadge.Visibility = Visibility.Visible;
            _trayUpdateItem.Text = $"Güncelleme Mevcut: v{result.LatestVersionText}";

            UpdateBannerTitleText.Text = $"W1SLEY Edition v{result.LatestVersionText} Hazır!";
            UpdateBannerKindText.Text = result.InstallKind == UpdateInstallKind.Installer ? "KURULUM GÜNCELLEMESİ" : "TAŞINABİLİR GÜNCELLEME";
            UpdateBannerSubtitleText.Text = $"Mevcut sürüm: v{result.CurrentVersionText}  •  Paket: {result.AssetFileName} ({result.AssetSizeLabel})";

            if (userInitiated || (!result.IsSkipped && !_updateBannerDismissed))
                UpdateBanner.Visibility = Visibility.Visible;

            SetStatus($"Yeni güncelleme hazır: v{result.LatestVersionText}");

            var settings = _updateService.LoadSettings();
            if (settings.ShowTrayNotification &&
                !result.IsSkipped &&
                !string.Equals(_trayNotifiedVersion, result.LatestVersionText, StringComparison.OrdinalIgnoreCase))
            {
                _trayNotifiedVersion = result.LatestVersionText;
                ShowTrayNotification(
                    $"W1SLEY Edition v{result.LatestVersionText} Hazır",
                    "Uygulama içindeki Güncelleme Merkezi'nden tek tıkla güncelleyebilirsin.",
                    Forms.ToolTipIcon.Info);
            }
        }
        else
        {
            UpdateStatusTitleText.Text = $"W1SLEY Edition güncel (v{result.CurrentVersionText})";
            UpdateStatusSubtitleText.Text = "En son yayınlanan sürümü kullanıyorsun.";
            ApplyUpdateButton.IsEnabled = false;
            SkipVersionButton.IsEnabled = false;
            UpdateBanner.Visibility = Visibility.Collapsed;
            SidebarUpdateBadge.Visibility = Visibility.Collapsed;

            HeaderUpdateDot.Fill = (System.Windows.Media.Brush)FindResource("SuccessBrush");
            HeaderUpdateText.Text = $"v{result.CurrentVersionText} • Güncel";
            HeaderUpdatePill.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(19, 23, 32));
            HeaderUpdatePill.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(41, 48, 64));
            _trayUpdateItem.Text = "Güncellemeleri Denetle";
        }
    }

    private async void InstallUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_updateDownloadBusy) return;
        if (_latestUpdate is null || !_latestUpdate.IsUpdateAvailable)
        {
            await CheckForUpdatesAsync(userInitiated: true);
            if (_latestUpdate is null || !_latestUpdate.IsUpdateAvailable) return;
        }

        if (!AppUpdateService.IsPackagedExecutable)
        {
            var openPage = ShowThemedDialog(
                "Şu anda uygulama geliştirme/dotnet oturumundan çalıştırıldığı için yerinde otomatik değiştirme yapılamıyor.\n\nGitHub Releases sayfasını tarayıcıda açmak ister misin?",
                "Güncelleme Bilgisi",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);
            if (openPage == MessageBoxResult.Yes) OpenReleasePageButton_Click(sender, e);
            return;
        }

        if (_gameProfiles.IsActive)
        {
            var confirmProfile = ShowThemedDialog(
                $"'{_gameProfiles.ActiveProfileName}' uygulama profili şu anda aktif. Güncelleme için profil ayarları geri yüklenip uygulama yeniden başlatılacak. Devam edilsin mi?",
                "Güncelleme Onayı",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirmProfile != MessageBoxResult.Yes) return;
        }

        _hasPendingUpdateFailure = false;
        _updateDownloadBusy = true;
        _updateDownloadCancellation?.Dispose();
        _updateDownloadCancellation = new CancellationTokenSource();

        SetUpdateDownloadControls(isDownloading: true);
        UpdateDownloadCard.Visibility = Visibility.Visible;
        UpdateBannerProgressPanel.Visibility = Visibility.Visible;
        UpdateBanner.Visibility = Visibility.Visible;

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            UpdateDownloadProgressBar.Value = p.Percentage;
            UpdateBannerProgressBar.Value = p.Percentage;

            var receivedMb = p.BytesReceived / 1024d / 1024d;
            var totalText = p.TotalBytes is long total && total > 0 ? $" / {total / 1024d / 1024d:N1} MB" : "";
            var speedText = p.BytesPerSecond > 1024 ? $" • {p.BytesPerSecond / 1024d / 1024d:N1} MB/s" : "";
            var stats = $"{p.Percentage:N0}% • {receivedMb:N1}{totalText}{speedText}";

            UpdateDownloadStageText.Text = p.StageText;
            UpdateDownloadStatsText.Text = stats;
            UpdateBannerProgressText.Text = stats;
            SetStatus(p.StageText);
        });

        try
        {
            var packagePath = await _updateService.DownloadAndVerifyAsync(_latestUpdate, progress, _updateDownloadCancellation.Token);

            UpdateDownloadStageText.Text = "Doğrulandı! Uygulama yeniden başlatılıyor…";
            UpdateDownloadStatsText.Text = "100%";
            UpdateSha256Text.Text = string.IsNullOrWhiteSpace(_latestUpdate.ExpectedSha256)
                ? "İndirme tamamlandı. Güncelleme uygulanıyor…"
                : $"SHA-256 doğrulandı ({_latestUpdate.ExpectedSha256[..12]}…). Kurulum başlatılıyor…";

            if (_gameProfiles.IsActive)
            {
                try { await _gameProfiles.StopAsync(); }
                catch { }
            }

            _updateService.LaunchUpdaterScript(packagePath, _latestUpdate);
            _isClosing = true;
            Close();
            System.Windows.Application.Current.Shutdown(0);
        }
        catch (OperationCanceledException)
        {
            UpdateDownloadStageText.Text = "İndirme iptal edildi.";
            UpdateDownloadStatsText.Text = "İptal";
            SetStatus("Güncelleme indirmesi iptal edildi");
        }
        catch (Exception ex)
        {
            UpdateDownloadStageText.Text = "Güncelleme başarısız oldu.";
            UpdateSha256Text.Text = ex.Message;
            ShowError($"Güncelleme indirilemedi veya doğrulanamadı:\n\n{ex.Message}");
        }
        finally
        {
            SetUpdateDownloadControls(isDownloading: false);
            _updateDownloadBusy = false;
            _updateDownloadCancellation?.Dispose();
            _updateDownloadCancellation = null;
        }
    }

    private void SetUpdateDownloadControls(bool isDownloading)
    {
        ApplyUpdateButton.IsEnabled = !isDownloading && (_latestUpdate?.IsUpdateAvailable ?? false);
        CheckUpdatesButton.IsEnabled = !isDownloading;
        CancelUpdateButton.Visibility = isDownloading ? Visibility.Visible : Visibility.Collapsed;

        UpdateBannerInstallBtn.IsEnabled = !isDownloading;
        UpdateBannerCancelBtn.Visibility = isDownloading ? Visibility.Visible : Visibility.Collapsed;
        UpdateBannerDismissBtn.IsEnabled = !isDownloading;
        if (!isDownloading)
            UpdateBannerProgressPanel.Visibility = Visibility.Collapsed;
    }

    private void CancelUpdateDownload_Click(object sender, RoutedEventArgs e)
        => _updateDownloadCancellation?.Cancel();

    private void DismissUpdateBanner_Click(object sender, RoutedEventArgs e)
    {
        _updateBannerDismissed = true;
        UpdateBanner.Visibility = Visibility.Collapsed;
    }

    private void SkipUpdateVersionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_latestUpdate is null || !_latestUpdate.IsUpdateAvailable) return;
        var settings = _updateService.LoadSettings();
        settings.SkippedVersion = _latestUpdate.LatestVersionText;
        _updateService.SaveSettings(settings);
        _updateBannerDismissed = true;
        UpdateBanner.Visibility = Visibility.Collapsed;
        SetStatus($"v{_latestUpdate.LatestVersionText} bildirimi atlandı.");
        ShowInfo($"v{_latestUpdate.LatestVersionText} sürümü için açılış bildirimleri gizlendi. Güncelleme Merkezi'nden istediğin zaman kurabilirsin.");
    }

    private void ResetSkippedVersionButton_Click(object sender, RoutedEventArgs e)
    {
        var settings = _updateService.LoadSettings();
        settings.SkippedVersion = null;
        _updateService.SaveSettings(settings);
        _updateBannerDismissed = false;
        if (_latestUpdate is not null && _latestUpdate.IsUpdateAvailable)
            UpdateBanner.Visibility = Visibility.Visible;
        ShowInfo("Atlanan sürüm tercihi sıfırlandı.");
    }

    private void CleanUpdateCacheButton_Click(object sender, RoutedEventArgs e)
    {
        _updateService.CleanOldUpdateFiles();
        ShowInfo("İndirilen eski güncelleme önbelleği temizlendi.");
    }

    private void UpdateSettingsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingUpdateSettings) return;
        var settings = _updateService.LoadSettings();
        settings.AutoCheckOnStartup = AutoCheckUpdatesToggle?.IsChecked == true;
        settings.ShowTrayNotification = TrayUpdateNotifyToggle?.IsChecked == true;
        settings.NotificationSoundEnabled = NotificationSoundToggle?.IsChecked == true;
        _notificationSoundEnabled = settings.NotificationSoundEnabled;
        _updateService.SaveSettings(settings);
    }

    private void OpenReleasePageButton_Click(object sender, RoutedEventArgs e)
    {
        var url = _latestUpdate?.ReleasePageUrl ?? "https://github.com/07wess/W1SLEY-Edition/releases";
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    #endregion

    private MessageBoxResult ShowThemedDialog(string message, string title,
        MessageBoxButton buttons, MessageBoxImage image,
        MessageBoxDefaultButton defaultButton = MessageBoxDefaultButton.Button1) =>
        AppDialogWindow.Show(this, message, title, buttons, image, defaultButton);

    private void SetStatus(string text)
    {
        if (FooterStatusText != null) FooterStatusText.Text = text;
    }

    private void NotificationsButton_Click(object sender, RoutedEventArgs e)
    {
        var open = NotificationCenterPanel.Visibility != Visibility.Visible;
        NotificationCenterPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (!open) return;

        foreach (var item in _notificationHistory) item.IsRead = true;
        _unreadNotificationCount = 0;
        UpdateNotificationCenter();
        PersistNotificationHistory();
        NotificationHistoryScrollViewer.ScrollToTop();
    }

    private void CloseNotificationCenterButton_Click(object sender, RoutedEventArgs e) =>
        NotificationCenterPanel.Visibility = Visibility.Collapsed;

    private void ClearNotificationsButton_Click(object sender, RoutedEventArgs e)
    {
        _notificationHistory.Clear();
        _unreadNotificationCount = 0;
        UpdateNotificationCenter();
        _notificationSaveTimer.Stop();
        PersistNotificationHistory();
    }

    private void LoadNotificationHistory()
    {
        foreach (var item in _notificationHistoryService.Load()) _notificationHistory.Add(item);
        _unreadNotificationCount = _notificationHistory.Count(item => !item.IsRead);
        UpdateNotificationCenter();
    }

    private void AddNotification(string title, string message, NotificationKind kind)
    {
        var alreadyOpen = NotificationCenterPanel.Visibility == Visibility.Visible;
        var item = new AppNotificationRecord
        {
            Timestamp = DateTimeOffset.Now,
            Title = title,
            Message = message,
            Kind = kind,
            IsRead = alreadyOpen
        };
        _notificationHistory.Insert(0, item);
        while (_notificationHistory.Count > 60)
        {
            if (!_notificationHistory[^1].IsRead) _unreadNotificationCount = Math.Max(0, _unreadNotificationCount - 1);
            _notificationHistory.RemoveAt(_notificationHistory.Count - 1);
        }
        if (!item.IsRead) _unreadNotificationCount++;
        UpdateNotificationCenter();
        _notificationSaveTimer.Stop();
        _notificationSaveTimer.Start();
    }

    private void UpdateNotificationCenter()
    {
        if (NotificationBadge is null) return;
        NotificationCenterCountText.Text = _notificationHistory.Count == 1
            ? "1 kayıt saklandı"
            : $"{_notificationHistory.Count:N0} kayıt saklandı";
        NotificationEmptyText.Visibility = _notificationHistory.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NotificationHistoryScrollViewer.Visibility = _notificationHistory.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        NotificationBadge.Visibility = _unreadNotificationCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        NotificationBadgeText.Text = _unreadNotificationCount > 9 ? "9+" : _unreadNotificationCount.ToString();
        NotificationsButton.ToolTip = _unreadNotificationCount > 0
            ? $"Bildirim geçmişi • {_unreadNotificationCount} okunmamış"
            : "Bildirim geçmişi";
    }

    private void PersistNotificationHistory()
    {
        try { _notificationHistoryService.Save(_notificationHistory); }
        catch { }
    }

    private void ShowInfo(string message) => ShowToast("Bilgi", message, ToastKind.Info);

    private void ShowToast(string title, string message, ToastKind kind = ToastKind.Info)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => ShowToast(title, message, kind)));
            return;
        }

        AddNotification(title, message, kind switch
        {
            ToastKind.Success => NotificationKind.Success,
            ToastKind.Warning => NotificationKind.Warning,
            ToastKind.Error => NotificationKind.Error,
            _ => NotificationKind.Info
        });

        if (!IsVisible)
        {
            var trayIcon = kind switch
            {
                ToastKind.Warning => Forms.ToolTipIcon.Warning,
                ToastKind.Error => Forms.ToolTipIcon.Error,
                _ => Forms.ToolTipIcon.Info
            };
            ShowTrayNotification(title, message, trayIcon, recordHistory: false);
            return;
        }

        PlayNotificationSound();

        var palette = kind switch
        {
            ToastKind.Success => (Glyph: "\uE73E", Accent: System.Windows.Media.Color.FromRgb(63, 208, 143), Surface: System.Windows.Media.Color.FromRgb(20, 37, 29), Border: System.Windows.Media.Color.FromRgb(43, 93, 68)),
            ToastKind.Warning => (Glyph: "\uE7BA", Accent: System.Windows.Media.Color.FromRgb(243, 176, 90), Surface: System.Windows.Media.Color.FromRgb(42, 33, 22), Border: System.Windows.Media.Color.FromRgb(103, 75, 42)),
            ToastKind.Error => (Glyph: "\uEA39", Accent: System.Windows.Media.Color.FromRgb(238, 93, 117), Surface: System.Windows.Media.Color.FromRgb(45, 23, 32), Border: System.Windows.Media.Color.FromRgb(105, 49, 70)),
            _ => (Glyph: "\uE946", Accent: System.Windows.Media.Color.FromRgb(77, 208, 225), Surface: System.Windows.Media.Color.FromRgb(18, 33, 41), Border: System.Windows.Media.Color.FromRgb(40, 80, 91))
        };

        ToastTitleText.Text = title;
        ToastMessageText.Text = message;
        ToastIconText.Text = palette.Glyph;
        ToastIconText.Foreground = new SolidColorBrush(palette.Accent);
        ToastIconSurface.Background = new SolidColorBrush(palette.Surface);
        ToastIconSurface.BorderBrush = new SolidColorBrush(palette.Border);
        ToastNotification.BorderBrush = new SolidColorBrush(palette.Border);
        ToastAccentLine.Background = new SolidColorBrush(palette.Accent);

        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(message.Length > 160 ? 10 : message.Length > 90 ? 8 : 6);
        ToastNotification.BeginAnimation(UIElement.OpacityProperty, null);
        var slide = (TranslateTransform)ToastNotification.RenderTransform;
        slide.BeginAnimation(TranslateTransform.YProperty, null);
        ToastNotification.Visibility = Visibility.Visible;
        ToastNotification.IsHitTestVisible = true;
        ToastNotification.Opacity = 1;
        slide.Y = 0;

        if (SystemParameters.ClientAreaAnimation)
        {
            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (_, _) => ToastNotification.BeginAnimation(UIElement.OpacityProperty, null);
            ToastNotification.BeginAnimation(UIElement.OpacityProperty, fadeIn, HandoffBehavior.SnapshotAndReplace);

            var slideIn = new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            slideIn.Completed += (_, _) => slide.BeginAnimation(TranslateTransform.YProperty, null);
            slide.BeginAnimation(TranslateTransform.YProperty, slideIn, HandoffBehavior.SnapshotAndReplace);
        }

        _toastTimer.Start();
    }

    private static System.Media.SoundPlayer? CreateNotificationSoundPlayer()
    {
        try
        {
            var resource = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/notification.wav"));
            if (resource is null) return null;
            var player = new System.Media.SoundPlayer(resource.Stream);
            player.Load();
            return player;
        }
        catch
        {
            return null;
        }
    }

    private void PlayNotificationSound()
    {
        if (!_notificationSoundEnabled) return;
        try { NotificationSoundPlayer.Value?.Play(); }
        catch { }
    }

    private void DismissToast()
    {
        _toastTimer.Stop();
        if (ToastNotification.Visibility != Visibility.Visible) return;
        ToastNotification.IsHitTestVisible = false;

        if (!SystemParameters.ClientAreaAnimation)
        {
            HideToastImmediately();
            return;
        }

        ToastNotification.BeginAnimation(UIElement.OpacityProperty, null);
        var slide = (TranslateTransform)ToastNotification.RenderTransform;
        slide.BeginAnimation(TranslateTransform.YProperty, null);
        var fadeOut = new DoubleAnimation(ToastNotification.Opacity, 0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        fadeOut.Completed += (_, _) => HideToastImmediately();
        ToastNotification.BeginAnimation(UIElement.OpacityProperty, fadeOut, HandoffBehavior.SnapshotAndReplace);
        slide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(slide.Y, 5, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
            }, HandoffBehavior.SnapshotAndReplace);
    }

    private void HideToastImmediately()
    {
        _toastTimer.Stop();
        ToastNotification.BeginAnimation(UIElement.OpacityProperty, null);
        ToastNotification.Opacity = 0;
        ToastNotification.Visibility = Visibility.Collapsed;
        ToastNotification.IsHitTestVisible = false;
        if (ToastNotification.RenderTransform is TranslateTransform slide)
        {
            slide.BeginAnimation(TranslateTransform.YProperty, null);
            slide.Y = 0;
        }
    }

    private void ToastDismissButton_Click(object sender, RoutedEventArgs e) => DismissToast();

    private void ShowError(string message)
    {
        SetStatus("Hata: " + message);
        ShowThemedDialog(message, "W1SLEY Edition", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private sealed record ModeOption(string Label, PowerMode Value);
    private sealed record DnsOption(string Label, GameDnsMode Value);
    private sealed record ProfileTypeOption(string Label, WorkloadProfileType Value);
    private enum ToastKind { Success, Info, Warning, Error }
}
