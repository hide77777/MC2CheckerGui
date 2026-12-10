using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace MC2CheckerGui.Services;

/// <summary>WebView2 専用プロファイルを用いた YouTube Cookie の自動更新・Netscape 形式書き出し。</summary>
public static class YouTubeCookieService
{
    public const string YouTubeHomeUrl = "https://www.youtube.com/";
    public const string YouTubeSignInUrl = "https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fwww.youtube.com%2F";

    public static string ProfileDir => Path.Combine(SettingsService.ToolsDir, "yt_webview_profile");
    public static string PrimaryCookiePath => Path.Combine(SettingsService.ToolsDir, "youtube_cookies.txt");
    public static string BackupCookiePath => Path.Combine(SettingsService.ToolsDir, "bak", "youtube_cookies.txt");

    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly SemaphoreSlim WebViewLock = new(1, 1);

    private static readonly HashSet<string> LoginCookieNames = new(StringComparer.Ordinal)
    {
        "LOGIN_INFO",
        "SID",
        "__Secure-1PSID",
        "__Secure-3PSID"
    };

    public static bool HasSavedProfile
    {
        get
        {
            try
            {
                return Directory.Exists(ProfileDir) && Directory.EnumerateFileSystemEntries(ProfileDir).Any();
            }
            catch
            {
                return false;
            }
        }
    }

