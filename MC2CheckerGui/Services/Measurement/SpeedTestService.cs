using System;
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace MC2CheckerGui.Services.Measurement;

/// <summary>Google・Twitter・直接ダウンロード・YouTube (yt-dlp) の省データ・高精度速度計測。</summary>
public static class SpeedTestService
{
    private static readonly string[] TwitterImgUrls =
    [
        "https://pbs.twimg.com/media/HW8EzXvbsAI8r_o?format=png&name=4096x4096",
        "https://pbs.twimg.com/media/HW8EzXrbsAcohRR?format=png&name=4096x4096",
        "https://pbs.twimg.com/media/HYfzftub0AAtzUC?format=png&name=4096x4096"
    ];

    private static readonly string[] TwitterVidUrls =
    [
        "https://video.twimg.com/amplify_video/2110704990339678208/vid/avc1/45000/48000/3840x2160/MosYI3ZbZzfdOyTd.m4s",
        "https://video.twimg.com/amplify_video/2110704990339678208/vid/avc1/48000/51000/3840x2160/ovdSqTKEC_68V5TT.m4s",
        "https://video.twimg.com/amplify_video/2110704990339678208/vid/avc1/24000/27000/3840x2160/OpsmOIAcdAVOsgZq.m4s"
    ];

    public static async Task<(bool Ok, double AvgLatencyMs, double AvgMbs, double PeakMbs, double TotalMb, string Detail, string IpVersion, string IpAddress, string Host)>
        MeasureGoogleSpeedAsync(
            HttpClient client,
            string primaryUrl,
            string nodeName,
            CancellationToken ct,
            SpeedProgressCallback? onProgress = null,
            Action<string, string, string, double>? onEndpointDetected = null)
    {
        bool isDefault = string.IsNullOrWhiteSpace(primaryUrl)
            || primaryUrl.Trim().TrimEnd('/').Equals("https://www.google.com", StringComparison.OrdinalIgnoreCase);

        string url = isDefault ? "https://dl.google.com/chrome/install/ChromeStandaloneSetup64.exe" : primaryUrl.Trim();
        var res = await HttpBurstMeasurer.MeasureHttpBurstAsync(
            client, [url, url, url],
            targetMaxBytes: 10L * 1024 * 1024,
            maxSampleSec: 3.0,
            warmupSec: 0.45,
            hardTimeoutSec: 8.0,
            minValidBytes: 65536,
            monitorIntervalMs: SettingsService.UiUpdateIntervalMs,
            ct,
            nodeName: nodeName,
            onProgress: onProgress,
            perStreamRangeBytes: 4L * 1024 * 1024,
            onEndpointDetected: onEndpointDetected).ConfigureAwait(false);

        if (!res.Ok)
            return (false, 0, 0, 0, 0, LocalizationService.Get("Detail_ConnTimeout"), "-", "-", "-");

        string detail = LocalizationService.Format("Detail_GoogleSpeedFmt", res.FirstTtfbMs, res.DlSec, res.TotalMb);
        return (true, res.FirstTtfbMs, res.AvgMbs, res.PeakMbs, res.TotalMb, detail, res.IpVersion, res.IpAddress, res.Host);
    }

