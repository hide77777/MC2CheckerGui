using MC2CheckerGui.Helpers;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;
using YoutubeExplode;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.Streams;

namespace MC2CheckerGui.Services.Measurement;

/// <summary>Google・Twitter・直接ダウンロード・YouTube (YoutubeExplode) の省データ・高精度速度計測。</summary>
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

        string trafficText = RegionMatcher.FormatDetailTraffic(res.TotalMb, nodeName, "F2");
        string detail = LocalizationService.Format("Detail_GoogleSpeedFmt", res.FirstTtfbMs, res.DlSec, trafficText);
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
        ResolveYouTubeStreamUrlAsync(
            int localProxyPort,
            string videoUrl,
            CancellationToken ct,
            Action<string>? onLog = null,
            Func<CancellationToken, Task<bool>>? refreshCookiesAsync = null)
        => ExecuteWithYtCookieFallbackAsync(
            ct,
            useCookies => ResolveYouTubeStreamUrlCoreAsync(localProxyPort, videoUrl, useCookies, ct),
            res => res.Ok,
            res => res.ErrorDetail,
            onLog,
            refreshCookiesAsync);

    /// <summary>YoutubeExplode を用いてローカルプロキシ経由で YouTube 動画ストリームのダウンロード速度を計測する。</summary>
    public static Task<(bool Ok, double AvgMbs, double PeakMbs, double TotalMb, double StartupSec, string ErrorDetail)>
        MeasureYouTubeBurstAsync(
            int localProxyPort,
            string videoUrl,
            CancellationToken ct,
            Action<double, double, double>? onProgress = null,
            Action<string>? onStage = null,
            Action<double>? onFirstByte = null,
            Action<string>? onLog = null,
            Func<CancellationToken, Task<bool>>? refreshCookiesAsync = null)
        => ExecuteWithYtCookieFallbackAsync(
            ct,
            useCookies => MeasureYouTubeBurstCoreAsync(
                localProxyPort, videoUrl, useCookies, ct, onProgress, onStage, onFirstByte),
            res => res.Ok,
            res => res.ErrorDetail,
            onLog,
            refreshCookiesAsync);

    private static bool IsBotVerificationError(string errorDetail)
        => errorDetail.Contains("not a bot", StringComparison.OrdinalIgnoreCase)
           || errorDetail.Contains("Sign in", StringComparison.OrdinalIgnoreCase)
           || errorDetail.Contains("LOGIN_REQUIRED", StringComparison.OrdinalIgnoreCase)
           || errorDetail.Contains("403", StringComparison.OrdinalIgnoreCase)
           || errorDetail.Contains("Forbidden", StringComparison.OrdinalIgnoreCase)
           || errorDetail.Contains("unplayable", StringComparison.OrdinalIgnoreCase);

    private static async Task<T> ExecuteWithYtCookieFallbackAsync<T>(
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
        string? currentCookiePath = YouTubeCookieService.FindCookiesFile();
        if (currentCookiePath == null)
        {
            restoredBeforeRetry = YouTubeCookieService.TryRestoreCookiesFromBackup();
            if (restoredBeforeRetry)
            {
                currentCookiePath = YouTubeCookieService.FindCookiesFile();
                onLog?.Invoke("[Cookie] tools\\youtube_cookies.txt が見つからないため tools\\bak\\youtube_cookies.txt から復元しました");
            }
        }

        if (currentCookiePath != null)
        {
            onLog?.Invoke("[Cookie] Bot 判定・制限を検出 -> youtube_cookies.txt を使用して再試行します...");
            res = await executeAsync(true).ConfigureAwait(false);
            if (isSuccess(res) || !IsBotVerificationError(getErrorDetail(res)))
                return res;
        }

        if (!restoredBeforeRetry && YouTubeCookieService.HasDistinctBackupCookie(currentCookiePath) &&
            YouTubeCookieService.TryRestoreCookiesFromBackup())
        {
            onLog?.Invoke("[Cookie] 制限が継続 -> tools\\bak\\youtube_cookies.txt で tools\\youtube_cookies.txt を置き換えて再試行します...");
            res = await executeAsync(true).ConfigureAwait(false);
            if (isSuccess(res) || !IsBotVerificationError(getErrorDetail(res)))
                return res;
        }

        if (refreshCookiesAsync != null)
        {
            bool refreshed = await refreshCookiesAsync(ct).ConfigureAwait(false);
            if (refreshed && YouTubeCookieService.FindCookiesFile() != null)
            {
                onLog?.Invoke("[Cookie] 更新した youtube_cookies.txt を使用して再試行します...");
                res = await executeAsync(true).ConfigureAwait(false);
            }
        }

        return res;
    }

    private static HttpClient CreateYouTubeProxyHttpClient(int localProxyPort)
    {
        var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy($"http://127.0.0.1:{localProxyPort}"),
            UseProxy = true,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            }
        };

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        return client;
    }

    private static YoutubeClient CreateYoutubeClient(HttpClient httpClient, bool useCookies)
    {
        if (!useCookies)
            return new YoutubeClient(httpClient);

        IReadOnlyList<Cookie> cookies = YouTubeCookieService.LoadNetscapeCookies(YouTubeCookieService.FindCookiesFile());
        return cookies.Count > 0
            ? new YoutubeClient(httpClient, cookies)
            : new YoutubeClient(httpClient);
    }

    private static IStreamInfo? SelectBestSpeedTestStream(StreamManifest manifest)
    {
        var video1080 = manifest.GetVideoOnlyStreams()
            .Where(s => s.VideoQuality.MaxHeight <= 1080)
            .OrderByDescending(s => s.Bitrate.BitsPerSecond)
            .FirstOrDefault();
        if (video1080 != null) return video1080;

        var muxed = manifest.GetMuxedStreams()
            .OrderByDescending(s => s.Bitrate.BitsPerSecond)
            .FirstOrDefault();
        if (muxed != null) return muxed;

        return manifest.Streams
            .OrderByDescending(s => s.Bitrate.BitsPerSecond)
            .FirstOrDefault();
    }

    private static string DescribeStreamFormat(IStreamInfo streamInfo) => streamInfo switch
    {
        IVideoStreamInfo v => $"{v.VideoQuality.Label} ({v.Container.Name})",
        _ => $"{streamInfo.Container.Name} ({streamInfo.Bitrate.KiloBitsPerSecond:F0} kbps)"
    };

    private static async Task<(bool Ok, string StreamUrl, string ErrorDetail)>
        ResolveYouTubeStreamUrlCoreAsync(
            int localProxyPort,
            string videoUrl,
            bool useCookies,
            CancellationToken ct)
    {
        var videoId = VideoId.TryParse(videoUrl?.Trim() ?? "");
        if (!videoId.HasValue)
            return (false, "", "YouTube 動画 URL が不正です");

        using var httpClient = CreateYouTubeProxyHttpClient(localProxyPort);
        var youtube = CreateYoutubeClient(httpClient, useCookies);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(6000, SettingsService.MeasureTimeoutMs)));

        try
        {
            var manifest = await youtube.Videos.Streams.GetManifestAsync(videoId.Value, timeoutCts.Token).ConfigureAwait(false);
            var streamInfo = SelectBestSpeedTestStream(manifest);
            if (streamInfo == null || string.IsNullOrWhiteSpace(streamInfo.Url))
                return (false, "", "再生可能なストリームが見つかりませんでした");

            if (streamInfo.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                return (false, "", "HLS(m3u8) 形式のため個別計測へ切替");

            return (true, streamInfo.Url, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return (false, "", "ストリーム URL 解決タイムアウト");
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }

    private static async Task<(bool Ok, double AvgMbs, double PeakMbs, double TotalMb, double StartupSec, string ErrorDetail)>
        MeasureYouTubeBurstCoreAsync(
            int localProxyPort,
            string videoUrl,
            bool useCookies,
            CancellationToken ct,
            Action<double, double, double>? onProgress = null,
            Action<string>? onStage = null,
            Action<double>? onFirstByte = null)
    {
        var videoId = VideoId.TryParse(videoUrl?.Trim() ?? "");
        if (!videoId.HasValue)
            return (false, 0, 0, 0, 0, "YouTube 動画 URL が不正です");

        string lastStage = LocalizationService.Get("Stage_YtStarting");
        void ReportStage(string s)
        {
            lastStage = s;
            onStage?.Invoke(s);
        }

        long totalStartTs = Stopwatch.GetTimestamp();
        long dlStartTs = 0;
        long totalBytes = 0;
        long prevBytes = 0;
        double prevTime = 0;
        double lastUiTime = 0;
        double measuredPeakMbs = 0;
        bool timedOutBeforeData = false;
        string? fetchError = null;
        byte[]? rented = null;

        using var httpClient = CreateYouTubeProxyHttpClient(localProxyPort);
        var youtube = CreateYoutubeClient(httpClient, useCookies);

        try
        {
            ReportStage(LocalizationService.Get("Stage_YtFetchingApi"));

            IStreamInfo? streamInfo;
            using (var manifestCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                manifestCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(6000, SettingsService.MeasureTimeoutMs)));
                var manifest = await youtube.Videos.Streams.GetManifestAsync(videoId.Value, manifestCts.Token).ConfigureAwait(false);
                streamInfo = SelectBestSpeedTestStream(manifest);
            }

            if (streamInfo == null)
                return (false, 0, 0, 0, Math.Round(Stopwatch.GetElapsedTime(totalStartTs).TotalSeconds, 2), "再生可能なストリームが見つかりませんでした");

            ReportStage(LocalizationService.Format("Stage_YtFormatFmt", DescribeStreamFormat(streamInfo)));
            ReportStage(LocalizationService.Get("Stage_YtConnectingCdn"));

            using var firstByteCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            firstByteCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(3000, SettingsService.MeasureTimeoutMs)));

            await using var stream = await youtube.Videos.Streams.GetAsync(streamInfo, firstByteCts.Token).ConfigureAwait(false);
            rented = ArrayPool<byte>.Shared.Rent(MeasurementPatterns.BufferSize);
            var mem = rented.AsMemory(0, MeasurementPatterns.BufferSize);

            int firstRead = await stream.ReadAsync(mem, firstByteCts.Token).ConfigureAwait(false);
            if (firstRead <= 0)
            {
                double startupEmpty = Math.Round(Stopwatch.GetElapsedTime(totalStartTs).TotalSeconds, 2);
                return (false, 0, 0, 0, startupEmpty, $"受信データ不足 (0B / 最終段階: {lastStage})");
            }

            dlStartTs = Stopwatch.GetTimestamp();
            totalBytes = firstRead;
            prevBytes = firstRead;
            double firstByteSec = Math.Round(Stopwatch.GetElapsedTime(totalStartTs, dlStartTs).TotalSeconds, 2);
            onFirstByte?.Invoke(firstByteSec);

            using var dlCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dlCts.CancelAfter(TimeSpan.FromSeconds(MeasurementPatterns.YtMaxDurationSeconds + 2.0));
            var dlToken = dlCts.Token;

            while (totalBytes < MeasurementPatterns.YtTargetMaxBytes)
            {
                int read = await stream.ReadAsync(mem, dlToken).ConfigureAwait(false);
                if (read <= 0) break;

                totalBytes += read;
                double elapsed = Stopwatch.GetElapsedTime(dlStartTs).TotalSeconds;
                double dt = elapsed - prevTime;
                if (dt >= 0.2)
                {
                    long deltaBytes = totalBytes - prevBytes;
                    if (deltaBytes > 0)
                    {
                        double instantMbs = (deltaBytes / 1048576.0) / dt;
                        if (instantMbs > measuredPeakMbs) measuredPeakMbs = instantMbs;
                        if ((elapsed - lastUiTime) * 1000.0 >= SettingsService.UiUpdateIntervalMs)
                        {
                            onProgress?.Invoke(instantMbs, totalBytes / 1048576.0, elapsed);
                            lastUiTime = elapsed;
                        }
                    }
                    prevBytes = totalBytes;
                    prevTime = elapsed;
                }

                if (elapsed >= MeasurementPatterns.YtMaxDurationSeconds)
                    break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            if (dlStartTs == 0)
                timedOutBeforeData = true;
        }
        catch (Exception ex)
        {
            fetchError = ex.Message;
        }
        finally
        {
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented);
        }

        double startupSec = dlStartTs != 0
            ? Math.Round(Stopwatch.GetElapsedTime(totalStartTs, dlStartTs).TotalSeconds, 2)
            : Math.Round(Stopwatch.GetElapsedTime(totalStartTs).TotalSeconds, 2);
        double finalSec = dlStartTs != 0 ? Stopwatch.GetElapsedTime(dlStartTs).TotalSeconds : 0;

        if (totalBytes < 10240 || finalSec <= 0.05)
        {
            string reason = !string.IsNullOrWhiteSpace(fetchError)
                ? fetchError
                : timedOutBeforeData
                    ? $"タイムアウト ({SettingsService.MeasureTimeoutMs}ms / 最終段階: {lastStage})"
                    : $"受信データ不足 ({totalBytes}B / 最終段階: {lastStage})";
            return (false, 0, 0, 0, startupSec, reason);
        }

        double totalMb = totalBytes / 1048576.0;
        double avgMbs = totalMb / finalSec;
        double peakMbs = Math.Max(measuredPeakMbs, avgMbs);
        return (true, avgMbs, peakMbs, totalMb, startupSec, "");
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
}

