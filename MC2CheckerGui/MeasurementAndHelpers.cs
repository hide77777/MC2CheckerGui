using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using Microsoft.Win32;
using System;
using System.Buffers;
using System.Collections;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using TL;
using WTelegram;

namespace MC2CheckerGui.Services.Measurement
{
    public delegate void SpeedProgressCallback(double avgMbs, double peakMbs, double totalMb);

    public sealed record TwitterTierMetric(
        bool Ok,
        double AvgMbs,
        double PeakMbs,
        double TotalMb,
        double? TtfbMs,
        string IpVersion,
        string IpAddress,
        string Detail);

    /// <summary>コンパイル時生成 Regex・定数・Range 制御付き高速 HTTP バースト基盤。</summary>
    public static partial class MeasurementPatterns
    {
        public const double BurstDurationSeconds = 5.0;
        public const double DirectMaxTimeSeconds = 12.0;
        public const double YtMaxDurationSeconds = 5.0;
        public const long YtTargetMaxBytes = 35L * 1024 * 1024;
        public const int BufferSize = 65536;

        public static readonly FrozenSet<string> GeminiBlockedCountries = new[]
        {
            "CN", "CHN", "RU", "RUS", "BY", "BLR",
            "KP", "PRK", "IR", "IRN", "SY", "SYR", "CU", "CUB"
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        [GeneratedRegex(@"t\.me/([A-Za-z0-9_]+)/(\d+)", RegexOptions.IgnoreCase)]
        public static partial Regex TgLinkRegex();

        [GeneratedRegex(@"""INNERTUBE_CONTEXT_GL""\s*:\s*""([A-Z]{2})""")]
        public static partial Regex YtGlRegex1();

        [GeneratedRegex(@"""gl""\s*:\s*""([A-Z]{2})""")]
        public static partial Regex YtGlRegex2();

        [GeneratedRegex(@",2,1,200,""([A-Z]{2,3})""")]
        public static partial Regex GeminiCountryRegex1();

        [GeneratedRegex(@"""countryCode""\s*:\s*""([A-Z]{2,3})""")]
        public static partial Regex GeminiCountryRegex2();

        [GeneratedRegex(@"at\s+(?<speed>[0-9.]+)\s*(?<unit>[KMG]i?B)/s", RegexOptions.IgnoreCase)]
        public static partial Regex YtDlpSpeedRegex();

        /// <summary>Range 上限指定と ArrayPool を組み合わせた省データ・高精度並列 HTTP バースト計測。</summary>
        public static async Task<(bool Ok, double FirstTtfbMs, double AvgMbs, double PeakMbs, double TotalMb, double DlSec, int LastHttpError, string IpVersion, string IpAddress)>
            MeasureHttpBurstAsync(
                HttpClient client,
                string[] urls,
                long targetMaxBytes,
                double maxSampleSec,
                double warmupSec,
                double hardTimeoutSec,
                long minValidBytes,
                int monitorIntervalMs,
                CancellationToken ct,
                HttpClient? apiClient = null,
                int localApiPort = 0,
                string? nodeName = null,
                SpeedProgressCallback? onProgress = null,
                long? perStreamRangeBytes = null)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(TimeSpan.FromSeconds(hardTimeoutSec));
            var token = linkedCts.Token;

            long totalBytes = 0;
            long warmupBytes = 0;
            double firstTtfbMs = 0;
            int lastHttpError = 0;
            long totalStartTs = Stopwatch.GetTimestamp();
            long dlStartTs = 0;
            var lockObj = new Lock();
            Task<(string IpVersion, string IpAddress)>? ipTask = null;

            var tasks = urls.Select(async targetUrl =>
            {
                byte[]? rented = null;
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, targetUrl);
                    if (perStreamRangeBytes is > 0)
                        req.Headers.Range = new RangeHeaderValue(0, perStreamRangeBytes.Value - 1);

                    using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                    if (!res.IsSuccessStatusCode)
                    {
                        Interlocked.CompareExchange(ref lastHttpError, (int)res.StatusCode, 0);
                        return;
                    }

                    lock (lockObj)
                    {
                        if (dlStartTs == 0)
                        {
                            firstTtfbMs = Math.Round(Stopwatch.GetElapsedTime(totalStartTs).TotalMilliseconds, 0);
                            dlStartTs = Stopwatch.GetTimestamp();
                            if (apiClient != null && nodeName != null)
                                ipTask = NetworkProbeService.DetectTestedIpInfoAsync(apiClient, localApiPort, nodeName, ct);
                        }
                    }

                    await using var stream = await res.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    rented = ArrayPool<byte>.Shared.Rent(BufferSize);
                    var mem = rented.AsMemory(0, BufferSize);

                    while (!token.IsCancellationRequested)
                    {
                        double elapsed = Stopwatch.GetElapsedTime(Volatile.Read(ref dlStartTs)).TotalSeconds;
                        if (elapsed >= maxSampleSec)
                        {
                            linkedCts.Cancel();
                            break;
                        }

                        int read = await stream.ReadAsync(mem, token).ConfigureAwait(false);
                        if (read <= 0) break;

                        long cur = Interlocked.Add(ref totalBytes, read);
                        if (elapsed <= warmupSec) Interlocked.Add(ref warmupBytes, read);

                        if (cur >= targetMaxBytes)
                        {
                            linkedCts.Cancel();
                            break;
                        }
                    }
                }
                catch { }
                finally
                {
                    if (rented != null) ArrayPool<byte>.Shared.Return(rented);
                }
            }).ToArray();

            var allTasks = Task.WhenAll(tasks);
            double peakMbs = 0;
            var monitorTask = Task.Run(async () =>
            {
                long prevBytes = 0;
                double prevSec = 0;
                while (!allTasks.IsCompleted && !token.IsCancellationRequested)
                {
                    try { await Task.Delay(monitorIntervalMs, token).ConfigureAwait(false); }
                    catch { break; }

                    long started = Volatile.Read(ref dlStartTs);
                    if (started == 0) continue;

                    double curSec = Stopwatch.GetElapsedTime(started).TotalSeconds;
                    double dt = curSec - prevSec;
                    long curBytes = Interlocked.Read(ref totalBytes);

                    if (dt >= 0.05 && curBytes > prevBytes)
                    {
                        double sample = ((curBytes - prevBytes) / 1048576.0) / dt;
                        if (sample > peakMbs) peakMbs = sample;
                        prevBytes = curBytes;
                        prevSec = curSec;
                    }

                    if (onProgress != null && curBytes > 0 && curSec > 0.05)
                    {
                        long curWarmup = Interlocked.Read(ref warmupBytes);
                        double curTotalMb = Math.Round(curBytes / 1048576.0, 2);
                        double curAvgMbs = (curSec > warmupSec + 0.12 && curBytes > curWarmup)
                            ? Math.Round(((curBytes - curWarmup) / 1048576.0) / (curSec - warmupSec), 2)
                            : Math.Round((curBytes / 1048576.0) / curSec, 2);
                        onProgress(curAvgMbs, Math.Round(Math.Max(peakMbs, curAvgMbs), 2), curTotalMb);
                    }
                }
            }, CancellationToken.None);

            try
            {
                await allTasks.ConfigureAwait(false);
                await monitorTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }

