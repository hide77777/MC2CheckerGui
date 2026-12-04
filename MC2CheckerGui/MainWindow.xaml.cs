using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using MC2CheckerGui.Services;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using MC2CheckerGui.Models;

namespace MC2CheckerGui;

public partial class MainWindow : Window
{
    private const int LocalApiPort = 19090;
    private const int LocalProxyPort = 17890;
    private const int RegionCheckConcurrency = 12;

    private const string LocalSecret = "mc2check";
    private const string TestGroupName = "TEST_GROUP";
    private const int MaxSubUrlHistory = 20;

    private const double ConnectTimeoutSeconds = 3.0;
    private const long GitHubMaxBytes = 5 * 1024 * 1024;
    private const long CloudflareMaxBytes = 3 * 1024 * 1024;

    private bool _isLoadingSettings = false;

    // Gstatics check (204)
    private const string DefaultPing204Url = "http://www.gstatic.com/generate_204";

    // YouTube Region Check
    private const string DefaultYtRegionUrl = "https://music.youtube.com/";

    // YouTube Speed Test
    private const string DefaultYtVideoUrl = "https://www.youtube.com/watch?v=gd6l71tK6PY";

    // Gemini Unlock Check
    private const string DefaultGeminiUrl = "https://gemini.google.com/";

    // Google Speed Test
    private const string DefaultGoogleSpeedUrl = "https://www.google.com/";

    // GitHub Speed Test
    private const string DefaultGitHubUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";

    // Twitter Speed Test
    private const string DefaultTwitterUrl = "https://x.com/";

    // Telegram Speed Test
    private const string DefaultTelegramUrl = "https://t.me/Telegram/270";

    // Cloudflare Speed Test
    private const string DefaultCloudflareUrl = "https://speed.cloudflare.com/__down?bytes=5000000";

    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly string ToolsDir = Path.Combine(AppContext.BaseDirectory, "tools");
    private static readonly string YamlCacheDir = Path.Combine(AppContext.BaseDirectory, "yaml");
    private static readonly string SettingsPath = Path.Combine(AppContext.BaseDirectory, "settings.json");
    private static readonly string TgSessionPath = Path.Combine(ToolsDir, "tg_session.dat");
    private static readonly string TgConfigPath = Path.Combine(ToolsDir, "tg_config.json");

    private static readonly Regex ExcludeRegex = new(
        @"剩余流量|距离下次|套餐到期|二倍计费|正常计费区|不显示节点|官网|重置|到期|余额|公告|通知|网址|群组|👇|👆|👉|👈|✈️|✈|📢|⚠|🔥|💡|❗|❓|📌|-{5,}|bgp\.bet",
        RegexOptions.Compiled);

    private readonly ObservableCollection<string> _subUrlHistory = new();
    private readonly ObservableCollection<NodeItem> _nodes = new();
    private readonly ObservableCollection<MeasureResult> _results = new();

    private ICollectionView? _nodesView;
    private ICollectionView? _resultsView;
    private CancellationTokenSource? _cts;
    private Process? _mihomoProc;
    private string? _workDir;
    private bool _isBusy;
    private bool _suppressSelectionUpdate;

