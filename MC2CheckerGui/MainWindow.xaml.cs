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

        CmbSubUrl.ItemsSource = _subUrlHistory;
        ListNodes.ItemsSource = _nodes;
        GridResults.ItemsSource = _results;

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

    private void CmbLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbLanguage?.SelectedItem is ComboBoxItem item && item.Tag is string langCode)
        {
            LocalizationService.SetLanguage(langCode);
            RefreshDataGridHeaders();
        }
    }

    private void BtnApplyLanguage_Click(object sender, RoutedEventArgs e)
    {
        if (CmbLanguage?.SelectedItem is ComboBoxItem item && item.Tag is string langCode)
        {
            LocalizationService.SetLanguage(langCode);
            RefreshDataGridHeaders();
        }
    }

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
            ? $"{baseMessage} (合計受信データ量: {totalMb:F1} MB / {totalMb / 1024.0:F2} GB)"
            : $"{baseMessage} (合計受信データ量: {totalMb:F1} MB)";
    }

    private IEnumerable<NodeItem> GetVisibleNodes()
        => _nodesView?.Cast<NodeItem>() ?? _nodes;

    private void UpdateSelectedCount()
    {
        var visibleList = GetVisibleNodes().ToList();
        var selectedVisible = visibleList.Count(n => n.IsSelected);
        LblSelectedCount.Text = $"選択中: {selectedVisible} / {visibleList.Count} 件";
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
                if (TxtTargetUrl.Text is DefaultPing204Url or DefaultYtVideoUrl or DefaultGitHubUrl or DefaultCloudflareUrl or DefaultYtRegionUrl or DefaultGeminiUrl or DefaultGoogleSpeedUrl or DefaultTelegramUrl)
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
            Title = "mihomo.exe を選択",
            Filter = "実行ファイル (*.exe)|*.exe|すべてのファイル (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) TxtMihomoPath.Text = dlg.FileName;
    }

    private void BtnBrowseYtDlp_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "yt-dlp.exe を選択",
            Filter = "実行ファイル (*.exe)|*.exe|すべてのファイル (*.*)|*.*"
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
            LblStatus.Content = "最新ツールの取得・更新が完了しました";
            AppendLog("すべての実行ツールの取得・更新が完了しました。");
        }
        catch (Exception ex)
        {
            LblStatus.Content = "ツール取得エラー";
            AppendLog($"GitHub ツール取得エラー: {ex.Message}");
            MessageBox.Show($"GitHub からのツール取得に失敗しました:\n{ex.Message}",
                "ダウンロードエラー", MessageBoxButton.OK, MessageBoxImage.Error);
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
        AppendLog("Checking for latest release on GitHub (MetaCubeX/mihomo)...");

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
            throw new InvalidOperationException("mihomo の Windows 64bit 用 ZIP アセットが見つかりませんでした。");

        LblStatus.Content = $"mihomo {tag} をダウンロード中...";
        AppendLog($"ダウンロード開始: {assetName} ({tag})");

        var zipBytes = await client.GetByteArrayAsync(downloadUrl, ct);
        var tempZip = Path.Combine(Path.GetTempPath(), $"mihomo_{Guid.NewGuid():N}.zip");

        try
        {
            await File.WriteAllBytesAsync(tempZip, zipBytes, ct);
            using var archive = ZipFile.OpenRead(tempZip);
            var exeEntry = archive.Entries.FirstOrDefault(e => e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("ダウンロードした ZIP 内に .exe ファイルが含まれていませんでした。");

            var tempExe = destExe + ".tmp";
            exeEntry.ExtractToFile(tempExe, overwrite: true);
            File.Move(tempExe, destExe, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }

        AppendLog($"mihomo.exe ({tag}) を保存しました: {destExe}");
        return destExe;
    }

    private async Task<string> DownloadLatestYtDlpAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(ToolsDir);
        var destExe = Path.Combine(ToolsDir, "yt-dlp.exe");

        LblStatus.Content = "GitHub から最新 yt-dlp の情報を取得中...";
        AppendLog("GitHub (yt-dlp/yt-dlp) の最新リリースを確認中...");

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

        LblStatus.Content = $"yt-dlp {tag} をダウンロード中...";
        AppendLog($"ダウンロード開始: yt-dlp.exe ({tag})");

        var exeBytes = await client.GetByteArrayAsync(downloadUrl, ct);
        var tempExe = destExe + ".tmp";
        await File.WriteAllBytesAsync(tempExe, exeBytes, ct);
        File.Move(tempExe, destExe, overwrite: true);

        AppendLog($"yt-dlp.exe ({tag}) を保存しました: {destExe} ({exeBytes.Length / 1048576.0:F1} MB)");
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
            MessageBox.Show("サブスク URL を入力してください。", "入力不足", MessageBoxButton.OK, MessageBoxImage.Information);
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
                AppendLog("mihomo.exe が見つからないため、GitHub から自動ダウンロードします...");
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
                LblStatus.Content = "ローカルの保存済み YAML を読み込み中...";
                subBytes = await File.ReadAllBytesAsync(cachedYamlPath);
                loadedFromCache = true;
                var lastWrite = File.GetLastWriteTime(cachedYamlPath);
                AppendLog($"ローカル YAML を読み込みました: {Path.GetFileName(cachedYamlPath)} ({subBytes.Length / 1024.0:F1} KB / 更新日時: {lastWrite:yyyy-MM-dd HH:mm:ss})");
            }
            else
            {
                LblStatus.Content = forceUpdate ? "最新のサブスクをダウンロードして更新中..." : "サブスクをダウンロード中...";
                AppendLog($"{(forceUpdate ? "サブスク更新ダウンロード中" : "サブスクをダウンロード中")}: {subUrl}");
                subBytes = await DownloadSubscriptionAsync(subUrl);
                await File.WriteAllBytesAsync(cachedYamlPath, subBytes);
                AppendLog($"ダウンロード完了・ローカル保存済: {Path.GetFileName(cachedYamlPath)} ({subBytes.Length / 1024.0:F1} KB)");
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

            LblStatus.Content = "Mihomo コアを起動してノードを解析中...";
            StartLocalMihomo(mihomoPath, _workDir, configFile);

            using var api = CreateLocalApiClient();
            var rawNodes = await WaitAndFetchNodesAsync(api, TimeSpan.FromSeconds(10));

            var filtered = rawNodes
                .Where(n => n is not ("DIRECT" or "REJECT" or "GLOBAL"))
                .Where(n => !ExcludeRegex.IsMatch(n))
                .ToList();

            _suppressSelectionUpdate = true;
            foreach (var name in filtered)
            {
                var item = new NodeItem(_nodes.Count + 1, name, isSelected: true);
                item.PropertyChanged += NodeItem_PropertyChanged;
                _nodes.Add(item);
            }
            _suppressSelectionUpdate = false;

            var sourceLabel = loadedFromCache ? "ローカルYAML" : (forceUpdate ? "最新更新" : "新規DL");
            LblStatus.Content = $"読込完了 [{sourceLabel}] ({_nodes.Count} ノード)";
            AppendLog($"ノード読込完了 [{sourceLabel}]: 有効 {_nodes.Count} 件 (除外 {rawNodes.Count - _nodes.Count} 件)");
        }
        catch (Exception ex)
        {
            StopLocalMihomo();
            LblStatus.Content = "読込エラー";
            AppendLog($"サブスク読込エラー: {ex.Message}");
            MessageBox.Show($"サブスクの読み込みに失敗しました:\n{ex.Message}", "読込エラー", MessageBoxButton.OK, MessageBoxImage.Error);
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
            MessageBox.Show("先に「サブスク読込」を実行してください。", "未読込", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var targetNodes = GetVisibleNodes().Where(n => n.IsSelected).Select(n => (n.Index, n.Name)).ToList();
        if (targetNodes.Count == 0)
        {
            MessageBox.Show("表示中のノードから測定対象を 1 件以上選択してください。", "ノード未選択", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var modeItem = (ComboBoxItem)CmbTestMode.SelectedItem;
        var mode = modeItem.Tag?.ToString() ?? "YT_REGION";
        var targetUrl = TxtTargetUrl.Text.Trim();

        var needYtDlp = mode is "YT_BOTH";
        var needUrlInput = mode is "YT_BOTH" or "GITHUB" or "CLOUDFLARE" or "CUSTOM_URL";

        if (needUrlInput && string.IsNullOrEmpty(targetUrl))
        {
            MessageBox.Show("テスト対象 URL を入力してください。", "入力不足", MessageBoxButton.OK, MessageBoxImage.Information);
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
                    AppendLog("yt-dlp.exe が見つからないため、GitHub から自動ダウンロードします...");
                    ytdlpPath = await DownloadLatestYtDlpAsync(ct);
                    TxtYtDlpPath.Text = ytdlpPath;
                }
            }

            using var api = CreateLocalApiClient();
            using var checkClient = CreateLocalProxyHttpClient(timeoutSeconds: 4.5);
            using var speedClient = CreateLocalProxyHttpClient(timeoutSeconds: MeasurementService.DirectMaxTimeSeconds + 2);

            AppendLog($"測定開始 [{modeItem.Content}]: 選択ノード {targetNodes.Count} 件");
            int okCount = 0, ngOrCnCount = 0, deadCount = 0, speedOkCount = 0;

            // === 1. 軽量判定のみ（PING_204 / YT_REGION / GEMINI）は 12 並列で高速実行 ===
            if (mode is "YT_REGION" or "GEMINI" or "PING_204")
            {
                AppendLog($"並列判定を実行中 ({RegionCheckConcurrency}並列): {modeItem.Content} ...");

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
                                Dispatcher.Invoke(() => AppendLog($"切替失敗: {node}"));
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
                                    LblStatus.Content = $"並列死活チェック中 ({done}/{targetNodes.Count})";
                                    _results.Add(new MeasureResult(
                                        nodeIndex, node, ping.Status, "-",
                                        ping.Ipv4, ping.Ipv4Ms, ping.Ipv6, ping.Ipv6Ms,
                                        null, null, ping.TotalMb > 0 ? ping.TotalMb : null, ping.Detail));

                                    var ipTag = ping.Status == "DEAD" ? "" : $" [v4:{ping.Ipv4} / v6:{ping.Ipv6}]";
                                    AppendLog($"[{done}/{targetNodes.Count}] {node} -> [{ping.Status}]{ipTag} {ping.Detail}");
                                    LblSummary.Content = $"生存(OK): {okCount} / 死亡(DEAD): {deadCount}";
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
                                    LblStatus.Content = $"並列判定中 ({done}/{targetNodes.Count})";
                                    _results.Add(new MeasureResult(
                                        nodeIndex, node, reg.Status, reg.GlCode,
                                        dual.Ipv4, dual.Ipv4Ms, dual.Ipv6, dual.Ipv6Ms,
                                        null, null, totalMb > 0 ? totalMb : null, reg.Detail));

                                    var ipTag = reg.Status == "DEAD" ? "" : $" [v4:{dual.Ipv4} / v6:{dual.Ipv6}]";
                                    AppendLog($"[{done}/{targetNodes.Count}] {node} -> [{reg.Status}]{ipTag} {reg.Detail}");
                                    LblSummary.Content = $"OK: {okCount} / 送中(CN): {ngOrCnCount} / DEAD: {deadCount}";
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
                                    LblStatus.Content = $"並列判定中 ({done}/{targetNodes.Count})";
                                    _results.Add(new MeasureResult(
                                        nodeIndex, node, gem.Status, gem.Country,
                                        dual.Ipv4, dual.Ipv4Ms, dual.Ipv6, dual.Ipv6Ms,
                                        null, null, totalMb > 0 ? totalMb : null, gem.Detail));

                                    var ipTag = gem.Status == "DEAD" ? "" : $" [v4:{dual.Ipv4} / v6:{dual.Ipv6}]";
                                    AppendLog($"[{done}/{targetNodes.Count}] {node} -> [{gem.Status}]{ipTag} {gem.Detail}");
                                    LblSummary.Content = $"OK: {okCount} / NG: {ngOrCnCount} / DEAD: {deadCount}";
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

                LblStatus.Content = "完了";
                AppendLog(FormatCompletionLog($"並列判定完了: 全 {targetNodes.Count} 件"));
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
                LblStatus.Content = $"測定中 ({i + 1}/{targetNodes.Count}): {node}";

                var switched = await SwitchNodeAsync(api, node, ct);
                if (!switched)
                {
                    AppendLog($"[{i + 1}/{targetNodes.Count}] 切替失敗: {node}");
                    continue;
                }

                await Task.Delay(50, ct);

                switch (mode)
                {
                    case "YT_BOTH":
                        {
                            // ① まず該当ノードの YouTube 速度測定を実行
                            LblStatus.Content = $"[速度測定] ({i + 1}/{targetNodes.Count}): {node}";
                            AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> (1/2) YouTube 速度測定中... ");
                            int logPos = TxtLog.Text.TrimEnd('\r', '\n').Length;

                            var spd = await MeasurementService.MeasureYtDlpBurstAsync(
                                ytdlpPath!, LocalProxyPort, targetUrl, ct,
                                (curMbs, curMb, elapsed) => UpdateLogSuffix(logPos, $"{curMbs:F2} MB/s ({curMb:F1} MB / {elapsed:F1}s)"));

                            if (!spd.Ok)
                            {
                                UpdateLogSuffix(logPos, "タイムアウト");
                                deadCount++;
                                var detail = "動画DLタイムアウト / 応答不良";
                                _results.Add(new MeasureResult(nodeIndex, node, "DEAD", "-", "-", null, "-", null, null, null, null, detail));
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [DEAD] {detail}");
                                LblSummary.Content = $"OK: {okCount} / CN: {ngOrCnCount} / DEAD: {deadCount} / 速度成功: {speedOkCount}";
                                break;
                            }

                            UpdateLogSuffix(logPos, $"完了 (平均 {spd.AvgMbs:F2} MB/s / 計 {spd.TotalMb:F1} MB)");
                            speedOkCount++;

                            // ② 続けて同じノードの YouTube 送中判定 ＋ IPv4/IPv6 デュアルスタック応答を同時実行
                            LblStatus.Content = $"[送中判定] ({i + 1}/{targetNodes.Count}): {node}";
                            AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> (2/2) YouTube 送中 & IP判定中... ");
                            int regLogPos = TxtLog.Text.TrimEnd('\r', '\n').Length;

                            var regTask = MeasurementService.CheckYouTubeRegionAsync(checkClient, DefaultYtRegionUrl, ct);
                            var dualTask = MeasurementService.CheckNodeDualStackAsync(checkClient, ct);
                            await Task.WhenAll(regTask, dualTask);

                            var reg = await regTask;
                            var dual = await dualTask;

                            if (reg.Status == "OK") okCount++;
                            else if (reg.Status == "CN") ngOrCnCount++;
                            else deadCount++;

                            UpdateLogSuffix(regLogPos, $"完了 ({reg.Status})");

                            double combinedMb = Math.Round(spd.TotalMb + reg.TotalMb + dual.TotalMb, 1);
                            var mergedDetail = $"{reg.Detail} | 計 {combinedMb:F1}MB";
                            _results.Add(new MeasureResult(
                                nodeIndex,
                                node,
                                reg.Status,
                                reg.GlCode,
                                dual.Ipv4,
                                dual.Ipv4Ms,
                                dual.Ipv6,
                                dual.Ipv6Ms,
                                spd.AvgMbs,
                                spd.PeakMbs,
                                combinedMb,
                                mergedDetail));

                            var ipTag = reg.Status == "DEAD" ? "" : $" [v4:{dual.Ipv4} / v6:{dual.Ipv6}]";
                            AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [{reg.Status}]{ipTag} 平均 {spd.AvgMbs:F2} MB/s | 最大 {spd.PeakMbs:F2} MB/s ({mergedDetail})");
                            LblSummary.Content = $"OK: {okCount} / CN: {ngOrCnCount} / DEAD: {deadCount} / 速度成功: {speedOkCount}";
                            break;
                        }

                    case "GITHUB":
                    case "CLOUDFLARE":
                    case "CUSTOM_URL":
                        {
                            AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> {modeItem.Content} 計測中... ");
                            int logPos = TxtLog.Text.TrimEnd('\r', '\n').Length;

                            long maxBytes = mode == "GITHUB" ? GitHubMaxBytes : CloudflareMaxBytes;
                            var spd = await MeasurementService.MeasureDirectDownloadAsync(
                                speedClient, api, LocalApiPort, node, targetUrl, maxBytes, ct,
                                (curMbs, curMb) => UpdateLogSuffix(logPos, $"{curMbs:F2} MB/s ({curMb:F1} MB)"));

                            if (spd.Ok)
                            {
                                speedOkCount++;
                                var detail = $"初期応答 {spd.LatencySec:F2}s / DL {spd.DlTimeSec:F2}s";
                                string v4Addr = spd.IpVersion == "IPv4" ? spd.IpAddress : "-";
                                string v6Addr = spd.IpVersion == "IPv6" ? spd.IpAddress : "-";
                                double? v4Lat = spd.IpVersion == "IPv4" ? spd.LatencySec : null;
                                double? v6Lat = spd.IpVersion == "IPv6" ? spd.LatencySec : null;

                                _results.Add(new MeasureResult(nodeIndex, node, "OK", "-", v4Addr, v4Lat, v6Addr, v6Lat, spd.AvgMbs, spd.PeakMbs, spd.TotalMb, detail));
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} → [{spd.IpVersion}: {spd.IpAddress}] 平均 {spd.AvgMbs:F2} MB/s (最大 {spd.PeakMbs:F2} MB/s)");
                            }
                            else
                            {
                                deadCount++;
                                _results.Add(new MeasureResult(nodeIndex, node, "DEAD", "-", "-", null, "-", null, null, null, null, spd.ErrorDetail));
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [DEAD] {spd.ErrorDetail}");
                            }

                            LblSummary.Content = $"速度成功: {speedOkCount} / 失敗: {deadCount}";
                            break;
                        }

                    case "TELEGRAM":
                        {
                            AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> {modeItem.Content} 計測中... ");
                            int logPos = TxtLog.Text.TrimEnd('\r', '\n').Length;
                            var tg = await MeasurementService.MeasureTelegramMediaAsync(
                                tgConfig!.ApiId, tgConfig.ApiHash, tgConfig.Phone, targetUrl,
                                ToolsDir, TgSessionPath, LocalProxyPort,
                                (t, m) => Dispatcher.Invoke(() => PromptInput(t, m)),
                                ct, status => UpdateLogSuffix(logPos, status));

                            if (tg.Ok)
                            {
                                speedOkCount++;
                                var detail = $"DC{tg.DcId} | 計 {tg.TotalMb:F1}MB";
                                var ipInfo = await MeasurementService.DetectTestedIpInfoAsync(api, LocalApiPort, node, ct);
                                string v4Addr = ipInfo.IpVersion == "IPv4" ? ipInfo.IpAddress : "-";
                                string v6Addr = ipInfo.IpVersion == "IPv6" ? ipInfo.IpAddress : "-";
                                _results.Add(new MeasureResult(nodeIndex, node, "OK", $"DC{tg.DcId}", v4Addr, null, v6Addr, null, tg.AvgMbs, tg.PeakMbs, tg.TotalMb, detail));
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [OK] [{ipInfo.IpVersion}: {ipInfo.IpAddress}] 平均 {tg.AvgMbs:F2} MB/s | 最大 {tg.PeakMbs:F2} MB/s ({detail})");
                            }
                            else
                            {
                                deadCount++;
                                _results.Add(new MeasureResult(nodeIndex, node, "DEAD", "-", "-", null, "-", null, null, null, null, tg.ErrorDetail));
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [DEAD] {tg.ErrorDetail}");
                            }

                            LblSummary.Content = $"速度成功: {speedOkCount} / 失敗: {deadCount}";
                            break;
                        }

                    case "GOOGLE_SPEED":
                        {
                            LblStatus.Content = $"Gemini 判定・速度計測中 ({i + 1}/{targetNodes.Count}): {node}";
                            AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> {modeItem.Content} 計測中... ");
                            int logPos = TxtLog.Text.TrimEnd('\r', '\n').Length;

                            UpdateLogSuffix(logPos, "アンロック & IP判定中...");
                            var gemTask = MeasurementService.CheckGeminiUnlockAsync(checkClient, DefaultGeminiUrl, ct);
                            var dualTask = MeasurementService.CheckNodeDualStackAsync(checkClient, ct);
                            await Task.WhenAll(gemTask, dualTask);

                            var gem = await gemTask;
                            var dual = await dualTask;

                            if (gem.Status == "DEAD")
                            {
                                deadCount++;
                                _results.Add(new MeasureResult(nodeIndex, node, "DEAD", "-", "-", null, "-", null, null, null, null, gem.Detail));
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [DEAD] {gem.Detail}");
                                LblSummary.Content = $"OK: {okCount} / NG: {ngOrCnCount} / DEAD: {deadCount} / 速度成功: {speedOkCount}";
                                break;
                            }

                            if (gem.Status != "OK")
                            {
                                ngOrCnCount++;
                                double ngMb = Math.Round(gem.TotalMb + dual.TotalMb, 2);
                                _results.Add(new MeasureResult(nodeIndex, node, gem.Status, gem.Country, dual.Ipv4, dual.Ipv4Ms, dual.Ipv6, dual.Ipv6Ms, null, null, ngMb > 0 ? ngMb : null, gem.Detail));
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [{gem.Status}] [v4:{dual.Ipv4} / v6:{dual.Ipv6}] {gem.Detail}");
                                LblSummary.Content = $"OK: {okCount} / NG: {ngOrCnCount} / DEAD: {deadCount} / 速度成功: {speedOkCount}";
                                break;
                            }

                            okCount++;

                            const string googleSpeedUrl = "https://dl.google.com/chrome/install/standalonesetup64.exe";
                            long maxBytes = 3L * 1024 * 1024;
                            var spd = await MeasurementService.MeasureDirectDownloadAsync(
                                speedClient, api, LocalApiPort, node, googleSpeedUrl, maxBytes, ct,
                                (curMbs, curMb) => UpdateLogSuffix(logPos, $"アンロックOK → 速度計測中: {curMbs:F2} MB/s ({curMb:F1} MB)"));

                            double combinedMb = Math.Round(gem.TotalMb + dual.TotalMb + (spd.Ok ? spd.TotalMb : 0), 2);
                            if (spd.Ok)
                            {
                                speedOkCount++;
                                var detail = $"{gem.Detail} | 初期応答 {spd.LatencySec:F2}s / DL {spd.DlTimeSec:F2}s";
                                _results.Add(new MeasureResult(nodeIndex, node, "OK", gem.Country, dual.Ipv4, dual.Ipv4Ms, dual.Ipv6, dual.Ipv6Ms, spd.AvgMbs, spd.PeakMbs, combinedMb, detail));
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [OK] [v4:{dual.Ipv4} / v6:{dual.Ipv6}] 平均 {spd.AvgMbs:F2} MB/s | 最大 {spd.PeakMbs:F2} MB/s ({detail})");
                            }
                            else
                            {
                                var detail = $"{gem.Detail} | 速度計測タイムアウト";
                                _results.Add(new MeasureResult(nodeIndex, node, "OK", gem.Country, dual.Ipv4, dual.Ipv4Ms, dual.Ipv6, dual.Ipv6Ms, null, null, combinedMb, detail));
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [OK] [v4:{dual.Ipv4} / v6:{dual.Ipv6}] {detail}");
                            }

                            LblSummary.Content = $"OK: {okCount} / NG: {ngOrCnCount} / DEAD: {deadCount} / 速度成功: {speedOkCount}";
                            break;
                        }
                }
            }

            LblStatus.Content = "完了";
            AppendLog(FormatCompletionLog("すべての選択ノードの測定が完了しました。"));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            LblStatus.Content = "中断されました";
            AppendLog(FormatCompletionLog("ユーザー操作により測定を中断しました。"));
        }
        catch (Exception ex)
        {
            LblStatus.Content = "エラー終了";
            AppendLog($"実行エラー: {ex.Message}");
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
        LblStatus.Content = "中断処理中...";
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
            MessageBox.Show("出力できる測定結果がありません。", "情報", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var modeText = (CmbTestMode.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "測定結果";
        var safeModeTag = (CmbTestMode.SelectedItem as ComboBoxItem)?.Tag?.ToString()?.ToLowerInvariant() ?? "result";

        var dlg = new SaveFileDialog
        {
            Title = "測定結果の出力",
            Filter = "CSV ファイル (*.csv)|*.csv|テキスト ファイル (*.txt)|*.txt",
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

            LblStatus.Content = $"結果を出力しました: {Path.GetFileName(dlg.FileName)}";
            AppendLog($"測定結果を出力しました: {dlg.FileName} ({exportItems.Count} 件)");
        }
        catch (Exception ex)
        {
            AppendLog($"結果出力エラー: {ex.Message}");
            MessageBox.Show($"ファイルの保存に失敗しました:\n{ex.Message}", "出力エラー", MessageBoxButton.OK, MessageBoxImage.Error);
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

        _mihomoProc = Process.Start(psi) ?? throw new InvalidOperationException("mihomo.exe の起動に失敗しました。");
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
                throw new InvalidOperationException($"Mihomo が異常終了しました:\n{err}\n{outText}".Trim());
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

        throw new TimeoutException("Mihomo API の応答待ちがタイムアウトしました。");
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