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
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Threading;

namespace MC2CheckerGui;

/// <summary>メインウィンドウの初期化・設定適用・UI 状態・ログ管理。</summary>
public partial class MainWindow : Window
{
    private const long GitHubMaxBytes = 5 * 1024 * 1024;
    private const long CloudflareMaxBytes = 3 * 1024 * 1024;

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
    private readonly ObservableCollection<SubscriptionProfile> _profiles = new();
    private readonly ObservableCollection<NodeItem> _nodes = new();

    private readonly DispatcherTimer _profileTimeTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private ToolDownloadService.GitHubReleaseInfo? _latestMihomoRelease;
    private ToolDownloadService.GitHubReleaseInfo? _latestYtDlpRelease;
    private SubscriptionProfile? _activeProfile;
    private ICollectionView? _nodesView;
    private ICollectionView? _resultsView;
    private CancellationTokenSource? _cts;
    private readonly ManualResetEventSlim _pauseEvent = new(true);
    private bool _isAbortDialogOpen;
    private bool _isLoadingSettings;
    private bool _isBusy;
    private bool _suppressSelectionUpdate;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public MainWindow()
    {
        InitializeComponent();
        LocalizationService.EnsureCacheInitialized();

        ListRouterGroups.ItemsSource = _routerGroups;
        ListProfiles.ItemsSource = _profiles;
        ListNodes.ItemsSource = _nodes;
        ListResultTabs.ItemsSource = _resultTabs;

        var pastLogs = SettingsService.CleanupAndLoadAllLogs();
        if (!string.IsNullOrEmpty(pastLogs))
        {
            TxtLog.Text = pastLogs;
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

        _profileTimeTimer.Tick += (_, _) => RefreshProfileRelativeTimes();
        _profileTimeTimer.Start();

        SourceInitialized += (_, _) => EnableDarkTitleBar();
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

    private void EnableDarkTitleBar()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = 1;
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
    }

    private void BtnApplyLanguage_Click(object sender, RoutedEventArgs e)
    {
        if (CmbLanguage?.SelectedItem is ComboBoxItem { Tag: string langCode })
        {
            LocalizationService.SetLanguage(langCode);
            RefreshDataGridHeaders();
            RefreshDefaultTabTitles();
            RefreshProfileRelativeTimes();
            RefreshToolsUpdatedDisplay();
            UpdateSelectedCount();
            UpdateResultFilterCount();
            SaveSettings();
        }
    }

    /// <summary>mihomo.exe と yt-dlp.exe の取得日時をボタン表示とツールチップに反映する。</summary>
    /// <summary>起動時に GitHub から mihomo と yt-dlp の最新リリースを確認し、更新があれば NEW を表示する。</summary>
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
        catch
        {
            // オフライン・レート制限時は静かにスキップ
        }

        await Dispatcher.InvokeAsync(RefreshToolsUpdatedDisplay);
    }