    public MainWindow()
    {
        InitializeComponent();
        ListRouterGroups.ItemsSource = _routerGroups;

        LoadSettings();

        if (string.IsNullOrWhiteSpace(TxtNodeExclude.Text))
        {
            TxtNodeExclude.Text = "×2 ipv6";
        }

        CmbSubUrl.ItemsSource = _subUrlHistory;
        ListNodes.ItemsSource = _nodes;
        GridResults.ItemsSource = _results;

        _results.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add &&
                CollectionViewSource.GetDefaultView(GridResults.ItemsSource) is ListCollectionView view &&
                view.CustomSort != null)
            {
                // CustomSort 有効中に逐次 Add されると ListCollectionView の挿入位置がズレるため再評価
                view.Refresh();
            }
        };

        _nodesView = CollectionViewSource.GetDefaultView(_nodes);
        _nodesView.Filter = FilterNodeItem;

        _resultsView = CollectionViewSource.GetDefaultView(_results);
        _resultsView.Filter = FilterMeasureResult;

        _results.CollectionChanged += (_, _) =>
        {
            UpdateExportButtonState();
            UpdateResultFilterCount();
        };

        CmbTestMode_SelectionChanged(CmbTestMode, null!);
        RefreshDataGridHeaders();
        UpdateSelectedCount();

        SourceInitialized += (_, _) => EnableDarkTitleBar();
        Closing += (_, _) => SaveSettings();
        Closed += (_, _) => StopLocalMihomo();

        _ = LoadRouterProxyGroupsAsync();
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private void EnableDarkTitleBar()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = 1;
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
    }

    private void ApplySelectedLanguage()
    {
        if (CmbLanguage?.SelectedItem is ComboBoxItem item && item.Tag is string langCode)
        {
            LocalizationService.SetLanguage(langCode);
            RefreshDataGridHeaders();
            UpdateSelectedCount();
            UpdateResultFilterCount();
        }
    }

    private void CmbLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => ApplySelectedLanguage();

    private void BtnApplyLanguage_Click(object sender, RoutedEventArgs e)
        => ApplySelectedLanguage();

    /// <summary>
    /// DataGrid の列ヘッダーは DynamicResource に自動追従しないため手動で更新する
    /// </summary>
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

    // === 設定の読み込み・保存 ===
    private void LoadSettings()
    {
        _isLoadingSettings = true;
        try
        {
            if (!File.Exists(SettingsPath)) return;
            var json = File.ReadAllText(SettingsPath, Encoding.UTF8);
            var data = JsonSerializer.Deserialize<AppSettings>(json);
            if (data == null) return;

            _subUrlHistory.Clear();
            if (data.SubUrlHistory != null)
            {
                foreach (var url in data.SubUrlHistory.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct())
                {
                    _subUrlHistory.Add(url.Trim());
                }
            }
            if (!string.IsNullOrWhiteSpace(data.LastSubUrl))
                CmbSubUrl.Text = data.LastSubUrl;
            else if (_subUrlHistory.Count > 0)
                CmbSubUrl.Text = _subUrlHistory[0];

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
                if (data.LogPaneHeight > 0)
                    RowLogPane.Height = new GridLength(data.LogPaneHeight, GridUnitType.Star);
            }

            if (data.WindowLeft.HasValue && data.WindowTop.HasValue)
            {
                double vLeft = SystemParameters.VirtualScreenLeft;
                double vTop = SystemParameters.VirtualScreenTop;
                double vWidth = SystemParameters.VirtualScreenWidth;
                double vHeight = SystemParameters.VirtualScreenHeight;

                if (data.WindowLeft.Value >= vLeft - 100 && data.WindowLeft.Value < vLeft + vWidth - 100 &&
                    data.WindowTop.Value >= vTop - 50 && data.WindowTop.Value < vTop + vHeight - 100)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Left = data.WindowLeft.Value;
                    Top = data.WindowTop.Value;
                }
            }

            if (data.IsMaximized) WindowState = WindowState.Maximized;
        }
        catch { }
        finally
        {
            _isLoadingSettings = false;
        }
    }

    private void SaveSettings()
    {
        if (_isLoadingSettings || !IsLoaded) return;

        try
        {
            var isMax = WindowState == WindowState.Maximized;
            var bounds = isMax ? RestoreBounds : new Rect(Left, Top, Width, Height);

            var data = new AppSettings
            {
                LastSubUrl = CmbSubUrl.Text.Trim(),
                SubUrlHistory = _subUrlHistory.Take(MaxSubUrlHistory).ToList(),
                MihomoPath = TxtMihomoPath.Text.Trim(),
                YtDlpPath = TxtYtDlpPath.Text.Trim(),
                RouterApiUrl = TxtRouterApiUrl.Text.Trim(),
                RouterSecret = TxtRouterSecret.Text.Trim(),
                WindowWidth = bounds.Width >= MinWidth ? bounds.Width : Width,
                WindowHeight = bounds.Height >= MinHeight ? bounds.Height : Height,
                WindowLeft = double.IsFinite(bounds.Left) ? bounds.Left : null,
                WindowTop = double.IsFinite(bounds.Top) ? bounds.Top : null,
                IsMaximized = isMax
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
                if (RowLogPane.ActualHeight > 0)
                    data.LogPaneHeight = RowLogPane.ActualHeight;
            }

            if (CmbTestMode.SelectedItem is ComboBoxItem modeItem && modeItem.Tag is string tag)
                data.SelectedTestModeTag = tag;

            data.CustomTargetUrl = TxtTargetUrl.Text;
            data.NodeFilterText = TxtNodeFilter.Text;
            data.NodeExcludeText = TxtNodeExclude.Text;
            data.ResultFilterText = TxtResultFilter.Text;
            data.ResultExcludeText = TxtResultExclude.Text;

            foreach (var col in GridResults.Columns)
            {
                if (col.Header is string h && col.ActualWidth > 0)
                {
                    string cleanName = h.Replace(" ▲", "").Replace(" ▼", "").Replace(" ↑", "").Replace(" ↓", "");
                    data.ResultColumnWidths[cleanName] = col.ActualWidth;
                }
            }

            var json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json, new UTF8Encoding(false));
        }
        catch { }
    }

    private void RememberSubUrl(string url)
    {
        var trimmed = url.Trim();
        if (string.IsNullOrEmpty(trimmed)) return;

        int existingIndex = -1;
        for (int i = 0; i < _subUrlHistory.Count; i++)
        {
            if (string.Equals(_subUrlHistory[i], trimmed, StringComparison.Ordinal))
            {
                existingIndex = i;
                break;
            }
        }

        if (existingIndex == 0)
        {
            SaveSettings();
            return;
        }

        if (existingIndex > 0) _subUrlHistory.RemoveAt(existingIndex);
        _subUrlHistory.Insert(0, trimmed);
        while (_subUrlHistory.Count > MaxSubUrlHistory) _subUrlHistory.RemoveAt(_subUrlHistory.Count - 1);

        CmbSubUrl.Text = trimmed;
        SaveSettings();
    }

    private void AppendLog(string message)
    {
        TxtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        TxtLog.ScrollToEnd();
    }

    private void UpdateLogSuffix(int startIndex, string suffix)
    {
        Dispatcher.Invoke(() =>
        {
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
        double totalMb = _results.Sum(r => r.TotalMb ?? 0.0);
        if (totalMb <= 0) return baseMessage;

        return totalMb >= 1024.0
            ? LocalizationService.Format("Log_TotalTrafficGbFmt", baseMessage, totalMb, totalMb / 1024.0)
            : LocalizationService.Format("Log_TotalTrafficMbFmt", baseMessage, totalMb);
    }

    private IEnumerable<NodeItem> GetVisibleNodes()
        => _nodesView?.Cast<NodeItem>() ?? _nodes;

    private void UpdateSelectedCount()
    {
        var visibleList = GetVisibleNodes().ToList();
        var selectedVisible = visibleList.Count(n => n.IsSelected);
        LblSelectedCount.Text = LocalizationService.Format("Label_SelectedCountFmt", selectedVisible, visibleList.Count);
        BtnStart.IsEnabled = !_isBusy && selectedVisible > 0 && _mihomoProc is { HasExited: false };
    }

    private void NodeItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_suppressSelectionUpdate && e.PropertyName == nameof(NodeItem.IsSelected))
        {
            UpdateSelectedCount();
        }
    }

    private void CmbTestMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TxtTargetUrl == null || CmbTestMode.SelectedItem is not ComboBoxItem item) return;
        var mode = item.Tag?.ToString() ?? "YT_BOTH";

        switch (mode)
        {
            case "PING_204":
                TxtTargetUrl.Text = DefaultPing204Url;
                TxtTargetUrl.IsReadOnly = false;
                break;
            case "YT_BOTH":
                TxtTargetUrl.Text = DefaultYtVideoUrl;
                TxtTargetUrl.IsReadOnly = false;
                break;
            case "YT_REGION":
                TxtTargetUrl.Text = DefaultYtRegionUrl;
                TxtTargetUrl.IsReadOnly = true;
                break;
            case "GITHUB":
                TxtTargetUrl.Text = DefaultGitHubUrl;
                TxtTargetUrl.IsReadOnly = false;
                break;
            case "TWITTER":
                TxtTargetUrl.Text = DefaultTwitterUrl;
                TxtTargetUrl.IsReadOnly = false;
                break;
            case "CLOUDFLARE":
                TxtTargetUrl.Text = DefaultCloudflareUrl;
                TxtTargetUrl.IsReadOnly = false;
                break;
            case "GEMINI":
                TxtTargetUrl.Text = DefaultGeminiUrl;
                TxtTargetUrl.IsReadOnly = true;
                break;
            case "GOOGLE_SPEED":
                TxtTargetUrl.Text = DefaultGoogleSpeedUrl;
                TxtTargetUrl.IsReadOnly = false;
                break;
            case "TELEGRAM":
                TxtTargetUrl.Text = DefaultTelegramUrl;
                TxtTargetUrl.IsReadOnly = false;
                break;
            case "CUSTOM_URL":
                if (TxtTargetUrl.Text is DefaultPing204Url or DefaultYtVideoUrl or DefaultGitHubUrl or DefaultCloudflareUrl or DefaultYtRegionUrl or DefaultGeminiUrl or DefaultGoogleSpeedUrl or DefaultTelegramUrl or DefaultTwitterUrl)
                {
                    TxtTargetUrl.Text = "";
                }
                TxtTargetUrl.IsReadOnly = false;
                break;
        }
    }

    private void BtnBrowseMihomo_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = LocalizationService.Get("Dlg_SelectMihomo"),
            Filter = LocalizationService.Get("Dlg_ExeFilter")
        };
        if (dlg.ShowDialog() == true) TxtMihomoPath.Text = dlg.FileName;
    }

    private void BtnBrowseYtDlp_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = LocalizationService.Get("Dlg_SelectYtDlp"),
            Filter = LocalizationService.Get("Dlg_ExeFilter")
        };
        if (dlg.ShowDialog() == true) TxtYtDlpPath.Text = dlg.FileName;
    }

    // === GitHub 最新 Release 自動取得・更新 ===
    private async void BtnDownloadTools_Click(object sender, RoutedEventArgs e)
    {
        SetUiBusy(true);
        try
        {
            var mihomoSaved = await DownloadLatestMihomoAsync(CancellationToken.None);
            TxtMihomoPath.Text = mihomoSaved;

            var ytdlpSaved = await DownloadLatestYtDlpAsync(CancellationToken.None);
            TxtYtDlpPath.Text = ytdlpSaved;

            SaveSettings();
            LblStatus.Content = LocalizationService.Get("Status_ToolsUpdated");
            AppendLog(LocalizationService.Get("Log_ToolsUpdated"));
        }
        catch (Exception ex)
        {
            LblStatus.Content = LocalizationService.Get("Status_ToolError");
            AppendLog(LocalizationService.Format("Log_ToolErrorFmt", ex.Message));
            MessageBox.Show(LocalizationService.Format("Log_ToolErrorFmt", ex.Message),
                "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetUiBusy(false);
        }
    }

    private static HttpClient CreateGitHubHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MC2CheckerGui/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private async Task<string> DownloadLatestMihomoAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(ToolsDir);
        var destExe = Path.Combine(ToolsDir, "mihomo.exe");

        if (_mihomoProc is { HasExited: false }) StopLocalMihomo();

        LblStatus.Content = "Fetching latest mihomo info from GitHub...";
        AppendLog("Checking latest release on GitHub (MetaCubeX/mihomo)...");

        using var client = CreateGitHubHttpClient();
        using var apiResp = await client.GetAsync("https://api.github.com/repos/MetaCubeX/mihomo/releases/latest", ct);
        apiResp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await apiResp.Content.ReadAsStringAsync(ct));
        var tag = doc.RootElement.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "unknown" : "unknown";

        string? assetName = null;
        string? downloadUrl = null;

        if (doc.RootElement.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                if (name.StartsWith("mihomo-windows-amd64-v", StringComparison.OrdinalIgnoreCase) &&
                    name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    assetName = name;
                    downloadUrl = asset.GetProperty("browser_download_url").GetString();
                    break;
                }
            }

            if (downloadUrl == null)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    var name = asset.GetProperty("name").GetString() ?? "";
                    if (name.Contains("windows-amd64", StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                        !name.Contains("compatible", StringComparison.OrdinalIgnoreCase))
                    {
                        assetName = name;
                        downloadUrl = asset.GetProperty("browser_download_url").GetString();
                        break;
                    }
                }
            }
        }

        if (string.IsNullOrEmpty(downloadUrl))
            throw new InvalidOperationException("Windows 64bit ZIP asset for mihomo not found.");

        LblStatus.Content = $"Downloading mihomo {tag}...";
        AppendLog($"Downloading: {assetName} ({tag})");

        var zipBytes = await client.GetByteArrayAsync(downloadUrl, ct);
        var tempZip = Path.Combine(Path.GetTempPath(), $"mihomo_{Guid.NewGuid():N}.zip");

        try
        {
            await File.WriteAllBytesAsync(tempZip, zipBytes, ct);
            using var archive = ZipFile.OpenRead(tempZip);
            var exeEntry = archive.Entries.FirstOrDefault(e => e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("No .exe found inside downloaded ZIP.");

            var tempExe = destExe + ".tmp";
            exeEntry.ExtractToFile(tempExe, overwrite: true);
            File.Move(tempExe, destExe, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }

        AppendLog($"Saved mihomo.exe ({tag}): {destExe}");
        return destExe;
    }

    private async Task<string> DownloadLatestYtDlpAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(ToolsDir);
        var destExe = Path.Combine(ToolsDir, "yt-dlp.exe");

        LblStatus.Content = "Fetching latest yt-dlp info from GitHub...";
        AppendLog("Checking latest release on GitHub (yt-dlp/yt-dlp)...");

        using var client = CreateGitHubHttpClient();
        using var apiResp = await client.GetAsync("https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest", ct);
        apiResp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await apiResp.Content.ReadAsStringAsync(ct));
        var tag = doc.RootElement.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "unknown" : "unknown";

        string? downloadUrl = null;
        if (doc.RootElement.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                if (name.Equals("yt-dlp.exe", StringComparison.OrdinalIgnoreCase))
                {
                    downloadUrl = asset.GetProperty("browser_download_url").GetString();
                    break;
                }
            }
        }

        downloadUrl ??= "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";

        LblStatus.Content = $"Downloading yt-dlp {tag}...";
        AppendLog($"Downloading: yt-dlp.exe ({tag})");

        var exeBytes = await client.GetByteArrayAsync(downloadUrl, ct);
        var tempExe = destExe + ".tmp";
        await File.WriteAllBytesAsync(tempExe, exeBytes, ct);
        File.Move(tempExe, destExe, overwrite: true);

        AppendLog($"Saved yt-dlp.exe ({tag}): {destExe} ({exeBytes.Length / 1048576.0:F1} MB)");
        return destExe;
    }

    // === サブスク読込 & 更新 ===
    private async void BtnLoadSub_Click(object sender, RoutedEventArgs e)
        => await LoadSubscriptionCoreAsync(forceUpdate: false);

    private async void BtnUpdateSub_Click(object sender, RoutedEventArgs e)
        => await LoadSubscriptionCoreAsync(forceUpdate: true);

    private static string GetCachedYamlPath(string subUrl)
    {
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(subUrl.Trim()));
        var hashHex = Convert.ToHexString(hashBytes)[..16].ToLowerInvariant();
        return Path.Combine(YamlCacheDir, $"sub_{hashHex}.yaml");
    }

    private async Task LoadSubscriptionCoreAsync(bool forceUpdate)
    {
        var subUrl = CmbSubUrl.Text.Trim();
        if (string.IsNullOrEmpty(subUrl))
        {
            MessageBox.Show(LocalizationService.Get("Dlg_MissingSubUrl"), "Info", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        RememberSubUrl(subUrl);

        SetUiBusy(true);
        foreach (var old in _nodes) old.PropertyChanged -= NodeItem_PropertyChanged;
        _nodes.Clear();
        _results.Clear();
        LblSummary.Content = "";
        UpdateSelectedCount();

        try
        {
            var mihomoPath = ResolveExecutablePath(TxtMihomoPath.Text.Trim());
            if (mihomoPath == null)
            {
                AppendLog(LocalizationService.Get("Log_AutoDownloadMihomo"));
                mihomoPath = await DownloadLatestMihomoAsync(CancellationToken.None);
                TxtMihomoPath.Text = mihomoPath;
            }

            StopLocalMihomo();

            _workDir = Path.Combine(Path.GetTempPath(), $"mc2_checker_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_workDir);
            Directory.CreateDirectory(YamlCacheDir);

            var cachedYamlPath = GetCachedYamlPath(subUrl);
            byte[] subBytes;
            bool loadedFromCache = false;

            if (!forceUpdate && File.Exists(cachedYamlPath))
            {
                LblStatus.Content = LocalizationService.Get("Status_LoadingLocalYaml");
                subBytes = await File.ReadAllBytesAsync(cachedYamlPath);
                loadedFromCache = true;
                var lastWrite = File.GetLastWriteTime(cachedYamlPath);
                AppendLog(LocalizationService.Format(
                    "Log_LocalYamlLoaded",
                    Path.GetFileName(cachedYamlPath),
                    subBytes.Length / 1024.0,
                    $"{lastWrite:yyyy-MM-dd HH:mm:ss}"));
            }
            else
            {
                LblStatus.Content = LocalizationService.Get(forceUpdate ? "Status_UpdatingSub" : "Status_DownloadingSub");
                AppendLog(LocalizationService.Format("Log_DownloadSubscription", subUrl));
                subBytes = await DownloadSubscriptionAsync(subUrl);
                await File.WriteAllBytesAsync(cachedYamlPath, subBytes);
                AppendLog(LocalizationService.Format(
                    "Log_SubscriptionDownloaded",
                    Path.GetFileName(cachedYamlPath),
                    subBytes.Length / 1024.0));
            }

            var subFile = Path.Combine(_workDir, "sub_nodes.yaml");
            await File.WriteAllBytesAsync(subFile, subBytes);

            var configFile = Path.Combine(_workDir, "config.yaml");
            var sbYaml = new StringBuilder();
            sbYaml.AppendLine($"mixed-port: {LocalProxyPort}");
            sbYaml.AppendLine("allow-lan: false");
            sbYaml.AppendLine("bind-address: 127.0.0.1");
            sbYaml.AppendLine("mode: rule");
            sbYaml.AppendLine("log-level: warning");
            sbYaml.AppendLine("ipv6: true");
            sbYaml.AppendLine("dns:");
            sbYaml.AppendLine("  enable: true");
            sbYaml.AppendLine("  ipv6: true");
            sbYaml.AppendLine("  nameserver:");
            sbYaml.AppendLine("    - 223.5.5.5");
            sbYaml.AppendLine("    - 119.29.29.29");
            sbYaml.AppendLine($"external-controller: 127.0.0.1:{LocalApiPort}");
            sbYaml.AppendLine($"secret: \"{LocalSecret}\"");

            sbYaml.AppendLine("listeners:");
            for (int w = 0; w < RegionCheckConcurrency; w++)
            {
                int port = LocalProxyPort + 1 + w;
                sbYaml.AppendLine($"  - name: in_{w}");
                sbYaml.AppendLine("    type: mixed");
                sbYaml.AppendLine($"    port: {port}");
                sbYaml.AppendLine("    listen: 127.0.0.1");
            }

            sbYaml.AppendLine("proxy-providers:");
            sbYaml.AppendLine("  sub:");
            sbYaml.AppendLine("    type: file");
            sbYaml.AppendLine("    path: ./sub_nodes.yaml");
            sbYaml.AppendLine("    override:");
            sbYaml.AppendLine("      ip-version: ipv6-prefer");

            sbYaml.AppendLine("proxy-groups:");
            sbYaml.AppendLine($"  - name: \"{TestGroupName}\"");
            sbYaml.AppendLine("    type: select");
            sbYaml.AppendLine("    use:");
            sbYaml.AppendLine("      - sub");
            for (int w = 0; w < RegionCheckConcurrency; w++)
            {
                sbYaml.AppendLine($"  - name: \"{TestGroupName}_{w}\"");
                sbYaml.AppendLine("    type: select");
                sbYaml.AppendLine("    use:");
                sbYaml.AppendLine("      - sub");
            }

            sbYaml.AppendLine("rules:");
            for (int w = 0; w < RegionCheckConcurrency; w++)
            {
                sbYaml.AppendLine($"  - IN-NAME,in_{w},{TestGroupName}_{w}");
            }
            sbYaml.AppendLine($"  - MATCH,{TestGroupName}");

            await File.WriteAllTextAsync(configFile, sbYaml.ToString(), new UTF8Encoding(false));

            LblStatus.Content = LocalizationService.Get("Status_StartingMihomo");
            StartLocalMihomo(mihomoPath, _workDir, configFile);

            using var api = CreateLocalApiClient();
            var rawNodes = await WaitAndFetchNodesAsync(api, TimeSpan.FromSeconds(10));

            var candidateNodes = rawNodes
                .Where(n => n is not ("DIRECT" or "REJECT" or "GLOBAL"))
                .ToList();

            var filtered = candidateNodes
                .Where(n => !ExcludeRegex.IsMatch(n))
                .ToList();

            int validCount = filtered.Count;
            int excludedCount = candidateNodes.Count - validCount;

            _suppressSelectionUpdate = true;
            foreach (var name in filtered)
            {
                var item = new NodeItem(_nodes.Count + 1, name, isSelected: true);
                item.PropertyChanged += NodeItem_PropertyChanged;
                _nodes.Add(item);
            }
            _suppressSelectionUpdate = false;

            var sourceLabel = LocalizationService.Get(loadedFromCache ? "Source_LocalYaml" : (forceUpdate ? "Source_Updated" : "Source_Downloaded"));
            LblStatus.Content = LocalizationService.Format("Status_LoadedFmt", sourceLabel, _nodes.Count);
            AppendLog(LocalizationService.Format("Log_NodesLoaded", sourceLabel, validCount, excludedCount));
        }
        catch (Exception ex)
        {
            StopLocalMihomo();
            LblStatus.Content = LocalizationService.Get("Status_LoadError");
            AppendLog(LocalizationService.Format("Log_SubLoadErrorFmt", ex.Message));
            MessageBox.Show(LocalizationService.Format("Log_SubLoadErrorFmt", ex.Message), "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetUiBusy(false);
            UpdateSelectedCount();
        }
    }

    // === 測定実行 ===
    private async void BtnStart_Click(object sender, RoutedEventArgs e)
    {
        if (_mihomoProc == null || _mihomoProc.HasExited)
        {
            MessageBox.Show(LocalizationService.Get("Dlg_NoSubLoaded"), "Info", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var targetNodes = GetVisibleNodes().Where(n => n.IsSelected).Select(n => (n.Index, n.Name)).ToList();
        if (targetNodes.Count == 0)
        {
            MessageBox.Show(LocalizationService.Get("Dlg_NoNodeSelected"), "Info", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var modeItem = (ComboBoxItem)CmbTestMode.SelectedItem;
        var mode = modeItem.Tag?.ToString() ?? "YT_REGION";
        var targetUrl = TxtTargetUrl.Text.Trim();

        var needYtDlp = mode is "YT_BOTH";
        var needUrlInput = mode is "YT_BOTH" or "GITHUB" or "CLOUDFLARE" or "CUSTOM_URL";

        if (needUrlInput && string.IsNullOrEmpty(targetUrl))
        {
            MessageBox.Show(LocalizationService.Get("Dlg_MissingTargetUrl"), "Info", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _results.Clear();
        SetRunningState(true);
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        try
        {
            string? ytdlpPath = null;
            if (needYtDlp)
            {
                ytdlpPath = ResolveExecutablePath(TxtYtDlpPath.Text.Trim());
                if (ytdlpPath == null)
                {
                    AppendLog(LocalizationService.Get("Log_AutoDownloadYtDlp"));
                    ytdlpPath = await DownloadLatestYtDlpAsync(ct);
                    TxtYtDlpPath.Text = ytdlpPath;
                }
            }

            using var api = CreateLocalApiClient();
            using var checkClient = CreateLocalProxyHttpClient(timeoutSeconds: 4.5);
            using var speedClient = CreateLocalProxyHttpClient(timeoutSeconds: MeasurementService.DirectMaxTimeSeconds + 2);

            AppendLog(LocalizationService.Format("Log_TestStartedFmt", modeItem.Content ?? mode, targetNodes.Count));
            int okCount = 0, ngOrCnCount = 0, deadCount = 0, speedOkCount = 0;

            // === 1. 軽量判定のみ（PING_204 / YT_REGION / GEMINI）は 12 並列で高速実行 ===
            if (mode is "YT_REGION" or "GEMINI" or "PING_204")
            {
                AppendLog(LocalizationService.Format("Log_ParallelRunningFmt", RegionCheckConcurrency, modeItem.Content ?? mode));

                var workerClients = Enumerable.Range(0, RegionCheckConcurrency)
                    .Select(w => CreateLocalProxyHttpClient(timeoutSeconds: 4.5, proxyPort: LocalProxyPort + 1 + w))
                    .ToArray();

                var slotQueue = new System.Collections.Concurrent.ConcurrentQueue<int>(Enumerable.Range(0, RegionCheckConcurrency));
                using var sem = new SemaphoreSlim(RegionCheckConcurrency);
                int completed = 0;

                try
                {
                    var tasks = targetNodes.Select(async item =>
                    {
                        int nodeIndex = item.Index;
                        string node = item.Name;

                        await sem.WaitAsync(ct);
                        if (!slotQueue.TryDequeue(out int slot)) slot = 0;

                        try
                        {
                            ct.ThrowIfCancellationRequested();
                            string groupName = $"{TestGroupName}_{slot}";
                            var client = workerClients[slot];

                            var switched = await SwitchNodeInGroupAsync(api, groupName, node, ct);
                            if (!switched)
                            {
                                Dispatcher.Invoke(() => AppendLog(LocalizationService.Format("Log_SwitchFailedFmt", node)));
                                return;
                            }

                            await Task.Delay(30, ct);

                            if (mode == "PING_204")
                            {
                                var ping = await MeasurementService.CheckNodeDualStackAsync(client, ct);
                                Dispatcher.Invoke(() =>
                                {
                                    if (ping.Status == "OK") okCount++;
                                    else deadCount++;

                                    int done = Interlocked.Increment(ref completed);
                                    LblStatus.Content = LocalizationService.Format("Status_ParallelPing", done, targetNodes.Count);
                                    _results.Add(new MeasureResult(
                                        nodeIndex, node, ping.Status, "-",
                                        ping.Ipv4, ping.Ipv4Ms, ping.Ipv6, ping.Ipv6Ms,
                                        null, null, ping.TotalMb > 0 ? ping.TotalMb : null, ping.Detail));

                                    var ipTag = ping.Status == "DEAD" ? "" : $" [v4:{ping.Ipv4} / v6:{ping.Ipv6}]";
                                    AppendLog($"[{done}/{targetNodes.Count}] {node} -> [{ping.Status}]{ipTag} {ping.Detail}");
                                    LblSummary.Content = LocalizationService.Format("Summary_PingFmt", okCount, deadCount);
                                });
                            }
                            else if (mode == "YT_REGION")
                            {
                                var regTask = MeasurementService.CheckYouTubeRegionAsync(client, DefaultYtRegionUrl, ct);
                                var dualTask = MeasurementService.CheckNodeDualStackAsync(client, ct);
                                await Task.WhenAll(regTask, dualTask);

                                var reg = await regTask;
                                var dual = await dualTask;
                                double totalMb = Math.Round(reg.TotalMb + dual.TotalMb, 2);

                                Dispatcher.Invoke(() =>
                                {
                                    if (reg.Status == "OK") okCount++;
                                    else if (reg.Status == "CN") ngOrCnCount++;
                                    else deadCount++;

                                    int done = Interlocked.Increment(ref completed);
                                    LblStatus.Content = LocalizationService.Format("Status_ParallelCheck", done, targetNodes.Count);
                                    _results.Add(new MeasureResult(
                                        nodeIndex, node, reg.Status, reg.GlCode,
                                        dual.Ipv4, dual.Ipv4Ms, dual.Ipv6, dual.Ipv6Ms,
                                        null, null, totalMb > 0 ? totalMb : null, reg.Detail));

                                    var ipTag = reg.Status == "DEAD" ? "" : $" [v4:{dual.Ipv4} / v6:{dual.Ipv6}]";
                                    AppendLog($"[{done}/{targetNodes.Count}] {node} -> [{reg.Status}]{ipTag} {reg.Detail}");
                                    LblSummary.Content = LocalizationService.Format("Summary_RegionFmt", okCount, ngOrCnCount, deadCount);
                                });
                            }
                            else // GEMINI
                            {
                                var gemTask = MeasurementService.CheckGeminiUnlockAsync(client, DefaultGeminiUrl, ct);
                                var dualTask = MeasurementService.CheckNodeDualStackAsync(client, ct);
                                await Task.WhenAll(gemTask, dualTask);

                                var gem = await gemTask;
                                var dual = await dualTask;
                                double totalMb = Math.Round(gem.TotalMb + dual.TotalMb, 2);

                                Dispatcher.Invoke(() =>
                                {
                                    if (gem.Status == "OK") okCount++;
                                    else if (gem.Status == "NG") ngOrCnCount++;
                                    else deadCount++;

                                    int done = Interlocked.Increment(ref completed);
                                    LblStatus.Content = LocalizationService.Format("Status_ParallelCheck", done, targetNodes.Count);
                                    _results.Add(new MeasureResult(
                                        nodeIndex, node, gem.Status, gem.Country,
                                        dual.Ipv4, dual.Ipv4Ms, dual.Ipv6, dual.Ipv6Ms,
                                        null, null, totalMb > 0 ? totalMb : null, gem.Detail));

                                    var ipTag = gem.Status == "DEAD" ? "" : $" [v4:{dual.Ipv4} / v6:{dual.Ipv6}]";
                                    AppendLog($"[{done}/{targetNodes.Count}] {node} -> [{gem.Status}]{ipTag} {gem.Detail}");
                                    LblSummary.Content = LocalizationService.Format("Summary_GeminiFmt", okCount, ngOrCnCount, deadCount);
                                });
                            }
                        }
                        finally
                        {
                            slotQueue.Enqueue(slot);
                            sem.Release();
                        }
                    }).ToList();

                    await Task.WhenAll(tasks);
                }
                finally
                {
                    foreach (var wc in workerClients) wc.Dispose();
                }

                LblStatus.Content = LocalizationService.Get("Status_Ready");
                AppendLog(FormatCompletionLog(LocalizationService.Format("Log_ParallelDoneFmt", targetNodes.Count)));
                return;
            }

            // === 2. 速度測定を含むモード ===
            TelegramConfig? tgConfig = null;
            if (mode == "TELEGRAM")
            {
                tgConfig = LoadOrPromptTelegramConfig();
                if (tgConfig == null) return;
            }

            for (int i = 0; i < targetNodes.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                int nodeIndex = targetNodes[i].Index;
                string node = targetNodes[i].Name;
                LblStatus.Content = LocalizationService.Format("Status_TestingNode", i + 1, targetNodes.Count, node);

                var switched = await SwitchNodeAsync(api, node, ct);
                if (!switched)
                {
                    AppendLog($"[{i + 1}/{targetNodes.Count}] {LocalizationService.Format("Log_SwitchFailedFmt", node)}");
                    continue;
                }

                await Task.Delay(50, ct);

                string statusMeasuring = LocalizationService.Get("Status_Measuring");
                string statusWaiting = LocalizationService.Get("Status_Waiting");

                // ノード単位の経過タイマー（1秒間隔で "(0s)" → "(1s)" → "(2s)" と表示し、終了時に自動消去）
                var nodeSw = Stopwatch.StartNew();
                using var timerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                MeasureResult? activeTimerRow = null;
                string activeBaseDetail = "";

                void SetTimerTarget(MeasureResult? targetRow, string baseDetail)
                {
                    activeTimerRow = targetRow;
                    activeBaseDetail = baseDetail;
                    if (targetRow != null)
                    {
                        targetRow.Detail = $"{baseDetail} ({(int)Math.Round(nodeSw.Elapsed.TotalSeconds)}s)";
                    }
                }

                var elapsedTimerTask = Task.Run(async () =>
                {
                    using var periodicTimer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                    try
                    {
                        while (await periodicTimer.WaitForNextTickAsync(timerCts.Token).ConfigureAwait(false))
                        {
                            var target = activeTimerRow;
                            var text = activeBaseDetail;
                            int curSec = (int)Math.Round(nodeSw.Elapsed.TotalSeconds);
                            if (target != null)
                            {
                                await Dispatcher.InvokeAsync(() =>
                                {
                                    if (target.Status == statusMeasuring)
                                    {
                                        target.Detail = $"{text} ({curSec}s)";
                                    }
                                });
                            }
                        }
                    }
                    catch { }
                }, timerCts.Token);

                try
                {
                    switch (mode)
                    {
                        case "YT_BOTH":
                            {
                                LblStatus.Content = LocalizationService.Format("Status_YtSpeedNode", i + 1, targetNodes.Count, node);
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> (1/2) ... ");
                                int logPos = TxtLog.Text.TrimEnd('\r', '\n').Length;

                                string initStage = LocalizationService.Get("Stage_YtDlpStarting");
                                var row = new MeasureResult(nodeIndex, node, statusMeasuring, "-", "-", null, "-", null, null, null, null, initStage);
                                _results.Add(row);
                                GridResults.ScrollIntoView(row);
                                SetTimerTarget(row, initStage);

                                var spd = await MeasurementService.MeasureYtDlpBurstAsync(
                                    ytdlpPath!, LocalProxyPort, targetUrl, ct,
                                    onProgress: (curMbs, curMb, elapsed) =>
                                    {
                                        UpdateLogSuffix(logPos, $"{curMbs:F2} MB/s ({curMb:F1} MB / {elapsed:F1}s)");
                                        Dispatcher.InvokeAsync(() =>
                                        {
                                            double avg = elapsed > 0.05 ? Math.Round(curMb / elapsed, 2) : curMbs;
                                            row.AvgSpeed = avg;
                                            if (!row.PeakSpeed.HasValue || curMbs > row.PeakSpeed.Value) row.PeakSpeed = Math.Round(curMbs, 2);
                                            row.TotalMb = Math.Round(curMb, 1);
                                            SetTimerTarget(row, LocalizationService.Format("Stage_YtReceivingFmt", curMb));
                                        });
                                    },
                                    onStage: stage =>
                                    {
                                        UpdateLogSuffix(logPos, stage);
                                        Dispatcher.InvokeAsync(() => SetTimerTarget(row, stage));
                                    });

                                if (!spd.Ok)
                                {
                                    UpdateLogSuffix(logPos, LocalizationService.Get("Log_Timeout"));
                                    deadCount++;
                                    var detail = LocalizationService.Get("Detail_YtTimeout");
                                    SetTimerTarget(null, "");
                                    row.Status = "DEAD";
                                    row.AvgSpeed = null;
                                    row.PeakSpeed = null;
                                    row.TotalMb = null;
                                    row.Detail = detail;
                                    AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [DEAD] {detail}");
                                    LblSummary.Content = LocalizationService.Format("Summary_YtBothFmt", okCount, ngOrCnCount, deadCount, speedOkCount);
                                    break;
                                }

                                UpdateLogSuffix(logPos, LocalizationService.Format("Log_SpeedDoneFmt", spd.AvgMbs, spd.TotalMb));
                                speedOkCount++;
                                row.AvgSpeed = Math.Round(spd.AvgMbs, 2);
                                row.PeakSpeed = Math.Round(spd.PeakMbs, 2);
                                row.TotalMb = Math.Round(spd.TotalMb, 1);
                                SetTimerTarget(row, LocalizationService.Get("Stage_YtCheckingRegion"));

                                LblStatus.Content = LocalizationService.Format("Status_YtRegionNode", i + 1, targetNodes.Count, node);
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> (2/2) ... ");
                                int regLogPos = TxtLog.Text.TrimEnd('\r', '\n').Length;

                                var regTask = MeasurementService.CheckYouTubeRegionAsync(checkClient, DefaultYtRegionUrl, ct);
                                var dualTask = Task.Run(async () =>
                                {
                                    var d = await MeasurementService.CheckNodeDualStackAsync(checkClient, ct);
                                    await Dispatcher.InvokeAsync(() =>
                                    {
                                        row.Ipv4 = d.Ipv4;
                                        row.Ipv4LatencyMs = d.Ipv4Ms;
                                        row.Ipv6 = d.Ipv6;
                                        row.Ipv6LatencyMs = d.Ipv6Ms;
                                    });
                                    return d;
                                }, ct);
                                await Task.WhenAll(regTask, dualTask);

                                var reg = await regTask;
                                var dual = await dualTask;

                                if (reg.Status == "OK") okCount++;
                                else if (reg.Status == "CN") ngOrCnCount++;
                                else deadCount++;

                                UpdateLogSuffix(regLogPos, LocalizationService.Format("Log_RegionDoneFmt", reg.Status));

                                double combinedMb = Math.Round(spd.TotalMb + reg.TotalMb + dual.TotalMb, 1);
                                var mergedDetail = $"{reg.Detail} | {combinedMb:F1}MB";
                                SetTimerTarget(null, "");
                                row.Status = reg.Status;
                                row.RegionCode = reg.GlCode;
                                row.TotalMb = combinedMb;
                                row.Detail = mergedDetail;

                                var ipTag = reg.Status == "DEAD" ? "" : $" [v4:{dual.Ipv4} / v6:{dual.Ipv6}]";
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [{reg.Status}]{ipTag} Avg {spd.AvgMbs:F2} MB/s | Peak {spd.PeakMbs:F2} MB/s ({mergedDetail})");
                                LblSummary.Content = LocalizationService.Format("Summary_YtBothFmt", okCount, ngOrCnCount, deadCount, speedOkCount);
                                break;
                            }

                        case "GITHUB":
                        case "CLOUDFLARE":
                        case "CUSTOM_URL":
                            {
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> {modeItem.Content} ... ");
                                int logPos = TxtLog.Text.TrimEnd('\r', '\n').Length;

                                string initStage = LocalizationService.Get("Stage_DirectDownloading");
                                var row = new MeasureResult(nodeIndex, node, statusMeasuring, "-", "-", null, "-", null, null, null, null, initStage);
                                _results.Add(row);
                                GridResults.ScrollIntoView(row);
                                SetTimerTarget(row, initStage);

                                var swDirect = Stopwatch.StartNew();
                                long maxBytes = mode == "GITHUB" ? GitHubMaxBytes : CloudflareMaxBytes;
                                var spd = await MeasurementService.MeasureDirectDownloadAsync(
                                    speedClient, api, LocalApiPort, node, targetUrl, maxBytes, ct,
                                    (curMbs, curMb) =>
                                    {
                                        UpdateLogSuffix(logPos, $"{curMbs:F2} MB/s ({curMb:F1} MB)");
                                        Dispatcher.InvokeAsync(() =>
                                        {
                                            double elapsed = Math.Max(swDirect.Elapsed.TotalSeconds, 0.1);
                                            row.AvgSpeed = Math.Round(curMb / elapsed, 2);
                                            if (!row.PeakSpeed.HasValue || curMbs > row.PeakSpeed.Value) row.PeakSpeed = Math.Round(curMbs, 2);
                                            row.TotalMb = Math.Round(curMb, 1);
                                        });
                                    });

                                SetTimerTarget(null, "");
                                if (spd.Ok)
                                {
                                    speedOkCount++;
                                    var detail = $"TTFB {spd.LatencySec:F2}s / DL {spd.DlTimeSec:F2}s";
                                    row.Status = "OK";
                                    row.Ipv4 = spd.IpVersion == "IPv4" ? spd.IpAddress : "-";
                                    row.Ipv4LatencyMs = spd.IpVersion == "IPv4" ? Math.Round(spd.LatencySec * 1000, 0) : null;
                                    row.Ipv6 = spd.IpVersion == "IPv6" ? spd.IpAddress : "-";
                                    row.Ipv6LatencyMs = spd.IpVersion == "IPv6" ? Math.Round(spd.LatencySec * 1000, 0) : null;
                                    row.AvgSpeed = spd.AvgMbs;
                                    row.PeakSpeed = spd.PeakMbs;
                                    row.TotalMb = spd.TotalMb;
                                    row.Detail = detail;
                                    AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [{spd.IpVersion}: {spd.IpAddress}] Avg {spd.AvgMbs:F2} MB/s (Peak {spd.PeakMbs:F2} MB/s)");
                                }
                                else
                                {
                                    deadCount++;
                                    row.Status = "DEAD";
                                    row.AvgSpeed = null;
                                    row.PeakSpeed = null;
                                    row.TotalMb = null;
                                    row.Detail = spd.ErrorDetail;
                                    AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [DEAD] {spd.ErrorDetail}");
                                }

                                LblSummary.Content = LocalizationService.Format("Summary_SpeedFmt", speedOkCount, deadCount);
                                break;
                            }

                        case "TWITTER":
                            {
                                LblStatus.Content = LocalizationService.Format("Status_TwitterNode", i + 1, targetNodes.Count, node);
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> {modeItem.Content} ... ");
                                int logPos = TxtLog.Text.TrimEnd('\r', '\n').Length;

                                string twConnectStage = LocalizationService.Get("Stage_TwConnecting");
                                var siteRow = new MeasureResult(nodeIndex, node, statusMeasuring, "-", "-", null, "-", null, null, null, null, twConnectStage, SubOrder: 0);
                                var imgRow = new MeasureResult(nodeIndex, LocalizationService.Get("Row_TwitterImg"), statusWaiting, "-", "-", null, "-", null, null, null, null, "-", SubOrder: 1);
                                var vidRow = new MeasureResult(nodeIndex, LocalizationService.Get("Row_TwitterVid"), statusWaiting, "-", "-", null, "-", null, null, null, null, "-", SubOrder: 2);

                                _results.Add(siteRow);
                                _results.Add(imgRow);
                                _results.Add(vidRow);
                                GridResults.ScrollIntoView(vidRow);
                                SetTimerTarget(siteRow, twConnectStage);

                                UpdateLogSuffix(logPos, LocalizationService.Get("Log_TwitterProbing"));
                                string probeUrl = string.IsNullOrWhiteSpace(targetUrl) ? DefaultTwitterUrl : targetUrl;

                                var dualTask = Task.Run(async () =>
                                {
                                    var dual = await MeasurementService.CheckNodeDualStackAsync(checkClient, ct);
                                    await Dispatcher.InvokeAsync(() =>
                                    {
                                        siteRow.Ipv4 = dual.Ipv4;
                                        siteRow.Ipv4LatencyMs = dual.Ipv4Ms;
                                        siteRow.Ipv6 = dual.Ipv6;
                                        siteRow.Ipv6LatencyMs = dual.Ipv6Ms;
                                    });
                                    return dual;
                                }, ct);

                                var twTask = MeasurementService.MeasureTwitterThreeTierAsync(
                                    speedClient, api, LocalApiPort, node, probeUrl, ct,
                                    onSiteProgress: (avg, peak, mb) => Dispatcher.InvokeAsync(() =>
                                    {
                                        siteRow.AvgSpeed = avg > 0 ? avg : null;
                                        siteRow.PeakSpeed = peak > 0 ? peak : null;
                                        siteRow.TotalMb = mb > 0 ? mb : null;
                                    }),
                                    onImgProgress: (avg, peak, mb) => Dispatcher.InvokeAsync(() =>
                                    {
                                        if (siteRow.Status == statusMeasuring)
                                        {
                                            siteRow.Status = "OK";
                                            siteRow.Detail = LocalizationService.Get("Stage_TwSiteDone");
                                        }
                                        imgRow.Status = statusMeasuring;
                                        SetTimerTarget(imgRow, LocalizationService.Get("Stage_TwMeasuringImg"));
                                        imgRow.AvgSpeed = avg > 0 ? avg : null;
                                        imgRow.PeakSpeed = peak > 0 ? peak : null;
                                        imgRow.TotalMb = mb > 0 ? mb : null;
                                    }),
                                    onVidProgress: (avg, peak, mb) => Dispatcher.InvokeAsync(() =>
                                    {
                                        if (imgRow.Status == statusMeasuring)
                                        {
                                            imgRow.Status = "OK";
                                            imgRow.Detail = LocalizationService.Get("Stage_TwImgDone");
                                        }
                                        vidRow.Status = statusMeasuring;
                                        SetTimerTarget(vidRow, LocalizationService.Get("Stage_TwMeasuringVid"));
                                        vidRow.AvgSpeed = avg > 0 ? avg : null;
                                        vidRow.PeakSpeed = peak > 0 ? peak : null;
                                        vidRow.TotalMb = mb > 0 ? mb : null;
                                    }));

                                await Task.WhenAll(twTask, dualTask);
                                var (site, img, vid) = await twTask;

                                SetTimerTarget(null, "");
                                bool anyOk = site.Ok || img.Ok || vid.Ok;
                                if (anyOk) speedOkCount++;
                                else deadCount++;

                                siteRow.Status = site.Ok ? "OK" : "DEAD";
                                siteRow.AvgSpeed = site.Ok && site.AvgMbs > 0 ? site.AvgMbs : null;
                                siteRow.PeakSpeed = site.Ok && site.PeakMbs > 0 ? site.PeakMbs : null;
                                siteRow.TotalMb = site.Ok && site.TotalMb > 0 ? site.TotalMb : null;
                                siteRow.Detail = site.Detail;

                                imgRow.Status = img.Ok ? "OK" : "DEAD";
                                imgRow.Ipv4 = img.Ok && img.IpVersion == "IPv4" ? img.IpAddress : "-";
                                imgRow.Ipv4LatencyMs = img.Ok && img.IpVersion == "IPv4" ? img.TtfbMs : null;
                                imgRow.Ipv6 = img.Ok && img.IpVersion == "IPv6" ? img.IpAddress : "-";
                                imgRow.Ipv6LatencyMs = img.Ok && img.IpVersion == "IPv6" ? img.TtfbMs : null;
                                imgRow.AvgSpeed = img.Ok && img.AvgMbs > 0 ? img.AvgMbs : null;
                                imgRow.PeakSpeed = img.Ok && img.PeakMbs > 0 ? img.PeakMbs : null;
                                imgRow.TotalMb = img.Ok && img.TotalMb > 0 ? img.TotalMb : null;
                                imgRow.Detail = img.Detail;

                                vidRow.Status = vid.Ok ? "OK" : "DEAD";
                                vidRow.Ipv4 = vid.Ok && vid.IpVersion == "IPv4" ? vid.IpAddress : "-";
                                vidRow.Ipv4LatencyMs = vid.Ok && vid.IpVersion == "IPv4" ? vid.TtfbMs : null;
                                vidRow.Ipv6 = vid.Ok && vid.IpVersion == "IPv6" ? vid.IpAddress : "-";
                                vidRow.Ipv6LatencyMs = vid.Ok && vid.IpVersion == "IPv6" ? vid.TtfbMs : null;
                                vidRow.AvgSpeed = vid.Ok && vid.AvgMbs > 0 ? vid.AvgMbs : null;
                                vidRow.PeakSpeed = vid.Ok && vid.PeakMbs > 0 ? vid.PeakMbs : null;
                                vidRow.TotalMb = vid.Ok && vid.TotalMb > 0 ? vid.TotalMb : null;
                                vidRow.Detail = vid.Detail;

                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [Site:{(site.Ok ? "OK" : "DEAD")} {site.AvgMbs:F2}MB/s | Img:{(img.Ok ? "OK" : "DEAD")} {img.AvgMbs:F2}MB/s | Vid:{(vid.Ok ? "OK" : "DEAD")} {vid.AvgMbs:F2}MB/s]");
                                LblSummary.Content = LocalizationService.Format("Summary_SpeedFmt", speedOkCount, deadCount);
                                break;
                            }

                        case "TELEGRAM":
                            {
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> {modeItem.Content} ... ");
                                int logPos = TxtLog.Text.TrimEnd('\r', '\n').Length;

                                string tgInitStage = LocalizationService.Get("Stage_TgConnecting");
                                var row = new MeasureResult(nodeIndex, node, statusMeasuring, "-", "-", null, "-", null, null, null, null, tgInitStage);
                                _results.Add(row);
                                GridResults.ScrollIntoView(row);
                                SetTimerTarget(row, tgInitStage);

                                var tg = await MeasurementService.MeasureTelegramMediaAsync(
                                    tgConfig!.ApiId, tgConfig.ApiHash, tgConfig.Phone, targetUrl,
                                    ToolsDir, TgSessionPath, LocalProxyPort,
                                    (t, m) => Dispatcher.Invoke(() => PromptInput(t, m)),
                                    ct, status =>
                                    {
                                        UpdateLogSuffix(logPos, status);
                                        Dispatcher.InvokeAsync(() => SetTimerTarget(row, status));
                                    });

                                SetTimerTarget(null, "");
                                if (tg.Ok)
                                {
                                    speedOkCount++;
                                    var detail = $"DC{tg.DcId} | {tg.TotalMb:F1}MB";
                                    var ipInfo = await MeasurementService.DetectTestedIpInfoAsync(api, LocalApiPort, node, ct);
                                    row.Status = "OK";
                                    row.RegionCode = $"DC{tg.DcId}";
                                    row.Ipv4 = ipInfo.IpVersion == "IPv4" ? ipInfo.IpAddress : "-";
                                    row.Ipv6 = ipInfo.IpVersion == "IPv6" ? ipInfo.IpAddress : "-";
                                    row.AvgSpeed = tg.AvgMbs;
                                    row.PeakSpeed = tg.PeakMbs;
                                    row.TotalMb = tg.TotalMb;
                                    row.Detail = detail;
                                    AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [OK] [{ipInfo.IpVersion}: {ipInfo.IpAddress}] Avg {tg.AvgMbs:F2} MB/s | Peak {tg.PeakMbs:F2} MB/s ({detail})");
                                }
                                else
                                {
                                    deadCount++;
                                    row.Status = "DEAD";
                                    row.Detail = tg.ErrorDetail;
                                    AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [DEAD] {tg.ErrorDetail}");
                                }

                                LblSummary.Content = LocalizationService.Format("Summary_SpeedFmt", speedOkCount, deadCount);
                                break;
                            }

                        case "GOOGLE_SPEED":
                            {
                                LblStatus.Content = LocalizationService.Format("Status_GoogleNode", i + 1, targetNodes.Count, node);
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> {modeItem.Content} ... ");
                                int logPos = TxtLog.Text.TrimEnd('\r', '\n').Length;

                                string gInitStage = LocalizationService.Get("Stage_GoogleMeasuring");
                                var row = new MeasureResult(nodeIndex, node, statusMeasuring, "-", "-", null, "-", null, null, null, null, gInitStage);
                                _results.Add(row);
                                GridResults.ScrollIntoView(row);
                                SetTimerTarget(row, gInitStage);

                                UpdateLogSuffix(logPos, LocalizationService.Get("Log_GoogleProbing"));
                                string probeUrl = string.IsNullOrWhiteSpace(targetUrl) ? DefaultGoogleSpeedUrl : targetUrl;

                                var gSpeedTask = MeasurementService.MeasureGoogleSpeedAsync(speedClient, probeUrl, ct);
                                var dualTask = Task.Run(async () =>
                                {
                                    var d = await MeasurementService.CheckNodeDualStackAsync(checkClient, ct);
                                    await Dispatcher.InvokeAsync(() =>
                                    {
                                        row.Ipv4 = d.Ipv4;
                                        row.Ipv4LatencyMs = d.Ipv4Ms;
                                        row.Ipv6 = d.Ipv6;
                                        row.Ipv6LatencyMs = d.Ipv6Ms;
                                    });
                                    return d;
                                }, ct);
                                await Task.WhenAll(gSpeedTask, dualTask);

                                var gSpeed = await gSpeedTask;
                                var dual = await dualTask;

                                SetTimerTarget(null, "");
                                if (!gSpeed.Ok)
                                {
                                    deadCount++;
                                    row.Status = "DEAD";
                                    row.Detail = gSpeed.Detail;
                                    AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [DEAD] {gSpeed.Detail}");
                                    LblSummary.Content = LocalizationService.Format("Summary_SpeedFmt", speedOkCount, deadCount);
                                    break;
                                }

                                speedOkCount++;
                                double combinedMb = Math.Round(gSpeed.TotalMb + dual.TotalMb, 2);

                                row.Status = "OK";
                                row.AvgSpeed = gSpeed.AvgMbs;
                                row.PeakSpeed = gSpeed.PeakMbs;
                                row.TotalMb = combinedMb > 0 ? combinedMb : null;
                                row.Detail = gSpeed.Detail;

                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [OK] [v4:{dual.Ipv4} / v6:{dual.Ipv6}] Avg {gSpeed.AvgMbs:F2} MB/s | Peak {gSpeed.PeakMbs:F2} MB/s ({gSpeed.Detail})");
                                LblSummary.Content = LocalizationService.Format("Summary_SpeedFmt", speedOkCount, deadCount);
                                break;
                            }
                    }
                }
                finally
                {
                    timerCts.Cancel();
                    try { await elapsedTimerTask; } catch { }
                }
            } // ← for ループの閉じ括弧

            LblStatus.Content = LocalizationService.Get("Status_Ready");
            AppendLog(FormatCompletionLog(LocalizationService.Get("Log_AllTestsDone")));
        } // ← BtnStart_Click 全体の try ブロックの閉じ括弧（ここが不足しています）
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            LblStatus.Content = LocalizationService.Get("Status_Cancelled");
            AppendLog(FormatCompletionLog(LocalizationService.Get("Log_CancelledByUser")));
        }
        catch (Exception ex)
        {
            LblStatus.Content = LocalizationService.Get("Status_ErrorExit");
            AppendLog(LocalizationService.Format("Log_ExecErrorFmt", ex.Message));
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            SetRunningState(false);
            UpdateSelectedCount();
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
        CmbSubUrl.IsEnabled = !busy;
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
        {
            BtnExport.IsEnabled = !_isBusy && _results.Count > 0;
        }
    }

    private void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        if (_results.Count == 0)
        {
            MessageBox.Show(LocalizationService.Get("Dlg_NoResults"), "Info", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var modeText = (CmbTestMode.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Results";
        var safeModeTag = (CmbTestMode.SelectedItem as ComboBoxItem)?.Tag?.ToString()?.ToLowerInvariant() ?? "result";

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

            var ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
            if (ext == ".txt")
            {
                ResultExporter.ExportToTxt(dlg.FileName, exportItems, modeText, TxtTargetUrl.Text.Trim(), LblSummary.Content?.ToString());
            }
            else
            {
                ResultExporter.ExportToCsv(dlg.FileName, exportItems);
            }

            LblStatus.Content = LocalizationService.Format("Status_ExportedFmt", Path.GetFileName(dlg.FileName));
            AppendLog(LocalizationService.Format("Log_ExportedFmt", dlg.FileName, exportItems.Count));
        }
        catch (Exception ex)
        {
            AppendLog(LocalizationService.Format("Log_ExportErrorFmt", ex.Message));
            MessageBox.Show(LocalizationService.Format("Log_ExportErrorFmt", ex.Message), "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // === ローカル Mihomo プロセス・API ヘルパー ===
    private static string? ResolveExecutablePath(string inputPath)
    {
        if (string.IsNullOrWhiteSpace(inputPath)) return null;
        if (File.Exists(inputPath)) return Path.GetFullPath(inputPath);

        var inBaseDir = Path.Combine(AppContext.BaseDirectory, inputPath);
        if (File.Exists(inBaseDir)) return inBaseDir;

        var fileNameOnly = Path.GetFileName(inputPath);
        var inToolsDir = Path.Combine(ToolsDir, fileNameOnly);
        if (File.Exists(inToolsDir)) return inToolsDir;

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim(), fileNameOnly);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }
        return null;
    }

    private static async Task<byte[]> DownloadSubscriptionAsync(string url)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("clash-verge/v1.7.7");

        using var resp = await client.GetAsync(url);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync();
    }

    private void StartLocalMihomo(string mihomoPath, string workDir, string configFile)
    {
        var psi = new ProcessStartInfo
        {
            FileName = mihomoPath,
            Arguments = $"-d \"{workDir}\" -f \"{configFile}\"",
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        _mihomoProc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start mihomo.exe.");
    }

    private void StopLocalMihomo()
    {
        if (_mihomoProc != null)
        {
            try
            {
                if (!_mihomoProc.HasExited)
                {
                    _mihomoProc.Kill(entireProcessTree: true);
                    _mihomoProc.WaitForExit(2000);
                }
            }
            catch { }
            finally
            {
                _mihomoProc.Dispose();
                _mihomoProc = null;
            }
        }

        if (!string.IsNullOrEmpty(_workDir) && Directory.Exists(_workDir))
        {
            try { Directory.Delete(_workDir, recursive: true); } catch { }
            _workDir = null;
        }
    }

    private static HttpClient CreateLocalApiClient()
    {
        var handler = new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(3) };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", LocalSecret);
        return client;
    }

    private static HttpClient CreateLocalProxyHttpClient(double timeoutSeconds, int proxyPort = LocalProxyPort)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = new WebProxy($"http://127.0.0.1:{proxyPort}"),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 8,
            ConnectTimeout = TimeSpan.FromSeconds(ConnectTimeoutSeconds),
            PooledConnectionLifetime = TimeSpan.Zero,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUserAgent);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        client.DefaultRequestHeaders.ConnectionClose = true;
        return client;
    }

    private async Task<List<string>> WaitAndFetchNodesAsync(HttpClient api, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        var url = $"http://127.0.0.1:{LocalApiPort}/proxies/{Uri.EscapeDataString(TestGroupName)}";

        while (DateTime.UtcNow < deadline)
        {
            if (_mihomoProc is { HasExited: true })
            {
                var err = await _mihomoProc.StandardError.ReadToEndAsync();
                var outText = await _mihomoProc.StandardOutput.ReadToEndAsync();
                throw new InvalidOperationException($"Mihomo exited unexpectedly:\n{err}\n{outText}".Trim());
            }

            try
            {
                using var resp = await api.GetAsync(url);
                if (resp.IsSuccessStatusCode)
                {
                    var json = await resp.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(json);
                    var list = new List<string>();
                    if (doc.RootElement.TryGetProperty("all", out var allEl) && allEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in allEl.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                            {
                                list.Add(s);
                            }
                        }
                    }
                    return list;
                }
            }
            catch { }

            await Task.Delay(200);
        }

        throw new TimeoutException("Timed out waiting for Mihomo API response.");
    }

    private static Task<bool> SwitchNodeAsync(HttpClient api, string nodeName, CancellationToken ct)
        => SwitchNodeInGroupAsync(api, TestGroupName, nodeName, ct);

    private static async Task<bool> SwitchNodeInGroupAsync(HttpClient api, string groupName, string nodeName, CancellationToken ct)
    {
        var url = $"http://127.0.0.1:{LocalApiPort}/proxies/{Uri.EscapeDataString(groupName)}";
        var payload = JsonSerializer.Serialize(new { name = nodeName });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await api.PutAsync(url, content, ct);
        return resp.IsSuccessStatusCode;
    }
}