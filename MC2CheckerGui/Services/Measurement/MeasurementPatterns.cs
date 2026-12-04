using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MC2CheckerGui.Services.Measurement;

/// <summary>リアルタイム速度進捗通知デリゲート。</summary>
public delegate void SpeedProgressCallback(double avgMbs, double peakMbs, double totalMb);

/// <summary>Twitter 3層テストの各層測定結果。</summary>
public sealed record TwitterTierMetric(
    bool Ok,
    double AvgMbs,
    double PeakMbs,
    double TotalMb,
    double? TtfbMs,
    string IpVersion,
    string IpAddress,
    string Detail);

/// <summary>測定処理で共通利用するコンパイル時生成 Regex・定数・高速 HTTP バースト基盤。</summary>
public static partial class MeasurementPatterns
{
    public const double BurstDurationSeconds = 5.0;
    public const double DirectMaxTimeSeconds = 12.0;
    public const double YtMaxDurationSeconds = 5.0;
    public const long YtTargetMaxBytes = 55L * 1024 * 1024;
    public const int BufferSize = 65536;

    public static readonly FrozenSet<string> GeminiBlockedCountries = new[]
    {
        "CHN", "CN", "HKG", "HK", "MAC", "MO",
        "RUS", "RU", "BLR", "BY", "PRK", "KP",
        "IRN", "IR", "SYR", "SY", "CUB", "CU"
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

    /// <summary>ArrayPool を用いたゼロアロケーション並列 HTTP バースト速度計測の共通エンジン。</summary>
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
            SpeedProgressCallback? onProgress = null)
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
        var lockObj = new object();
        Task<(string IpVersion, string IpAddress)>? ipTask = null;

        var tasks = urls.Select(async targetUrl =>
        {
            byte[]? rented = null;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, targetUrl);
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
                            ipTask = NetworkProbeService.DetectTestedIpInfoAsync(apiClient, localApiPort, nodeName, token);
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

        double peakMbs = 0;
        var monitorTask = Task.Run(async () =>
        {
            long prevBytes = 0;
            double prevSec = 0;
            while (!tasks.All(t => t.IsCompleted) && !token.IsCancellationRequested)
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
        });

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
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