    /// <summary>mihomo.exe と yt-dlp.exe の GitHub リリース日付・バージョンと NEW 通知を UI に反映する。</summary>
    private void RefreshToolsUpdatedDisplay()
    {
        if (LblMihomoInfo == null || LblYtDlpInfo == null) return;

        var meta = ToolDownloadService.LoadMetadata();

        // Mihomo 表示
        var mihomoResolved = ToolDownloadService.ResolveExecutablePath(TxtMihomoPath?.Text.Trim() ?? "");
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

        // yt-dlp 表示（未配置の場合は何も表示しない）
        var ytdlpResolved = ToolDownloadService.ResolveYtDlpExecutablePath(TxtYtDlpPath?.Text.Trim() ?? "");
        if (ytdlpResolved != null && File.Exists(ytdlpResolved))
        {
            DateTime releaseDate = meta.YtDlp?.ReleaseDate ?? File.GetLastWriteTime(ytdlpResolved);
            string verPart = !string.IsNullOrWhiteSpace(meta.YtDlp?.Version) ? $"{meta.YtDlp.Version} · " : "";
            LblYtDlpInfo.Text = $"{verPart}{releaseDate:yyyy-MM-dd}";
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

    private void RefreshProfileRelativeTimes()
    {
        foreach (var p in _profiles) p.RefreshRelativeTime();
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

    private void LoadSettings()
    {
        _isLoadingSettings = true;
        try
        {
            var data = SettingsService.LoadAppSettings();

            string langCode = !string.IsNullOrWhiteSpace(data?.Language) ? data.Language : "ja";
            var langItem = CmbLanguage.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(i => string.Equals(i.Tag?.ToString(), langCode, StringComparison.OrdinalIgnoreCase));
            if (langItem != null)
                CmbLanguage.SelectedItem = langItem;
            LocalizationService.SetLanguage(langCode);

            if (!string.IsNullOrWhiteSpace(data?.SelectedTestModeTag))
            {
                var modeItem = CmbTestMode.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(i => string.Equals(i.Tag?.ToString(), data.SelectedTestModeTag, StringComparison.OrdinalIgnoreCase));
                if (modeItem != null)
                    CmbTestMode.SelectedItem = modeItem;
            }
            CmbTestMode_SelectionChanged(CmbTestMode, null!);

            if (data != null && !TxtTargetUrl.IsReadOnly && !string.IsNullOrWhiteSpace(data.CustomTargetUrl))
            {
                TxtTargetUrl.Text = data.CustomTargetUrl;
            }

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
            if (data.Profiles != null && data.Profiles.Count > 0)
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

            if (!string.IsNullOrWhiteSpace(data.MihomoPath)) TxtMihomoPath.Text = data.MihomoPath;
            if (!string.IsNullOrWhiteSpace(data.YtDlpPath)) TxtYtDlpPath.Text = data.YtDlpPath;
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
            }
            if (ChkShowSelectedOnly != null)
                ChkShowSelectedOnly.IsChecked = data.ShowSelectedNodesOnly;
            if (ChkShowIpv4Only != null)
                ChkShowIpv4Only.IsChecked = data.ShowIpv4BadgeOnly;
            if (ChkShowIpv6Only != null)
                ChkShowIpv6Only.IsChecked = data.ShowIpv6BadgeOnly;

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
            Profiles = _profiles.ToList(),
            ActiveProfileId = _activeProfile?.Id,
            MihomoPath = TxtMihomoPath.Text.Trim(),
            YtDlpPath = TxtYtDlpPath.Text.Trim(),
            RouterApiUrl = TxtRouterApiUrl.Text.Trim(),
            RouterSecret = TxtRouterSecret.Text.Trim(),
            Language = (CmbLanguage.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "ja",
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

        if (CmbTestMode.SelectedItem is ComboBoxItem { Tag: string tag })
            data.SelectedTestModeTag = tag;

        foreach (var col in GridResults.Columns)
        {
            if (col.Header is string h && col.ActualWidth > 0)
                data.ResultColumnWidths[h.TrimEnd(' ', '▲', '▼', '↑', '↓')] = col.ActualWidth;
        }

        SettingsService.SaveAppSettings(data);
    }

    private void CmbUpdateInterval_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbUpdateInterval?.SelectedItem is ComboBoxItem { Tag: string tagStr } &&
            int.TryParse(tagStr, out int ms) && ms > 0)
        {
            SettingsService.UiUpdateIntervalMs = ms;
            if (!_isLoadingSettings) SaveSettings();
        }
    }

    private async void RbMeasureIpMode_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsChecked: true, Tag: string mode }) return;
        SettingsService.MeasureIpMode = mode;
        UpdateResultIpColumnsVisibility();

        if (_isLoadingSettings) return;

        SaveSettings();

