using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using MC2CheckerGui.Views.Dialogs;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

namespace MC2CheckerGui.Views;

/// <summary>メインウィンドウの初期化・設定永続化・言語切替・ツール管理・テスト設定 UI 制御。</summary>
public partial class MainWindow : Window
{
    private const long GitHubMaxBytes = 5 * 1024 * 1024;
    private const long CloudflareMaxBytes = 3 * 1024 * 1024;
    private const int MaxDisplayLogLines = 3000;

    private const string DefaultPing204Url = "http://www.gstatic.com/generate_204";
    private const string DefaultYtRegionUrl = "https://music.youtube.com/";
    private const string DefaultYtVideoUrl = "https://www.youtube.com/watch?v=gd6l71tK6PY";
    private const string DefaultGeminiUrl = "https://gemini.google.com/";
    private const string DefaultAntigravityUrl = "https://antigravity.google/";
    private const string DefaultGoogleSpeedUrl = "https://www.google.com/";
    private const string DefaultGitHubUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
    private const string DefaultTwitterUrl = "https://x.com/";
    private const string DefaultTelegramUrl = "https://t.me/DC_Speed_Test/68";
    private const string DefaultCloudflareUrl = "https://speed.cloudflare.com/__down?bytes=5000000";

    private readonly LocalMihomoService _mihomo = new();
    private readonly ObservableCollection<SubscriptionProfile> _profiles = [];
    private readonly ObservableCollection<NodeItem> _nodes = [];
    private readonly Dictionary<string, NodeItem> _nodeMap = new(StringComparer.Ordinal);
    private readonly ObservableCollection<RouterProxyGroupItem> _routerGroups = [];
    private readonly ObservableCollection<LogLineItem> _logLines = [];
    private readonly ICollectionView _nodesView;
    private readonly AsyncPauseGate _pauseGate = new();
    private readonly DispatcherTimer _profileTimeTimer = new() { Interval = TimeSpan.FromMinutes(1) };

    private List<string>? _customRouterGroupNames;
    private ScrollViewer? _logScrollViewer;
    private DispatcherTimer? _nodeFilterDebounceTimer;
    private DispatcherTimer? _nodeBadgeRefreshTimer;

    private ToolDownloadService.GitHubReleaseInfo? _latestMihomoRelease;
    private ToolDownloadService.GitHubReleaseInfo? _latestYtDlpRelease;
    private SubscriptionProfile? _activeProfile;
    private ResultTabItem? _runningTab;
    private CancellationTokenSource? _cts;

    private string _currentLanguage = "ja";
    private bool _isLoadingSettings;
    private bool _isBusy;
    private bool _suppressSelectionUpdate;
    private bool _isLoadingRouterGroups;
    private bool _isAbortDialogOpen;
    private bool _anyNodeHasIpv4;
    private bool _isSplitView;
    private bool _isClosed;

    private int _draggingSourcePane;
    private ResultTabItem? _draggingTab;
    private FrameworkElement? _draggingTabElement;
    private Point _tabDragStartPoint;
    private Point _tabDragOffsetInItem;
    private bool _isDraggingTab;

    public MainWindow(AppSettings? initialSettings = null)
    {
        InitializeComponent();

        ListRouterGroups.ItemsSource = _routerGroups;
        ListProfiles.ItemsSource = _profiles;
        ListNodes.ItemsSource = _nodes;
        ListLog.ItemsSource = _logLines;

        WireResultPaneEvents();
        ApplySettings(initialSettings ?? SettingsService.LoadAppSettings());

        _nodesView = CollectionViewSource.GetDefaultView(_nodes);
        _nodesView.Filter = FilterNodeItem;

        InitializeResultTabs();

        RefreshDataGridHeaders();
        RefreshDefaultTabTitles();
        RefreshToolsUpdatedDisplay();
        UpdateSelectedCount();
        LeftResultPane.UpdateFilterCount();

        _profileTimeTimer.Tick += (_, _) =>
        {
            foreach (var p in _profiles) p.RefreshRelativeTime();
        };
        _profileTimeTimer.Start();

        AppDialog.AttachDarkWindowChrome(this);
        Loaded += MainWindow_Loaded;
        Closing += (_, _) =>
        {
            _profileTimeTimer.Stop();
            SaveSettings();
            SaveTabsSession();
        };
        Closed += (_, _) =>
        {
            _isClosed = true;
            _cts?.Cancel();
            _cts?.Dispose();
            _mihomo.Dispose();
        };
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_Loaded;

        // 起動表示をブロックしないよう、過去ログ読込・ルーター取得・リリース確認を並列非同期実行
        var logsTask = LoadPastLogsAsync();
        var routerTask = LoadRouterProxyGroupsAsync();
        var releaseTask = CheckLatestToolReleasesAsync();

        if (_activeProfile != null)
            await ActivateProfileAsync(_activeProfile, forceUpdate: false);

        await Task.WhenAll(logsTask, routerTask, releaseTask);
    }