            long finalBytes = Interlocked.Read(ref totalBytes);
            long finalStart = Volatile.Read(ref dlStartTs);
            if (finalBytes > minValidBytes && finalStart != 0)
            {
                var (ipVer, ipAddr) = ipTask != null ? await ipTask.ConfigureAwait(false) : ("-", "-");
                double dlSec = Math.Max(Stopwatch.GetElapsedTime(finalStart).TotalSeconds, 0.05);
                double totalMb = Math.Round(finalBytes / 1048576.0, 2);
                long finalWarmup = Interlocked.Read(ref warmupBytes);
                double avgMbs = (dlSec > warmupSec + 0.12 && finalBytes > finalWarmup)
                    ? Math.Round(((finalBytes - finalWarmup) / 1048576.0) / (dlSec - warmupSec), 2)
                    : Math.Round((finalBytes / 1048576.0) / dlSec, 2);
                double peakOut = Math.Round(Math.Max(peakMbs, avgMbs), 2);

                return (true, firstTtfbMs, avgMbs, peakOut, totalMb, dlSec, 0, ipVer, ipAddr);
            }

            return (false, 0, 0, 0, 0, 0, lastHttpError, "-", "-");
        }
    }

    /// <summary>IPv4/IPv6 死活・YouTube 送中判定・Gemini アンロック判定・接続先 IP 検出。</summary>
    public static class NetworkProbeService
    {
        public static async Task<(string Status, double? Ipv4Ms, double? Ipv6Ms, double TotalMb, string Detail, string Ipv4, string Ipv6)>
            CheckNodeDualStackAsync(HttpClient client, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(500, SettingsService.MeasureTimeoutMs)));
            var token = timeoutCts.Token;

            static async Task<(bool Ok, string Ip, double Ms)> ProbeAsync(HttpClient c, string url, CancellationToken probeToken)
            {
                long start = Stopwatch.GetTimestamp();
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    using var resp = await c.SendAsync(req, probeToken).ConfigureAwait(false);
                    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (resp.StatusCode == HttpStatusCode.OK)
                    {
                        var text = (await resp.Content.ReadAsStringAsync(probeToken).ConfigureAwait(false)).Trim();
                        if (IPAddress.TryParse(text, out _))
                            return (true, text, ms);
                    }
                }
                catch { }
                return (false, "-", 0);
            }

            var v4Task = ProbeAsync(client, "http://api4.ipify.org", token);
            var v6Task = ProbeAsync(client, "http://api6.ipify.org", token);
            await Task.WhenAll(v4Task, v6Task).ConfigureAwait(false);

            var v4 = v4Task.Result;
            var v6 = v6Task.Result;

            if (v4.Ok && v6.Ok)
                return ("OK", v4.Ms, v6.Ms, 0.004, LocalizationService.Format("Detail_DualOkFmt", v4.Ms, v6.Ms), v4.Ip, v6.Ip);
            if (v4.Ok)
                return ("OK", v4.Ms, null, 0.002, LocalizationService.Format("Detail_DualV4OnlyFmt", v4.Ms), v4.Ip, "-");
            if (v6.Ok)
                return ("OK", null, v6.Ms, 0.002, LocalizationService.Format("Detail_DualV6OnlyFmt", v6.Ms), "-", v6.Ip);

            return ("DEAD", null, null, 0, LocalizationService.Get("Detail_DualDead"), "-", "-");
        }

        public static async Task<(string Status, string GlCode, string Detail, double TotalMb)>
            CheckYouTubeRegionAsync(HttpClient checkClient, string ytRegionUrl, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(500, SettingsService.MeasureTimeoutMs)));
            var token = timeoutCts.Token;

            string unknown = LocalizationService.Get("Detail_Unknown");
            try
            {
                using var resp = await checkClient.GetAsync(ytRegionUrl, token).ConfigureAwait(false);
                var httpCode = (int)resp.StatusCode;
                var finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? "";
                var bytes = await resp.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                double totalMb = Math.Round(bytes.Length / 1048576.0, 2);
                var html = Encoding.UTF8.GetString(bytes);

                var glMatch = MeasurementPatterns.YtGlRegex1().Match(html);
                if (!glMatch.Success) glMatch = MeasurementPatterns.YtGlRegex2().Match(html);
                var glCode = glMatch.Success ? glMatch.Groups[1].Value : unknown;

                bool isCn = glCode == "CN"
                    || html.Contains("not available in your area", StringComparison.OrdinalIgnoreCase)
                    || html.Contains("not available in your country", StringComparison.OrdinalIgnoreCase)
                    || html.Contains("YouTube Music is not available", StringComparison.OrdinalIgnoreCase)
                    || finalUrl.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                    || httpCode == 403;

                if (isCn) return ("CN", glCode, LocalizationService.Format("Detail_YtCnFmt", glCode), totalMb);
                if (glCode != unknown && httpCode == 200) return ("OK", glCode, LocalizationService.Format("Detail_YtOkFmt", glCode), totalMb);
                return ("CN", glCode, LocalizationService.Format("Detail_YtRestrictedFmt", httpCode, glCode), totalMb);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                return ("DEAD", "-", LocalizationService.Get("Detail_ConnTimeout"), 0);
            }
        }

        public static async Task<(string Status, string Country, string Detail, double TotalMb)>
            CheckGeminiUnlockAsync(HttpClient checkClient, string geminiUrl, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(500, SettingsService.MeasureTimeoutMs)));
            var token = timeoutCts.Token;

            string unknown = LocalizationService.Get("Detail_Unknown");
            try
            {
                using var resp = await checkClient.GetAsync(geminiUrl, token).ConfigureAwait(false);
                var httpCode = (int)resp.StatusCode;
                var finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? "";
                var bytes = await resp.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                double totalMb = Math.Round(bytes.Length / 1048576.0, 2);
                var html = Encoding.UTF8.GetString(bytes);

                var m = MeasurementPatterns.GeminiCountryRegex1().Match(html);
                if (!m.Success) m = MeasurementPatterns.GeminiCountryRegex2().Match(html);
                var country = m.Success ? m.Groups[1].Value : unknown;

                if (finalUrl.Contains("consent.google.com", StringComparison.OrdinalIgnoreCase))
                    return ("OK", country, LocalizationService.Format("Detail_GemConsentFmt", country, httpCode), totalMb);

                bool isBlocked = (country != unknown && MeasurementPatterns.GeminiBlockedCountries.Contains(country))
                    || finalUrl.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                    || finalUrl.Contains("google.com/gemini/faq", StringComparison.OrdinalIgnoreCase)
                    || html.Contains("Gemini isn't currently supported", StringComparison.OrdinalIgnoreCase)
                    || html.Contains("isn't available in your country", StringComparison.OrdinalIgnoreCase)
                    || html.Contains("not available in your country", StringComparison.OrdinalIgnoreCase)
                    || httpCode == 403;

                if (isBlocked) return ("NG", country, LocalizationService.Format("Detail_GemUnsupportedFmt", country, httpCode), totalMb);
                if (httpCode == 200 && country != unknown) return ("OK", country, LocalizationService.Format("Detail_GemUnlockedFmt", country), totalMb);
                return ("NG", country, LocalizationService.Format("Detail_GemUndeterminedFmt", country, httpCode), totalMb);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                return ("DEAD", "-", LocalizationService.Get("Detail_ConnTimeout"), 0);
            }
        }

        public static async Task<(string IpVersion, string IpAddress)> DetectTestedIpInfoAsync(
            HttpClient apiClient, int localApiPort, string nodeName, CancellationToken ct, bool isDead = false)
        {
            if (isDead) return ("-", "-");
            try
            {
                using var resp = await apiClient.GetAsync($"http://127.0.0.1:{localApiPort}/connections", ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                    if (doc.RootElement.TryGetProperty("connections", out var conns) && conns.ValueKind == JsonValueKind.Array)
                    {
                        for (int i = conns.GetArrayLength() - 1; i >= 0; i--)
                        {
                            var conn = conns[i];
                            bool matched = false;
                            if (conn.TryGetProperty("chains", out var chains) && chains.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var ch in chains.EnumerateArray())
                                {
                                    if (string.Equals(ch.GetString(), nodeName, StringComparison.Ordinal))
                                    {
                                        matched = true;
                                        break;
                                    }
                                }
                            }

                            if (!matched || !conn.TryGetProperty("metadata", out var meta)) continue;

                            string? destIp = meta.TryGetProperty("destinationIP", out var dip) ? dip.GetString() : null;
                            if (string.IsNullOrEmpty(destIp) && meta.TryGetProperty("remoteDestination", out var rdip))
                                destIp = rdip.GetString();

                            if (!string.IsNullOrEmpty(destIp))
                                return (destIp.Contains(':') ? "IPv6" : "IPv4", destIp);
                        }
                    }
                }
            }
            catch { }

            string fallbackVer = nodeName.Contains("ipv6", StringComparison.OrdinalIgnoreCase)
                || nodeName.Contains("v6", StringComparison.OrdinalIgnoreCase)
                ? "IPv6" : "IPv4";
            return (fallbackVer, LocalizationService.Get("Detail_ConnClosed"));
        }
    }

    /// <summary>Google・Twitter・直接ダウンロード・YouTube(yt-dlp) の省データ・高精度速度計測。</summary>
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

        public static async Task<(bool Ok, double AvgLatencyMs, double AvgMbs, double PeakMbs, double TotalMb, string Detail)>
            MeasureGoogleSpeedAsync(HttpClient client, string primaryUrl, CancellationToken ct, SpeedProgressCallback? onProgress = null)
        {
            bool isDefault = string.IsNullOrWhiteSpace(primaryUrl)
                || primaryUrl.Trim().TrimEnd('/').Equals("https://www.google.com", StringComparison.OrdinalIgnoreCase);

            string url = isDefault ? "https://dl.google.com/chrome/install/ChromeStandaloneSetup64.exe" : primaryUrl.Trim();
            var res = await MeasurementPatterns.MeasureHttpBurstAsync(
                client, [url, url, url],
                targetMaxBytes: 10L * 1024 * 1024,
                maxSampleSec: 3.0,
                warmupSec: 0.45,
                hardTimeoutSec: 8.0,
                minValidBytes: 65536,
                monitorIntervalMs: SettingsService.UiUpdateIntervalMs,
                ct,
                onProgress: onProgress,
                perStreamRangeBytes: 4L * 1024 * 1024).ConfigureAwait(false);

            if (!res.Ok)
                return (false, 0, 0, 0, 0, LocalizationService.Get("Detail_ConnTimeout"));

            string detail = LocalizationService.Format("Detail_GoogleSpeedFmt", res.FirstTtfbMs, res.DlSec, res.TotalMb);
            return (true, res.FirstTtfbMs, res.AvgMbs, res.PeakMbs, res.TotalMb, detail);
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
                SpeedProgressCallback? onVidProgress = null)
        {
            string trimmed = primaryUrl?.Trim() ?? "";
            string[] vidUrls = !string.IsNullOrWhiteSpace(trimmed) && trimmed.Contains("video.twimg.com", StringComparison.OrdinalIgnoreCase)
                ? [trimmed, trimmed, trimmed]
                : TwitterVidUrls;

            var site = await MeasureTwitterSiteAsync(speedClient, ct).ConfigureAwait(false);
            if (site.Ok) onSiteProgress?.Invoke(site.AvgMbs, site.PeakMbs, site.TotalMb);

            var imgBurst = await MeasurementPatterns.MeasureHttpBurstAsync(
                speedClient, TwitterImgUrls, 4L * 1024 * 1024, 1.3, 0.25, 3.5, 1024, SettingsService.UiUpdateIntervalMs,
                ct, apiClient, localApiPort, nodeName, onImgProgress, perStreamRangeBytes: 2L * 1024 * 1024).ConfigureAwait(false);
            var img = ToTwitterMetric(imgBurst, "Detail_TwImgOkFmt");

            var vidBurst = await MeasurementPatterns.MeasureHttpBurstAsync(
                speedClient, vidUrls, 6L * 1024 * 1024, 1.5, 0.30, 3.5, 1024, SettingsService.UiUpdateIntervalMs,
                ct, apiClient, localApiPort, nodeName, onVidProgress, perStreamRangeBytes: 3L * 1024 * 1024).ConfigureAwait(false);
            var vid = ToTwitterMetric(vidBurst, "Detail_TwVidOkFmt");

            return (site, img, vid);
        }

        public static async Task<(bool Ok, double AvgMbs, double PeakMbs, double TotalMb, double LatencySec, double DlTimeSec, string ErrorDetail, string IpVersion, string IpAddress)>
            MeasureDirectDownloadAsync(
                HttpClient client,
                HttpClient apiClient,
                int localApiPort,
                string nodeName,
                string url,
                long maxBytes,
                CancellationToken ct,
                Action<double, double>? onProgress = null)
        {
            int ttfbTimeoutMs = Math.Max(500, SettingsService.MeasureTimeoutMs);
            using var ttfbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ttfbCts.CancelAfter(TimeSpan.FromMilliseconds(ttfbTimeoutMs));

            using var dlCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var dlToken = dlCts.Token;

            long startTotalTs = Stopwatch.GetTimestamp();
            long startDlTs = 0;
            long totalBytes = 0;
            long prevBytes = 0;
            double prevSec = 0;
            double lastUiSec = 0;
            double peakMbs = 0;
            double latencySec = 0;
            string ipVer = "IPv4";
            string ipAddr = LocalizationService.Get("Detail_ConnClosed");

            Task<(string IpVersion, string IpAddress)>? ipTask = null;
            byte[]? rented = null;

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Range = new RangeHeaderValue(0, maxBytes - 1);

                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ttfbCts.Token).ConfigureAwait(false);
                if (resp.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
                    return (false, 0, 0, 0, 0, 0, $"HTTP {(int)resp.StatusCode}", "-", "-");

                dlCts.CancelAfter(TimeSpan.FromSeconds(MeasurementPatterns.DirectMaxTimeSeconds));
                ipTask = NetworkProbeService.DetectTestedIpInfoAsync(apiClient, localApiPort, nodeName, ct);
                latencySec = Stopwatch.GetElapsedTime(startTotalTs).TotalSeconds;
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
                if (rented != null) ArrayPool<byte>.Shared.Return(rented);
            }

            if (totalBytes > 102400 && startDlTs != 0)
            {
                if (ipTask != null) (ipVer, ipAddr) = await ipTask.ConfigureAwait(false);
                double dlSec = Math.Max(Stopwatch.GetElapsedTime(startDlTs).TotalSeconds, 0.05);
                double avgMbs = Math.Round((totalBytes / dlSec) / 1048576.0, 2);
                double peakOut = Math.Round(Math.Max(peakMbs, avgMbs), 2);
                double totalMb = Math.Round(totalBytes / 1048576.0, 1);
                return (true, avgMbs, peakOut, totalMb, Math.Round(latencySec, 2), Math.Round(dlSec, 2), "", ipVer, ipAddr);
            }

            return (false, 0, 0, 0, 0, 0, LocalizationService.Get("Detail_DirectTimeout"), "-", "-");
        }

        public static async Task<(bool Ok, double AvgMbs, double PeakMbs, double TotalMb)>
            MeasureYtDlpBurstAsync(
                string ytdlpPath,
                int localProxyPort,
                string videoUrl,
                CancellationToken ct,
                Action<double, double, double>? onProgress = null,
                Action<string>? onStage = null)
        {
            var psi = new ProcessStartInfo
            {
                FileName = ytdlpPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--no-part");
            psi.ArgumentList.Add("--no-cache-dir");
            psi.ArgumentList.Add("--no-check-certificates");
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

            using var proc = new Process { StartInfo = psi };
            try
            {
                onStage?.Invoke(LocalizationService.Get("Stage_YtDlpStarting"));
                if (!proc.Start()) return (false, 0, 0, 0);
                onStage?.Invoke(LocalizationService.Get("Stage_YtConnecting"));
            }
            catch { return (false, 0, 0, 0); }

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
            }, ct);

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

                        if (Interlocked.Read(ref totalBytes) == 0 && onStage != null)
                            NotifyYtDlpStage(line, onStage);
                    }
                }
                catch { }
            }, ct);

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
                        }
                        else if (Stopwatch.GetElapsedTime(totalStartTs).TotalMilliseconds >= Math.Max(1500, SettingsService.MeasureTimeoutMs))
                        {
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
            double finalSec = dlStartTs != 0 ? Stopwatch.GetElapsedTime(dlStartTs).TotalSeconds : 0;
            if (finalBytes < 10240 || finalSec <= 0.05)
                return (false, 0, 0, 0);

            double totalMb = finalBytes / 1048576.0;
            double avgMbs = totalMb / finalSec;
            double peakMbs = Math.Max(Math.Max(measuredPeakMbs, reportedPeakMbs), avgMbs);
            return (true, avgMbs, peakMbs, totalMb);
        }

        private static async Task<TwitterTierMetric> MeasureTwitterSiteAsync(HttpClient client, CancellationToken ct)
        {
            using var siteCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            siteCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(500, SettingsService.MeasureTimeoutMs)));
            var token = siteCts.Token;

            long totalStartTs = Stopwatch.GetTimestamp();
            byte[]? rented = null;
            try
            {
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

                double dlSec = Math.Max(Stopwatch.GetElapsedTime(dlStartTs).TotalSeconds, 0.01);
                double totalMb = Math.Round(totalBytes / 1048576.0, 2);
                double avgMbs = totalBytes > 0 ? Math.Round((totalBytes / 1048576.0) / dlSec, 2) : 0;
                return new TwitterTierMetric(true, avgMbs, avgMbs, totalMb, ttfbMs, "-", "-", LocalizationService.Format("Detail_TwSiteOkFmt", code, ttfbMs));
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
            (bool Ok, double FirstTtfbMs, double AvgMbs, double PeakMbs, double TotalMb, double DlSec, int LastHttpError, string IpVersion, string IpAddress) r,
            string detailKeyFmt)
        {
            if (r.Ok)
                return new TwitterTierMetric(true, r.AvgMbs, r.PeakMbs, r.TotalMb, r.FirstTtfbMs, r.IpVersion, r.IpAddress,
                    LocalizationService.Format(detailKeyFmt, r.FirstTtfbMs, r.DlSec));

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

    /// <summary>SOCKS5 経由の MTProto Telegram 実メディアダウンロード速度計測。</summary>
    public static class TelegramSpeedService
    {
        public static async Task<(bool Ok, double AvgMbs, double PeakMbs, double TotalMb, double LatencySec, int DcId, string ErrorDetail)>
            MeasureMediaAsync(
                string apiId,
                string apiHash,
                string phone,
                string messageUrl,
                string toolsDir,
                string tgSessionPath,
                int localProxyPort,
                Func<string, string, string?> promptCallback,
                CancellationToken ct,
                Action<string>? onStatus = null)
        {
            var linkMatch = MeasurementPatterns.TgLinkRegex().Match(messageUrl);
            if (!linkMatch.Success)
                return (false, 0, 0, 0, 0, 0, LocalizationService.Get("Detail_TgUrlInvalid"));

            string channelUsername = linkMatch.Groups[1].Value;
            int messageId = int.Parse(linkMatch.Groups[2].Value);

            Directory.CreateDirectory(toolsDir);
            WTelegram.Helpers.Log = (_, _) => { };

            string? ConfigProvider(string what) => what switch
            {
                "api_id" => apiId,
                "api_hash" => apiHash,
                "phone_number" => phone,
                "session_pathname" => tgSessionPath,
                "verification_code" => promptCallback(LocalizationService.Get("Tg_CodeTitle"), LocalizationService.Get("Tg_CodePrompt")),
                "password" => promptCallback(LocalizationService.Get("Tg_2faTitle"), LocalizationService.Get("Tg_2faPrompt")),
                _ => null
            };

            using var client = new Client(ConfigProvider);
            client.TcpHandler = async (host, port) =>
            {
                try
                {
                    onStatus?.Invoke(LocalizationService.Format("Status_TgSocksConnectingFmt", host, port));
                    var tcp = await ConnectSocks5Async("127.0.0.1", localProxyPort, host, port, ct).ConfigureAwait(false);
                    onStatus?.Invoke(LocalizationService.Format("Status_TgHandshakeFmt", host));
                    return tcp;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && !host.Contains(':'))
                {
                    string? ipv6Host = MapIpv4ToIpv6(host);
                    if (!string.IsNullOrEmpty(ipv6Host))
                    {
                        onStatus?.Invoke(LocalizationService.Format("Status_TgIpv6FallbackFmt", ex.Message, ipv6Host, port));
                        var tcp6 = await ConnectSocks5Async("127.0.0.1", localProxyPort, ipv6Host, port, ct).ConfigureAwait(false);
                        onStatus?.Invoke(LocalizationService.Format("Status_TgIpv6HandshakeFmt", ipv6Host));
                        return tcp6;
                    }
                    throw;
                }
            };

            long connectStartTs = Stopwatch.GetTimestamp();
            try
            {
                // 初回ログイン時はユーザー入力（認証コード / 2FA）を待つため強制タイムアウトを掛けない
                onStatus?.Invoke(LocalizationService.Get("Status_TgCheckingLogin"));
                await client.LoginUserIfNeeded().WaitAsync(ct).ConfigureAwait(false);

                double latencySec = Math.Round(Stopwatch.GetElapsedTime(connectStartTs).TotalSeconds, 2);

                using var apiCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                apiCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(4000, SettingsService.MeasureTimeoutMs)));

                onStatus?.Invoke(LocalizationService.Format("Status_TgFetchingMsgFmt", channelUsername, messageId));
                var resolved = await client.Contacts_ResolveUsername(channelUsername).WaitAsync(apiCts.Token).ConfigureAwait(false);
                if (resolved.Chat is not TL.Channel channel)
                    return (false, 0, 0, 0, 0, 0, LocalizationService.Get("Detail_TgChannelNotFound"));

                var msgBase = await client.Channels_GetMessages(channel, new InputMessageID { id = messageId }).WaitAsync(apiCts.Token).ConfigureAwait(false);
                var msg = msgBase.Messages.OfType<Message>().FirstOrDefault();
                if (msg?.media is not MessageMediaDocument { document: TL.Document doc })
                    return (false, 0, 0, 0, 0, 0, LocalizationService.Get("Detail_TgNoMedia"));

                using var burstStream = new BurstMeasureStream(MeasurementPatterns.BurstDurationSeconds, ct);
                try
                {
                    onStatus?.Invoke(LocalizationService.Format("Status_TgDownloadingFmt", doc.dc_id));
                    await client.DownloadFileAsync(doc, burstStream).ConfigureAwait(false);
                }
                catch (BurstCompletedException) { }

                if (burstStream.TotalBytes > 102400)
                {
                    double elapsed = Math.Max(burstStream.ElapsedSeconds, 0.2);
                    double avgMbs = Math.Round((burstStream.TotalBytes / elapsed) / 1048576.0, 2);
                    double peakMbs = Math.Round(Math.Max(burstStream.PeakMbs, avgMbs), 2);
                    double totalMb = Math.Round(burstStream.TotalBytes / 1048576.0, 1);
                    return (true, avgMbs, peakMbs, totalMb, latencySec, doc.dc_id, "");
                }

                return (false, 0, 0, 0, 0, doc.dc_id, LocalizationService.Get("Detail_TgRecvTimeout"));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException)
            {
                return (false, 0, 0, 0, 0, 0, LocalizationService.Get("Detail_TgConnTimeout"));
            }
            catch (Exception ex)
            {
                return (false, 0, 0, 0, 0, 0, LocalizationService.Format("Detail_TgMtprotoErrFmt", ex.Message));
            }
        }

        private static string? MapIpv4ToIpv6(string ipv4Host) => ipv4Host switch
        {
            "149.154.175.50" or "149.154.175.53" => "2001:b28:f23d:f001::a",
            "149.154.167.50" or "149.154.167.51" or "149.154.167.41" => "2001:67c:4e8:f002::a",
            "149.154.175.100" => "2001:b28:f23d:f003::a",
            "149.154.167.91" or "149.154.167.92" => "2001:67c:4e8:f004::a",
            "91.108.56.130" or "91.108.56.100" or "91.108.56.149" => "2001:b28:f23f:f005::a",
            _ => null
        };

        private static async Task<TcpClient> ConnectSocks5Async(string proxyHost, int proxyPort, string targetHost, int targetPort, CancellationToken ct)
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(2000, SettingsService.MeasureTimeoutMs)));
            var token = connectCts.Token;

            var tcp = new TcpClient { NoDelay = true };
            try
            {
                await tcp.ConnectAsync(proxyHost, proxyPort, token).ConfigureAwait(false);
                var stream = tcp.GetStream();

                await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, token).ConfigureAwait(false);
                var greet = new byte[2];
                await stream.ReadExactlyAsync(greet, token).ConfigureAwait(false);
                if (greet[0] != 0x05 || greet[1] != 0x00) throw new IOException("SOCKS5 auth failed");

                var hostBytes = Encoding.UTF8.GetBytes(targetHost);
                var req = new byte[4 + 1 + hostBytes.Length + 2];
                req[0] = 0x05; req[1] = 0x01; req[2] = 0x00; req[3] = 0x03;
                req[4] = (byte)hostBytes.Length;
                Buffer.BlockCopy(hostBytes, 0, req, 5, hostBytes.Length);
                req[^2] = (byte)(targetPort >> 8);
                req[^1] = (byte)(targetPort & 0xFF);

                await stream.WriteAsync(req, token).ConfigureAwait(false);

                var resp = new byte[10];
                await stream.ReadExactlyAsync(resp.AsMemory(0, 4), token).ConfigureAwait(false);
                if (resp[1] != 0x00) throw new IOException($"SOCKS5 connection rejected (0x{resp[1]:X2})");

                int addrLen = resp[3] switch { 0x01 => 4, 0x04 => 16, _ => 0 };
                if (resp[3] == 0x03)
                {
                    var lenBuf = new byte[1];
                    await stream.ReadExactlyAsync(lenBuf, token).ConfigureAwait(false);
                    addrLen = lenBuf[0];
                }
                if (addrLen + 2 > 0)
                {
                    var discard = new byte[addrLen + 2];
                    await stream.ReadExactlyAsync(discard, token).ConfigureAwait(false);
                }
                return tcp;
            }
            catch
            {
                tcp.Dispose();
                throw;
            }
        }

        private sealed class BurstCompletedException : Exception { }

        private sealed class BurstMeasureStream(double durationSec, CancellationToken ct) : Stream
        {
            private readonly double _durationSec = durationSec;
            private readonly CancellationToken _ct = ct;
            private long _startTs;
            private long _prevBytes;
            private double _prevSec;

            public long TotalBytes { get; private set; }
            public double PeakMbs { get; private set; }
            public double ElapsedSeconds => _startTs == 0 ? 0 : Stopwatch.GetElapsedTime(_startTs).TotalSeconds;

            public override void Write(byte[] buffer, int offset, int count) => RecordBytes(count);
            public override void Write(ReadOnlySpan<byte> buffer) => RecordBytes(buffer.Length);
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                RecordBytes(count);
                return Task.CompletedTask;
            }
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                RecordBytes(buffer.Length);
                return ValueTask.CompletedTask;
            }

            private void RecordBytes(int count)
            {
                _ct.ThrowIfCancellationRequested();
                if (_startTs == 0) _startTs = Stopwatch.GetTimestamp();

                TotalBytes += count;
                double curSec = Stopwatch.GetElapsedTime(_startTs).TotalSeconds;
                double dt = curSec - _prevSec;
                if (dt >= 0.15)
                {
                    long db = TotalBytes - _prevBytes;
                    if (db > 0)
                    {
                        double sample = (db / dt) / 1048576.0;
                        if (sample > PeakMbs) PeakMbs = sample;
                    }
                    _prevBytes = TotalBytes;
                    _prevSec = curSec;
                }

                if (curSec >= _durationSec) throw new BurstCompletedException();
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => TotalBytes;
            public override long Position { get => TotalBytes; set { } }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) { }
        }
    }
}

