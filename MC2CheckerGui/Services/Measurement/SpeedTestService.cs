using System;
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MC2CheckerGui.Services.Measurement;

/// <summary>Google・Twitter・直接ダウンロード・YouTube(yt-dlp) の速度計測サービス。</summary>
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

    /// <summary>Google CDN への 3 並列省データ速度計測を行う。</summary>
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
            onProgress: onProgress).ConfigureAwait(false);

        if (!res.Ok)
            return (false, 0, 0, 0, 0, LocalizationService.Get("Detail_ConnTimeout"));

        string detail = LocalizationService.Format("Detail_GoogleSpeedFmt", res.FirstTtfbMs, res.DlSec, res.TotalMb);
        return (true, res.FirstTtfbMs, res.AvgMbs, res.PeakMbs, res.TotalMb, detail);
    }

    /// <summary>Twitter(X) のサイト・画像 CDN・動画 CDN の 3 層を順次計測する。</summary>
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
            ct, apiClient, localApiPort, nodeName, onImgProgress).ConfigureAwait(false);
        var img = ToTwitterMetric(imgBurst, "Detail_TwImgOkFmt");

        var vidBurst = await MeasurementPatterns.MeasureHttpBurstAsync(
            speedClient, vidUrls, 6L * 1024 * 1024, 1.5, 0.30, 3.5, 1024, SettingsService.UiUpdateIntervalMs,
            ct, apiClient, localApiPort, nodeName, onVidProgress).ConfigureAwait(false);
        var vid = ToTwitterMetric(vidBurst, "Detail_TwVidOkFmt");

        return (site, img, vid);
    }

    /// <summary>単一ストリーム直接ダウンロードの速度を計測する（GitHub / Cloudflare / カスタムURL）。</summary>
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

            // 第1段階（TTFB）突破後に第2段階（ダウンロード計測）の制限時間を開始
            dlCts.CancelAfter(TimeSpan.FromSeconds(MeasurementPatterns.DirectMaxTimeSeconds));

            ipTask = NetworkProbeService.DetectTestedIpInfoAsync(apiClient, localApiPort, nodeName, dlToken);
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

    /// <summary>yt-dlp 経由の YouTube 5 秒間バースト速度計測と内部ステージ進捗通知を行う。</summary>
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
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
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
            string detail = LocalizationService.Format("Detail_TwSiteOkFmt", code, ttfbMs);
            return new TwitterTierMetric(true, avgMbs, avgMbs, totalMb, ttfbMs, "-", "-", detail);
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