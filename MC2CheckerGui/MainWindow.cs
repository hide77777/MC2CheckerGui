using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace MC2CheckerGui;

/// <summary>メインウィンドウの初期化・設定・プロファイル・ノード選択・タブ・ルーター UI 制御。</summary>
public partial class MainWindow : Window
{
    private const long GitHubMaxBytes = 5 * 1024 * 1024;
    private const long CloudflareMaxBytes = 3 * 1024 * 1024;
    private const int MaxDisplayLogChars = 250_000;

    private const string DefaultPing204Url = "http://www.gstatic.com/generate_204";
    private const string DefaultYtRegionUrl = "https://music.youtube.com/";
    private const string DefaultYtVideoUrl = "https://www.youtube.com/watch?v=gd6l71tK6PY";
    private const string DefaultGeminiUrl = "https://gemini.google.com/";
    private const string DefaultGoogleSpeedUrl = "https://www.google.com/";
    private const string DefaultGitHubUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
    private const string DefaultTwitterUrl = "https://x.com/";
    private const string DefaultTelegramUrl = "https://t.me/Telegram/270";
    private const string DefaultCloudflareUrl = "https://speed.cloudflare.com/__down?bytes=5000000";

    private readonly LocalMihomoService _mihomo = new();
    private readonly ObservableCollection<SubscriptionProfile> _profiles = [];
    private readonly ObservableCollection<NodeItem> _nodes = [];
    private readonly Dictionary<string, NodeItem> _nodeMap = new(StringComparer.Ordinal);
    private readonly ObservableCollection<RouterProxyGroupItem> _routerGroups = [];
    private readonly ObservableCollection<ResultTabItem> _resultTabs = [];
    private readonly ObservableCollection<MeasureResult> _emptyResults = [];

    private readonly DispatcherTimer _profileTimeTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private DispatcherTimer? _nodeFilterDebounceTimer;
    private DispatcherTimer? _nodeBadgeRefreshTimer;
    private DispatcherTimer? _resultFilterDebounceTimer;
    private DispatcherTimer? _resultSelectionSyncTimer;

    private ToolDownloadService.GitHubReleaseInfo? _latestMihomoRelease;
    private ToolDownloadService.GitHubReleaseInfo? _latestYtDlpRelease;
    private SubscriptionProfile? _activeProfile;
    private readonly ICollectionView _nodesView;
    private ICollectionView? _resultsView;

    private CancellationTokenSource? _cts;
    private readonly AsyncPauseGate _pauseGate = new();
    private bool _isAbortDialogOpen;
    private string _currentLanguage = "ja";
    private bool _isLoadingSettings;
    private bool _isBusy;
    private bool _suppressSelectionUpdate;
    private bool _isLoadingRouterGroups;

    private DataGridColumn? _currentSortColumn;
    private ListSortDirection? _currentSortDirection;
    private List<(int Index, string SearchText, int RowCount)>? _resultGroupSearchCache;
    private int _resultSearchCacheCount = -1;
    private HashSet<int>? _matchedResultIndices;
    private HashSet<int>? _knownResultIndices;
    private string _lastResultFilterKey = "";
    private int _resultFilterVersion;
    private int _pendingSelectionSyncVersion;
    private bool _anyNodeHasIpv4;

    private ResultTabItem? _activeResultTab;
    private ResultTabItem? _runningTab;
    private bool _suppressTabSelectionChanged;
    private Point _tabDragStartPoint;
    private ResultTabItem? _draggingTab;
    private bool _isDraggingTab;

    private ObservableCollection<MeasureResult> ActiveResults => _activeResultTab?.Results ?? _emptyResults;

    public MainWindow()
    {
        InitializeComponent();

        ListRouterGroups.ItemsSource = _routerGroups;
        ListProfiles.ItemsSource = _profiles;
        ListNodes.ItemsSource = _nodes;
        ListResultTabs.ItemsSource = _resultTabs;

        var pastLogs = SettingsService.CleanupAndLoadAllLogs();
        if (!string.IsNullOrEmpty(pastLogs))
        {
            TxtLog.Text = pastLogs.Length > MaxDisplayLogChars
                ? pastLogs[^MaxDisplayLogChars..]
                : pastLogs;
            TxtLog.ScrollToEnd();
        }

        LoadSettings();

        _nodesView = CollectionViewSource.GetDefaultView(_nodes);
        _nodesView.Filter = FilterNodeItem;

        InitializeResultTabs();

        RefreshDataGridHeaders();
        RefreshDefaultTabTitles();
        RefreshToolsUpdatedDisplay();
        UpdateSelectedCount();
        UpdateResultFilterCount();

        _profileTimeTimer.Tick += (_, _) =>
        {
            foreach (var p in _profiles) p.RefreshRelativeTime();
        };
        _profileTimeTimer.Start();

        SourceInitialized += (_, _) => WindowCenteredDialog.ApplyDarkTitleBar(this);
        Loaded += MainWindow_Loaded;
        Closing += (_, _) =>
        {
            _profileTimeTimer.Stop();
            SaveSettings();
            SaveTabsSession();
        };
        Closed += (_, _) => _mihomo.Dispose();

        _ = LoadRouterProxyGroupsAsync();
        _ = CheckLatestToolReleasesAsync();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_Loaded;
        if (_activeProfile != null)
            await ActivateProfileAsync(_activeProfile, forceUpdate: false);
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
        UpdateResultFilterCount();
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
        if (GridResults == null || GridResults.Columns.Count < 13) return;

        GridResults.Columns[1].Header = "#";
        GridResults.Columns[2].Header = LocalizationService.Get("Col_NodeName");
        GridResults.Columns[3].Header = LocalizationService.Get("Col_Status");
        GridResults.Columns[4].Header = LocalizationService.Get("Col_Region");
        GridResults.Columns[5].Header = LocalizationService.Get("Col_Average");
        GridResults.Columns[6].Header = LocalizationService.Get("Col_Peak");
        GridResults.Columns[7].Header = LocalizationService.Get("Col_Received");
        GridResults.Columns[8].Header = LocalizationService.Get("Col_IPv4");
        GridResults.Columns[9].Header = LocalizationService.Get("Col_Response");
        GridResults.Columns[10].Header = LocalizationService.Get("Col_IPv6");
        GridResults.Columns[11].Header = LocalizationService.Get("Col_Response");
        GridResults.Columns[12].Header = LocalizationService.Get("Col_Details");

        if (_currentSortColumn != null && _currentSortDirection.HasValue)
            UpdateSortHeaderIndicators(GridResults, _currentSortColumn, _currentSortDirection);
    }

    // =========================================================================
    // 設定の読み込み・保存
    // =========================================================================