namespace MC2CheckerGui.Helpers
{
    /// <summary>ゼロアロケーション Span 走査を用いた AND/OR キーワード検索フィルター。</summary>
    public static class KeywordFilter
    {
        public static bool MatchesAny(ReadOnlySpan<char> sourceText, string? query)
        {
            if (string.IsNullOrWhiteSpace(query)) return false;
            ReadOnlySpan<char> span = query.AsSpan();
            while (TryNextToken(ref span, out var token))
            {
                if (sourceText.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public static bool MatchesAll(ReadOnlySpan<char> target, string? query)
        {
            if (string.IsNullOrWhiteSpace(query)) return true;
            ReadOnlySpan<char> span = query.AsSpan();
            while (TryNextToken(ref span, out var token))
            {
                if (!target.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        private static bool TryNextToken(ref ReadOnlySpan<char> span, out ReadOnlySpan<char> token)
        {
            while (span.Length > 0 && (span[0] == ' ' || span[0] == '\u3000'))
                span = span[1..];

            if (span.Length == 0)
            {
                token = default;
                return false;
            }

            int end = 0;
            while (end < span.Length && span[end] != ' ' && span[end] != '\u3000')
                end++;

            token = span[..end];
            span = span[end..];
            return true;
        }

        /// <summary>検索キャッシュ構築とフォールバック判定で共通使用する検索対象テキスト生成（定型文誤爆を防ぐため Detail は除外）。</summary>
        public static void AppendSearchableText(StringBuilder sb, MeasureResult r)
        {
            sb.Append(r.Node).Append(' ')
              .Append(r.Status).Append(' ')
              .Append(r.RegionCode).Append(' ')
              .Append(r.Ipv4).Append(' ')
              .Append(r.Ipv6).Append(' ');
            if (r.AvgSpeed.HasValue) sb.Append($"{r.AvgSpeed.Value:F2}").Append(' ');
            if (r.PeakSpeed.HasValue) sb.Append($"{r.PeakSpeed.Value:F2}").Append(' ');
            if (r.TotalMb.HasValue) sb.Append($"{r.TotalMb.Value:F1}").Append(' ');
            if (r.Ipv4LatencyMs.HasValue) sb.Append($"{r.Ipv4LatencyMs.Value:F0}").Append(' ');
            if (r.Ipv6LatencyMs.HasValue) sb.Append($"{r.Ipv6LatencyMs.Value:F0}").Append(' ');
        }

        public static bool MatchesResultGroup(IList<MeasureResult> allResults, int index, string? includeQuery, string? excludeQuery)
        {
            var sb = new StringBuilder(160);
            for (int i = 0; i < allResults.Count; i++)
            {
                if (allResults[i].Index == index)
                    AppendSearchableText(sb, allResults[i]);
            }
            string combined = sb.ToString();
            if (!string.IsNullOrWhiteSpace(excludeQuery) && MatchesAny(combined, excludeQuery)) return false;
            return MatchesAll(combined, includeQuery);
        }
    }

    /// <summary>応答時間（ms）を警告・遅延閾値に応じて緑・黄・赤のブラシへ変換する。</summary>
    public sealed class LatencyBrushConverter : IValueConverter
    {
        private static readonly Brush DefaultBrush = WindowCenteredDialog.CreateFrozenBrush(0xE6, 0xE6, 0xE6);
        private static readonly Brush GreenBrush = WindowCenteredDialog.CreateFrozenBrush(0x4E, 0xC9, 0xB0);
        private static readonly Brush YellowBrush = WindowCenteredDialog.CreateFrozenBrush(0xFF, 0xD5, 0x4F);
        private static readonly Brush RedBrush = WindowCenteredDialog.CreateFrozenBrush(0xF4, 0x47, 0x47);

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is not double ms || double.IsNaN(ms) || ms < 0)
                return DefaultBrush;

            int yellow = SettingsService.YellowThresholdMs;
            int red = Math.Max(yellow, SettingsService.RedThresholdMs);

            if (ms < yellow) return GreenBrush;
            if (ms < red) return YellowBrush;
            return RedBrush;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>ノード名からの地域・倍率・IPv6判定および情報ノード除外用コンパイル済み正規表現。</summary>
    public static partial class RegionMatcher
    {
        [GeneratedRegex(@"剩余流量|距离下次|套餐到期|二倍计费|正常计费区|不显示节点|官网|重置|到期|余额|公告|通知|网址|群组|👇|👆|👉|👈|✈️|✈|📢|⚠|🔥|💡|❗|❓|📌|-{5,}|bgp\.bet")]
        private static partial Regex ExcludeInfoRegex();

        [GeneratedRegex(@"香港|HK|Hong\s*Kong|🇭🇰", RegexOptions.IgnoreCase)]
        private static partial Regex HkRegex();

        [GeneratedRegex(@"日本|JP|Japan|东京|東京|大阪|Tokyo|Osaka|🇯🇵", RegexOptions.IgnoreCase)]
        private static partial Regex JpRegex();

        [GeneratedRegex(@"台湾|台灣|TW|Taiwan|台北|臺北|🇹🇼", RegexOptions.IgnoreCase)]
        private static partial Regex TwRegex();

        [GeneratedRegex(@"新加坡|狮城|獅城|SG|Singapore|🇸🇬", RegexOptions.IgnoreCase)]
        private static partial Regex SgRegex();

        [GeneratedRegex(@"韩国|韓國|KR|Korea|首尔|首爾|Seoul|🇰🇷", RegexOptions.IgnoreCase)]
        private static partial Regex KrRegex();

        [GeneratedRegex(@"美国|美國|US|USA|United\s*States|洛杉矶|圣何塞|西雅图|纽约|硅谷|芝加哥|达拉斯|🇺🇸", RegexOptions.IgnoreCase)]
        private static partial Regex UsRegex();

        [GeneratedRegex(@"马来西亚|馬來西亞|马来|MY|Malaysia|泰国|泰國|TH|Thailand|越南|VN|Vietnam|菲律宾|菲律賓|PH|Philippines|印尼|印度尼西亚|ID|Indonesia|柬埔寨|KH|老挝|缅甸|文莱|🇲🇾|🇹🇭|🇻🇳|🇵🇭|🇮🇩", RegexOptions.IgnoreCase)]
        private static partial Regex SeaRegex();

        [GeneratedRegex(@"(?:[×xX✕✖＊*]\s*[2２](?:\.0)?|[2２](?:\.0)?\s*[×xX✕✖＊*]|[2２]倍|二倍)(?![0-9０-９])")]
        private static partial Regex X2Regex();

        [GeneratedRegex(@"(?:ipv6|(?<![a-zA-Z0-9])v6(?![0-9]))", RegexOptions.IgnoreCase)]
        private static partial Regex Ipv6Regex();

        public static bool IsExcludedInfoNode(string nodeName) => ExcludeInfoRegex().IsMatch(nodeName);

        public static bool IsMatch(string nodeName, string regionKey) => regionKey switch
        {
            "HK" => HkRegex().IsMatch(nodeName),
            "JP" => JpRegex().IsMatch(nodeName),
            "TW" => TwRegex().IsMatch(nodeName),
            "SG" => SgRegex().IsMatch(nodeName),
            "KR" => KrRegex().IsMatch(nodeName),
            "US" => UsRegex().IsMatch(nodeName),
            "SEA" => SeaRegex().IsMatch(nodeName),
            "X2" => X2Regex().IsMatch(nodeName),
            "IPV6" => Ipv6Regex().IsMatch(nodeName),
            "OTHER" => !HkRegex().IsMatch(nodeName)
                    && !JpRegex().IsMatch(nodeName)
                    && !TwRegex().IsMatch(nodeName)
                    && !SgRegex().IsMatch(nodeName)
                    && !KrRegex().IsMatch(nodeName)
                    && !UsRegex().IsMatch(nodeName)
                    && !SeaRegex().IsMatch(nodeName),
            _ => false
        };
    }

    /// <summary>DataGrid 用の高速グループ単位ソート比較器（O(1) 事前集計キャッシュ付き）。</summary>
    public sealed partial class ResultComparer : IComparer
    {
        private readonly string _propertyName;
        private readonly ListSortDirection _direction;
        private readonly IList<MeasureResult> _allResults;
        private readonly Dictionary<int, GroupAggregate> _groupCache = [];

        [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
        private static partial int StrCmpLogicalW(string psz1, string psz2);

        private sealed record GroupAggregate(MeasureResult Parent, double? NumericMetric, string BestStatus);

        public ResultComparer(string propertyName, ListSortDirection direction, IList<MeasureResult> allResults)
        {
            _propertyName = propertyName;
            _direction = direction;
            _allResults = allResults;
            RebuildCache();
        }

        public void RebuildCache()
        {
            _groupCache.Clear();
            bool isNumeric = _propertyName is nameof(MeasureResult.AvgSpeed)
                or nameof(MeasureResult.PeakSpeed)
                or nameof(MeasureResult.TotalMb)
                or nameof(MeasureResult.Ipv4LatencyMs)
                or nameof(MeasureResult.Ipv6LatencyMs);

            var grouped = new Dictionary<int, List<MeasureResult>>();
            for (int i = 0; i < _allResults.Count; i++)
            {
                var r = _allResults[i];
                if (!grouped.TryGetValue(r.Index, out var list))
                {
                    list = new List<MeasureResult>(3);
                    grouped[r.Index] = list;
                }
                list.Add(r);
            }

            foreach (var (idx, group) in grouped)
            {
                MeasureResult parent = group[0];
                double? bestNum = null;
                int bestStatusRank = 99;
                string bestStatus = parent.Status;

                for (int i = 0; i < group.Count; i++)
                {
                    var item = group[i];
                    if (item.SubOrder == 0) parent = item;

                    if (isNumeric)
                    {
                        double? val = _propertyName switch
                        {
                            nameof(MeasureResult.AvgSpeed) => item.AvgSpeed,
                            nameof(MeasureResult.PeakSpeed) => item.PeakSpeed,
                            nameof(MeasureResult.TotalMb) => item.TotalMb,
                            nameof(MeasureResult.Ipv4LatencyMs) => item.Ipv4LatencyMs,
                            nameof(MeasureResult.Ipv6LatencyMs) => item.Ipv6LatencyMs,
                            _ => null
                        };
                        if (val.HasValue)
                        {
                            if (!bestNum.HasValue) bestNum = val.Value;
                            else if (_direction == ListSortDirection.Descending && val.Value > bestNum.Value) bestNum = val.Value;
                            else if (_direction == ListSortDirection.Ascending && val.Value < bestNum.Value) bestNum = val.Value;
                        }
                    }

                    int rank = item.Status switch { "OK" => 1, "CN" => 2, "NG" => 3, _ => 4 };
                    if (rank < bestStatusRank)
                    {
                        bestStatusRank = rank;
                        bestStatus = item.Status;
                    }
                }

                _groupCache[idx] = new GroupAggregate(parent, bestNum, bestStatus);
            }
        }

        public int Compare(object? x, object? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is not MeasureResult resX) return 1;
            if (y is not MeasureResult resY) return -1;

            if (resX.Index == resY.Index)
                return resX.SubOrder.CompareTo(resY.SubOrder);

            if (!_groupCache.TryGetValue(resX.Index, out var aggX) || !_groupCache.TryGetValue(resY.Index, out var aggY))
                return resX.Index.CompareTo(resY.Index);

            if (_propertyName is nameof(MeasureResult.AvgSpeed)
                or nameof(MeasureResult.PeakSpeed)
                or nameof(MeasureResult.TotalMb)
                or nameof(MeasureResult.Ipv4LatencyMs)
                or nameof(MeasureResult.Ipv6LatencyMs))
            {
                if (!aggX.NumericMetric.HasValue && !aggY.NumericMetric.HasValue) return resX.Index.CompareTo(resY.Index);
                if (!aggX.NumericMetric.HasValue) return 1;
                if (!aggY.NumericMetric.HasValue) return -1;

                int numCmp = aggX.NumericMetric.Value.CompareTo(aggY.NumericMetric.Value);
                if (numCmp == 0) return resX.Index.CompareTo(resY.Index);
                return _direction == ListSortDirection.Ascending ? numCmp : -numCmp;
            }

            if (_propertyName == nameof(MeasureResult.Node))
            {
                int nameCmp = StrCmpLogicalW(aggX.Parent.Node ?? "", aggY.Parent.Node ?? "");
                if (nameCmp == 0) return resX.Index.CompareTo(resY.Index);
                return _direction == ListSortDirection.Ascending ? nameCmp : -nameCmp;
            }

            if (_propertyName == nameof(MeasureResult.Status))
            {
                int stCmp = string.Compare(aggX.BestStatus, aggY.BestStatus, StringComparison.OrdinalIgnoreCase);
                if (stCmp == 0) return resX.Index.CompareTo(resY.Index);
                return _direction == ListSortDirection.Ascending ? stCmp : -stCmp;
            }

            if (_propertyName == nameof(MeasureResult.IndexText))
            {
                int idxCmp = resX.Index.CompareTo(resY.Index);
                return _direction == ListSortDirection.Ascending ? idxCmp : -idxCmp;
            }

            string strX = GetParentStringField(aggX.Parent, _propertyName);
            string strY = GetParentStringField(aggY.Parent, _propertyName);
            bool emptyX = strX.Length == 0 || strX == "-";
            bool emptyY = strY.Length == 0 || strY == "-";

            if (emptyX && emptyY) return resX.Index.CompareTo(resY.Index);
            if (emptyX) return 1;
            if (emptyY) return -1;

            int cmp = string.Compare(strX, strY, StringComparison.OrdinalIgnoreCase);
            if (cmp == 0) return resX.Index.CompareTo(resY.Index);
            return _direction == ListSortDirection.Ascending ? cmp : -cmp;
        }

        private static string GetParentStringField(MeasureResult parent, string propName) => propName switch
        {
            nameof(MeasureResult.RegionCode) => parent.RegionCode,
            nameof(MeasureResult.Ipv4) => parent.Ipv4,
            nameof(MeasureResult.Ipv6) => parent.Ipv6,
            nameof(MeasureResult.Detail) => parent.Detail,
            _ => ""
        };
    }

    /// <summary>オーナーウィンドウ中心表示のカスタムダイアログおよびファイルダイアログ（全 LibraryImport 化）。</summary>
    public static partial class WindowCenteredDialog
    {
        public static readonly SolidColorBrush BgBrush = CreateFrozenBrush(30, 30, 30);
        public static readonly SolidColorBrush PanelBrush = CreateFrozenBrush(37, 37, 38);
        public static readonly SolidColorBrush InputBgBrush = CreateFrozenBrush(45, 45, 48);
        public static readonly SolidColorBrush BorderBrushDark = CreateFrozenBrush(75, 75, 82);
        private static readonly SolidColorBrush AccentBrush = CreateFrozenBrush(14, 99, 156);
        private static readonly SolidColorBrush BtnBrush = CreateFrozenBrush(58, 58, 64);

        public static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var bsh = new SolidColorBrush(Color.FromRgb(r, g, b));
            bsh.Freeze();
            return bsh;
        }

        public static void ApplyDarkTitleBar(Window window)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
            {
                int dark = 1;
                _ = DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            }
        }

        public static MessageBoxResult Show(
            Window? owner,
            string message,
            string title = "Info",
            MessageBoxButton buttons = MessageBoxButton.OK,
            MessageBoxImage icon = MessageBoxImage.None)
        {
            owner ??= Application.Current?.MainWindow;

            var win = new Window
            {
                Title = title,
                Icon = owner?.Icon ?? System.Windows.Media.Imaging.BitmapFrame.Create(
                    new Uri("pack://application:,,,/MC2CheckerGui.ico", UriKind.Absolute)),
                SizeToContent = SizeToContent.WidthAndHeight,
                MinWidth = 340,
                MaxWidth = 540,
                MinHeight = 140,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Background = BgBrush,
                Foreground = Brushes.White
            };

            if (owner is { IsLoaded: true })
            {
                win.Owner = owner;
                win.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                win.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            win.SourceInitialized += (_, _) => ApplyDarkTitleBar(win);

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var bodyPanel = new Grid { Margin = new Thickness(20, 18, 22, 16) };
            bodyPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bodyPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var badge = CreateIconBadge(icon);
            if (badge != null)
            {
                badge.Margin = new Thickness(0, 0, 14, 0);
                badge.VerticalAlignment = VerticalAlignment.Top;
                Grid.SetColumn(badge, 0);
                bodyPanel.Children.Add(badge);
            }

            var msgText = new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.White,
                FontSize = 13,
                LineHeight = 19,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(msgText, 1);
            bodyPanel.Children.Add(msgText);
            Grid.SetRow(bodyPanel, 0);
            root.Children.Add(bodyPanel);

            var footer = new Border
            {
                Background = PanelBrush,
                BorderBrush = BorderBrushDark,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(16, 10, 16, 10)
            };

            var btnStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };

            var result = buttons switch
            {
                MessageBoxButton.OKCancel or MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
                MessageBoxButton.YesNo => MessageBoxResult.No,
                _ => MessageBoxResult.OK
            };

            void AddBtn(string label, MessageBoxResult res, bool isPrimary, bool isCancel)
            {
                var btn = new Button
                {
                    Content = label,
                    MinWidth = 84,
                    Height = 28,
                    Padding = new Thickness(14, 2, 14, 2),
                    Margin = new Thickness(8, 0, 0, 0),
                    Background = isPrimary ? AccentBrush : BtnBrush,
                    Foreground = Brushes.White,
                    BorderBrush = BorderBrushDark,
                    IsDefault = isPrimary,
                    IsCancel = isCancel
                };
                btn.Click += (_, _) =>
                {
                    result = res;
                    win.Close();
                };
                btnStack.Children.Add(btn);
            }

            var (yesLabel, noLabel, cancelLabel) = LocalizationService.GetDialogButtons();
            switch (buttons)
            {
                case MessageBoxButton.OK:
                    AddBtn("OK", MessageBoxResult.OK, true, true);
                    break;
                case MessageBoxButton.OKCancel:
                    AddBtn("OK", MessageBoxResult.OK, true, false);
                    AddBtn(cancelLabel, MessageBoxResult.Cancel, false, true);
                    break;
                case MessageBoxButton.YesNo:
                    AddBtn(yesLabel, MessageBoxResult.Yes, true, false);
                    AddBtn(noLabel, MessageBoxResult.No, false, true);
                    break;
                case MessageBoxButton.YesNoCancel:
                    AddBtn(yesLabel, MessageBoxResult.Yes, true, false);
                    AddBtn(noLabel, MessageBoxResult.No, false, false);
                    AddBtn(cancelLabel, MessageBoxResult.Cancel, false, true);
                    break;
            }

            win.PreviewKeyDown += (_, e) =>
            {
                Key key = e.Key == Key.System ? e.SystemKey : e.Key;
                if (key == Key.Y && buttons is MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel)
                {
                    result = MessageBoxResult.Yes;
                    e.Handled = true;
                    win.Close();
                }
                else if (key == Key.N && buttons is MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel)
                {
                    result = MessageBoxResult.No;
                    e.Handled = true;
                    win.Close();
                }
                else if (key == Key.C && buttons is MessageBoxButton.OKCancel or MessageBoxButton.YesNoCancel)
                {
                    result = MessageBoxResult.Cancel;
                    e.Handled = true;
                    win.Close();
                }
            };

            footer.Child = btnStack;
            Grid.SetRow(footer, 1);
            root.Children.Add(footer);

            win.Content = root;
            win.ShowDialog();
            return result;
        }

        public static bool? ShowCommonDialogCentered(CommonDialog dialog, Window? owner)
        {
            owner ??= Application.Current?.MainWindow;
            if (owner is not { IsLoaded: true })
                return dialog.ShowDialog();

            var ownerHwnd = new WindowInteropHelper(owner).Handle;
            if (ownerHwnd == IntPtr.Zero)
                return dialog.ShowDialog(owner);

            IntPtr hook = IntPtr.Zero;
            HookProc callback = (code, wParam, lParam) =>
            {
                if (code == HCBT_ACTIVATE && wParam != IntPtr.Zero && wParam != ownerHwnd)
                {
                    if (GetWindowRect(ownerHwnd, out var ownerRect) && GetWindowRect(wParam, out var dlgRect))
                    {
                        int dlgW = dlgRect.Right - dlgRect.Left;
                        int dlgH = dlgRect.Bottom - dlgRect.Top;
                        int x = ownerRect.Left + ((ownerRect.Right - ownerRect.Left) - dlgW) / 2;
                        int y = ownerRect.Top + ((ownerRect.Bottom - ownerRect.Top) - dlgH) / 2;
                        _ = SetWindowPos(wParam, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                    }
                    if (hook != IntPtr.Zero)
                    {
                        _ = UnhookWindowsHookEx(hook);
                        hook = IntPtr.Zero;
                    }
                }
                return CallNextHookEx(hook, code, wParam, lParam);
            };

            hook = SetWindowsHookExW(WH_CBT, callback, IntPtr.Zero, GetCurrentThreadId());
            try
            {
                return dialog.ShowDialog(owner);
            }
            finally
            {
                if (hook != IntPtr.Zero)
                    _ = UnhookWindowsHookEx(hook);
                GC.KeepAlive(callback);
            }
        }

        private static Border? CreateIconBadge(MessageBoxImage icon)
        {
            (string symbol, Color color) = icon switch
            {
                MessageBoxImage.Error => ("✕", Color.FromRgb(220, 68, 68)),
                MessageBoxImage.Warning => ("!", Color.FromRgb(230, 175, 46)),
                MessageBoxImage.Question => ("?", Color.FromRgb(55, 148, 255)),
                MessageBoxImage.Information => ("i", Color.FromRgb(55, 148, 255)),
                _ => ("", Colors.Transparent)
            };
            if (string.IsNullOrEmpty(symbol)) return null;

            return new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(15),
                Background = CreateFrozenBrush(color.R, color.G, color.B),
                Child = new TextBlock
                {
                    Text = symbol,
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.Bold,
                    FontSize = 16,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }

        private const int WH_CBT = 5;
        private const int HCBT_ACTIVATE = 5;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;

        private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [LibraryImport("dwmapi.dll")]
        private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [LibraryImport("user32.dll")]
        private static partial IntPtr SetWindowsHookExW(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool UnhookWindowsHookEx(IntPtr hhk);

        [LibraryImport("user32.dll")]
        private static partial IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [LibraryImport("kernel32.dll")]
        private static partial uint GetCurrentThreadId();
    }
}