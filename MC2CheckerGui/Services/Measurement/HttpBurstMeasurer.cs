using System;
using System.Buffers;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace MC2CheckerGui.Services.Measurement;

/// <summary>Range 上限指定と ArrayPool を組み合わせた省データ・高精度並列 HTTP バースト計測エンジン。</summary>
public static class HttpBurstMeasurer
{
    public static async Task<(bool Ok, double FirstTtfbMs, double AvgMbs, double PeakMbs, double TotalMb, double DlSec, int LastHttpError, string IpVersion, string IpAddress, string Host)>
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
            long? perStreamRangeBytes = null,
            Action<string, string, string, double>? onEndpointDetected = null)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(hardTimeoutSec));
        var token = linkedCts.Token;

        string fallbackHost = urls.Length > 0 && Uri.TryCreate(urls[0], UriKind.Absolute, out var u0) ? u0.Host : "-";

        long totalBytes = 0;
        long warmupBytes = 0;
        double firstTtfbMs = 0;
        int lastHttpError = 0;
        long totalStartTs = Stopwatch.GetTimestamp();
        long dlStartTs = 0;
        int completedFlag = 0;
        var lockObj = new Lock();
        Task<(string IpVersion, string IpAddress, string Host)>? ipTask = null;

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

                bool isFirstStream = false;
                double capturedTtfbMs = 0;
                Task<(string IpVersion, string IpAddress, string Host)>? localIpTask = null;

                lock (lockObj)
                {
                    if (dlStartTs == 0)
                    {
                        isFirstStream = true;
                        capturedTtfbMs = Math.Round(Stopwatch.GetElapsedTime(totalStartTs).TotalMilliseconds, 0);
                        firstTtfbMs = capturedTtfbMs;
                        dlStartTs = Stopwatch.GetTimestamp();
                        localIpTask = NetworkProbeService.DetectTestedIpInfoAsync(
                            apiClient, localApiPort, nodeName ?? "", ct, proxyClient: client, expectedHost: fallbackHost);
                        ipTask = localIpTask;
                    }
                }

                if (isFirstStream && onEndpointDetected != null)
                {
                    string initVer = SettingsService.MeasureIpMode == "IPV6" ? "IPv6" : "IPv4";
                    onEndpointDetected(initVer, "-", fallbackHost, capturedTtfbMs);

                    if (localIpTask != null)
                    {
                        _ = localIpTask.ContinueWith(t =>
                        {
                            if (Volatile.Read(ref completedFlag) == 0 && t.IsCompletedSuccessfully)
                            {
                                var (v, ip, h) = t.Result;
                                string cleanH = !string.IsNullOrWhiteSpace(h) && h != "-" ? h : fallbackHost;
                                string ver = v is "IPv4" or "IPv6" ? v : initVer;
                                onEndpointDetected(ver, ip, cleanH, capturedTtfbMs);
                            }
                        }, TaskScheduler.Default);
                    }
                }

                await using var stream = await res.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                rented = ArrayPool<byte>.Shared.Rent(MeasurementPatterns.BufferSize);
                var mem = rented.AsMemory(0, MeasurementPatterns.BufferSize);

                while (!token.IsCancellationRequested)
                {
                    double elapsed = Stopwatch.GetElapsedTime(Volatile.Read(ref dlStartTs)).TotalSeconds;
                    if (elapsed >= maxSampleSec)
                    {
                        CancelQuietly(linkedCts);
                        break;
                    }

                    int read = await stream.ReadAsync(mem, token).ConfigureAwait(false);
                    if (read <= 0) break;

                    long cur = Interlocked.Add(ref totalBytes, read);
                    if (elapsed <= warmupSec) Interlocked.Add(ref warmupBytes, read);

                    if (cur >= targetMaxBytes)
                    {
                        CancelQuietly(linkedCts);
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

                if (onProgress != null && Volatile.Read(ref completedFlag) == 0 && curBytes > 0 && curSec > 0.05)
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
        finally
        {
            Volatile.Write(ref completedFlag, 1);
        }

        long finalBytes = Interlocked.Read(ref totalBytes);
        long finalStart = Volatile.Read(ref dlStartTs);
        if (finalBytes > minValidBytes && finalStart != 0)
        {
            var (ipVer, ipAddr, host) = ipTask != null ? await ipTask.ConfigureAwait(false) : ("-", "-", "");
            string cleanHost = !string.IsNullOrWhiteSpace(host) ? host : (!string.IsNullOrWhiteSpace(fallbackHost) ? fallbackHost : "-");
            double dlSec = Math.Max(Stopwatch.GetElapsedTime(finalStart).TotalSeconds, 0.05);
            double totalMb = Math.Round(finalBytes / 1048576.0, 2);
            long finalWarmup = Interlocked.Read(ref warmupBytes);
            double avgMbs = (dlSec > warmupSec + 0.12 && finalBytes > finalWarmup)
                ? Math.Round(((finalBytes - finalWarmup) / 1048576.0) / (dlSec - warmupSec), 2)
                : Math.Round((finalBytes / 1048576.0) / dlSec, 2);
            double peakOut = Math.Round(Math.Max(peakMbs, avgMbs), 2);

            return (true, firstTtfbMs, avgMbs, peakOut, totalMb, dlSec, 0, ipVer, ipAddr, cleanHost);
        }

        return (false, 0, 0, 0, 0, 0, lastHttpError, "-", "-", "-");
    }

    private static void CancelQuietly(CancellationTokenSource cts)
    {
        try { cts.Cancel(); } catch { }
    }
}

