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
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;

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
    private readonly ObservableCollection<MeasureResult> _results = new();

    private SubscriptionProfile? _activeProfile;
    private ICollectionView? _nodesView;
    private ICollectionView? _resultsView;
    private CancellationTokenSource? _cts;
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
        GridResults.ItemsSource = _results;

        LoadSettings();
        if (string.IsNullOrWhiteSpace(TxtNodeExclude.Text))
            TxtNodeExclude.Text = "×2 ipv6";

        _nodesView = CollectionViewSource.GetDefaultView(_nodes);
        _nodesView.Filter = FilterNodeItem;

        _resultsView = CollectionViewSource.GetDefaultView(_results);
        _resultsView.Filter = FilterMeasureResult;

        _results.CollectionChanged += Results_CollectionChanged;

        CmbTestMode_SelectionChanged(CmbTestMode, null!);
        RefreshDataGridHeaders();
        UpdateSelectedCount();

        SourceInitialized += (_, _) => EnableDarkTitleBar();
        Loaded += MainWindow_Loaded;
        Closing += (_, _) => SaveSettings();
        Closed += (_, _) => _mihomo.Dispose();

        _ = LoadRouterProxyGroupsAsync();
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
            _resultsView is ListCollectionView { CustomSort: ResultComparer comparer } view)
        {
            comparer.RebuildCache();
            view.Refresh();
        }
        UpdateExportButtonState();
        UpdateResultFilterCount();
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
            UpdateSelectedCount();
            UpdateResultFilterCount();
        }
    }

    /// <summary>DataGrid 列ヘッダーを現在の言語リソースで更新する。</summary>
    private void RefreshDataGridHeaders()
    {
        if (GridResults == null || GridResults.Columns.Count < 12) return;

        GridResults.Columns[1].Header = LocalizationService.Get("Col_NodeName");
        GridResults.Columns[2].Header = LocalizationService.Get("Col_Status");
        GridResults.Columns[3].Header = LocalizationService.Get("Col_Region");
        GridResults.Columns[4].Header = LocalizationService.Get("Col_Average");
        GridResults.Columns[5].Header = LocalizationService.Get("Col_Peak");
        GridResults.Columns[6].Header = LocalizationService.Get("Col_Received");
        GridResults.Columns[7].Header = LocalizationService.Get("Col_IPv4");
        GridResults.Columns[8].Header = LocalizationService.Get("Col_Response");
        GridResults.Columns[9].Header = LocalizationService.Get("Col_IPv6");
        GridResults.Columns[10].Header = LocalizationService.Get("Col_Response");
        GridResults.Columns[11].Header = LocalizationService.Get("Col_Details");
    }

    private void LoadSettings()
    {
        _isLoadingSettings = true;
        try
        {
            var data = SettingsService.LoadAppSettings();
            if (data == null) return;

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
        }
        finally
        {
            _isLoadingSettings = false;
        }
    }

    private void SaveSettings()
    {
        if (_isLoadingSettings || !IsLoaded) return;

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
            WindowWidth = bounds.Width >= MinWidth ? bounds.Width : Width,
            WindowHeight = bounds.Height >= MinHeight ? bounds.Height : Height,
            WindowLeft = double.IsFinite(bounds.Left) ? bounds.Left : null,
            WindowTop = double.IsFinite(bounds.Top) ? bounds.Top : null,
            IsMaximized = isMax,
            CustomTargetUrl = TxtTargetUrl.Text,
            NodeFilterText = TxtNodeFilter.Text,
            NodeExcludeText = TxtNodeExclude.Text,
            ResultFilterText = TxtResultFilter.Text,
            ResultExcludeText = TxtResultExclude.Text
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

    private void AppendLog(string message)
    {
        TxtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        TxtLog.ScrollToEnd();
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
            }
        });
    }

    private string FormatCompletionLog(string baseMessage)
    {
        double totalMb = 0;
        for (int i = 0; i < _results.Count; i++) totalMb += _results[i].TotalMb ?? 0.0;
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
        foreach (var n in GetVisibleNodes())
        {
            visible++;
            if (n.IsSelected) selected++;
        }
        LblSelectedCount.Text = LocalizationService.Format("Label_SelectedCountFmt", selected, visible);
        BtnStart.IsEnabled = !_isBusy && selected > 0 && _mihomo.IsRunning;
    }

    private void NodeItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_suppressSelectionUpdate && e.PropertyName == nameof(NodeItem.IsSelected))
            UpdateSelectedCount();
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

    private static void BrowseExecutable(string titleKey, TextBox targetBox)
    {
        var dlg = new OpenFileDialog
        {
            Title = LocalizationService.Get(titleKey),
            Filter = LocalizationService.Get("Dlg_ExeFilter")
        };
        if (dlg.ShowDialog() == true) targetBox.Text = dlg.FileName;
    }

    private async void BtnDownloadTools_Click(object sender, RoutedEventArgs e)
    {
        SetUiBusy(true);
        try
        {
            if (_mihomo.IsRunning) _mihomo.Stop();

            AppendLog("Downloading mihomo.exe: ");
            int mihomoLogPos = TxtLog.Text.TrimEnd('\r', '\n').Length;
            bool mihomoActive = true;

            TxtMihomoPath.Text = await ToolDownloadService.DownloadLatestMihomoAsync(
                s => Dispatcher.InvokeAsync(() => LblStatus.Content = s).Task,
                _ => Task.CompletedTask,
                CancellationToken.None,
                (curMbs, mb, elapsed) => UpdateLogSuffix(
                    mihomoLogPos,
                    $"{curMbs:F2} MB/s ({mb:F1} MB / {elapsed:F1}s)",
                    () => mihomoActive));
            mihomoActive = false;
            UpdateLogSuffix(mihomoLogPos, "Done");

            AppendLog("Downloading yt-dlp.exe: ");
            int ytdlpLogPos = TxtLog.Text.TrimEnd('\r', '\n').Length;
            bool ytdlpActive = true;

            TxtYtDlpPath.Text = await ToolDownloadService.DownloadLatestYtDlpAsync(
                s => Dispatcher.InvokeAsync(() => LblStatus.Content = s).Task,
                _ => Task.CompletedTask,
                CancellationToken.None,
                (curMbs, mb, elapsed) => UpdateLogSuffix(
                    ytdlpLogPos,
                    $"{curMbs:F2} MB/s ({mb:F1} MB / {elapsed:F1}s)",
                    () => ytdlpActive));
            ytdlpActive = false;
            UpdateLogSuffix(ytdlpLogPos, "Done");

            SaveSettings();
            LblStatus.Content = LocalizationService.Get("Status_ToolsUpdated");
            AppendLog(LocalizationService.Get("Log_ToolsUpdated"));
        }
        catch (Exception ex)
        {
            LblStatus.Content = LocalizationService.Get("Status_ToolError");
            AppendLog(LocalizationService.Format("Log_ToolErrorFmt", ex.Message));
            MessageBox.Show(LocalizationService.Format("Log_ToolErrorFmt", ex.Message), "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetUiBusy(false);
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        BtnCancel.IsEnabled = false;
        LblStatus.Content = LocalizationService.Get("Status_Cancelling");
    }

    private void SetUiBusy(bool busy)
    {
        _isBusy = busy;
        BtnLoadSub.IsEnabled = !busy;
        BtnUpdateSub.IsEnabled = !busy;
        BtnDownloadTools.IsEnabled = !busy;
        BtnBrowseMihomo.IsEnabled = !busy;
        BtnBrowseYtDlp.IsEnabled = !busy;
        TxtSubUrl.IsEnabled = !busy;
        ListProfiles.IsEnabled = !busy;
        TxtMihomoPath.IsEnabled = !busy;
        TxtYtDlpPath.IsEnabled = !busy;
        TxtTargetUrl.IsEnabled = !busy;
        CmbTestMode.IsEnabled = !busy;
        PanelSelectButtons.IsEnabled = !busy;
        ListNodes.IsEnabled = !busy;
        TxtNodeFilter.IsEnabled = !busy;
        UpdateSelectedCount();
        UpdateExportButtonState();
    }

    private void SetRunningState(bool running)
    {
        SetUiBusy(running);
        BtnCancel.IsEnabled = running;
    }

    private void UpdateExportButtonState()
    {
        if (BtnExport != null)
            BtnExport.IsEnabled = !_isBusy && _results.Count > 0;
    }

    private void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        if (_results.Count == 0)
        {
            MessageBox.Show(LocalizationService.Get("Dlg_NoResults"), "Info", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var modeItem = CmbTestMode.SelectedItem as ComboBoxItem;
        var modeText = modeItem?.Content?.ToString() ?? "Results";
        var safeModeTag = modeItem?.Tag?.ToString()?.ToLowerInvariant() ?? "result";

        var dlg = new SaveFileDialog
        {
            Title = LocalizationService.Get("Dlg_ExportTitle"),
            Filter = LocalizationService.Get("Dlg_ExportFilter"),
            FileName = $"mc2_{safeModeTag}_{DateTime.Now:yyyyMMdd_HHmmss}",
            DefaultExt = ".csv"
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            var exportItems = GridResults.Items.OfType<MeasureResult>().ToList();
            if (exportItems.Count == 0) exportItems = _results.ToList();

            if (Path.GetExtension(dlg.FileName).Equals(".txt", StringComparison.OrdinalIgnoreCase))
                ResultExporter.ExportToTxt(dlg.FileName, exportItems, modeText, TxtTargetUrl.Text.Trim(), LblSummary.Content?.ToString());
            else
                ResultExporter.ExportToCsv(dlg.FileName, exportItems);

            LblStatus.Content = LocalizationService.Format("Status_ExportedFmt", Path.GetFileName(dlg.FileName));
            AppendLog(LocalizationService.Format("Log_ExportedFmt", dlg.FileName, exportItems.Count));
        }
        catch (Exception ex)
        {
            AppendLog(LocalizationService.Format("Log_ExportErrorFmt", ex.Message));
            MessageBox.Show(LocalizationService.Format("Log_ExportErrorFmt", ex.Message), "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}