    public static bool IsWebView2RuntimeAvailable()
    {
        try
        {
            return !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString());
        }
        catch
        {
            return false;
        }
    }

    public static async Task<CoreWebView2Environment> CreateEnvironmentAsync(int? localProxyPort)
    {
        Directory.CreateDirectory(ProfileDir);

        if (localProxyPort is > 0)
        {
            try
            {
                var options = new CoreWebView2EnvironmentOptions
                {
                    AdditionalBrowserArguments = $"--proxy-server=\"http://127.0.0.1:{localProxyPort}\""
                };
                return await CoreWebView2Environment.CreateAsync(null, ProfileDir, options);
            }
            catch
            {
                // 既存の同一プロファイルプロセスと引数が競合した場合はデフォルトオプションで再試行
            }
        }

        return await CoreWebView2Environment.CreateAsync(null, ProfileDir, null);
    }

    public static bool HasValidLoginCookies(IReadOnlyList<CoreWebView2Cookie> cookies)
    {
        var nowUtc = DateTime.UtcNow;
        foreach (var c in cookies)
        {
            if (string.IsNullOrEmpty(c.Value) || !LoginCookieNames.Contains(c.Name))
                continue;

            if (c.IsSession || c.Expires.ToUniversalTime() > nowUtc)
                return true;
        }
        return false;
    }

    public static async Task<(bool Saved, int CookieCount, bool HasLogin)> ExportCookiesFromWebViewAsync(
        CoreWebView2 coreWebView2,
        bool requireLogin)
    {
        var cookies = await coreWebView2.CookieManager.GetCookiesAsync(YouTubeHomeUrl);
        bool hasLogin = HasValidLoginCookies(cookies);
        if (requireLogin && !hasLogin)
            return (false, cookies.Count, false);

        string content = BuildNetscapeCookiesText(cookies, out int writtenCount);
        if (writtenCount == 0)
            return (false, 0, hasLogin);

        WriteCookieFiles(content);
        return (true, writtenCount, hasLogin);
    }

    /// <summary>保存済み専用プロファイルを使って裏側で YouTube へ接続し、最新 Cookie を自動更新する。</summary>
    public static async Task<(bool Refreshed, bool NeedsLogin, string? ErrorMessage)> TrySilentRefreshAsync(
        Window owner,
        int? localProxyPort,
        CancellationToken ct,
        Action<string>? onLog = null)
    {
        if (!HasSavedProfile)
            return (false, true, null);

        if (!IsWebView2RuntimeAvailable())
            return (false, false, "Microsoft Edge WebView2 Runtime が見つかりません");

        await WebViewLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var tcs = new TaskCompletionSource<(bool Refreshed, bool NeedsLogin, string? ErrorMessage)>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            await owner.Dispatcher.InvokeAsync(async () =>
            {
                Window? hostWin = null;
                WebView2? webView = null;
                try
                {
                    webView = new WebView2();
                    hostWin = new Window
                    {
                        Width = 1,
                        Height = 1,
                        Left = -32000,
                        Top = -32000,
                        WindowStyle = WindowStyle.ToolWindow,
                        ShowInTaskbar = false,
                        ShowActivated = false,
                        ResizeMode = ResizeMode.NoResize,
                        Focusable = false,
                        Content = webView
                    };

                    var loadedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    hostWin.Loaded += (_, _) => loadedTcs.TrySetResult(true);
                    hostWin.Show();
                    await loadedTcs.Task;

                    ct.ThrowIfCancellationRequested();
                    onLog?.Invoke("[Cookie] WebView2 専用プロファイルで YouTube Cookie を自動更新中...");

                    var env = await CreateEnvironmentAsync(localProxyPort);
                    await webView.EnsureCoreWebView2Async(env);

                    var navTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    void OnNavCompleted(object? s, CoreWebView2NavigationCompletedEventArgs e) => navTcs.TrySetResult(e.IsSuccess);
                    webView.CoreWebView2.NavigationCompleted += OnNavCompleted;

                    try
                    {
                        webView.CoreWebView2.Navigate(YouTubeHomeUrl);
                        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
                        try
                        {
                            await navTcs.Task.WaitAsync(timeoutCts.Token);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            // 読み込みが遅くても既にレスポンスで Cookie が更新されている可能性があるため続行
                        }
                    }
                    finally
                    {
                        webView.CoreWebView2.NavigationCompleted -= OnNavCompleted;
                    }

                    ct.ThrowIfCancellationRequested();
                    // YouTube 側の Cookie ローテーション応答完了を少し待機
                    await Task.Delay(1200, ct);

                    var exported = await ExportCookiesFromWebViewAsync(webView.CoreWebView2, requireLogin: true);
                    if (exported.Saved)
                    {
                        onLog?.Invoke($"[Cookie] WebView2 から最新 Cookie ({exported.CookieCount} 件) を自動更新しました");
                        tcs.TrySetResult((true, false, null));
                    }
                    else
                    {
                        onLog?.Invoke("[Cookie] WebView2 プロファイルの YouTube ログインが切れています（再ログインが必要）");
                        tcs.TrySetResult((false, true, null));
                    }
                }
                catch (OperationCanceledException)
                {
                    tcs.TrySetCanceled(ct);
                }
                catch (Exception ex)
                {
                    tcs.TrySetResult((false, false, ex.Message));
                }
                finally
                {
                    try { webView?.Dispose(); } catch { }
                    try { hostWin?.Close(); } catch { }
                }
            });

            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            WebViewLock.Release();
        }
    }

    /// <summary>WebView2 ログインダイアログを排他制御付きで実行するためのロック取得。</summary>
    public static Task AcquireWebViewLockAsync(CancellationToken ct) => WebViewLock.WaitAsync(ct);

    public static void ReleaseWebViewLock() => WebViewLock.Release();

    /// <summary>有効な youtube_cookies.txt の配置先を優先順に探索する。</summary>
    public static string? FindCookiesFile()
    {
        string[] candidates =
        [
            PrimaryCookiePath,
            Path.Combine(AppContext.BaseDirectory, "youtube_cookies.txt")
        ];

        foreach (var path in candidates)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
            try
            {
                if (new FileInfo(path).Length > 0) return path;
            }
            catch { }
        }
        return null;
    }

    /// <summary>バックアップ用 youtube_cookies.txt（tools\bak\youtube_cookies.txt 等）を探索する。</summary>
    public static string? FindCookiesBackupFile()
    {
        string[] candidates =
        [
            BackupCookiePath,
            Path.Combine(AppContext.BaseDirectory, "bak", "youtube_cookies.txt")
        ];

        foreach (var path in candidates)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
            try
            {
                if (new FileInfo(path).Length > 0) return path;
            }
            catch { }
        }
        return null;
    }

    /// <summary>tools\bak\youtube_cookies.txt で tools\youtube_cookies.txt を上書き復元する。</summary>
    public static bool TryRestoreCookiesFromBackup()
    {
        string? backup = FindCookiesBackupFile();
        if (backup == null) return false;

        try
        {
            Directory.CreateDirectory(SettingsService.ToolsDir);
            File.Copy(backup, PrimaryCookiePath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>バックアップが現在の Cookie ファイルと異なる内容を持つかどうかを判定する。</summary>
    public static bool HasDistinctBackupCookie(string? currentCookiePath)
    {
        string? backup = FindCookiesBackupFile();
        if (backup == null) return false;
        if (string.IsNullOrEmpty(currentCookiePath) || !File.Exists(currentCookiePath)) return true;

        try
        {
            byte[] a = File.ReadAllBytes(currentCookiePath);
            byte[] b = File.ReadAllBytes(backup);
            return !a.AsSpan().SequenceEqual(b);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>Netscape 形式の youtube_cookies.txt を YoutubeExplode 用の Cookie リストへ読み込む。</summary>
    public static IReadOnlyList<Cookie> LoadNetscapeCookies(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return [];

        var result = new List<Cookie>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        try
        {
            foreach (var rawLine in File.ReadLines(filePath))
            {
                if (string.IsNullOrWhiteSpace(rawLine)) continue;

                string line = rawLine;
                bool httpOnly = false;
                if (line.StartsWith("#HttpOnly_", StringComparison.OrdinalIgnoreCase))
                {
                    httpOnly = true;
                    line = line["#HttpOnly_".Length..];
                }
                else if (line.StartsWith('#'))
                {
                    continue;
                }

                var parts = line.Split('\t');
                if (parts.Length < 7) continue;

                string domain = parts[0].Trim();
                string path = string.IsNullOrWhiteSpace(parts[2]) ? "/" : parts[2].Trim();
                bool secure = string.Equals(parts[3].Trim(), "TRUE", StringComparison.OrdinalIgnoreCase);
                string name = parts[5].Trim();
                string value = parts[6].Trim();

                if (string.IsNullOrEmpty(domain) || string.IsNullOrEmpty(name))
                    continue;

                if (long.TryParse(parts[4].Trim(), out long expUnix) && expUnix > 0 && expUnix < nowUnix)
                    continue;

                string dedupeKey = $"{domain}\t{path}\t{name}";
                if (!seen.Add(dedupeKey))
                    continue;

                try
                {
                    var cookie = new Cookie(name, value, path, domain)
                    {
                        Secure = secure,
                        HttpOnly = httpOnly
                    };
                    if (expUnix > 0)
                        cookie.Expires = DateTimeOffset.FromUnixTimeSeconds(expUnix).UtcDateTime;
                    result.Add(cookie);
                }
                catch
                {
                    // System.Net.Cookie の厳格な文字検証に抵触する補助 Cookie はスキップ
                }
            }
        }
        catch { }

        return result;
    }

    /// <summary>Netscape 形式の cookies.txt を検証し、有効 Cookie 数とログイン Cookie の有無を返す。</summary>
    public static (int CookieCount, bool HasLogin) InspectNetscapeCookiesFile(string? filePath)
    {
        var cookies = LoadNetscapeCookies(filePath);
        if (cookies.Count == 0) return (0, false);

        bool hasLogin = cookies.Any(c => !string.IsNullOrEmpty(c.Value) && LoginCookieNames.Contains(c.Name));
        return (cookies.Count, hasLogin);
    }

    /// <summary>外部ブラウザ（Chrome 等）でエクスポートした Netscape 形式の cookies.txt を取り込んで保存する。</summary>
    public static (bool Imported, int CookieCount, bool HasLogin) ImportNetscapeCookiesFile(string sourcePath)
    {
        var (count, hasLogin) = InspectNetscapeCookiesFile(sourcePath);
        if (count == 0)
            return (false, 0, false);

        string content = File.ReadAllText(sourcePath, Encoding.UTF8);
        WriteCookieFiles(content);
        return (true, count, hasLogin);
    }

    private static string BuildNetscapeCookiesText(IReadOnlyList<CoreWebView2Cookie> cookies, out int writtenCount)
    {
        var sb = new StringBuilder(4096);
        sb.Append("# Netscape HTTP Cookie File\n");
        sb.Append("# Generated by MC2CheckerGui (WebView2)\n");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        writtenCount = 0;

        foreach (var c in cookies)
        {
            if (string.IsNullOrWhiteSpace(c.Domain) || string.IsNullOrWhiteSpace(c.Name))
                continue;

            string domain = c.Domain.Trim();
            string path = string.IsNullOrEmpty(c.Path) ? "/" : c.Path;
            string dedupeKey = $"{domain}\t{path}\t{c.Name}";
            if (!seen.Add(dedupeKey))
                continue;

            string includeSubdomains = domain.StartsWith('.') ? "TRUE" : "FALSE";
            string secure = c.IsSecure ? "TRUE" : "FALSE";
            long expiresUnix = 0;
            if (!c.IsSession && c.Expires > DateTime.UnixEpoch)
            {
                try
                {
                    expiresUnix = new DateTimeOffset(c.Expires.ToUniversalTime()).ToUnixTimeSeconds();
                    if (expiresUnix < 0) expiresUnix = 0;
                }
                catch
                {
                    expiresUnix = 0;
                }
            }

            string value = (c.Value ?? "").Replace("\r", "").Replace("\n", "");
            sb.Append(domain).Append('\t')
              .Append(includeSubdomains).Append('\t')
              .Append(path).Append('\t')
              .Append(secure).Append('\t')
              .Append(expiresUnix).Append('\t')
              .Append(c.Name).Append('\t')
              .Append(value).Append('\n');
            writtenCount++;
        }

        return sb.ToString();
    }

    private static void WriteCookieFiles(string content)
    {
        Directory.CreateDirectory(SettingsService.ToolsDir);
        File.WriteAllText(PrimaryCookiePath, content, Utf8NoBom);

        try
        {
            string? bakDir = Path.GetDirectoryName(BackupCookiePath);
            if (!string.IsNullOrEmpty(bakDir))
                Directory.CreateDirectory(bakDir);
            File.WriteAllText(BackupCookiePath, content, Utf8NoBom);
        }
        catch { }
    }
}