    private void LoadSettings()
    {
        _isLoadingSettings = true;
        try
        {
            var data = SettingsService.LoadAppSettings();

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
            TxtResultFilter.Text = data.ResultFilterText ?? "";
            TxtResultExclude.Text = data.ResultExcludeText ?? "";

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

            // タイムアウト・遅延閾値はウィンドウ座標の有無に関係なく常に復元する
            int timeoutMs = data.MeasureTimeoutMs >= 500 ? data.MeasureTimeoutMs : 5000;
            int yellowMs = data.YellowThresholdMs > 0 ? data.YellowThresholdMs : 400;
            int redMs = data.RedThresholdMs > yellowMs ? data.RedThresholdMs : Math.Max(800, yellowMs + 100);
            SettingsService.MeasureTimeoutMs = timeoutMs;
            SettingsService.YellowThresholdMs = yellowMs;
            SettingsService.RedThresholdMs = redMs;
            if (TxtMeasureTimeout != null) TxtMeasureTimeout.Text = timeoutMs.ToString();
            if (TxtYellowThreshold != null) TxtYellowThreshold.Text = yellowMs.ToString();
            if (TxtRedThreshold != null) TxtRedThreshold.Text = redMs.ToString();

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
            if (CmbUpdateInterval != null)
            {
                foreach (ComboBoxItem item in CmbUpdateInterval.Items)
                {
                    if (item.Tag?.ToString() == intervalMs.ToString())
                    {
                        item.IsSelected = true;
                        break;
                    }
                }
            }

            string ipMode = !string.IsNullOrWhiteSpace(data.MeasureIpMode) ? data.MeasureIpMode : "IPV4";
            SettingsService.MeasureIpMode = ipMode;
            if (RbMeasureIpv4 != null && RbMeasureIpv6 != null && RbMeasureDual != null)
            {
                RbMeasureIpv4.IsChecked = ipMode == "IPV4";
                RbMeasureIpv6.IsChecked = ipMode == "IPV6";
                RbMeasureDual.IsChecked = ipMode == "DUAL";
                UpdateMeasureIpModeAvailability();
            }

            if (ChkShowSelectedOnly != null) ChkShowSelectedOnly.IsChecked = data.ShowSelectedNodesOnly;
            if (ChkShowIpv4Only != null) ChkShowIpv4Only.IsChecked = data.ShowIpv4BadgeOnly;
            if (ChkShowIpv6Only != null) ChkShowIpv6Only.IsChecked = data.ShowIpv6BadgeOnly;

            if (data.ResultColumnWidths is { Count: > 0 } && GridResults != null)
            {
                foreach (var (colIdx, width) in data.ResultColumnWidths)
                {
                    if (colIdx >= 1 && colIdx < GridResults.Columns.Count - 1 && width >= 30)
                        GridResults.Columns[colIdx].Width = new DataGridLength(width);
                }
            }

            UpdateResultIpColumnsVisibility();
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
            Language = _currentLanguage,
            WindowWidth = bounds.Width >= MinWidth ? bounds.Width : Width,
            WindowHeight = bounds.Height >= MinHeight ? bounds.Height : Height,
            WindowLeft = double.IsFinite(bounds.Left) ? bounds.Left : null,
            WindowTop = double.IsFinite(bounds.Top) ? bounds.Top : null,
            IsMaximized = isMax,
            CustomTargetUrl = TxtTargetUrl.Text,
            NodeFilterText = TxtNodeFilter.Text,
            NodeExcludeText = TxtNodeExclude.Text,
            ResultFilterText = TxtResultFilter.Text,
            ResultExcludeText = TxtResultExclude.Text,
            UiUpdateIntervalMs = SettingsService.UiUpdateIntervalMs,
            MeasureTimeoutMs = SettingsService.MeasureTimeoutMs,
            YellowThresholdMs = SettingsService.YellowThresholdMs,
            RedThresholdMs = SettingsService.RedThresholdMs,
            MeasureIpMode = SettingsService.MeasureIpMode,
            ShowSelectedNodesOnly = ChkShowSelectedOnly?.IsChecked == true,
            ShowIpv4BadgeOnly = ChkShowIpv4Only?.IsChecked == true,
            ShowIpv6BadgeOnly = ChkShowIpv6Only?.IsChecked == true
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

        for (int i = 1; i < GridResults.Columns.Count - 1; i++)
        {
            var col = GridResults.Columns[i];
            if (col.Visibility == Visibility.Visible && col.ActualWidth > 0)
                data.ResultColumnWidths[i] = col.ActualWidth;
        }

        SettingsService.SaveAppSettings(data);
    }

    // =========================================================================
    // サブスクリプション・プロファイル管理
    // =========================================================================

    private async void BtnLoadSub_Click(object sender, RoutedEventArgs e)
    {
        var subUrl = TxtSubUrl.Text.Trim();
        if (string.IsNullOrEmpty(subUrl))
        {
            if (_activeProfile != null)
            {
                await ActivateProfileAsync(_activeProfile, forceUpdate: false);
                return;
            }
            WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_MissingSubUrl"), LocalizationService.Get("Title_Info"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        TxtSubUrl.Clear();

        var existing = _profiles.FirstOrDefault(p => string.Equals(p.Url, subUrl, StringComparison.Ordinal));
        if (existing != null)
        {
            await ActivateProfileAsync(existing, forceUpdate: true);
            return;
        }

        var profile = new SubscriptionProfile
        {
            Name = $"Profile {_profiles.Count + 1}",
            Url = subUrl
        };
        _profiles.Add(profile);
        await ActivateProfileAsync(profile, forceUpdate: true);
    }

    private async void BtnUpdateSub_Click(object sender, RoutedEventArgs e)
    {
        if (_profiles.Count == 0)
        {
            WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_MissingSubUrl"), LocalizationService.Get("Title_Info"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await ExecuteProfileActionAsync(async () =>
        {
            Directory.CreateDirectory(SettingsService.YamlCacheDir);
            foreach (var profile in _profiles.ToList())
                await UpdateSingleProfileFileAsync(profile);
            SaveSettings();

            if (_activeProfile != null && _profiles.Contains(_activeProfile))
                await LoadProfileIntoMihomoAsync(_activeProfile, loadedFromCache: false, isUpdate: true);
        });
    }

    private async void ProfileCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isBusy) return;
        if (sender is FrameworkElement { DataContext: SubscriptionProfile profile })
            await ActivateProfileAsync(profile, forceUpdate: false);
    }