        // 待機中かつプロファイル読込済みなら、新しい IP 設定（ipv6: true/false）でローカル Mihomo を即時再起動
        if (!_isBusy && _activeProfile != null)
            await ActivateProfileAsync(_activeProfile, forceUpdate: false);
    }

    /// <summary>選択中の IP 測定モードに応じて結果一覧の IPv4 / IPv6 列と各応答列の表示を切り替える。</summary>
    private void UpdateResultIpColumnsVisibility()
    {
        if (ColGridIpv4 == null || ColGridIpv4Latency == null || ColGridIpv6 == null || ColGridIpv6Latency == null)
            return;

        string mode = SettingsService.MeasureIpMode;
        bool showIpv4 = mode != "IPV6";
        bool showIpv6 = mode != "IPV4";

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

    private void AppendLog(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        TxtLog.AppendText(line + Environment.NewLine);
        TxtLog.ScrollToEnd();
        SettingsService.AppendDailyLogLine(line);
    }

    private void UpdateLogSuffix(int startIndex, string suffix, Func<bool>? isActive = null)
    {
        Dispatcher.InvokeAsync(() =>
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
        });
    }

    /// <summary>1 MB/s (1024 KB/s) 以上は MB/s、未満は KB/s で速度文字列をフォーマットする。</summary>
    private static string FormatDownloadSpeed(double speedMbs)
        => speedMbs >= 1.0
            ? $"{speedMbs:F2} MB/s"
            : $"{speedMbs * 1024.0:F1} KB/s";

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

    private IEnumerable<NodeItem> GetVisibleNodes()
        => _nodesView?.Cast<NodeItem>() ?? _nodes;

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
        if (!_suppressSelectionUpdate && e.PropertyName == nameof(NodeItem.IsSelected))
        {
            UpdateSelectedCount();
            SyncActiveProfileSelectedNodes();
            if (sender is NodeItem node)
                SyncNodeSelectionToResultTabs(node.Name, node.IsSelected);

            if (ChkShowSelectedOnly?.IsChecked == true)
                _ = Dispatcher.InvokeAsync(() => _nodesView?.Refresh(), DispatcherPriority.Background);
        }
    }

    /// <summary>結果テーブルの行チェックボックス変更時：複数行選択中なら選択行すべてを一括操作し、ノード一覧・全タブへ同期する。</summary>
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

        _suppressSelectionUpdate = true;
        try
        {
            foreach (var r in ActiveResults)
            {
                if (targetNodes.Contains(r.Node))
                    r.IsSelected = isChecked;
            }

            foreach (var node in _nodes)
            {
                if (targetNodes.Contains(node.Name))
                    node.IsSelected = isChecked;
            }

            foreach (var tab in _resultTabs)
            {
                if (ReferenceEquals(tab, _activeResultTab)) continue;
                foreach (var otherRow in tab.Results)
                {
                    if (targetNodes.Contains(otherRow.Node))
                        otherRow.IsSelected = isChecked;
                }
            }
        }
        finally
        {
            _suppressSelectionUpdate = false;
        }

        if (ChkShowSelectedOnly?.IsChecked == true)
            _nodesView?.Refresh();

        UpdateSelectedCount();
        SyncActiveProfileSelectedNodes();
        UpdateResultHeaderCheckBoxState();
    }

    private IEnumerable<MeasureResult> GetVisibleResultRows()
        => _resultsView?.Cast<MeasureResult>() ?? ActiveResults;

    /// <summary>結果テーブルヘッダーの全選択/全解除チェックボックス（表示中の行のみ対象）。</summary>
    private void ChkSelectAllResults_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox headerChk) return;
        bool targetState = headerChk.IsChecked == true;

        var visibleNodeNames = new HashSet<string>(
            GetVisibleResultRows().Select(r => r.Node),
            StringComparer.Ordinal);

        _suppressSelectionUpdate = true;
        try
        {
            foreach (var row in ActiveResults)
            {
                if (visibleNodeNames.Contains(row.Node))
                    row.IsSelected = targetState;
            }

            foreach (var node in _nodes)
            {
                if (visibleNodeNames.Contains(node.Name))
                    node.IsSelected = targetState;
            }

            foreach (var tab in _resultTabs)
            {
                if (ReferenceEquals(tab, _activeResultTab)) continue;
                foreach (var otherRow in tab.Results)
                {
                    if (visibleNodeNames.Contains(otherRow.Node))
                        otherRow.IsSelected = targetState;
                }
            }
        }
        finally
        {
            _suppressSelectionUpdate = false;
        }

        if (ChkShowSelectedOnly?.IsChecked == true)
            _nodesView?.Refresh();

        UpdateSelectedCount();
        SyncActiveProfileSelectedNodes();
        UpdateResultHeaderCheckBoxState();
    }

    /// <summary>結果行のチェック状態をノード一覧（_nodes）へ反映する。</summary>
    private void SyncResultSelectionToNodeList(string nodeName, bool isSelected)
    {
        var node = _nodes.FirstOrDefault(n => string.Equals(n.Name, nodeName, StringComparison.Ordinal));
        if (node != null && node.IsSelected != isSelected)
        {
            _suppressSelectionUpdate = true;
            node.IsSelected = isSelected;
            _suppressSelectionUpdate = false;
            if (ChkShowSelectedOnly?.IsChecked == true)
                _nodesView?.Refresh();
            UpdateSelectedCount();
            SyncActiveProfileSelectedNodes();
        }
    }

    /// <summary>ノード一覧側のチェック変更を開いている全結果タブへ反映する。</summary>
    private void SyncNodeSelectionToResultTabs(string nodeName, bool isSelected)
    {
        foreach (var tab in _resultTabs)
        {
            foreach (var row in tab.Results)
            {
                if (string.Equals(row.Node, nodeName, StringComparison.Ordinal))
                    row.IsSelected = isSelected;
            }
        }
        UpdateResultHeaderCheckBoxState();
    }

    /// <summary>全結果タブのチェック状態を現在のノード一覧（_nodes）に合わせる。</summary>
    private void SyncAllResultsFromNodeList()
    {
        if (_nodes.Count == 0) return;
        var map = _nodes.ToDictionary(n => n.Name, n => n.IsSelected, StringComparer.Ordinal);
        foreach (var tab in _resultTabs)
        {
            foreach (var row in tab.Results)
            {
                if (map.TryGetValue(row.Node, out bool sel))
                    row.IsSelected = sel;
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

    /// <summary>現在のチェック状態をアクティブなプロファイルへ記憶する。</summary>
    private void SyncActiveProfileSelectedNodes()
    {
        if (_activeProfile == null || _nodes.Count == 0) return;
        _activeProfile.SelectedNodes = _nodes
            .Where(n => n.IsSelected)
            .Select(n => n.Name)
            .ToList();
    }

    private void CmbTestMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TxtTargetUrl == null || CmbTestMode.SelectedItem is not ComboBoxItem item) return;
        var mode = item.Tag?.ToString() ?? "YT_BOTH";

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
    }

    private void BtnBrowseMihomo_Click(object sender, RoutedEventArgs e)
        => BrowseExecutable("Dlg_SelectMihomo", TxtMihomoPath);

    private void BtnBrowseYtDlp_Click(object sender, RoutedEventArgs e)
        => BrowseExecutable("Dlg_SelectYtDlp", TxtYtDlpPath);

    private void BrowseExecutable(string titleKey, TextBox targetBox)
    {
        var dlg = new OpenFileDialog
        {
            Title = LocalizationService.Get(titleKey),
            Filter = LocalizationService.Get("Dlg_ExeFilter")
        };
        if (WindowCenteredDialog.ShowCommonDialogCentered(dlg, this) == true)
        {
            targetBox.Text = dlg.FileName;
            RefreshToolsUpdatedDisplay();
        }
    }

    private async void BtnUpdateMihomo_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        SetRunningState(true);
        bool mihomoActive = false;
        int mihomoLogPos = -1;

        try
        {
            if (_mihomo.IsRunning) _mihomo.Stop();

            AppendLog("Downloading mihomo.exe: ");
            mihomoLogPos = TxtLog.Text.TrimEnd('\r', '\n').Length;
            mihomoActive = true;
            double downloadedMb = 0;

            TxtMihomoPath.Text = await ToolDownloadService.DownloadLatestMihomoAsync(
                s => Dispatcher.InvokeAsync(() => LblStatus.Content = s).Task,
                _ => Task.CompletedTask,
                token,
                (curMbs, mb, elapsed) =>
                {
                    downloadedMb = mb;
                    UpdateLogSuffix(
                        mihomoLogPos,
                        $"{FormatDownloadSpeed(curMbs)} ({mb:F1} MB / {elapsed:F1}s)",
                        () => mihomoActive);
                });
            mihomoActive = false;
            UpdateLogSuffix(mihomoLogPos, $"Done ({downloadedMb:F1} MB)");

            SaveSettings();
            RefreshToolsUpdatedDisplay();
            LblStatus.Content = LocalizationService.Get("Status_MihomoUpdated");
            AppendLog(LocalizationService.Get("Log_MihomoUpdated"));
        }
        catch (OperationCanceledException)
        {
            mihomoActive = false;
            if (mihomoLogPos >= 0) UpdateLogSuffix(mihomoLogPos, "Cancelled");
            LblStatus.Content = LocalizationService.Get("Status_Cancelled");
            AppendLog(LocalizationService.Get("Log_Cancelled"));
        }
        catch (Exception ex)
        {
            mihomoActive = false;
            LblStatus.Content = LocalizationService.Get("Status_ToolError");
            AppendLog(LocalizationService.Format("Log_ToolErrorFmt", ex.Message));
            WindowCenteredDialog.Show(this, LocalizationService.Format("Log_ToolErrorFmt", ex.Message), "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetRunningState(false);
        }

        // 成功・中断いずれの場合も、ローカルに mihomo.exe と有効プロファイルがあれば再起動して「開始」ボタンを復帰させる
        if (_activeProfile != null && !_mihomo.IsRunning)
            await ActivateProfileAsync(_activeProfile, forceUpdate: false);
    }

    private async void BtnUpdateYtDlp_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        SetRunningState(true);
        bool ytdlpActive = false;
        int ytdlpLogPos = -1;

        try
        {
            AppendLog("Downloading yt-dlp.exe: ");
            ytdlpLogPos = TxtLog.Text.TrimEnd('\r', '\n').Length;
            ytdlpActive = true;
            double downloadedMb = 0;

            TxtYtDlpPath.Text = await ToolDownloadService.DownloadLatestYtDlpAsync(
                s => Dispatcher.InvokeAsync(() => LblStatus.Content = s).Task,
                _ => Task.CompletedTask,
                token,
                (curMbs, mb, elapsed) =>
                {
                    downloadedMb = mb;
                    UpdateLogSuffix(
                        ytdlpLogPos,
                        $"{FormatDownloadSpeed(curMbs)} ({mb:F1} MB / {elapsed:F1}s)",
                        () => ytdlpActive);
                });
            ytdlpActive = false;
            UpdateLogSuffix(ytdlpLogPos, $"Done ({downloadedMb:F1} MB)");

            SaveSettings();
            RefreshToolsUpdatedDisplay();
            LblStatus.Content = LocalizationService.Get("Status_YtDlpUpdated");
            AppendLog(LocalizationService.Get("Log_YtDlpUpdated"));
        }
        catch (OperationCanceledException)
        {
            ytdlpActive = false;
            if (ytdlpLogPos >= 0) UpdateLogSuffix(ytdlpLogPos, "Cancelled");
            LblStatus.Content = LocalizationService.Get("Status_Cancelled");
            AppendLog(LocalizationService.Get("Log_Cancelled"));
        }
        catch (Exception ex)
        {
            ytdlpActive = false;
            LblStatus.Content = LocalizationService.Get("Status_ToolError");
            AppendLog(LocalizationService.Format("Log_ToolErrorFmt", ex.Message));
            WindowCenteredDialog.Show(this, LocalizationService.Format("Log_ToolErrorFmt", ex.Message), "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetRunningState(false);
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        BtnCancel.IsEnabled = false;
        LblStatus.Content = LocalizationService.Get("Status_Cancelling");
    }

    private void TxtTargetUrl_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter && BtnStart.IsEnabled)
        {
            e.Handled = true;
            BtnStart_Click(BtnStart, new RoutedEventArgs());
        }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        if (!BtnCancel.IsEnabled || _isAbortDialogOpen) return;

        e.Handled = true;
        _isAbortDialogOpen = true;
        _pauseEvent.Reset();

        try
        {
            var result = WindowCenteredDialog.Show(
                this,
                "測定を中止しますか？",
                "確認",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result == MessageBoxResult.Yes)
            {
                BtnCancel_Click(BtnCancel, new RoutedEventArgs());
            }
        }
        finally
        {
            _pauseEvent.Set();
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
        if (RbMeasureIpv4 != null) RbMeasureIpv4.IsEnabled = !busy;
        if (RbMeasureIpv6 != null) RbMeasureIpv6.IsEnabled = !busy;
        if (RbMeasureDual != null) RbMeasureDual.IsEnabled = !busy;
        PanelSelectButtons.IsEnabled = !busy;
        ListNodes.IsEnabled = !busy;
        TxtNodeFilter.IsEnabled = !busy;
        if (BtnLoadResults != null) BtnLoadResults.IsEnabled = !busy;
        UpdateSelectedCount();
    }

    private void SetRunningState(bool running)
    {
        SetUiBusy(running);
        BtnCancel.IsEnabled = running;
    }
}