    // =========================================================================
    // 言語・ツールバージョン表示
    // =========================================================================

    private void CmbLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingSettings || CmbLanguage?.SelectedItem is not ComboBoxItem { Tag: string langCode })
            return;

        _currentLanguage = langCode;
        LocalizationService.SetLanguage(langCode);
        RefreshDataGridHeaders();
        RefreshDefaultTabTitles();
        foreach (var p in _profiles) p.RefreshRelativeTime();
        RefreshToolsUpdatedDisplay();
        UpdateSelectedCount();
        LeftResultPane.UpdateFilterCount();
        RightResultPane.UpdateFilterCount();
        SaveSettings();
    }

    private async Task CheckLatestToolReleasesAsync()
    {
        try
        {
            var mTask = ToolDownloadService.FetchLatestMihomoReleaseAsync();
            var yTask = ToolDownloadService.FetchLatestYtDlpReleaseAsync();
            await Task.WhenAll(mTask, yTask);
            _latestMihomoRelease = mTask.Result;
            _latestYtDlpRelease = yTask.Result;
        }
        catch { }

        if (!_isClosed)
            await Dispatcher.InvokeAsync(RefreshToolsUpdatedDisplay);
    }

    private void RefreshToolsUpdatedDisplay()
    {
        if (LblMihomoInfo == null || LblYtDlpInfo == null) return;

        var meta = ToolDownloadService.LoadMetadata();

        var mihomoResolved = ToolDownloadService.ResolveMihomoPath(ResolveToolInputPath(TxtMihomoPath?.Text));
        if (mihomoResolved != null && File.Exists(mihomoResolved))
        {
            DateTime releaseDate = meta.Mihomo?.ReleaseDate ?? File.GetLastWriteTime(mihomoResolved);
            string verPart = !string.IsNullOrWhiteSpace(meta.Mihomo?.Version) ? $"{meta.Mihomo.Version} · " : "";
            LblMihomoInfo.Text = $"{verPart}{releaseDate:yyyy-MM-dd}";
            LblMihomoInfo.ToolTip = $"{mihomoResolved}\nRelease: {releaseDate:yyyy-MM-dd HH:mm}";
        }
        else
        {
            LblMihomoInfo.Text = LocalizationService.Get("Tool_NotFetched");
            LblMihomoInfo.ToolTip = null;
        }

        bool mHasNew = ToolDownloadService.HasNewerRelease(meta.Mihomo, mihomoResolved, _latestMihomoRelease);
        BadgeMihomoNew.Visibility = mHasNew ? Visibility.Visible : Visibility.Collapsed;
        BtnUpdateMihomo.ToolTip = mHasNew && _latestMihomoRelease != null
            ? $"{LocalizationService.Get("Tip_UpdateMihomo")} (NEW: {_latestMihomoRelease.TagName} / {_latestMihomoRelease.PublishedAtLocal:yyyy-MM-dd})"
            : LocalizationService.Get("Tip_UpdateMihomo");

        var ytdlpResolved = ToolDownloadService.ResolveYtDlpPath(ResolveToolInputPath(TxtYtDlpPath?.Text));
        if (ytdlpResolved != null && File.Exists(ytdlpResolved))
        {
            DateTime releaseDate = meta.YtDlp?.ReleaseDate ?? File.GetLastWriteTime(ytdlpResolved);
            LblYtDlpInfo.Text = !string.IsNullOrWhiteSpace(meta.YtDlp?.Version)
                ? meta.YtDlp.Version
                : $"{releaseDate:yyyy-MM-dd}";
            LblYtDlpInfo.ToolTip = $"{ytdlpResolved}\nRelease: {releaseDate:yyyy-MM-dd HH:mm}";
        }
        else
        {
            LblYtDlpInfo.Text = "";
            LblYtDlpInfo.ToolTip = null;
        }

        bool yHasNew = ToolDownloadService.HasNewerRelease(meta.YtDlp, ytdlpResolved, _latestYtDlpRelease);
        BadgeYtDlpNew.Visibility = yHasNew ? Visibility.Visible : Visibility.Collapsed;
        BtnUpdateYtDlp.ToolTip = yHasNew && _latestYtDlpRelease != null
            ? $"{LocalizationService.Get("Tip_UpdateYtDlp")} (NEW: {_latestYtDlpRelease.TagName} / {_latestYtDlpRelease.PublishedAtLocal:yyyy-MM-dd})"
            : LocalizationService.Get("Tip_UpdateYtDlp");
    }

    private void RefreshDataGridHeaders()
    {
        LeftResultPane.RefreshHeaders();
        RightResultPane.RefreshHeaders();
    }

    // =========================================================================
    // 設定の適用・保存
    // =========================================================================

    private void ApplySettings(AppSettings? data)
    {
        _isLoadingSettings = true;
        try
        {
            _currentLanguage = !string.IsNullOrWhiteSpace(data?.Language) ? data.Language : "ja";
            LocalizationService.SetLanguage(_currentLanguage);
            if (CmbLanguage != null)
            {
                foreach (ComboBoxItem item in CmbLanguage.Items)
                {
                    if (string.Equals(item.Tag?.ToString(), _currentLanguage, StringComparison.OrdinalIgnoreCase))
                    {
                        CmbLanguage.SelectedItem = item;
                        break;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(data?.SelectedTestModeTag))
            {
                var modeItem = CmbTestMode.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(i => string.Equals(i.Tag?.ToString(), data.SelectedTestModeTag, StringComparison.OrdinalIgnoreCase));
                if (modeItem != null)
                    CmbTestMode.SelectedItem = modeItem;
            }
            UpdateTestModeUi();

            if (data != null && !TxtTargetUrl.IsReadOnly && !string.IsNullOrWhiteSpace(data.CustomTargetUrl))
                TxtTargetUrl.Text = data.CustomTargetUrl;

            if (data == null)
            {
                TxtNodeExclude.Text = "×2 ipv6";
                return;
            }

            TxtNodeFilter.Text = data.NodeFilterText ?? "";
            TxtNodeExclude.Text = data.NodeExcludeText ?? "";
            LeftResultPane.FilterText = data.ResultFilterText ?? "";
            LeftResultPane.ExcludeText = data.ResultExcludeText ?? "";

            _profiles.Clear();
            if (data.Profiles is { Count: > 0 })
            {
                foreach (var p in data.Profiles.Where(x => !string.IsNullOrWhiteSpace(x.Url)))
                    _profiles.Add(p);
            }
            else if (data.SubUrlHistory != null)
            {
                int idx = 1;
                foreach (var url in data.SubUrlHistory.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct())
                    _profiles.Add(new SubscriptionProfile { Name = $"Profile {idx++}", Url = url.Trim() });
            }

            if (!string.IsNullOrEmpty(data.ActiveProfileId))
            {
                _activeProfile = _profiles.FirstOrDefault(p => p.Id == data.ActiveProfileId);
                if (_activeProfile != null) _activeProfile.IsSelected = true;
            }

            if (!string.IsNullOrWhiteSpace(data.MihomoPath)) TxtMihomoPath.Text = ToDisplayToolPath(data.MihomoPath);
            if (!string.IsNullOrWhiteSpace(data.YtDlpPath)) TxtYtDlpPath.Text = ToDisplayToolPath(data.YtDlpPath);
            if (!string.IsNullOrWhiteSpace(data.RouterApiUrl)) TxtRouterApiUrl.Text = data.RouterApiUrl;
            if (data.RouterSecret != null) TxtRouterSecret.Text = data.RouterSecret;
            _customRouterGroupNames = data.RouterGroupNames != null ? [.. data.RouterGroupNames] : null;

            if (data.WindowWidth >= MinWidth) Width = data.WindowWidth;
            if (data.WindowHeight >= MinHeight) Height = data.WindowHeight;

            if (data.LeftPaneWidth > 0 && data.RightPaneWidth > 0)
            {
                ColNodeSelect.Width = new GridLength(data.LeftPaneWidth, GridUnitType.Star);
                ColRouterGroups.Width = new GridLength(data.RightPaneWidth, GridUnitType.Star);
            }

            if (data.MiddlePaneHeight > 0 && data.BottomPaneHeight > 0)
            {
                RowMiddlePane.Height = new GridLength(data.MiddlePaneHeight, GridUnitType.Star);
                RowBottomPane.Height = new GridLength(data.BottomPaneHeight, GridUnitType.Star);
                if (data.LogPaneHeight > 0) RowLogPane.Height = new GridLength(data.LogPaneHeight, GridUnitType.Star);
            }

            if (data.TopSubWidth > 0 && data.TopStartWidth > 0 && data.TopToolsWidth > 0)
            {
                ColTopSub.Width = new GridLength(data.TopSubWidth, GridUnitType.Star);
                ColTopStart.Width = new GridLength(data.TopStartWidth, GridUnitType.Star);
                ColTopTools.Width = new GridLength(data.TopToolsWidth, GridUnitType.Star);
            }

            int timeoutMs = data.MeasureTimeoutMs >= 500 ? data.MeasureTimeoutMs : 5000;
            int yellowMs = data.YellowThresholdMs > 0 ? data.YellowThresholdMs : 400;
            int redMs = data.RedThresholdMs > yellowMs ? data.RedThresholdMs : Math.Max(800, yellowMs + 100);
            SettingsService.MeasureTimeoutMs = timeoutMs;
            SettingsService.YellowThresholdMs = yellowMs;
            SettingsService.RedThresholdMs = redMs;
            TxtMeasureTimeout.Text = timeoutMs.ToString();
            TxtYellowThreshold.Text = yellowMs.ToString();
            TxtRedThreshold.Text = redMs.ToString();

            if (data.WindowLeft.HasValue && data.WindowTop.HasValue)
            {
                double vLeft = SystemParameters.VirtualScreenLeft;
                double vTop = SystemParameters.VirtualScreenTop;
                if (data.WindowLeft.Value >= vLeft - 100 && data.WindowLeft.Value < vLeft + SystemParameters.VirtualScreenWidth - 100 &&
                    data.WindowTop.Value >= vTop - 50 && data.WindowTop.Value < vTop + SystemParameters.VirtualScreenHeight - 100)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Left = data.WindowLeft.Value;
                    Top = data.WindowTop.Value;
                }
            }

            if (data.IsMaximized) WindowState = WindowState.Maximized;

            int intervalMs = data.UiUpdateIntervalMs > 0 ? data.UiUpdateIntervalMs : 500;
            SettingsService.UiUpdateIntervalMs = intervalMs;
            foreach (ComboBoxItem item in CmbUpdateInterval.Items)
            {
                if (item.Tag?.ToString() == intervalMs.ToString())
                {
                    item.IsSelected = true;
                    break;
                }
            }

            string ipMode = !string.IsNullOrWhiteSpace(data.MeasureIpMode) ? data.MeasureIpMode : "IPV4";
            SettingsService.MeasureIpMode = ipMode;
            RbMeasureIpv4.IsChecked = ipMode == "IPV4";
            RbMeasureIpv6.IsChecked = ipMode == "IPV6";
            RbMeasureDual.IsChecked = ipMode == "DUAL";
            UpdateMeasureIpModeAvailability();

            ChkShowSelectedOnly.IsChecked = data.ShowSelectedNodesOnly;
            ChkShowIpv4Only.IsChecked = data.ShowIpv4BadgeOnly;
            ChkShowIpv6Only.IsChecked = data.ShowIpv6BadgeOnly;

            LeftResultPane.ApplySavedColumnWidths(data.ResultColumnWidths);
            LeftResultPane.UpdateIpColumnsVisibility();
        }
        finally
        {
            _isLoadingSettings = false;
        }
    }

    private void SaveSettings()
    {
        if (_isLoadingSettings || !IsLoaded) return;
        SyncActiveProfileSelectedNodes();

        var isMax = WindowState == WindowState.Maximized;
        var bounds = isMax ? RestoreBounds : new Rect(Left, Top, Width, Height);

        var data = new AppSettings
        {
            Profiles = [.. _profiles],
            ActiveProfileId = _activeProfile?.Id,
            MihomoPath = ResolveToolInputPath(TxtMihomoPath.Text),
            YtDlpPath = ResolveToolInputPath(TxtYtDlpPath.Text),
            RouterApiUrl = TxtRouterApiUrl.Text.Trim(),
            RouterSecret = TxtRouterSecret.Text.Trim(),
            RouterGroupNames = _customRouterGroupNames != null ? [.. _customRouterGroupNames] : null,
            Language = _currentLanguage,
            WindowWidth = bounds.Width >= MinWidth ? bounds.Width : Width,
            WindowHeight = bounds.Height >= MinHeight ? bounds.Height : Height,
            WindowLeft = double.IsFinite(bounds.Left) ? bounds.Left : null,
            WindowTop = double.IsFinite(bounds.Top) ? bounds.Top : null,
            IsMaximized = isMax,
            CustomTargetUrl = TxtTargetUrl.Text,
            NodeFilterText = TxtNodeFilter.Text,
            NodeExcludeText = TxtNodeExclude.Text,
            ResultFilterText = LeftResultPane.FilterText,
            ResultExcludeText = LeftResultPane.ExcludeText,
            UiUpdateIntervalMs = SettingsService.UiUpdateIntervalMs,
            MeasureTimeoutMs = SettingsService.MeasureTimeoutMs,
            YellowThresholdMs = SettingsService.YellowThresholdMs,
            RedThresholdMs = SettingsService.RedThresholdMs,
            MeasureIpMode = SettingsService.MeasureIpMode,
            ShowSelectedNodesOnly = ChkShowSelectedOnly.IsChecked == true,
            ShowIpv4BadgeOnly = ChkShowIpv4Only.IsChecked == true,
            ShowIpv6BadgeOnly = ChkShowIpv6Only.IsChecked == true
        };

        if (ColNodeSelect.ActualWidth > 0 && ColRouterGroups.ActualWidth > 0)
        {
            data.LeftPaneWidth = ColNodeSelect.ActualWidth;
            data.RightPaneWidth = ColRouterGroups.ActualWidth;
        }

        if (RowMiddlePane.ActualHeight > 0 && RowBottomPane.ActualHeight > 0)
        {
            data.MiddlePaneHeight = RowMiddlePane.ActualHeight;
            data.BottomPaneHeight = RowBottomPane.ActualHeight;
            if (RowLogPane.ActualHeight > 0) data.LogPaneHeight = RowLogPane.ActualHeight;
        }

        if (ColTopSub.ActualWidth > 0 && ColTopStart.ActualWidth > 0 && ColTopTools.ActualWidth > 0)
        {
            data.TopSubWidth = ColTopSub.ActualWidth;
            data.TopStartWidth = ColTopStart.ActualWidth;
            data.TopToolsWidth = ColTopTools.ActualWidth;
        }

        if (CmbTestMode.SelectedItem is ComboBoxItem { Tag: string tag })
            data.SelectedTestModeTag = tag;

        LeftResultPane.CollectColumnWidths(data.ResultColumnWidths);
        SettingsService.SaveAppSettings(data);
    }

    // =========================================================================
    // テストモード・閾値・ツール設定操作
    // =========================================================================

    private void CmbUpdateInterval_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbUpdateInterval?.SelectedItem is ComboBoxItem { Tag: string tagStr } &&
            int.TryParse(tagStr, out int ms) && ms > 0)
        {
            SettingsService.UiUpdateIntervalMs = ms;
            if (!_isLoadingSettings) SaveSettings();
        }
    }

    private void NumericTextBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        for (int i = 0; i < e.Text.Length; i++)
        {
            if (!char.IsDigit(e.Text[i]))
            {
                e.Handled = true;
                return;
            }
        }
    }

    private void TxtThresholdOrTimeout_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingSettings) return;

        if (int.TryParse(TxtMeasureTimeout?.Text, out int timeout) && timeout >= 500)
            SettingsService.MeasureTimeoutMs = timeout;

        bool colorChanged = false;
        if (int.TryParse(TxtYellowThreshold?.Text, out int yellow) && yellow > 0 && SettingsService.YellowThresholdMs != yellow)
        {
            SettingsService.YellowThresholdMs = yellow;
            colorChanged = true;
        }
        if (int.TryParse(TxtRedThreshold?.Text, out int red) && red > 0 && SettingsService.RedThresholdMs != red)
        {
            SettingsService.RedThresholdMs = red;
            colorChanged = true;
        }

        if (colorChanged)
        {
            LeftResultPane.RefreshGridItems();
            RightResultPane.RefreshGridItems();
        }
    }

    private void TxtThresholdOrTimeout_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_isLoadingSettings) return;

        int timeout = int.TryParse(TxtMeasureTimeout.Text, out int t) && t >= 500 ? t : 5000;
        int yellow = int.TryParse(TxtYellowThreshold.Text, out int y) && y > 0 ? y : 400;
        int red = int.TryParse(TxtRedThreshold.Text, out int r) && r > yellow ? r : Math.Max(800, yellow + 100);

        bool colorChanged = SettingsService.YellowThresholdMs != yellow || SettingsService.RedThresholdMs != red;

        SettingsService.MeasureTimeoutMs = timeout;
        SettingsService.YellowThresholdMs = yellow;
        SettingsService.RedThresholdMs = red;

        _isLoadingSettings = true;
        try
        {
            TxtMeasureTimeout.Text = timeout.ToString();
            TxtYellowThreshold.Text = yellow.ToString();
            TxtRedThreshold.Text = red.ToString();
        }
        finally { _isLoadingSettings = false; }

        if (colorChanged)
        {
            _ = Dispatcher.InvokeAsync(() =>
            {
                LeftResultPane.RefreshGridItems();
                RightResultPane.RefreshGridItems();
            }, DispatcherPriority.Background);
        }

        SaveSettings();
    }

    private async void RbMeasureIpMode_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsChecked: true, Tag: string mode }) return;
        SettingsService.MeasureIpMode = mode;

        if (_isLoadingSettings) return;
        SaveSettings();

        if (!_isBusy && _activeProfile != null)
            await ActivateProfileAsync(_activeProfile, forceUpdate: false);
    }

    private void CmbTestMode_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateTestModeUi();

    private void UpdateTestModeUi()
    {
        if (TxtTargetUrl == null || CmbTestMode.SelectedItem is not ComboBoxItem item) return;
        var mode = item.Tag?.ToString() ?? "PING_204";

        (string? defaultUrl, bool isReadOnly) = mode switch
        {
            "PING_204" => (DefaultPing204Url, false),
            "YT_SPEED" => (DefaultYtVideoUrl, false),
            "YT_REGION" => (DefaultYtRegionUrl, true),
            "GITHUB" => (DefaultGitHubUrl, false),
            "TWITTER" => (DefaultTwitterUrl, false),
            "CLOUDFLARE" => (DefaultCloudflareUrl, false),
            "GEMINI" => (DefaultGeminiUrl, true),
            "ANTIGRAVITY" => (DefaultAntigravityUrl, true),
            "GOOGLE_SPEED" => (DefaultGoogleSpeedUrl, false),
            "TELEGRAM" => (DefaultTelegramUrl, false),
            _ => (null, false)
        };

        if (defaultUrl != null)
        {
            TxtTargetUrl.Text = defaultUrl;
        }
        else if (TxtTargetUrl.Text is DefaultPing204Url or DefaultYtVideoUrl or DefaultGitHubUrl
            or DefaultCloudflareUrl or DefaultYtRegionUrl or DefaultGeminiUrl or DefaultAntigravityUrl
            or DefaultGoogleSpeedUrl or DefaultTelegramUrl or DefaultTwitterUrl)
        {
            TxtTargetUrl.Text = "";
        }
        TxtTargetUrl.IsReadOnly = isReadOnly;
        UpdateMeasureIpModeAvailability(mode);
    }

    private void UpdateMeasureIpModeAvailability(string? mode = null)
    {
        if (RbMeasureIpv4 == null || RbMeasureIpv6 == null || RbMeasureDual == null) return;

        mode ??= (CmbTestMode?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "PING_204";

        bool allowIpv4, allowIpv6, allowDual;
        if (mode == "CUSTOM_URL")
        {
            allowIpv4 = false; allowIpv6 = false; allowDual = true;
        }
        else if (mode is "GITHUB" or "TWITTER")
        {
            allowIpv4 = true; allowIpv6 = false; allowDual = false;
        }
        else
        {
            allowIpv4 = true; allowIpv6 = true; allowDual = true;
        }

        RbMeasureIpv4.IsEnabled = !_isBusy && allowIpv4;
        RbMeasureIpv6.IsEnabled = !_isBusy && allowIpv6;
        RbMeasureDual.IsEnabled = !_isBusy && allowDual;

        if ((RbMeasureIpv4.IsChecked == true && !allowIpv4) ||
            (RbMeasureIpv6.IsChecked == true && !allowIpv6) ||
            (RbMeasureDual.IsChecked == true && !allowDual))
        {
            if (allowDual && !allowIpv4 && !allowIpv6) RbMeasureDual.IsChecked = true;
            else if (allowIpv4) RbMeasureIpv4.IsChecked = true;
            else if (allowIpv6) RbMeasureIpv6.IsChecked = true;
            else RbMeasureDual.IsChecked = true;
        }
    }

    private void BtnBrowseMihomo_Click(object sender, RoutedEventArgs e) => BrowseExecutable("Dlg_SelectMihomo", TxtMihomoPath);
    private void BtnBrowseYtDlp_Click(object sender, RoutedEventArgs e) => BrowseExecutable("Dlg_SelectYtDlp", TxtYtDlpPath);

    private void BrowseExecutable(string titleKey, TextBox targetBox)
    {
        string initialDir = Path.GetFullPath(SettingsService.ToolsDir);
        try
        {
            Directory.CreateDirectory(initialDir);
        }
        catch
        {
            initialDir = Path.GetFullPath(AppContext.BaseDirectory);
        }

        var dlg = new OpenFileDialog
        {
            Title = LocalizationService.Get(titleKey),
            Filter = LocalizationService.Get("Dlg_ExeFilter"),
            InitialDirectory = Directory.Exists(initialDir) ? initialDir : ""
        };
        if (AppDialog.ShowCommonDialogCentered(dlg, this) == true)
        {
            targetBox.Text = ToDisplayToolPath(dlg.FileName);
            RefreshToolsUpdatedDisplay();
            SaveSettings();
        }
    }

    internal static string ToDisplayToolPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string trimmed = path.Trim();
        try
        {
            string baseDir = Path.GetFullPath(AppContext.BaseDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string baseFolder = Path.GetFileName(baseDir);

            if (trimmed.StartsWith($@"\{baseFolder}\", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith($"/{baseFolder}/", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed.Replace('/', '\\');
            }

            string fullPath = Path.GetFullPath(trimmed);
            if (fullPath.StartsWith(baseDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                string rel = Path.GetRelativePath(baseDir, fullPath);
                return $@"\{baseFolder}\{rel}";
            }
        }
        catch { }
        return trimmed;
    }

    internal static string ResolveToolInputPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string trimmed = path.Trim();
        try
        {
            string baseDir = Path.GetFullPath(AppContext.BaseDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string baseFolder = Path.GetFileName(baseDir);

            if (trimmed.StartsWith($@"\{baseFolder}\", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith($"/{baseFolder}/", StringComparison.OrdinalIgnoreCase))
            {
                string rel = trimmed[(baseFolder.Length + 2)..];
                return Path.Combine(baseDir, rel);
            }
        }
        catch { }
        return trimmed;
    }

    private async void BtnUpdateMihomo_Click(object sender, RoutedEventArgs e)
    {
        await UpdateToolAsync(
            toolName: "mihomo.exe",
            targetBox: TxtMihomoPath,
            statusDoneKey: "Status_MihomoUpdated",
            logDoneKey: "Log_MihomoUpdated",
            beforeDownload: () => { if (_mihomo.IsRunning) _mihomo.Stop(); },
            downloader: (ct, progress) => ToolDownloadService.DownloadLatestMihomoAsync(
                s => Dispatcher.InvokeAsync(() => LblStatus.Content = s).Task, ct, progress));

        if (_activeProfile != null && !_mihomo.IsRunning)
            await ActivateProfileAsync(_activeProfile, forceUpdate: false);
    }

    private async void BtnUpdateYtDlp_Click(object sender, RoutedEventArgs e)
    {
        await UpdateToolAsync(
            toolName: "yt-dlp.exe",
            targetBox: TxtYtDlpPath,
            statusDoneKey: "Status_YtDlpUpdated",
            logDoneKey: "Log_YtDlpUpdated",
            beforeDownload: null,
            downloader: (ct, progress) => ToolDownloadService.DownloadLatestYtDlpAsync(
                s => Dispatcher.InvokeAsync(() => LblStatus.Content = s).Task, ct, progress));
    }

    private async Task UpdateToolAsync(
        string toolName,
        TextBox targetBox,
        string statusDoneKey,
        string logDoneKey,
        Action? beforeDownload,
        Func<CancellationToken, Action<double, double, double>, Task<string>> downloader)
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        SetRunningState(true);
        try
        {
            beforeDownload?.Invoke();

            string downloadedPath = await DownloadToolWithLogProgressAsync(toolName, downloader, token);
            targetBox.Text = ToDisplayToolPath(downloadedPath);

            SaveSettings();
            RefreshToolsUpdatedDisplay();
            LblStatus.Content = LocalizationService.Get(statusDoneKey);
            AppendLog(LocalizationService.Get(logDoneKey));
        }
        catch (OperationCanceledException)
        {
            LblStatus.Content = LocalizationService.Get("Status_Cancelled");
            AppendLog(LocalizationService.Get("Log_CancelledByUser"));
        }
        catch (Exception ex)
        {
            LblStatus.Content = LocalizationService.Get("Status_ToolError");
            var msg = LocalizationService.Format("Log_ToolErrorFmt", ex.Message);
            AppendLog(msg);
            AppDialog.Show(this, msg, LocalizationService.Get("Title_Error"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            SetRunningState(false);
        }
    }

    private async Task<string> DownloadToolWithLogProgressAsync(
        string toolName,
        Func<CancellationToken, Action<double, double, double>, Task<string>> downloader,
        CancellationToken ct)
    {
        var logLine = AppendLog(LocalizationService.Format("Log_DownloadingToolFmt", toolName));
        int active = 1;
        double downloadedMb = 0;

        try
        {
            string path = await downloader(ct, (curMbs, mb, elapsed) =>
            {
                downloadedMb = mb;
                string speedText = $"{FormatDownloadSpeed(curMbs)} ({mb:F1} MB / {elapsed:F1}s)";
                UpdateLogSuffix(logLine, speedText, () => Volatile.Read(ref active) == 1);
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (Volatile.Read(ref active) == 1) LblStatus.Content = $"{toolName}: {speedText}";
                });
            });

            Volatile.Write(ref active, 0);
            UpdateLogSuffix(logLine, LocalizationService.Format("Log_DownloadToolDoneFmt", downloadedMb));
            return path;
        }
        catch (OperationCanceledException)
        {
            Volatile.Write(ref active, 0);
            UpdateLogSuffix(logLine, LocalizationService.Get("Status_RowCancelled"));
            throw;
        }
        catch
        {
            Volatile.Write(ref active, 0);
            throw;
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        BtnCancel.IsEnabled = false;
        LblStatus.Content = LocalizationService.Get("Status_Cancelling");
    }

    private void TxtTargetUrl_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && BtnStart.IsEnabled)
        {
            e.Handled = true;
            BtnStart_Click(BtnStart, new RoutedEventArgs());
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !BtnCancel.IsEnabled || _isAbortDialogOpen) return;

        e.Handled = true;
        _isAbortDialogOpen = true;
        _pauseGate.Pause();

        try
        {
            var result = AppDialog.Show(
                this,
                LocalizationService.Get("Dlg_AbortConfirm"),
                LocalizationService.Get("Title_Confirm"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result == MessageBoxResult.Yes)
                BtnCancel_Click(BtnCancel, new RoutedEventArgs());
        }
        finally
        {
            _pauseGate.Resume();
            _isAbortDialogOpen = false;
        }
    }

    private void SetUiBusy(bool busy)
    {
        _isBusy = busy;
        BtnLoadSub.IsEnabled = !busy;
        BtnUpdateSub.IsEnabled = !busy;
        BtnUpdateMihomo.IsEnabled = !busy;
        BtnUpdateYtDlp.IsEnabled = !busy;
        BtnBrowseMihomo.IsEnabled = !busy;
        BtnBrowseYtDlp.IsEnabled = !busy;
        TxtSubUrl.IsEnabled = !busy;
        ListProfiles.IsEnabled = !busy;
        TxtMihomoPath.IsEnabled = !busy;
        TxtYtDlpPath.IsEnabled = !busy;
        TxtTargetUrl.IsEnabled = !busy;
        CmbTestMode.IsEnabled = !busy;
        UpdateMeasureIpModeAvailability();
        PanelSelectButtons.IsEnabled = !busy;
        ListNodes.IsEnabled = !busy;
        TxtNodeFilter.IsEnabled = !busy;
        TxtNodeExclude.IsEnabled = !busy;
        BtnClearNodeFilter.IsEnabled = !busy;
        BtnClearNodeExclude.IsEnabled = !busy;
        LeftResultPane.SetLoadButtonEnabled(!busy);
        CmbLanguage.IsEnabled = !busy;
        UpdateSelectedCount();
    }

    private void SetRunningState(bool running)
    {
        SetUiBusy(running);
        BtnCancel.IsEnabled = running;
    }

    private static DispatcherTimer CreateDebounceTimer(int intervalMs, DispatcherPriority priority, Action callback)
    {
        var timer = new DispatcherTimer(priority) { Interval = TimeSpan.FromMilliseconds(intervalMs) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            callback();
        };
        return timer;
    }
}