    public static async Task<(TwitterTierMetric Site, TwitterTierMetric Image, TwitterTierMetric Video)>
        MeasureTwitterThreeTierAsync(
            HttpClient speedClient,
            HttpClient apiClient,
            int localApiPort,
            string nodeName,
            string primaryUrl,
            CancellationToken ct,
            SpeedProgressCallback? onSiteProgress = null,
            SpeedProgressCallback? onImgProgress = null,
            SpeedProgressCallback? onVidProgress = null,
            Action<TwitterTierMetric>? onSiteDone = null,
            Action<string, string, string, double>? onImgEndpoint = null,
            Action<string, string, string, double>? onVidEndpoint = null)
    {
        string trimmed = primaryUrl?.Trim() ?? "";
        string[] vidUrls = !string.IsNullOrWhiteSpace(trimmed) && trimmed.Contains("video.twimg.com", StringComparison.OrdinalIgnoreCase)
            ? [trimmed, trimmed, trimmed]
            : TwitterVidUrls;

        var site = await MeasureTwitterSiteAsync(speedClient, nodeName, ct).ConfigureAwait(false);
        if (site.Ok) onSiteProgress?.Invoke(site.AvgMbs, site.PeakMbs, site.TotalMb);
        onSiteDone?.Invoke(site);

        var imgBurst = await HttpBurstMeasurer.MeasureHttpBurstAsync(
            speedClient, TwitterImgUrls, 4L * 1024 * 1024, 1.3, 0.25, 3.5, 1024, SettingsService.UiUpdateIntervalMs,
            ct, apiClient, localApiPort, nodeName, onImgProgress, perStreamRangeBytes: 2L * 1024 * 1024,
            onEndpointDetected: onImgEndpoint).ConfigureAwait(false);
        var img = ToTwitterMetric(imgBurst, "Detail_TwImgOkFmt");

        var vidBurst = await HttpBurstMeasurer.MeasureHttpBurstAsync(
            speedClient, vidUrls, 6L * 1024 * 1024, 1.5, 0.30, 3.5, 1024, SettingsService.UiUpdateIntervalMs,
            ct, apiClient, localApiPort, nodeName, onVidProgress, perStreamRangeBytes: 3L * 1024 * 1024,
            onEndpointDetected: onVidEndpoint).ConfigureAwait(false);
        var vid = ToTwitterMetric(vidBurst, "Detail_TwVidOkFmt");

        return (site, img, vid);
    }