    private async void ProfileCardUpdate_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_isBusy) return;

        SubscriptionProfile? profile = sender switch
        {
            MenuItem { CommandParameter: SubscriptionProfile p } => p,
            Button { CommandParameter: SubscriptionProfile p } => p,
            FrameworkElement { DataContext: SubscriptionProfile p } => p,
            _ => null
        };
        if (profile == null) return;

        await ExecuteProfileActionAsync(async () =>
        {
            await UpdateSingleProfileFileAsync(profile);
            SaveSettings();
            if (ReferenceEquals(profile, _activeProfile))
                await LoadProfileIntoMihomoAsync(profile, loadedFromCache: false, isUpdate: true);
        });
    }

    private void ProfileCardDelete_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_isBusy || sender is not MenuItem { CommandParameter: SubscriptionProfile profile }) return;

        bool wasActive = ReferenceEquals(profile, _activeProfile);
        _profiles.Remove(profile);
        if (wasActive)
        {
            _activeProfile = null;
            _mihomo.Stop();
            ClearNodeCollection();
            _nodesView.Refresh();
            UpdateSelectedCount();
        }
        SaveSettings();
    }

    private async Task ActivateProfileAsync(SubscriptionProfile profile, bool forceUpdate)
    {
        await ExecuteProfileActionAsync(async () =>
        {
            foreach (var p in _profiles) p.IsSelected = ReferenceEquals(p, profile);
            _activeProfile = profile;

            Directory.CreateDirectory(SettingsService.YamlCacheDir);
            var cachedYamlPath = SettingsService.GetCachedYamlPath(profile.Url);
            bool loadedFromCache = !forceUpdate && File.Exists(cachedYamlPath);

            if (!loadedFromCache)
                await UpdateSingleProfileFileAsync(profile);

            SaveSettings();
            await LoadProfileIntoMihomoAsync(profile, loadedFromCache, isUpdate: forceUpdate);
        }, stopMihomoOnError: true);
    }

    private async Task ExecuteProfileActionAsync(Func<Task> action, bool stopMihomoOnError = false)
    {
        SetUiBusy(true);
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            if (stopMihomoOnError) _mihomo.Stop();
            LblStatus.Content = LocalizationService.Get("Status_LoadError");
            var msg = LocalizationService.Format("Log_SubLoadErrorFmt", ex.Message);
            AppendLog(msg);
            WindowCenteredDialog.Show(this, msg, LocalizationService.Get("Title_Error"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetUiBusy(false);
            UpdateSelectedCount();
        }
    }

    private async Task UpdateSingleProfileFileAsync(SubscriptionProfile profile)
    {
        profile.IsUpdating = true;
        try
        {
            Directory.CreateDirectory(SettingsService.YamlCacheDir);
            LblStatus.Content = LocalizationService.Get("Status_UpdatingSub");
            AppendLog(LocalizationService.Format("Log_DownloadSubscription", profile.Name));

            var dl = await LocalMihomoService.DownloadSubscriptionAsync(profile.Url);
            if (!string.IsNullOrWhiteSpace(dl.ProfileName)) profile.Name = dl.ProfileName;
            profile.UploadBytes = dl.UploadBytes;
            profile.DownloadBytes = dl.DownloadBytes;
            profile.TotalBytes = dl.TotalBytes;
            profile.ExpireUnix = dl.ExpireUnix;
            profile.LastUpdated = DateTime.Now;

            var cachedYamlPath = SettingsService.GetCachedYamlPath(profile.Url);
            await File.WriteAllBytesAsync(cachedYamlPath, dl.Content);
            AppendLog(LocalizationService.Format("Log_SubscriptionDownloaded", profile.Name, dl.Content.Length / 1024.0));
        }
        finally
        {
            profile.IsUpdating = false;
        }
    }

    private async Task LoadProfileIntoMihomoAsync(SubscriptionProfile profile, bool loadedFromCache, bool isUpdate)
    {
        var mihomoPath = ToolDownloadService.ResolveMihomoPath(ResolveToolInputPath(TxtMihomoPath.Text));
        if (mihomoPath == null)
        {
            AppendLog(LocalizationService.Get("Log_AutoDownloadMihomo"));
            mihomoPath = await DownloadToolWithLogProgressAsync(
                "mihomo.exe",
                (ct, progress) => ToolDownloadService.DownloadLatestMihomoAsync(
                    s => Dispatcher.InvokeAsync(() => LblStatus.Content = s).Task, ct, progress),
                CancellationToken.None);
            TxtMihomoPath.Text = ToDisplayToolPath(mihomoPath);
            RefreshToolsUpdatedDisplay();
        }

        var cachedYamlPath = SettingsService.GetCachedYamlPath(profile.Url);
        byte[] subBytes = await File.ReadAllBytesAsync(cachedYamlPath);
        if (loadedFromCache)
        {
            var lastWrite = File.GetLastWriteTime(cachedYamlPath);
            if (!profile.LastUpdated.HasValue) profile.LastUpdated = lastWrite;
            LblStatus.Content = LocalizationService.Get("Status_LoadingLocalYaml");
            AppendLog(LocalizationService.Format("Log_LocalYamlLoaded",
                profile.Name, subBytes.Length / 1024.0, $"{lastWrite:yyyy-MM-dd HH:mm:ss}"));
        }

        LblStatus.Content = LocalizationService.Get("Status_StartingMihomo");
        var rawNodes = await _mihomo.StartAndFetchNodesAsync(mihomoPath, subBytes, TimeSpan.FromSeconds(10));

        int candidateCount = 0, excludedCount = 0;
        var builtNodes = new List<NodeItem>(rawNodes.Count);
        foreach (var name in rawNodes)
        {
            if (name is "DIRECT" or "REJECT" or "GLOBAL") continue;
            candidateCount++;
            if (RegionMatcher.IsExcludedInfoNode(name))
            {
                excludedCount++;
                continue;
            }
            builtNodes.Add(new NodeItem(builtNodes.Count + 1, name, isSelected: true));
        }

        var savedSet = profile.SelectedNodes != null
            ? new HashSet<string>(profile.SelectedNodes, StringComparer.Ordinal)
            : null;

        _suppressSelectionUpdate = true;
        try
        {
            ClearNodeCollection();
            foreach (var item in builtNodes)
            {
                item.IsSelected = savedSet == null || savedSet.Contains(item.Name);
                item.PropertyChanged += NodeItem_PropertyChanged;
                _nodes.Add(item);
                _nodeMap[item.Name] = item;
            }
        }
        finally
        {
            _suppressSelectionUpdate = false;
        }

        SyncActiveProfileSelectedNodes();
        _nodesView.Refresh();
        SyncAllResultsFromNodeList();
        SyncNodeIpv6BadgesFromResults();

        if (ActiveResults.Count > 0 &&
            (!string.IsNullOrWhiteSpace(TxtResultFilter?.Text) || !string.IsNullOrWhiteSpace(TxtResultExclude?.Text)))
        {
            FlushResultFilterAndSyncSelection();
        }

        var sourceLabel = LocalizationService.Get(loadedFromCache ? "Source_LocalYaml" : (isUpdate ? "Source_Updated" : "Source_Downloaded"));
        LblStatus.Content = LocalizationService.Format("Status_LoadedFmt", sourceLabel, _nodes.Count);
        AppendLog(LocalizationService.Format("Log_NodesLoaded", $"{profile.Name} / {sourceLabel}", candidateCount - excludedCount, excludedCount));
    }

    private void ClearNodeCollection()
    {
        foreach (var n in _nodes) n.PropertyChanged -= NodeItem_PropertyChanged;
        _nodes.Clear();
        _nodeMap.Clear();
    }

    // =========================================================================
    // ノード選択・フィルタリング・ソート
    // =========================================================================

    private void BtnSelectAll_Click(object sender, RoutedEventArgs e) => SetAllVisibleNodesSelected(true);
    private void BtnDeselectAll_Click(object sender, RoutedEventArgs e) => SetAllVisibleNodesSelected(false);

    private void SetAllVisibleNodesSelected(bool selected)
    {
        var visibleNodes = GetVisibleNodes().ToList();
        if (visibleNodes.Count == 0) return;

        _suppressSelectionUpdate = true;
        try
        {
            for (int i = 0; i < visibleNodes.Count; i++)
                visibleNodes[i].IsSelected = selected;
        }
        finally
        {
            _suppressSelectionUpdate = false;
        }

        if (ChkShowSelectedOnly?.IsChecked == true)
            _nodesView.Refresh();
        UpdateSelectedCount();
        SyncActiveProfileSelectedNodes();
        SyncAllResultsFromNodeList();
    }

    private void BtnSelectRegion_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string regionKey }) return;

        var matched = new List<NodeItem>();
        bool allSelected = true;
        foreach (var node in GetVisibleNodes())
        {
            if (!RegionMatcher.IsMatch(node.Name, regionKey)) continue;
            matched.Add(node);
            if (!node.IsSelected) allSelected = false;
        }
        if (matched.Count == 0) return;

        bool nextState = !allSelected;
        _suppressSelectionUpdate = true;
        try
        {
            for (int i = 0; i < matched.Count; i++)
                matched[i].IsSelected = nextState;
        }
        finally
        {
            _suppressSelectionUpdate = false;
        }

        if (ChkShowSelectedOnly?.IsChecked == true)
            _nodesView.Refresh();
        UpdateSelectedCount();
        SyncActiveProfileSelectedNodes();
        SyncAllResultsFromNodeList();
    }

    private bool MatchesNodeTextFilter(NodeItem item)
    {
        bool filterV4 = ChkShowIpv4Only?.IsChecked == true;
        bool filterV6 = ChkShowIpv6Only?.IsChecked == true;

        if (filterV4 || filterV6)
        {
            bool effectiveV4 = _anyNodeHasIpv4 ? item.HasIpv4 : !item.HasIpv6;
            if (filterV4 && !effectiveV4) return false;
            if (filterV6 && !item.HasIpv6) return false;
        }

        if (KeywordFilter.MatchesAny(item.Name, TxtNodeExclude?.Text)) return false;
        return KeywordFilter.MatchesAll(item.Name, TxtNodeFilter?.Text);
    }

    private bool FilterNodeItem(object obj)
    {
        if (obj is not NodeItem item) return false;
        if (ChkShowSelectedOnly?.IsChecked == true && !item.IsSelected) return false;
        return MatchesNodeTextFilter(item);
    }

    private void NodeFilterCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingSettings) return;
        _nodesView.Refresh();
        UpdateSelectedCount();
        SaveSettings();
    }

    private void SyncNodeIpv6BadgesFromResults()
    {
        if (_nodes.Count == 0)
        {
            _anyNodeHasIpv4 = false;
            return;
        }

        var ipv4Nodes = new HashSet<string>(StringComparer.Ordinal);
        var ipv6Nodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tab in _resultTabs)
        {
            foreach (var row in tab.Results)
            {
                if (!string.IsNullOrWhiteSpace(row.Ipv4) && row.Ipv4 != "-" && row.Ipv4.Contains('.'))
                    ipv4Nodes.Add(row.Node);
                if (!string.IsNullOrWhiteSpace(row.Ipv6) && row.Ipv6.Contains(':'))
                    ipv6Nodes.Add(row.Node);
            }
        }

        bool anyChanged = false;
        bool anyV4 = false;
        foreach (var node in _nodes)
        {
            bool hasV4 = ipv4Nodes.Contains(node.Name);
            bool hasV6 = ipv6Nodes.Contains(node.Name);
            if (hasV4) anyV4 = true;

            if (node.HasIpv4 != hasV4) { node.HasIpv4 = hasV4; anyChanged = true; }
            if (node.HasIpv6 != hasV6) { node.HasIpv6 = hasV6; anyChanged = true; }
        }
        _anyNodeHasIpv4 = anyV4;

        if (anyChanged && (ChkShowIpv4Only?.IsChecked == true || ChkShowIpv6Only?.IsChecked == true))
        {
            _nodesView.Refresh();
            UpdateSelectedCount();
        }
    }

    private void UpdateNodeIpBadges(string nodeName, string? ipv4, string? ipv6)
    {
        bool validV4 = !string.IsNullOrWhiteSpace(ipv4) && ipv4 != "-" && ipv4.Contains('.');
        bool validV6 = !string.IsNullOrWhiteSpace(ipv6) && ipv6.Contains(':');
        if (!validV4 && !validV6) return;

        if (!_nodeMap.TryGetValue(nodeName, out var node)) return;

        bool changed = false;
        if (validV4 && !node.HasIpv4)
        {
            node.HasIpv4 = true;
            _anyNodeHasIpv4 = true;
            changed = true;
        }
        if (validV6 && !node.HasIpv6)
        {
            node.HasIpv6 = true;
            changed = true;
        }

        if (changed && (ChkShowIpv4Only?.IsChecked == true || ChkShowIpv6Only?.IsChecked == true))
        {
            if (_nodeBadgeRefreshTimer == null)
            {
                _nodeBadgeRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromMilliseconds(200)
                };
                _nodeBadgeRefreshTimer.Tick += (_, _) =>
                {
                    _nodeBadgeRefreshTimer.Stop();
                    _nodesView.Refresh();
                    UpdateSelectedCount();
                };
            }
            if (!_nodeBadgeRefreshTimer.IsEnabled)
                _nodeBadgeRefreshTimer.Start();
        }
    }

    private bool FilterMeasureResult(object obj)
    {
        if (obj is not MeasureResult res) return false;
        var inc = TxtResultFilter?.Text;
        var exc = TxtResultExclude?.Text;
        if (string.IsNullOrWhiteSpace(inc) && string.IsNullOrWhiteSpace(exc)) return true;

        if (_matchedResultIndices != null && _knownResultIndices != null && _knownResultIndices.Contains(res.Index))
            return _matchedResultIndices.Contains(res.Index);

        return KeywordFilter.MatchesResultGroup(ActiveResults, res.Index, inc, exc);
    }

    private void BtnClearNodeFilter_Click(object sender, RoutedEventArgs e) { TxtNodeFilter.Text = ""; TxtNodeFilter.Focus(); }
    private void BtnClearNodeExclude_Click(object sender, RoutedEventArgs e) { TxtNodeExclude.Text = ""; TxtNodeExclude.Focus(); }
    private void BtnClearResultFilter_Click(object sender, RoutedEventArgs e) { TxtResultFilter.Text = ""; TxtResultFilter.Focus(); }
    private void BtnClearResultExclude_Click(object sender, RoutedEventArgs e) { TxtResultExclude.Text = ""; TxtResultExclude.Focus(); }

    private void TxtNodeFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TxtNodeFilter?.Text) && string.IsNullOrWhiteSpace(TxtNodeExclude?.Text))
        {
            _nodeFilterDebounceTimer?.Stop();
            _nodesView.Refresh();
            UpdateSelectedCount();
            return;
        }

        _nodeFilterDebounceTimer ??= CreateDebounceTimer(80, DispatcherPriority.Background, () =>
        {
            _nodesView.Refresh();
            UpdateSelectedCount();
        });
        _nodeFilterDebounceTimer.Stop();
        _nodeFilterDebounceTimer.Start();
    }

    private void TxtResultFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        var inc = (TxtResultFilter?.Text ?? "").Trim();
        var exc = (TxtResultExclude?.Text ?? "").Trim();
        var key = $"{inc}\n{exc}";

        if (string.Equals(key, _lastResultFilterKey, StringComparison.Ordinal)) return;

        _resultSelectionSyncTimer?.Stop();

        if (string.IsNullOrEmpty(inc) && string.IsNullOrEmpty(exc))
        {
            _resultFilterDebounceTimer?.Stop();
            ApplyResultFilter(inc, exc, key, syncSelectionImmediately: false);
            return;
        }

        _resultFilterDebounceTimer ??= CreateDebounceTimer(60, DispatcherPriority.Background, () =>
        {
            var curInc = (TxtResultFilter?.Text ?? "").Trim();
            var curExc = (TxtResultExclude?.Text ?? "").Trim();
            ApplyResultFilter(curInc, curExc, $"{curInc}\n{curExc}", syncSelectionImmediately: false);
        });
        _resultFilterDebounceTimer.Stop();
        _resultFilterDebounceTimer.Start();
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

    private void TxtResultFilter_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        FlushResultFilterAndSyncSelection();
    }

    private void TxtResultFilter_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_resultFilterDebounceTimer is { IsEnabled: true } || _resultSelectionSyncTimer is { IsEnabled: true })
            FlushResultFilterAndSyncSelection();
    }

    private void FlushResultFilterAndSyncSelection()
    {
        _resultFilterDebounceTimer?.Stop();
        _resultSelectionSyncTimer?.Stop();
        var inc = (TxtResultFilter?.Text ?? "").Trim();
        var exc = (TxtResultExclude?.Text ?? "").Trim();
        ApplyResultFilter(inc, exc, $"{inc}\n{exc}", syncSelectionImmediately: true);
    }

    private void ResetResultFilterCache()
    {
        _resultFilterDebounceTimer?.Stop();
        _resultSelectionSyncTimer?.Stop();
        _resultGroupSearchCache = null;
        _resultSearchCacheCount = -1;
        _matchedResultIndices = null;
        _knownResultIndices = null;
        _lastResultFilterKey = "";
        _resultFilterVersion++;
    }

    private List<(int Index, string SearchText, int RowCount)> GetOrBuildResultSearchCache()
    {
        bool isActiveTabMeasuring = _activeResultTab != null && ReferenceEquals(_activeResultTab, _runningTab);
        if (!isActiveTabMeasuring &&
            _resultGroupSearchCache != null &&
            _resultSearchCacheCount == ActiveResults.Count)
        {
            return _resultGroupSearchCache;
        }

        var groups = new Dictionary<int, StringBuilder>(ActiveResults.Count);
        var rowCounts = new Dictionary<int, int>(ActiveResults.Count);

        for (int i = 0; i < ActiveResults.Count; i++)
        {
            var r = ActiveResults[i];
            if (!groups.TryGetValue(r.Index, out var sb))
            {
                sb = new StringBuilder(160);
                groups[r.Index] = sb;
                rowCounts[r.Index] = 0;
            }
            KeywordFilter.AppendSearchableText(sb, r);
            rowCounts[r.Index]++;
        }

        var cache = new List<(int Index, string SearchText, int RowCount)>(groups.Count);
        foreach (var kv in groups)
            cache.Add((kv.Key, kv.Value.ToString(), rowCounts[kv.Key]));

        if (!isActiveTabMeasuring)
        {
            _resultGroupSearchCache = cache;
            _resultSearchCacheCount = ActiveResults.Count;
        }
        else
        {
            _resultGroupSearchCache = null;
            _resultSearchCacheCount = -1;
        }

        return cache;
    }

    private void ApplyResultFilter(string inc, string exc, string key, bool syncSelectionImmediately = false)
    {
        int version = ++_resultFilterVersion;
        _lastResultFilterKey = key;

        bool hasFilter = !string.IsNullOrEmpty(inc) || !string.IsNullOrEmpty(exc);
        if (!hasFilter || ActiveResults.Count == 0)
        {
            _resultSelectionSyncTimer?.Stop();
            bool hadFilter = _matchedResultIndices != null;
            _matchedResultIndices = null;
            _knownResultIndices = null;
            if (hadFilter) _resultsView?.Refresh();
            UpdateResultHeaderCheckBoxState();
            UpdateResultFilterCount(ActiveResults.Count);
            return;
        }

        var cache = GetOrBuildResultSearchCache();
        var matched = new HashSet<int>(cache.Count);
        var known = new HashSet<int>(cache.Count);
        int visibleRowCount = 0;

        for (int i = 0; i < cache.Count; i++)
        {
            var item = cache[i];
            known.Add(item.Index);

            if (!string.IsNullOrEmpty(exc) && KeywordFilter.MatchesAny(item.SearchText, exc))
                continue;
            if (!string.IsNullOrEmpty(inc) && !KeywordFilter.MatchesAll(item.SearchText, inc))
                continue;

            matched.Add(item.Index);
            visibleRowCount += item.RowCount;
        }

        bool sameAsBefore = _matchedResultIndices != null &&
                            _knownResultIndices != null &&
                            _matchedResultIndices.SetEquals(matched) &&
                            _knownResultIndices.SetEquals(known);

        _matchedResultIndices = matched;
        _knownResultIndices = known;

        if (!sameAsBefore)
            _resultsView?.Refresh();

        UpdateResultFilterCount(visibleRowCount);

        if (syncSelectionImmediately)
        {
            _resultSelectionSyncTimer?.Stop();
            SyncFilteredOutResultsSelection();
        }
        else
        {
            _pendingSelectionSyncVersion = version;
            _resultSelectionSyncTimer ??= CreateDebounceTimer(400, DispatcherPriority.ContextIdle, () =>
            {
                if (_pendingSelectionSyncVersion == _resultFilterVersion)
                    SyncFilteredOutResultsSelection();
            });
            _resultSelectionSyncTimer.Stop();
            _resultSelectionSyncTimer.Start();
        }
    }

    private void SyncFilteredOutResultsSelection()
    {
        if (ActiveResults.Count == 0 || _matchedResultIndices == null)
        {
            UpdateResultHeaderCheckBoxState();
            return;
        }

        var visibleNodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in ActiveResults)
        {
            if (_matchedResultIndices.Contains(row.Index))
                visibleNodes.Add(row.Node);
        }

        var excludedNodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in ActiveResults)
        {
            if (!visibleNodes.Contains(row.Node))
                excludedNodes.Add(row.Node);
        }

        ApplyNodeSelectionBatch(excludedNodes, isSelected: false);
    }

    private void ApplyNodeSelectionBatch(HashSet<string> targetNodeNames, bool isSelected)
    {
        if (targetNodeNames.Count == 0)
        {
            UpdateResultHeaderCheckBoxState();
            return;
        }

        bool anyChanged = false;
        _suppressSelectionUpdate = true;
        try
        {
            foreach (var r in ActiveResults)
            {
                if (targetNodeNames.Contains(r.Node) && r.IsSelected != isSelected)
                {
                    r.IsSelected = isSelected;
                    anyChanged = true;
                }
            }

            foreach (var name in targetNodeNames)
            {
                if (_nodeMap.TryGetValue(name, out var node) && node.IsSelected != isSelected)
                {
                    node.IsSelected = isSelected;
                    anyChanged = true;
                }
            }

            foreach (var tab in _resultTabs)
            {
                if (ReferenceEquals(tab, _activeResultTab)) continue;
                foreach (var otherRow in tab.Results)
                {
                    if (targetNodeNames.Contains(otherRow.Node) && otherRow.IsSelected != isSelected)
                    {
                        otherRow.IsSelected = isSelected;
                        anyChanged = true;
                    }
                }
            }
        }
        finally
        {
            _suppressSelectionUpdate = false;
        }

        if (anyChanged)
        {
            if (ChkShowSelectedOnly?.IsChecked == true)
                _nodesView.Refresh();
            UpdateSelectedCount();
            SyncActiveProfileSelectedNodes();
        }
        UpdateResultHeaderCheckBoxState();
    }

    private void UpdateResultFilterCount(int? precomputedVisibleCount = null)
    {
        if (LblResultFilterCount == null || _resultsView == null) return;
        if (string.IsNullOrWhiteSpace(TxtResultFilter?.Text) && string.IsNullOrWhiteSpace(TxtResultExclude?.Text))
        {
            LblResultFilterCount.Text = "";
            return;
        }
        int visibleCount = precomputedVisibleCount ?? _resultsView.Cast<object>().Count();
        LblResultFilterCount.Text = LocalizationService.Format("Label_FilterShowingFmt", visibleCount, ActiveResults.Count);
    }

    private void BtnClearResults_Click(object sender, RoutedEventArgs e)
    {
        if (_activeResultTab == null) return;
        if (ReferenceEquals(_activeResultTab, _runningTab))
        {
            WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_TabMeasuringCannotClose"), LocalizationService.Get("Title_Info"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ResetResultFilterCache();
        ActiveResults.Clear();
        _activeResultTab.Summary = "";
        _activeResultTab.IsSaved = true;
        LblSummary.Content = "";
        LblResultFilterCount.Text = "";
        SaveTabsSession();
    }

    private void BtnClearLog_Click(object sender, RoutedEventArgs e)
    {
        var answer = WindowCenteredDialog.Show(
            this,
            LocalizationService.Get("Dlg_ClearLogConfirm"),
            LocalizationService.Get("Dlg_ClearLogTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes) return;

        TxtLog.Clear();
        SettingsService.DeleteAllLogFiles();
    }

    private void GridResults_Sorting(object sender, DataGridSortingEventArgs e)
    {
        var grid = (DataGrid)sender;
        e.Handled = true;

        ListSortDirection? nextDirection = e.Column.SortDirection switch
        {
            null => ListSortDirection.Descending,
            ListSortDirection.Descending => ListSortDirection.Ascending,
            ListSortDirection.Ascending => null,
            _ => ListSortDirection.Descending
        };

        _currentSortColumn = nextDirection.HasValue ? e.Column : null;
        _currentSortDirection = nextDirection;

        UpdateSortHeaderIndicators(grid, e.Column, nextDirection);
        e.Column.SortDirection = nextDirection;
        ReapplyCurrentSort();
    }

    private void ReapplyCurrentSort()
    {
        if (_resultsView is not ListCollectionView view) return;

        view.SortDescriptions.Clear();
        if (_currentSortColumn != null &&
            _currentSortDirection.HasValue &&
            !string.IsNullOrEmpty(_currentSortColumn.SortMemberPath))
        {
            _currentSortColumn.SortDirection = _currentSortDirection;
            view.CustomSort = new ResultComparer(_currentSortColumn.SortMemberPath, _currentSortDirection.Value, ActiveResults);
        }
        else
        {
            view.CustomSort = null;
            view.Refresh();
        }
    }

    private void RefreshSortIfNeeded(ResultTabItem targetTab)
    {
        if (!ReferenceEquals(targetTab, _activeResultTab)) return;
        if (_resultsView is ListCollectionView { CustomSort: ResultComparer comparer } view)
        {
            comparer.RebuildCache();
            view.Refresh();
        }
    }

    private static void UpdateSortHeaderIndicators(DataGrid grid, DataGridColumn sortedColumn, ListSortDirection? direction)
    {
        foreach (var col in grid.Columns)
        {
            if (!ReferenceEquals(col, sortedColumn)) col.SortDirection = null;

            if (col.Header is string rawHeader)
            {
                string clean = rawHeader.TrimEnd(' ', '▲', '▼');
                col.Header = ReferenceEquals(col, sortedColumn) && direction.HasValue
                    ? $"{clean} {(direction.Value == ListSortDirection.Ascending ? "▲" : "▼")}"
                    : clean;
            }
        }
    }

    private IEnumerable<NodeItem> GetVisibleNodes() => _nodesView.Cast<NodeItem>();
    private IEnumerable<MeasureResult> GetVisibleResultRows() => _resultsView?.Cast<MeasureResult>() ?? ActiveResults;

    private void UpdateSelectedCount()
    {
        int visible = 0, selected = 0;
        foreach (var n in _nodes)
        {
            if (!MatchesNodeTextFilter(n)) continue;
            visible++;
            if (n.IsSelected) selected++;
        }
        LblSelectedCount.Text = LocalizationService.Format("Label_SelectedCountFmt", selected, visible);
        BtnStart.IsEnabled = !_isBusy && selected > 0 && _mihomo.IsRunning;
    }

    private void NodeItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suppressSelectionUpdate || e.PropertyName != nameof(NodeItem.IsSelected)) return;

        UpdateSelectedCount();
        SyncActiveProfileSelectedNodes();
        if (sender is NodeItem node)
        {
            foreach (var tab in _resultTabs)
            {
                foreach (var row in tab.Results)
                {
                    if (string.Equals(row.Node, node.Name, StringComparison.Ordinal))
                        row.IsSelected = node.IsSelected;
                }
            }
            UpdateResultHeaderCheckBoxState();
        }

        if (ChkShowSelectedOnly?.IsChecked == true)
            _ = Dispatcher.InvokeAsync(() => _nodesView.Refresh(), DispatcherPriority.Background);
    }

    private void ResultRowCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: MeasureResult row }) return;

        bool isChecked = row.IsSelected;
        var targetNodes = new HashSet<string>(StringComparer.Ordinal) { row.Node };

        if (GridResults.SelectedItems.Count > 1 && GridResults.SelectedItems.Contains(row))
        {
            foreach (var item in GridResults.SelectedItems)
            {
                if (item is MeasureResult selectedRow)
                    targetNodes.Add(selectedRow.Node);
            }
        }

        ApplyNodeSelectionBatch(targetNodes, isChecked);
    }

    private void ChkSelectAllResults_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox headerChk) return;
        bool targetState = headerChk.IsChecked == true;

        var visibleNodes = new HashSet<string>(
            GetVisibleResultRows().Select(r => r.Node),
            StringComparer.Ordinal);

        ApplyNodeSelectionBatch(visibleNodes, targetState);
    }

    private void SyncAllResultsFromNodeList()
    {
        if (_nodeMap.Count == 0) return;
        foreach (var tab in _resultTabs)
        {
            foreach (var row in tab.Results)
            {
                if (_nodeMap.TryGetValue(row.Node, out var node))
                    row.IsSelected = node.IsSelected;
            }
        }
        UpdateResultHeaderCheckBoxState();
    }

    private void UpdateResultHeaderCheckBoxState()
    {
        if (ChkSelectAllResults == null) return;
        var primaryRows = GetVisibleResultRows().Where(r => r.IsPrimaryRow).ToList();
        if (primaryRows.Count == 0)
        {
            ChkSelectAllResults.IsChecked = false;
            return;
        }
        int checkedCount = primaryRows.Count(r => r.IsSelected);
        ChkSelectAllResults.IsChecked = checkedCount == primaryRows.Count ? true : (checkedCount == 0 ? false : null);
    }

    private void SyncActiveProfileSelectedNodes()
    {
        if (_activeProfile == null || _nodes.Count == 0) return;
        _activeProfile.SelectedNodes = [.. _nodes.Where(n => n.IsSelected).Select(n => n.Name)];
    }

    // =========================================================================
    // タブ管理・JSON 保存/読込
    // =========================================================================

    private void InitializeResultTabs()
    {
        _resultTabs.Clear();
        var session = SettingsService.LoadTabsSession();

        if (session?.Tabs is { Count: > 0 })
        {
            foreach (var saved in session.Tabs)
            {
                var tab = new ResultTabItem
                {
                    Id = string.IsNullOrWhiteSpace(saved.Id) ? Guid.NewGuid().ToString("N")[..12] : saved.Id,
                    Title = string.IsNullOrWhiteSpace(saved.Title) ? LocalizationService.Get("Tab_DefaultTitle") : saved.Title,
                    TestModeTag = saved.TestModeTag ?? "",
                    TargetUrl = saved.TargetUrl ?? "",
                    Summary = saved.Summary ?? "",
                    CreatedAt = saved.CreatedAt,
                    IsDefaultEmpty = saved.IsDefaultEmpty && (saved.Results == null || saved.Results.Count == 0),
                    IsSaved = saved.IsSaved
                };
                if (saved.Results != null)
                {
                    foreach (var r in saved.Results)
                    {
                        if (r != null) tab.Results.Add(r);
                    }
                }
                _resultTabs.Add(tab);
            }

            var initial = _resultTabs.FirstOrDefault(t => t.Id == session.ActiveTabId) ?? _resultTabs[0];
            SwitchActiveResultTab(initial);
        }
        else
        {
            var initial = CreateDefaultEmptyTab();
            _resultTabs.Add(initial);
            SwitchActiveResultTab(initial);
        }
        SyncNodeIpv6BadgesFromResults();
    }

    private static ResultTabItem CreateDefaultEmptyTab() => new()
    {
        Title = LocalizationService.Get("Tab_DefaultTitle"),
        IsDefaultEmpty = true,
        IsSaved = true,
        CreatedAt = DateTime.Now
    };

    private void RefreshDefaultTabTitles()
    {
        var defaultTitle = LocalizationService.Get("Tab_DefaultTitle");
        foreach (var tab in _resultTabs)
        {
            if (tab.IsDefaultEmpty && tab.Results.Count == 0)
                tab.Title = defaultTitle;
        }
    }

    private ResultTabItem GetOrCreateTargetResultTab(string title, string modeTag, string targetUrl, string summary, DateTime createdAt, bool isSaved)
    {
        ResultTabItem tab;
        if (_resultTabs.Count == 1 && _resultTabs[0].IsDefaultEmpty && _resultTabs[0].Results.Count == 0)
        {
            tab = _resultTabs[0];
            tab.Results.Clear();
        }
        else
        {
            tab = new ResultTabItem();
            _resultTabs.Add(tab);
        }

        tab.Title = title;
        tab.TestModeTag = modeTag;
        tab.TargetUrl = targetUrl;
        tab.Summary = summary;
        tab.CreatedAt = createdAt;
        tab.IsDefaultEmpty = false;
        tab.IsSaved = isSaved;
        return tab;
    }

    private ResultTabItem PrepareTabForNewMeasurement(string modeTag, string modeLabel, string targetUrl)
    {
        var now = DateTime.Now;
        var tab = GetOrCreateTargetResultTab($"{modeLabel} ({now:HH:mm})", modeTag, targetUrl, "", now, isSaved: false);

        SwitchActiveResultTab(tab);
        UpdateResultIpColumnsVisibility(SettingsService.MeasureIpMode);
        TabScrollViewer?.ScrollToRightEnd();
        SaveTabsSession();
        return tab;
    }

    private void UpdateTabSummary(ResultTabItem tab, string summary)
    {
        tab.Summary = summary;
        if (ReferenceEquals(tab, _activeResultTab))
            LblSummary.Content = summary;
    }

    private void SwitchActiveResultTab(ResultTabItem? tab)
    {
        if (tab == null) return;

        if (_activeResultTab != null)
            _activeResultTab.Results.CollectionChanged -= Results_CollectionChanged;

        ResetResultFilterCache();

        _activeResultTab = tab;
        _activeResultTab.Results.CollectionChanged += Results_CollectionChanged;

        _suppressTabSelectionChanged = true;
        try
        {
            ListResultTabs.SelectedItem = tab;
        }
        finally
        {
            _suppressTabSelectionChanged = false;
        }

        GridResults.ItemsSource = tab.Results;
        _resultsView = CollectionViewSource.GetDefaultView(tab.Results);
        _resultsView.Filter = FilterMeasureResult;

        ReapplyCurrentSort();
        LblSummary.Content = tab.Summary;
        UpdateResultIpColumnsVisibility();

        if (ActiveResults.Count > 0 &&
            (!string.IsNullOrWhiteSpace(TxtResultFilter?.Text) || !string.IsNullOrWhiteSpace(TxtResultExclude?.Text)))
        {
            FlushResultFilterAndSyncSelection();
        }
        else
        {
            UpdateResultHeaderCheckBoxState();
            UpdateResultFilterCount();
        }
    }

    private void Results_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add &&
            _resultsView is ListCollectionView { CustomSort: ResultComparer comparer })
        {
            comparer.RebuildCache();
        }

        bool hasFilter = !string.IsNullOrWhiteSpace(TxtResultFilter?.Text) ||
                         !string.IsNullOrWhiteSpace(TxtResultExclude?.Text);
        if (hasFilter)
        {
            _lastResultFilterKey = "";
            _resultFilterDebounceTimer?.Stop();
            _resultFilterDebounceTimer?.Start();
        }
        else
        {
            UpdateResultFilterCount();
        }
    }

    private void SaveTabsSession()
    {
        if (_resultTabs.Count == 0) return;

        var session = new TabsSessionData
        {
            ActiveTabId = _activeResultTab?.Id,
            Tabs = [.. _resultTabs.Select(t => new SavedTabState
            {
                Id = t.Id,
                Title = t.Title,
                TestModeTag = t.TestModeTag,
                TargetUrl = t.TargetUrl,
                Summary = t.Summary,
                CreatedAt = t.CreatedAt,
                IsDefaultEmpty = t.IsDefaultEmpty,
                IsSaved = t.IsSaved,
                Results = [.. t.Results]
            })]
        };
        SettingsService.SaveTabsSession(session);
    }

    private void ListResultTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTabSelectionChanged) return;
        if (ListResultTabs.SelectedItem is ResultTabItem selected && !ReferenceEquals(selected, _activeResultTab))
        {
            SwitchActiveResultTab(selected);
            SaveTabsSession();
        }
    }

    private void TabScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (TabScrollViewer == null) return;
        if (e.Delta > 0) TabScrollViewer.LineLeft();
        else TabScrollViewer.LineRight();
        e.Handled = true;
    }

    private void ResultTab_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ResultTabItem tab }) return;

        if (e.ChangedButton == MouseButton.Middle)
        {
            e.Handled = true;
            CloseTabWithPrompt(tab);
            return;
        }

        if (e.ChangedButton == MouseButton.Left && _resultTabs.Count > 1)
        {
            DependencyObject? dep = e.OriginalSource as DependencyObject;
            while (dep != null && !ReferenceEquals(dep, sender))
            {
                if (dep is Button) return;
                dep = VisualTreeHelper.GetParent(dep);
            }

            _tabDragStartPoint = e.GetPosition(ListResultTabs);
            _draggingTab = tab;
            _isDraggingTab = false;
        }
    }

    private void ResultTab_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingTab == null || e.LeftButton != MouseButtonState.Pressed) return;

        Point pos = e.GetPosition(ListResultTabs);
        if (!_isDraggingTab)
        {
            if (Math.Abs(pos.X - _tabDragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance)
                return;

            _isDraggingTab = true;
            if (sender is UIElement el) el.CaptureMouse();
        }

        int oldIndex = _resultTabs.IndexOf(_draggingTab);
        if (oldIndex < 0) return;

        for (int i = 0; i < _resultTabs.Count; i++)
        {
            if (i == oldIndex) continue;
            if (ListResultTabs.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container)
                continue;

            Point topLeft = container.TranslatePoint(new Point(0, 0), ListResultTabs);
            double midX = topLeft.X + container.ActualWidth / 2.0;

            if ((i > oldIndex && pos.X > midX) || (i < oldIndex && pos.X < midX))
            {
                _suppressTabSelectionChanged = true;
                try
                {
                    _resultTabs.Move(oldIndex, i);
                    ListResultTabs.SelectedItem = _draggingTab;
                }
                finally
                {
                    _suppressTabSelectionChanged = false;
                }
                break;
            }
        }
    }

    private void ResultTab_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingTab)
        {
            if (sender is UIElement el && el.IsMouseCaptured)
                el.ReleaseMouseCapture();
            SaveTabsSession();
        }

        _draggingTab = null;
        _isDraggingTab = false;
    }

    private void BtnCloseTab_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { CommandParameter: ResultTabItem tab })
            CloseTabWithPrompt(tab);
    }

    private void ResultTab_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ResultTabItem tab, ContextMenu: ContextMenu menu })
            return;

        int idx = _resultTabs.IndexOf(tab);
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            switch (item.Name)
            {
                case "MenuTabClose":
                    item.IsEnabled = !ReferenceEquals(tab, _runningTab);
                    break;
                case "MenuTabCloseOthers":
                    item.IsEnabled = _resultTabs.Count > 1;
                    break;
                case "MenuTabCloseToRight":
                    item.IsEnabled = idx >= 0 && idx < _resultTabs.Count - 1;
                    break;
            }
        }
    }

    private void TabMenuClose_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { CommandParameter: ResultTabItem tab })
            CloseTabWithPrompt(tab);
    }

    private void TabMenuCloseOthers_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { CommandParameter: ResultTabItem keepTab })
            CloseMultipleTabs([.. _resultTabs.Where(t => !ReferenceEquals(t, keepTab))], keepTab);
    }

    private void TabMenuCloseToRight_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { CommandParameter: ResultTabItem baseTab }) return;
        int idx = _resultTabs.IndexOf(baseTab);
        if (idx >= 0 && idx < _resultTabs.Count - 1)
            CloseMultipleTabs([.. _resultTabs.Skip(idx + 1)], baseTab);
    }

    private void CloseMultipleTabs(List<ResultTabItem> targets, ResultTabItem keepTab)
    {
        foreach (var target in targets)
        {
            if (ReferenceEquals(target, _runningTab))
            {
                WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_TabMeasuringCannotClose"), LocalizationService.Get("Title_Info"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                continue;
            }
            if (!CloseTabWithPrompt(target)) break;
        }

        if (_resultTabs.Contains(keepTab))
            SwitchActiveResultTab(keepTab);
        SaveTabsSession();
    }

    private bool CloseTabWithPrompt(ResultTabItem tab)
    {
        if (ReferenceEquals(tab, _runningTab))
        {
            WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_TabMeasuringCannotClose"), LocalizationService.Get("Title_Info"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        if (tab.Results.Count > 0 && !tab.IsSaved)
        {
            var answer = WindowCenteredDialog.Show(
                this,
                LocalizationService.Format("Dlg_CloseTabSavePromptFmt", tab.Title),
                LocalizationService.Get("Dlg_CloseTabSaveTitle"),
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (answer == MessageBoxResult.Cancel) return false;
            if (answer == MessageBoxResult.Yes && !SaveTabResultWithDialog(tab)) return false;
        }

        int oldIndex = _resultTabs.IndexOf(tab);
        if (oldIndex < 0) return true;

        bool wasActive = ReferenceEquals(tab, _activeResultTab);
        if (wasActive)
            tab.Results.CollectionChanged -= Results_CollectionChanged;

        _resultTabs.RemoveAt(oldIndex);

        if (_resultTabs.Count == 0)
        {
            var fresh = CreateDefaultEmptyTab();
            _resultTabs.Add(fresh);
            SwitchActiveResultTab(fresh);
        }
        else if (wasActive)
        {
            SwitchActiveResultTab(_resultTabs[Math.Min(oldIndex, _resultTabs.Count - 1)]);
        }

        SaveTabsSession();
        return true;
    }

    private bool SaveTabResultWithDialog(ResultTabItem tab)
    {
        var dlg = new SaveFileDialog
        {
            Title = LocalizationService.Get("Dlg_SaveResultTitle"),
            Filter = LocalizationService.Get("Dlg_JsonFilter"),
            FileName = $"mc2checker_{DateTime.Now:yyyy-MM-dd}.json",
            DefaultExt = ".json"
        };

        if (WindowCenteredDialog.ShowCommonDialogCentered(dlg, this) != true) return false;

        try
        {
            var fileData = new SavedResultFile
            {
                Title = tab.Title,
                TestModeTag = tab.TestModeTag,
                TargetUrl = tab.TargetUrl,
                Summary = tab.Summary,
                SavedAt = DateTime.Now,
                Results = [.. tab.Results]
            };

            SettingsService.SaveResultFile(dlg.FileName, fileData);
            tab.IsSaved = true;

            LblStatus.Content = LocalizationService.Format("Status_ResultSavedFmt", Path.GetFileName(dlg.FileName));
            AppendLog(LocalizationService.Format("Log_ResultSavedFmt", dlg.FileName, fileData.Results.Count));
            return true;
        }
        catch (Exception ex)
        {
            var msg = LocalizationService.Format("Log_ResultSaveErrFmt", ex.Message);
            AppendLog(msg);
            WindowCenteredDialog.Show(this, msg, LocalizationService.Get("Title_Error"), MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private void BtnLoadResults_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = LocalizationService.Get("Dlg_LoadResultTitle"),
            Filter = LocalizationService.Get("Dlg_JsonFilter"),
            Multiselect = true
        };

        if (WindowCenteredDialog.ShowCommonDialogCentered(dlg, this) != true) return;

        foreach (var filePath in dlg.FileNames)
        {
            if (!SettingsService.TryLoadResultFile(filePath, out var loaded) || loaded == null)
            {
                AppendLog(LocalizationService.Format("Log_ResultLoadErrFmt", Path.GetFileName(filePath)));
                WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_InvalidResultFormat"),
                    LocalizationService.Get("Title_Error"), MessageBoxButton.OK, MessageBoxImage.Error);
                continue;
            }

            var tabTitle = !string.IsNullOrWhiteSpace(loaded.Title)
                ? loaded.Title
                : Path.GetFileNameWithoutExtension(filePath);

            var targetTab = GetOrCreateTargetResultTab(
                tabTitle, loaded.TestModeTag ?? "", loaded.TargetUrl ?? "", loaded.Summary ?? "", loaded.SavedAt, isSaved: true);

            foreach (var r in loaded.Results)
                targetTab.Results.Add(r);

            SwitchActiveResultTab(targetTab);
            TabScrollViewer?.ScrollToRightEnd();

            LblStatus.Content = LocalizationService.Format("Status_ResultLoadedFmt", Path.GetFileName(filePath), loaded.Results.Count);
            AppendLog(LocalizationService.Format("Log_ResultLoadedFmt", filePath, loaded.Results.Count));
        }

        SyncNodeIpv6BadgesFromResults();
        SaveTabsSession();
    }

    // =========================================================================
    // テストモード・閾値・IP 列表示・ツール操作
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

        if (colorChanged) GridResults?.Items.Refresh();
    }

    private void TxtThresholdOrTimeout_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_isLoadingSettings) return;

        int timeout = int.TryParse(TxtMeasureTimeout?.Text, out int t) && t >= 500 ? t : 5000;
        int yellow = int.TryParse(TxtYellowThreshold?.Text, out int y) && y > 0 ? y : 400;
        int red = int.TryParse(TxtRedThreshold?.Text, out int r) && r > yellow ? r : Math.Max(800, yellow + 100);

        SettingsService.MeasureTimeoutMs = timeout;
        SettingsService.YellowThresholdMs = yellow;
        SettingsService.RedThresholdMs = red;

        _isLoadingSettings = true;
        try
        {
            if (TxtMeasureTimeout != null) TxtMeasureTimeout.Text = timeout.ToString();
            if (TxtYellowThreshold != null) TxtYellowThreshold.Text = yellow.ToString();
            if (TxtRedThreshold != null) TxtRedThreshold.Text = red.ToString();
        }
        finally
        {
            _isLoadingSettings = false;
        }

        GridResults?.Items.Refresh();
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

    private void UpdateResultIpColumnsVisibility(string? overrideMode = null)
    {
        if (ColGridIpv4 == null || ColGridIpv4Latency == null || ColGridIpv6 == null || ColGridIpv6Latency == null)
            return;

        bool showIpv4, showIpv6;
        if (!string.IsNullOrEmpty(overrideMode))
        {
            showIpv4 = overrideMode != "IPV6";
            showIpv6 = overrideMode != "IPV4";
        }
        else if (ActiveResults.Count > 0)
        {
            bool hasIpv4 = ActiveResults.Any(r => (!string.IsNullOrWhiteSpace(r.Ipv4) && r.Ipv4 != "-") || r.Ipv4LatencyMs.HasValue);
            bool hasIpv6 = ActiveResults.Any(r => (!string.IsNullOrWhiteSpace(r.Ipv6) && r.Ipv6 != "-") || r.Ipv6LatencyMs.HasValue);

            if (hasIpv4 || hasIpv6)
            {
                showIpv4 = hasIpv4;
                showIpv6 = hasIpv6;
            }
            else
            {
                showIpv4 = SettingsService.MeasureIpMode != "IPV6";
                showIpv6 = SettingsService.MeasureIpMode != "IPV4";
            }
        }
        else
        {
            showIpv4 = SettingsService.MeasureIpMode != "IPV6";
            showIpv6 = SettingsService.MeasureIpMode != "IPV4";
        }

        ColGridIpv4.Visibility = showIpv4 ? Visibility.Visible : Visibility.Collapsed;
        ColGridIpv4.Width = showIpv4 ? new DataGridLength(125) : new DataGridLength(0);

        ColGridIpv4Latency.Visibility = showIpv4 ? Visibility.Visible : Visibility.Collapsed;
        ColGridIpv4Latency.Width = showIpv4 ? new DataGridLength(75) : new DataGridLength(0);

        ColGridIpv6.Visibility = showIpv6 ? Visibility.Visible : Visibility.Collapsed;
        ColGridIpv6.Width = showIpv6 ? new DataGridLength(210) : new DataGridLength(0);

        ColGridIpv6Latency.Visibility = showIpv6 ? Visibility.Visible : Visibility.Collapsed;
        ColGridIpv6Latency.Width = showIpv6 ? new DataGridLength(75) : new DataGridLength(0);

        GridResults?.UpdateLayout();
    }

    private void CmbTestMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateTestModeUi();

    private void UpdateTestModeUi()
    {
        if (TxtTargetUrl == null || CmbTestMode.SelectedItem is not ComboBoxItem item) return;
        var mode = item.Tag?.ToString() ?? "PING_204";

        (string? defaultUrl, bool isReadOnly) = mode switch
        {
            "PING_204" => (DefaultPing204Url, false),
            "YT_BOTH" => (DefaultYtVideoUrl, false),
            "YT_REGION" => (DefaultYtRegionUrl, true),
            "GITHUB" => (DefaultGitHubUrl, false),
            "TWITTER" => (DefaultTwitterUrl, false),
            "CLOUDFLARE" => (DefaultCloudflareUrl, false),
            "GEMINI" => (DefaultGeminiUrl, true),
            "GOOGLE_SPEED" => (DefaultGoogleSpeedUrl, false),
            "TELEGRAM" => (DefaultTelegramUrl, false),
            _ => (null, false)
        };

        if (defaultUrl != null)
        {
            TxtTargetUrl.Text = defaultUrl;
        }
        else if (TxtTargetUrl.Text is DefaultPing204Url or DefaultYtVideoUrl or DefaultGitHubUrl
            or DefaultCloudflareUrl or DefaultYtRegionUrl or DefaultGeminiUrl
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
            allowIpv4 = false;
            allowIpv6 = false;
            allowDual = true;
        }
        else if (mode is "GITHUB" or "TWITTER")
        {
            allowIpv4 = true;
            allowIpv6 = false;
            allowDual = false;
        }
        else
        {
            allowIpv4 = true;
            allowIpv6 = true;
            allowDual = true;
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
        var dlg = new OpenFileDialog
        {
            Title = LocalizationService.Get(titleKey),
            Filter = LocalizationService.Get("Dlg_ExeFilter")
        };
        if (WindowCenteredDialog.ShowCommonDialogCentered(dlg, this) == true)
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
            WindowCenteredDialog.Show(this, msg, LocalizationService.Get("Title_Error"), MessageBoxButton.OK, MessageBoxImage.Error);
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
        AppendLog(LocalizationService.Format("Log_DownloadingToolFmt", toolName));
        int logPos = TxtLog.Text.TrimEnd('\r', '\n').Length;
        bool active = true;
        double downloadedMb = 0;

        try
        {
            string path = await downloader(ct, (curMbs, mb, elapsed) =>
            {
                downloadedMb = mb;
                string speedText = $"{FormatDownloadSpeed(curMbs)} ({mb:F1} MB / {elapsed:F1}s)";
                UpdateLogSuffix(logPos, speedText, () => active);
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (active) LblStatus.Content = $"{toolName}: {speedText}";
                });
            });

            active = false;
            UpdateLogSuffix(logPos, LocalizationService.Format("Log_DownloadToolDoneFmt", downloadedMb));
            return path;
        }
        catch (OperationCanceledException)
        {
            active = false;
            UpdateLogSuffix(logPos, LocalizationService.Get("Status_RowCancelled"));
            throw;
        }
        catch
        {
            active = false;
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
            var result = WindowCenteredDialog.Show(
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
        if (BtnLoadResults != null) BtnLoadResults.IsEnabled = !busy;
        if (CmbLanguage != null) CmbLanguage.IsEnabled = !busy;
        UpdateSelectedCount();
    }

    private void SetRunningState(bool running)
    {
        SetUiBusy(running);
        BtnCancel.IsEnabled = running;
    }

    // =========================================================================
    // ログ・ダイアログ・ルーター操作
    // =========================================================================

    private void AppendLog(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        TxtLog.AppendText(line + Environment.NewLine);
        if (TxtLog.Text.Length > MaxDisplayLogChars + 30_000)
        {
            TxtLog.Text = TxtLog.Text[^MaxDisplayLogChars..];
        }
        TxtLog.ScrollToEnd();
        SettingsService.AppendDailyLogLine(line);
    }

    private void UpdateLogSuffix(int startIndex, string suffix, Func<bool>? isActive = null)
    {
        void Apply()
        {
            if (isActive != null && !isActive()) return;
            string trimmed = TxtLog.Text.TrimEnd('\r', '\n');
            if (startIndex >= 0 && startIndex <= trimmed.Length)
            {
                TxtLog.Select(startIndex, trimmed.Length - startIndex);
                TxtLog.SelectedText = suffix;
                TxtLog.CaretIndex = TxtLog.Text.Length;
                TxtLog.ScrollToEnd();

                if (isActive == null)
                {
                    var allTrimmed = TxtLog.Text.TrimEnd('\r', '\n');
                    int lastNl = allTrimmed.LastIndexOf('\n');
                    string lastLine = lastNl >= 0 ? allTrimmed[(lastNl + 1)..].TrimEnd('\r') : allTrimmed;
                    SettingsService.ReplaceLastDailyLogLine(lastLine);
                }
            }
        }

        if (Dispatcher.CheckAccess())
            Apply();
        else
            _ = Dispatcher.InvokeAsync(Apply);
    }

    private static string FormatDownloadSpeed(double speedMbs)
        => speedMbs >= 1.0 ? $"{speedMbs:F2} MB/s" : $"{speedMbs * 1024.0:F1} KB/s";

    private string FormatCompletionLog(string baseMessage, ObservableCollection<MeasureResult>? targetResults = null)
    {
        var list = targetResults ?? ActiveResults;
        double totalMb = 0;
        for (int i = 0; i < list.Count; i++) totalMb += list[i].TotalMb ?? 0.0;
        if (totalMb <= 0) return baseMessage;

        return totalMb >= 1024.0
            ? LocalizationService.Format("Log_TotalTrafficGbFmt", baseMessage, totalMb, totalMb / 1024.0)
            : LocalizationService.Format("Log_TotalTrafficMbFmt", baseMessage, totalMb);
    }

    private TelegramConfig? LoadOrPromptTelegramConfig()
    {
        var saved = SettingsService.LoadTelegramConfig();
        if (saved != null) return saved;

        var entered = PromptTelegramConfig();
        if (entered == null) return null;

        try
        {
            SettingsService.SaveTelegramConfig(entered);
            AppendLog(LocalizationService.Format("Log_TgConfigSavedFmt", SettingsService.TgConfigPath));
        }
        catch (Exception ex)
        {
            AppendLog(LocalizationService.Format("Log_TgConfigSaveErrFmt", ex.Message));
        }
        return entered;
    }

    private TelegramConfig? PromptTelegramConfig()
    {
        var win = new Window
        {
            Title = LocalizationService.Get("Tg_SetupTitle"),
            Width = 420,
            Height = 265,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = WindowCenteredDialog.BgBrush,
            Foreground = Brushes.White
        };
        win.SourceInitialized += (_, _) => WindowCenteredDialog.ApplyDarkTitleBar(win);

        var panel = new StackPanel { Margin = new Thickness(16) };
        TextBox AddInput(string labelKey, string hintKey)
        {
            panel.Children.Add(new TextBlock { Text = LocalizationService.Get(labelKey), Margin = new Thickness(0, 0, 0, 3) });
            var tb = new TextBox
            {
                ToolTip = LocalizationService.Get(hintKey),
                Background = WindowCenteredDialog.InputBgBrush,
                Foreground = Brushes.White,
                CaretBrush = Brushes.White,
                BorderBrush = WindowCenteredDialog.BorderBrushDark,
                Padding = new Thickness(5, 3, 5, 3),
                Margin = new Thickness(0, 0, 0, 10)
            };
            panel.Children.Add(tb);
            return tb;
        }

        var tbApiId = AddInput("Tg_ApiIdLabel", "Tg_ApiIdHint");
        var tbApiHash = AddInput("Tg_ApiHashLabel", "Tg_ApiHashHint");
        var tbPhone = AddInput("Tg_PhoneLabel", "Tg_PhoneHint");

        var btnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 4, 0, 0) };
        var btnCancel = new Button { Content = LocalizationService.Get("Tg_BtnCancel"), Width = 85, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var btnOk = new Button { Content = LocalizationService.Get("Tg_BtnSaveStart"), Width = 100, IsDefault = true };

        TelegramConfig? result = null;
        btnOk.Click += (_, _) =>
        {
            var id = tbApiId.Text.Trim();
            var hash = tbApiHash.Text.Trim();
            var phone = tbPhone.Text.Trim();
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(hash) || string.IsNullOrEmpty(phone))
            {
                WindowCenteredDialog.Show(win, LocalizationService.Get("Tg_FillAllFields"), LocalizationService.Get("Title_Info"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            result = new TelegramConfig(id, hash, phone);
            win.DialogResult = true;
            win.Close();
        };

        btnPanel.Children.Add(btnCancel);
        btnPanel.Children.Add(btnOk);
        panel.Children.Add(btnPanel);
        win.Content = panel;
        return win.ShowDialog() == true ? result : null;
    }

    private string? PromptInput(string title, string message)
    {
        var win = new Window
        {
            Title = title,
            Width = 380,
            Height = 155,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = WindowCenteredDialog.BgBrush,
            Foreground = Brushes.White
        };
        win.SourceInitialized += (_, _) => WindowCenteredDialog.ApplyDarkTitleBar(win);

        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = message, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap });
        var tb = new TextBox { Padding = new Thickness(4, 2, 4, 2), Margin = new Thickness(0, 0, 0, 10) };
        panel.Children.Add(tb);
        var btn = new Button { Content = "OK", Width = 80, HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true };
        btn.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        panel.Children.Add(btn);
        win.Content = panel;
        return win.ShowDialog() == true ? tb.Text.Trim() : null;
    }

    private void GridResults_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var dep = e.OriginalSource as DependencyObject;
        while (dep != null && dep is not DataGridRow)
            dep = VisualTreeHelper.GetParent(dep);

        if (dep is DataGridRow row)
            GridResults.SelectedItem = row.Item;
    }

    private async void MenuAssignRouterGroup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string groupName } menuItem) return;
        if (GridResults.SelectedItem is not MeasureResult selectedResult)
        {
            WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_SelectRowRightClick"), LocalizationService.Get("Title_Info"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var baseUrl = TxtRouterApiUrl.Text.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl))
        {
            WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_MissingRouterUrl"), LocalizationService.Get("Title_Info"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var parentRow = selectedResult.SubOrder == 0
            ? selectedResult
            : (ActiveResults.FirstOrDefault(r => r.Index == selectedResult.Index && r.SubOrder == 0) ?? selectedResult);
        var label = menuItem.Header?.ToString() ?? groupName;

        try
        {
            var res = await RouterApiService.AssignNodeAsync(baseUrl, TxtRouterSecret.Text.Trim(), groupName, parentRow.Node);

            if (res.StatusCode == HttpStatusCode.Unauthorized)
            {
                WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_RouterAuth401"), LocalizationService.Get("Title_Warning"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (res.StatusCode == HttpStatusCode.NotFound)
            {
                WindowCenteredDialog.Show(this, LocalizationService.Format("Dlg_RouterGroupNotFoundFmt", groupName), LocalizationService.Get("Title_Warning"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (res.StatusCode == HttpStatusCode.BadRequest)
            {
                var sampleHint = res.GroupNodes.Count > 0
                    ? LocalizationService.Format("Dlg_RouterNodeSampleHeaderFmt", groupName, res.GroupNodes.Count) + string.Join("\n• ", res.GroupNodes.Take(5))
                    : "";
                WindowCenteredDialog.Show(this, LocalizationService.Format("Dlg_RouterNodeNotFoundFmt", groupName, parentRow.Node, res.ErrorBody, sampleHint),
                    LocalizationService.Get("Title_Warning"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var matchedGroup = _routerGroups.FirstOrDefault(g =>
                string.Equals(g.GroupName, groupName, StringComparison.OrdinalIgnoreCase) ||
                g.GroupName.EndsWith(" " + groupName, StringComparison.OrdinalIgnoreCase));

            if (matchedGroup != null)
            {
                _isLoadingRouterGroups = true;
                try
                {
                    matchedGroup.CurrentNode = res.ResolvedNode;
                    LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterSwitchedFmt", matchedGroup.GroupName, res.ResolvedNode);
                }
                finally { _isLoadingRouterGroups = false; }
            }

            LblStatus.Content = LocalizationService.Format("Status_RouterAssignDoneFmt", label, groupName, res.ResolvedNode);
            AppendLog(LocalizationService.Format("Log_RouterAssignFmt", label, groupName, res.ResolvedNode));
        }
        catch (Exception ex)
        {
            AppendLog(LocalizationService.Format("Log_RouterAssignErrFmt", groupName, ex.Message));
            WindowCenteredDialog.Show(this, LocalizationService.Format("Dlg_RouterConnErrFmt", ex.Message), LocalizationService.Get("Title_Error"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void BtnRefreshRouterGroups_Click(object sender, RoutedEventArgs e)
        => await LoadRouterProxyGroupsAsync();

    private async Task LoadRouterProxyGroupsAsync()
    {
        var baseUrl = TxtRouterApiUrl.Text.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl))
        {
            LblRouterGroupStatus.Text = LocalizationService.Get("Status_RouterNoUrl");
            return;
        }

        _isLoadingRouterGroups = true;
        LblRouterGroupStatus.Text = LocalizationService.Get("Status_RouterFetching");
        try
        {
            var list = await RouterApiService.FetchProxyGroupsAsync(baseUrl, TxtRouterSecret.Text.Trim());
            _routerGroups.Clear();
            foreach (var item in list) _routerGroups.Add(item);
            LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterFetched", _routerGroups.Count);
        }
        catch (Exception ex)
        {
            LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterFetchFailFmt", ex.Message);
        }
        finally
        {
            _isLoadingRouterGroups = false;
        }
    }

    private async void CmbRouterGroupNode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingRouterGroups || e.RemovedItems.Count == 0) return;
        if (sender is not ComboBox { DataContext: RouterProxyGroupItem item }) return;
        if (!item.IsSelectable || string.IsNullOrEmpty(item.CurrentNode)) return;

        var baseUrl = TxtRouterApiUrl.Text.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl)) return;

        try
        {
            await RouterApiService.SwitchGroupNodeAsync(baseUrl, TxtRouterSecret.Text.Trim(), item.GroupName, item.CurrentNode);
            LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterSwitchedFmt", item.GroupName, item.CurrentNode);
            AppendLog(LocalizationService.Format("Log_RouterGroupSwitchFmt", item.GroupName, item.CurrentNode));
        }
        catch (Exception ex)
        {
            LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterSwitchFailFmt", ex.Message);
        }
    }

    /// <summary>スレッドプールをブロックしない非同期一時停止ゲート。</summary>
    private sealed class AsyncPauseGate
    {
        private volatile TaskCompletionSource _tcs = CreateCompleted();

        private static TaskCompletionSource CreateCompleted()
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs.TrySetResult();
            return tcs;
        }

        public void Pause()
        {
            if (_tcs.Task.IsCompleted)
                _tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void Resume() => _tcs.TrySetResult();

        public Task WaitAsync(CancellationToken ct)
        {
            var task = _tcs.Task;
            return task.IsCompleted ? Task.CompletedTask : task.WaitAsync(ct);
        }
    }
}