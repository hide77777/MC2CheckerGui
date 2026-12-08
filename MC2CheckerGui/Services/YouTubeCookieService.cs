using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