    public static async Task<(bool Ok, double AvgMbs, double PeakMbs, double TotalMb, double LatencySec, double DlTimeSec, string ErrorDetail, string IpVersion, string IpAddress, string Host)>
        MeasureDirectDownloadAsync(
            HttpClient client,
            HttpClient apiClient,
            int localApiPort,
            string nodeName,
            string url,
            long maxBytes,
            CancellationToken ct,
            Action<double, double>? onProgress = null,
            Action<string, string, string, double>? onEndpointDetected = null)
    {
        int ttfbTimeoutMs = Math.Max(500, SettingsService.MeasureTimeoutMs);
        using var ttfbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ttfbCts.CancelAfter(TimeSpan.FromMilliseconds(ttfbTimeoutMs));

        using var dlCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var dlToken = dlCts.Token;

        string expectedHost = Uri.TryCreate(url, UriKind.Absolute, out var u0) ? u0.Host : "-";

        long startTotalTs = Stopwatch.GetTimestamp();
        long startDlTs = 0;
        long totalBytes = 0;
        long prevBytes = 0;
        double prevSec = 0;
        double lastUiSec = 0;
        double peakMbs = 0;
        double latencySec = 0;
        string ipVer = SettingsService.MeasureIpMode == "IPV6" ? "IPv6" : "IPv4";
        string ipAddr = "-";
        string hostOut = expectedHost;
        int completedFlag = 0;

        Task<(string IpVersion, string IpAddress, string Host)>? ipTask = null;
        byte[]? rented = null;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(0, maxBytes - 1);

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ttfbCts.Token).ConfigureAwait(false);
            if (resp.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
                return (false, 0, 0, 0, 0, 0, $"HTTP {(int)resp.StatusCode}", "-", "-", "-");

            dlCts.CancelAfter(TimeSpan.FromSeconds(MeasurementPatterns.DirectMaxTimeSeconds));
            latencySec = Stopwatch.GetElapsedTime(startTotalTs).TotalSeconds;
            double ttfbMs = Math.Round(latencySec * 1000.0, 0);

            string finalHost = resp.RequestMessage?.RequestUri?.Host ?? expectedHost;
            ipTask = NetworkProbeService.DetectTestedIpInfoAsync(
                apiClient, localApiPort, nodeName, ct, proxyClient: client, expectedHost: finalHost);

            if (onEndpointDetected != null)
            {
                string initVer = SettingsService.MeasureIpMode == "IPV6" ? "IPv6" : "IPv4";
                onEndpointDetected(initVer, "-", string.IsNullOrWhiteSpace(finalHost) ? "-" : finalHost, ttfbMs);

                _ = ipTask.ContinueWith(t =>
                {
                    if (Volatile.Read(ref completedFlag) == 0 && t.IsCompletedSuccessfully)
                    {
                        var (v, ip, h) = t.Result;
                        string resolvedHost = !string.IsNullOrWhiteSpace(h) && h != "-" ? h : finalHost;
                        string ver = v is "IPv4" or "IPv6" ? v : initVer;
                        onEndpointDetected(ver, ip, string.IsNullOrWhiteSpace(resolvedHost) ? "-" : resolvedHost, ttfbMs);
                    }
                }, TaskScheduler.Default);
            }

            startDlTs = Stopwatch.GetTimestamp();

            await using var stream = await resp.Content.ReadAsStreamAsync(dlToken).ConfigureAwait(false);
            rented = ArrayPool<byte>.Shared.Rent(MeasurementPatterns.BufferSize);
            var mem = rented.AsMemory(0, MeasurementPatterns.BufferSize);

            while (totalBytes < maxBytes)
            {
                int read = await stream.ReadAsync(mem, dlToken).ConfigureAwait(false);
                if (read <= 0) break;

                totalBytes += read;
                double curSec = Stopwatch.GetElapsedTime(startDlTs).TotalSeconds;
                double dt = curSec - prevSec;
                if (dt >= 0.2)
                {
                    long db = totalBytes - prevBytes;
                    if (db > 0)
                    {
                        double sample = (db / dt) / 1048576.0;
                        if (sample > peakMbs) peakMbs = sample;
                        if ((curSec - lastUiSec) * 1000.0 >= SettingsService.UiUpdateIntervalMs)
                        {
                            onProgress?.Invoke(sample, totalBytes / 1048576.0);
                            lastUiSec = curSec;
                        }
                    }
                    prevBytes = totalBytes;
                    prevSec = curSec;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
        finally
        {
            Volatile.Write(ref completedFlag, 1);
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        }

        if (totalBytes > 102400 && startDlTs != 0)
        {
            if (ipTask != null)
            {
                var (v, ip, h) = await ipTask.ConfigureAwait(false);
                ipVer = v;
                ipAddr = ip;
                hostOut = !string.IsNullOrWhiteSpace(h) && h != "-" ? h : expectedHost;
            }
            double dlSec = Math.Max(Stopwatch.GetElapsedTime(startDlTs).TotalSeconds, 0.05);
            double avgMbs = Math.Round((totalBytes / dlSec) / 1048576.0, 2);
            double peakOut = Math.Round(Math.Max(peakMbs, avgMbs), 2);
            double totalMb = Math.Round(totalBytes / 1048576.0, 1);
            return (true, avgMbs, peakOut, totalMb, Math.Round(latencySec, 3), Math.Round(dlSec, 2), "", ipVer, ipAddr, hostOut);
        }

        return (false, 0, 0, 0, 0, 0, LocalizationService.Get("Detail_DirectTimeout"), "-", "-", "-");
    }

    /// <summary>YouTube の動画ストリーム直リンクを 1 回だけ解決する（通常は Cookie なし、Bot 判定時のみ Cookie／バックアップ復元／WebView2 自動更新で再試行）。</summary>
    public static Task<(bool Ok, string StreamUrl, string ErrorDetail)>
        ResolveYtDlpStreamUrlAsync(
            string ytdlpPath,
            int localProxyPort,
            string videoUrl,
            CancellationToken ct,
            Action<string>? onLog = null,
            Func<CancellationToken, Task<bool>>? refreshCookiesAsync = null)
        => ExecuteWithYtCookieFallbackAsync(
            ytdlpPath,
            ct,
            useCookies => ResolveYtDlpStreamUrlCoreAsync(ytdlpPath, localProxyPort, videoUrl, useCookies, ct),
            res => res.Ok,
            res => res.ErrorDetail,
            onLog,
            refreshCookiesAsync);

    public static Task<(bool Ok, double AvgMbs, double PeakMbs, double TotalMb, double StartupSec, string ErrorDetail)>
        MeasureYtDlpBurstAsync(
            string ytdlpPath,
            int localProxyPort,
            string videoUrl,
            CancellationToken ct,
            Action<double, double, double>? onProgress = null,
            Action<string>? onStage = null,
            Action<double>? onFirstByte = null,
            Action<string>? onLog = null,
            Func<CancellationToken, Task<bool>>? refreshCookiesAsync = null)
        => ExecuteWithYtCookieFallbackAsync(
            ytdlpPath,
            ct,
            useCookies => MeasureYtDlpBurstCoreAsync(
                ytdlpPath, localProxyPort, videoUrl, useCookies, ct, onProgress, onStage, onFirstByte),
            res => res.Ok,
            res => res.ErrorDetail,
            onLog,
            refreshCookiesAsync);

    private static bool IsBotVerificationError(string errorDetail)
        => errorDetail.Contains("not a bot", StringComparison.OrdinalIgnoreCase);

    private static async Task<T> ExecuteWithYtCookieFallbackAsync<T>(
        string ytdlpPath,
        CancellationToken ct,
        Func<bool, Task<T>> executeAsync,
        Func<T, bool> isSuccess,
        Func<T, string> getErrorDetail,
        Action<string>? onLog,
        Func<CancellationToken, Task<bool>>? refreshCookiesAsync)
    {
        var res = await executeAsync(false).ConfigureAwait(false);
        if (isSuccess(res) || !IsBotVerificationError(getErrorDetail(res)))
            return res;

        bool restoredBeforeRetry = false;
        string? currentCookiePath = FindYtCookiesFile(ytdlpPath);
        if (currentCookiePath == null)
        {
            restoredBeforeRetry = TryRestoreYtCookiesFromBackup(ytdlpPath);
            if (restoredBeforeRetry)
            {
                currentCookiePath = FindYtCookiesFile(ytdlpPath);
                onLog?.Invoke("[Cookie] tools\\youtube_cookies.txt が見つからないため tools\\bak\\youtube_cookies.txt から復元しました");
            }
        }

        if (currentCookiePath != null)
        {
            onLog?.Invoke("[Cookie] Bot 判定を検出 -> youtube_cookies.txt を使用して再試行します...");
            res = await executeAsync(true).ConfigureAwait(false);
            if (isSuccess(res) || !IsBotVerificationError(getErrorDetail(res)))
                return res;
        }

        if (!restoredBeforeRetry && HasDistinctBackupCookie(ytdlpPath, currentCookiePath) && TryRestoreYtCookiesFromBackup(ytdlpPath))
        {
            onLog?.Invoke("[Cookie] Bot 判定が継続 -> tools\\bak\\youtube_cookies.txt で tools\\youtube_cookies.txt を置き換えて再試行します...");
            res = await executeAsync(true).ConfigureAwait(false);
            if (isSuccess(res) || !IsBotVerificationError(getErrorDetail(res)))
                return res;
        }

        if (refreshCookiesAsync != null)
        {
            bool refreshed = await refreshCookiesAsync(ct).ConfigureAwait(false);
            if (refreshed && FindYtCookiesFile(ytdlpPath) != null)
            {
                onLog?.Invoke("[Cookie] 更新した youtube_cookies.txt を使用して再試行します...");
                res = await executeAsync(true).ConfigureAwait(false);
            }
        }

        return res;
    }

    private static bool HasDistinctBackupCookie(string ytdlpPath, string? currentCookiePath)
    {
        string? backup = FindYtCookiesBackupFile(ytdlpPath);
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

    private static string? FindYtCookiesFile(string ytdlpPath)
    {
        string? ytdlpDir = Path.GetDirectoryName(ytdlpPath);
        string[] candidates =
        [
            Path.Combine(SettingsService.ToolsDir, "youtube_cookies.txt"),
            !string.IsNullOrEmpty(ytdlpDir) ? Path.Combine(ytdlpDir, "youtube_cookies.txt") : "",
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

    private static string? FindYtCookiesBackupFile(string ytdlpPath)
    {
        string? ytdlpDir = Path.GetDirectoryName(ytdlpPath);
        string[] candidates =
        [
            Path.Combine(SettingsService.ToolsDir, "bak", "youtube_cookies.txt"),
            !string.IsNullOrEmpty(ytdlpDir) ? Path.Combine(ytdlpDir, "bak", "youtube_cookies.txt") : "",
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
    private static bool TryRestoreYtCookiesFromBackup(string ytdlpPath)
    {
        string? backup = FindYtCookiesBackupFile(ytdlpPath);
        if (backup == null) return false;

        try
        {
            Directory.CreateDirectory(SettingsService.ToolsDir);
            string dest = Path.Combine(SettingsService.ToolsDir, "youtube_cookies.txt");
            File.Copy(backup, dest, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>youtube_cookies.txt の元ファイルを破損させないよう一時コピーを作成する。</summary>
    private static string? PrepareTempYtCookiesFile(string ytdlpPath)
    {
        string? source = FindYtCookiesFile(ytdlpPath);
        if (source == null) return null;

        try
        {
            string tempPath = Path.Combine(Path.GetTempPath(), $"mc2_yt_cookies_{Guid.NewGuid():N}.txt");
            File.Copy(source, tempPath, overwrite: true);
            return tempPath;
        }
        catch { return null; }
    }

    private static void DeleteTempFileQuietly(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static async Task<(bool Ok, string StreamUrl, string ErrorDetail)>
        ResolveYtDlpStreamUrlCoreAsync(
            string ytdlpPath,
            int localProxyPort,
            string videoUrl,
            bool useCookies,
            CancellationToken ct)
    {
        string? tempCookies = useCookies ? PrepareTempYtCookiesFile(ytdlpPath) : null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ytdlpPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            int socketTimeoutSec = Math.Max(1, (int)Math.Ceiling(SettingsService.MeasureTimeoutMs / 1000.0));
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("--no-cache-dir");
            psi.ArgumentList.Add("--no-check-certificates");
            if (!string.IsNullOrEmpty(tempCookies))
            {
                psi.ArgumentList.Add("--cookies");
                psi.ArgumentList.Add(tempCookies);
            }
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("bv*[height<=1080][protocol=https]/b[height<=1080][protocol=https]/b[height<=1080]/bv*[height<=1080]/b");
            psi.ArgumentList.Add("--proxy");
            psi.ArgumentList.Add($"http://127.0.0.1:{localProxyPort}");
            psi.ArgumentList.Add("--socket-timeout");
            psi.ArgumentList.Add(socketTimeoutSec.ToString());
            psi.ArgumentList.Add("-g");
            psi.ArgumentList.Add(videoUrl);

            using var proc = new Process { StartInfo = psi };
            try
            {
                if (!proc.Start()) return (false, "", "yt-dlp 起動失敗");
            }
            catch (Exception ex)
            {
                return (false, "", $"yt-dlp 起動例外: {ex.Message}");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(6000, SettingsService.MeasureTimeoutMs)));
            var token = timeoutCts.Token;

            try
            {
                var stdoutTask = proc.StandardOutput.ReadToEndAsync(token);
                var stderrTask = proc.StandardError.ReadToEndAsync(token);
                await proc.WaitForExitAsync(token).ConfigureAwait(false);

                string stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
                string stderr = (await stderrTask.ConfigureAwait(false)).Trim();

                string? firstUrl = stdout
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim())
                    .FirstOrDefault(s => s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                                      || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

                if (!string.IsNullOrEmpty(firstUrl))
                {
                    if (firstUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                        return (false, "", "HLS(m3u8) 形式のため個別 yt-dlp で計測");
                    return (true, firstUrl, "");
                }

                var errLines = stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                string? errLine = errLines.LastOrDefault(l => l.Contains("ERROR:", StringComparison.OrdinalIgnoreCase))
                               ?? errLines.LastOrDefault();
                return (false, "", !string.IsNullOrWhiteSpace(errLine)
                    ? errLine.Trim()
                    : $"ストリーム URL 取得失敗 (ExitCode: {proc.ExitCode})");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return (false, "", "ストリーム URL 解決タイムアウト");
            }
            finally
            {
                if (!proc.HasExited)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                }
            }
        }
        finally
        {
            DeleteTempFileQuietly(tempCookies);
        }
    }

    private static async Task<(bool Ok, double AvgMbs, double PeakMbs, double TotalMb, double StartupSec, string ErrorDetail)>
        MeasureYtDlpBurstCoreAsync(
            string ytdlpPath,
            int localProxyPort,
            string videoUrl,
            bool useCookies,
            CancellationToken ct,
            Action<double, double, double>? onProgress = null,
            Action<string>? onStage = null,
            Action<double>? onFirstByte = null)
    {
        string? tempCookies = useCookies ? PrepareTempYtCookiesFile(ytdlpPath) : null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ytdlpPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("--no-part");
            psi.ArgumentList.Add("--no-cache-dir");
            psi.ArgumentList.Add("--no-check-certificates");
            if (!string.IsNullOrEmpty(tempCookies))
            {
                psi.ArgumentList.Add("--cookies");
                psi.ArgumentList.Add(tempCookies);
            }
            psi.ArgumentList.Add("--newline");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("b[height<=1080]/bv*[height<=1080]/b");
            psi.ArgumentList.Add("-N");
            psi.ArgumentList.Add("4");
            psi.ArgumentList.Add("--proxy");
            psi.ArgumentList.Add($"http://127.0.0.1:{localProxyPort}");
            int socketTimeoutSec = Math.Max(1, (int)Math.Ceiling(SettingsService.MeasureTimeoutMs / 1000.0));
            psi.ArgumentList.Add("--socket-timeout");
            psi.ArgumentList.Add(socketTimeoutSec.ToString());
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add("-");
            psi.ArgumentList.Add(videoUrl);

            string lastStage = LocalizationService.Get("Stage_YtDlpStarting");
            string? ytdlpError = null;
            string? lastStderrLine = null;
            bool timedOutBeforeData = false;

            void ReportStage(string s)
            {
                lastStage = s;
                onStage?.Invoke(s);
            }

            using var proc = new Process { StartInfo = psi };
            try
            {
                ReportStage(lastStage);
                if (!proc.Start())
                    return (false, 0, 0, 0, 0, "yt-dlp 起動失敗");
                ReportStage(LocalizationService.Get("Stage_YtConnecting"));
            }
            catch (Exception ex)
            {
                return (false, 0, 0, 0, 0, $"yt-dlp 起動例外: {ex.Message}");
            }

            long totalBytes = 0;
            var drainTask = Task.Run(async () =>
            {
                var rented = ArrayPool<byte>.Shared.Rent(MeasurementPatterns.BufferSize);
                try
                {
                    var mem = rented.AsMemory(0, MeasurementPatterns.BufferSize);
                    var stream = proc.StandardOutput.BaseStream;
                    while (true)
                    {
                        int read = await stream.ReadAsync(mem, ct).ConfigureAwait(false);
                        if (read <= 0) break;
                        Interlocked.Add(ref totalBytes, read);
                    }
                }
                catch { }
                finally { ArrayPool<byte>.Shared.Return(rented); }
            }, CancellationToken.None);

            double reportedPeakMbs = 0;
            var speedRegex = MeasurementPatterns.YtDlpSpeedRegex();
            var stderrTask = Task.Run(async () =>
            {
                try
                {
                    while (await proc.StandardError.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                    {
                        var m = speedRegex.Match(line);
                        if (m.Success && double.TryParse(m.Groups["speed"].ValueSpan, CultureInfo.InvariantCulture, out double val))
                        {
                            double mbs = m.Groups["unit"].Value.ToUpperInvariant() switch
                            {
                                "GIB" or "GB" => val * 1024.0,
                                "MIB" or "MB" => val,
                                "KIB" or "KB" => val / 1024.0,
                                _ => 0
                            };
                            if (mbs > reportedPeakMbs) reportedPeakMbs = mbs;
                            continue;
                        }
                        if (!string.IsNullOrWhiteSpace(line))
                            lastStderrLine = line.Trim();

                        int errIdx = line.IndexOf("ERROR:", StringComparison.OrdinalIgnoreCase);
                        if (errIdx >= 0)
                            ytdlpError = line[errIdx..].Trim();

                        if (Interlocked.Read(ref totalBytes) == 0)
                            NotifyYtDlpStage(line, ReportStage);
                    }
                }
                catch { }
            }, CancellationToken.None);

            long totalStartTs = Stopwatch.GetTimestamp();
            long dlStartTs = 0;
            long prevBytes = 0;
            double prevTime = 0;
            double lastUiTime = 0;
            double measuredPeakMbs = 0;

            try
            {
                while (!proc.HasExited)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(100, ct).ConfigureAwait(false);

                    long curBytes = Interlocked.Read(ref totalBytes);
                    if (dlStartTs == 0)
                    {
                        if (curBytes > 0)
                        {
                            dlStartTs = Stopwatch.GetTimestamp();
                            prevBytes = curBytes;
                            prevTime = 0;
                            double firstByteSec = Math.Round(Stopwatch.GetElapsedTime(totalStartTs, dlStartTs).TotalSeconds, 2);
                            onFirstByte?.Invoke(firstByteSec);
                        }
                        else if (Stopwatch.GetElapsedTime(totalStartTs).TotalMilliseconds >= Math.Max(1500, SettingsService.MeasureTimeoutMs))
                        {
                            timedOutBeforeData = true;
                            break;
                        }
                        continue;
                    }

                    double elapsed = Stopwatch.GetElapsedTime(dlStartTs).TotalSeconds;
                    double dt = elapsed - prevTime;
                    if (dt >= 0.2)
                    {
                        long deltaBytes = curBytes - prevBytes;
                        if (deltaBytes > 0)
                        {
                            double instantMbs = (deltaBytes / 1048576.0) / dt;
                            if (instantMbs > measuredPeakMbs) measuredPeakMbs = instantMbs;
                            if ((elapsed - lastUiTime) * 1000.0 >= SettingsService.UiUpdateIntervalMs)
                            {
                                onProgress?.Invoke(instantMbs, curBytes / 1048576.0, elapsed);
                                lastUiTime = elapsed;
                            }
                        }
                        prevBytes = curBytes;
                        prevTime = elapsed;
                    }

                    if (curBytes >= MeasurementPatterns.YtTargetMaxBytes || elapsed >= MeasurementPatterns.YtMaxDurationSeconds)
                        break;
                }
            }
            finally
            {
                if (!proc.HasExited)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                }
            }

            try { await Task.WhenAll(drainTask, stderrTask).ConfigureAwait(false); } catch { }

            long finalBytes = Interlocked.Read(ref totalBytes);
            double startupSec = dlStartTs != 0
                ? Math.Round(Stopwatch.GetElapsedTime(totalStartTs, dlStartTs).TotalSeconds, 2)
                : Math.Round(Stopwatch.GetElapsedTime(totalStartTs).TotalSeconds, 2);
            double finalSec = dlStartTs != 0 ? Stopwatch.GetElapsedTime(dlStartTs).TotalSeconds : 0;
            if (finalBytes < 10240 || finalSec <= 0.05)
            {
                string reason = !string.IsNullOrWhiteSpace(ytdlpError)
                    ? ytdlpError
                    : timedOutBeforeData
                        ? $"タイムアウト ({SettingsService.MeasureTimeoutMs}ms / 最終段階: {lastStage})"
                        : !string.IsNullOrWhiteSpace(lastStderrLine)
                            ? $"{lastStderrLine} (最終段階: {lastStage})"
                            : $"受信データ不足 ({finalBytes}B / 最終段階: {lastStage})";
                return (false, 0, 0, 0, startupSec, reason);
            }

            double totalMb = finalBytes / 1048576.0;
            double avgMbs = totalMb / finalSec;
            double peakMbs = Math.Max(Math.Max(measuredPeakMbs, reportedPeakMbs), avgMbs);
            return (true, avgMbs, peakMbs, totalMb, startupSec, "");
        }
        finally
        {
            DeleteTempFileQuietly(tempCookies);
        }
    }

    private static async Task<TwitterTierMetric> MeasureTwitterSiteAsync(HttpClient client, string nodeName, CancellationToken ct)
    {
        using var siteCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        siteCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(500, SettingsService.MeasureTimeoutMs)));
        var token = siteCts.Token;

        long totalStartTs = Stopwatch.GetTimestamp();
        byte[]? rented = null;
        try
        {
            var dohTask = NetworkProbeService.ResolveHostIpsViaProxyAsync(client, "x.com", nodeName, token);
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://x.com/robots.txt");
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            int code = (int)resp.StatusCode;
            double ttfbMs = Math.Round(Stopwatch.GetElapsedTime(totalStartTs).TotalMilliseconds, 0);

            if (code is < 200 or >= 400)
                return new TwitterTierMetric(false, 0, 0, 0, null, "-", "-", LocalizationService.Format("Detail_TwSiteNgFmt", code));

            await using var stream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            rented = ArrayPool<byte>.Shared.Rent(4096);
            var mem = rented.AsMemory(0, 4096);
            long totalBytes = 0;
            long dlStartTs = Stopwatch.GetTimestamp();

            while (!token.IsCancellationRequested)
            {
                int read = await stream.ReadAsync(mem, token).ConfigureAwait(false);
                if (read <= 0) break;
                totalBytes += read;
            }

            var (v4, v6) = await dohTask.ConfigureAwait(false);
            string ipVer = v4 != "-" ? "IPv4" : (v6 != "-" ? "IPv6" : "-");
            string ipAddr = v4 != "-" ? v4 : v6;

            double dlSec = Math.Max(Stopwatch.GetElapsedTime(dlStartTs).TotalSeconds, 0.01);
            double totalMb = Math.Round(totalBytes / 1048576.0, 2);
            double avgMbs = totalBytes > 0 ? Math.Round((totalBytes / 1048576.0) / dlSec, 2) : 0;
            return new TwitterTierMetric(true, avgMbs, avgMbs, totalMb, ttfbMs, ipVer, ipAddr,
                LocalizationService.Format("Detail_TwSiteOkFmt", code, ttfbMs), "x.com", v4, v6);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            return new TwitterTierMetric(false, 0, 0, 0, null, "-", "-", LocalizationService.Get("Detail_ConnTimeout"));
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static TwitterTierMetric ToTwitterMetric(
        (bool Ok, double FirstTtfbMs, double AvgMbs, double PeakMbs, double TotalMb, double DlSec, int LastHttpError, string IpVersion, string IpAddress, string Host) r,
        string detailKeyFmt)
    {
        if (r.Ok)
        {
            string v4 = r.IpVersion == "IPv4" ? r.IpAddress : "-";
            string v6 = r.IpVersion == "IPv6" ? r.IpAddress : "-";
            return new TwitterTierMetric(true, r.AvgMbs, r.PeakMbs, r.TotalMb, r.FirstTtfbMs, r.IpVersion, r.IpAddress,
                LocalizationService.Format(detailKeyFmt, r.FirstTtfbMs, r.DlSec), r.Host, v4, v6);
        }

        string err = r.LastHttpError > 0 ? $"HTTP {r.LastHttpError}" : LocalizationService.Get("Detail_ConnTimeout");
        return new TwitterTierMetric(false, 0, 0, 0, null, "-", "-", err);
    }

    private static void NotifyYtDlpStage(string line, Action<string> onStage)
    {
        if (line.Contains("Downloading webpage", StringComparison.OrdinalIgnoreCase))
            onStage(LocalizationService.Get("Stage_YtFetchingPage"));
        else if (line.Contains("player API JSON", StringComparison.OrdinalIgnoreCase))
            onStage(LocalizationService.Get("Stage_YtFetchingApi"));
        else if (line.Contains("m3u8 information", StringComparison.OrdinalIgnoreCase))
            onStage(LocalizationService.Get("Stage_YtFetchingM3u8"));
        else if (line.Contains("Downloading 1 format", StringComparison.OrdinalIgnoreCase))
        {
            int idx = line.IndexOf(':');
            string fmt = idx >= 0 ? line[(idx + 1)..].Trim() : "";
            onStage(LocalizationService.Format("Stage_YtFormatFmt", fmt));
        }
        else if (line.Contains("[download] Destination:", StringComparison.OrdinalIgnoreCase))
            onStage(LocalizationService.Get("Stage_YtConnectingCdn"));
        else if (line.Contains("ERROR:", StringComparison.OrdinalIgnoreCase))
        {
            int idx = line.IndexOf("ERROR:", StringComparison.OrdinalIgnoreCase);
            onStage(line[idx..].Trim());
        }
    }
}

