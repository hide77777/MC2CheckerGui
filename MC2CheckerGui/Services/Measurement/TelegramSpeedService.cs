using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TL;
using WTelegram;

namespace MC2CheckerGui.Services.Measurement;

/// <summary>
/// 純粋な C# 実装の MTProto ライブラリ（WTelegramClient）による Telegram メディアダウンロード速度計測。
/// 外部ネイティブ DLL 不要で、ローカル SOCKS5 / HTTP CONNECT プロキシ経由の通信に対応する。
/// </summary>
public static class TelegramSpeedService
{
    private const long TargetMaxBytes = 10L * 1024 * 1024; // 目標受信量: 10 MB
    private const double MaxDownloadSeconds = 12.0;        // 最大計測時間: 12 秒
    private const double PeakWindowSeconds = 1.0;          // 1 秒移動窓
    private const int ChunkSizeBytes = 512 * 1024;         // 512 KB チャンク
    private const int ParallelChunkWorkers = 4;            // 並列チャンク要求数

    public sealed record TelegramThreadSpeed(int ThreadNo, double SpeedMbs, double DownloadedMb);

    public sealed record TelegramMeasureResult(
        bool Ok,
        double AvgMbs,
        double PeakMbs,
        double TotalMb,
        double LatencySec,
        int DcId,
        string MeasuredIpVersion,
        int ActiveStreams,
        string DestIpv4,
        string DestIpv4Host,
        string DestIpv6,
        string DestIpv6Host,
        string ErrorDetail);

    private sealed class BurstCompletedException : Exception;

    /// <summary>1 秒移動窓での瞬間・ピーク・平均速度と目標サイズ／時間カットオフを管理するスレッドセーフ計測器。</summary>
    private sealed class BurstSpeedTracker(SpeedProgressCallback? onProgress)
    {
        private readonly Lock _lock = new();
        private readonly Queue<(double Sec, long Bytes)> _window = new();
        private long _startTs;
        private long _totalBytes;
        private double _peakMbs;
        private long _lastUiReportTs;
        private int _completed;

        public long TotalBytes => Volatile.Read(ref _totalBytes);
        public bool IsCompleted => Volatile.Read(ref _completed) == 1;
        public long StartTimestamp => Volatile.Read(ref _startTs);

        public void MarkCompleted() => Volatile.Write(ref _completed, 1);

        public bool RecordBytes(int count)
        {
            if (count <= 0) return IsCompleted;

            SpeedProgressCallback? cb = null;
            double cbAvg = 0, cbPeak = 0, cbMb = 0;
            bool reachedLimit;

            lock (_lock)
            {
                long nowTs = Stopwatch.GetTimestamp();
                if (_startTs == 0)
                    Volatile.Write(ref _startTs, nowTs);

                long newTotal = _totalBytes + count;
                Volatile.Write(ref _totalBytes, newTotal);

                double elapsed = Stopwatch.GetElapsedTime(_startTs, nowTs).TotalSeconds;
                _window.Enqueue((elapsed, newTotal));
                while (_window.Count > 2 && elapsed - _window.Peek().Sec > PeakWindowSeconds)
                    _window.Dequeue();

                var oldest = _window.Peek();
                double dt = elapsed - oldest.Sec;
                if (dt >= 0.35)
                {
                    double windowMbs = ((newTotal - oldest.Bytes) / 1048576.0) / dt;
                    if (windowMbs > _peakMbs) _peakMbs = windowMbs;
                }

                if (onProgress != null &&
                    Stopwatch.GetElapsedTime(_lastUiReportTs, nowTs).TotalMilliseconds >= SettingsService.UiUpdateIntervalMs)
                {
                    _lastUiReportTs = nowTs;
                    cb = onProgress;
                    cbMb = Math.Round(newTotal / 1048576.0, 2);
                    cbAvg = elapsed > 0.1 ? Math.Round((newTotal / 1048576.0) / elapsed, 2) : 0;
                    cbPeak = Math.Round(Math.Max(_peakMbs, cbAvg), 2);
                }

                reachedLimit = newTotal >= TargetMaxBytes || elapsed >= MaxDownloadSeconds;
                if (reachedLimit)
                    Volatile.Write(ref _completed, 1);
            }

            cb?.Invoke(cbAvg, cbPeak, cbMb);
            return reachedLimit;
        }

        public (long TotalBytes, double PeakMbs, double ElapsedSec) GetSnapshot()
        {
            lock (_lock)
            {
                double elapsed = _startTs == 0 ? 0 : Stopwatch.GetElapsedTime(_startTs).TotalSeconds;
                return (_totalBytes, _peakMbs, elapsed);
            }
        }
    }

    /// <summary>ディスク I/O なしで受信量と速度だけを計測する WTelegramClient 用ダミーストリーム。</summary>
    private sealed class BurstMeasureStream(BurstSpeedTracker tracker, CancellationToken ct) : Stream
    {
        private long _position;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _position;
        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) { }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ct.ThrowIfCancellationRequested();
            _position += count;
            if (tracker.RecordBytes(count))
                throw new BurstCompletedException();
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ct.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            _position += buffer.Length;
            if (tracker.RecordBytes(buffer.Length))
                throw new BurstCompletedException();
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <summary>測定ループ開始前に WTelegramClient の認証状態を確認し、未認証なら初回ログイン（コード／2FA 入力）を完了させる。</summary>
    public static async Task<(bool Ok, string ErrorDetail)> EnsureAuthorizedAsync(
        string apiId,
        string apiHash,
        string phone,
        string toolsDir,
        int localProxyPort,
        Func<string, string, bool, string?> promptCallback,
        CancellationToken ct,
        Action<string>? onStatus = null)
    {
        if (!int.TryParse(apiId?.Trim(), out int parsedApiId) || parsedApiId <= 0)
            return (false, "Invalid Telegram API ID");

        Directory.CreateDirectory(toolsDir);
        string sessionPath = Path.Combine(toolsDir, "tg_session.dat");

        string currentStep = "Init";
        try
        {
            // UI スレッドから呼ばれた場合でも同期ダイアログのデッドロックを防ぐためスレッドプール上で実行
            return await Task.Run(async () =>
            {
                using var client = CreateClient(parsedApiId, apiHash, sessionPath, localProxyPort, onStatus, onEndpointConnected: null, ct);
                currentStep = "Login";
                onStatus?.Invoke(LocalizationService.Get("Status_TgCheckingLogin"));

                int connectTimeoutMs = Math.Max(30_000, SettingsService.MeasureTimeoutMs);
                await LoginInteractiveAsync(client, phone, promptCallback, onStatus, connectTimeoutMs, ct).ConfigureAwait(false);
                return (true, "");
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return (false, $"{LocalizationService.Get("Detail_TgConnTimeout")} (Step: {currentStep})");
        }
        catch (Exception ex)
        {
            return (false, $"{LocalizationService.Format("Detail_TgMtprotoErrFmt", ex.Message)} (Step: {currentStep})");
        }
    }

    public static async Task<TelegramMeasureResult> MeasureMediaAsync(
        string apiId,
        string apiHash,
        string phone,
        string messageUrl,
        string toolsDir,
        int localProxyPort,
        Func<string, string, bool, string?> promptCallback,
        CancellationToken ct,
        Action<string>? onStatus = null,
        HttpClient? apiClient = null,
        int localApiPort = 0,
        string? nodeName = null,
        SpeedProgressCallback? onProgress = null,
        Action<IReadOnlyList<TelegramThreadSpeed>, double, double>? onThreadsProgress = null,
        Action<string, string, string, string>? onDestIpDetected = null,
        Action<double>? onLatencyDetected = null)
    {
        if (!int.TryParse(apiId?.Trim(), out int parsedApiId) || parsedApiId <= 0)
            return Failed("Invalid Telegram API ID");

        string trimmedUrl = messageUrl?.Trim() ?? "";
        var linkMatch = MeasurementPatterns.TgLinkRegex().Match(trimmedUrl);
        if (!linkMatch.Success || !int.TryParse(linkMatch.Groups[2].ValueSpan, out int messageId))
            return Failed(LocalizationService.Get("Detail_TgUrlInvalid"));

        Directory.CreateDirectory(toolsDir);
        string sessionPath = Path.Combine(toolsDir, "tg_session.dat");

        string? directV4 = null;
        string? directV6 = null;
        int directDc = 0;

        void OnEndpointConnected(string host)
        {
            if (string.IsNullOrWhiteSpace(host) || !IPAddress.TryParse(host, out _)) return;
            bool isV6 = host.Contains(':');
            if (isV6) Volatile.Write(ref directV6, host);
            else Volatile.Write(ref directV4, host);

            int dc = InferTelegramDcFromIp(host);
            if (dc > 0) Volatile.Write(ref directDc, dc);

            string curV4 = Volatile.Read(ref directV4) ?? "-";
            string curV6 = Volatile.Read(ref directV6) ?? "-";
            onDestIpDetected?.Invoke(curV4, FormatTgDc(curV4), curV6, FormatTgDc(curV6));
        }

        return await Task.Run(async () =>
        {
            long connectStartTs = Stopwatch.GetTimestamp();
            using var client = CreateClient(parsedApiId, apiHash, sessionPath, localProxyPort, onStatus, OnEndpointConnected, ct);

            try
            {
                onStatus?.Invoke(LocalizationService.Get("Status_TgCheckingLogin"));
                int connectTimeoutMs = Math.Max(5000, SettingsService.MeasureTimeoutMs);
                await LoginInteractiveAsync(client, phone, promptCallback, onStatus: null, connectTimeoutMs, ct).ConfigureAwait(false);

                double latencySec = Math.Round(Stopwatch.GetElapsedTime(connectStartTs).TotalSeconds, 2);
                onLatencyDetected?.Invoke(Math.Round(latencySec * 1000.0, 0));

                string channelUsername = linkMatch.Groups[1].Value;
                onStatus?.Invoke(LocalizationService.Format("Status_TgFetchingMsgFmt", channelUsername, messageId));

                using var apiCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                apiCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(5000, SettingsService.MeasureTimeoutMs)));

                var resolved = await client.Contacts_ResolveUsername(channelUsername).WaitAsync(apiCts.Token).ConfigureAwait(false);
                if (resolved.Chat is not Channel channel)
                    return Failed(LocalizationService.Get("Detail_TgNoMedia"), latencySec);

                var msgs = await client.Channels_GetMessages(channel, messageId).WaitAsync(apiCts.Token).ConfigureAwait(false);
                var message = msgs.Messages.OfType<Message>().FirstOrDefault(m => m.id == messageId)
                              ?? msgs.Messages.OfType<Message>().FirstOrDefault();

                var (doc, photo) = ExtractDownloadableMedia(message?.media);
                if (doc == null && photo == null)
                    return Failed(LocalizationService.Get("Detail_TgNoMedia"), latencySec);

                int mediaDcId = doc?.dc_id ?? photo?.dc_id ?? Volatile.Read(ref directDc);
                var tracker = new BurstSpeedTracker(onProgress);
                int activeWorkers = 1;
                bool tryParallel = doc != null && doc.size >= ChunkSizeBytes * 2L;

                onStatus?.Invoke(mediaDcId > 0 ? $"DC{mediaDcId} ダウンロード計測中..." : "Telegram ダウンロード計測中...");

                using var samplerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var connStatsTask = SampleMihomoTelegramConnectionsAsync(
                    apiClient, localApiPort, nodeName, samplerCts.Token,
                    () => tracker.TotalBytes,
                    tryParallel ? null : onThreadsProgress,
                    onDestIpDetected);

                double firstByteTimeoutSec = Math.Max(5.0, SettingsService.MeasureTimeoutMs / 1000.0);
                using var dlCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                dlCts.CancelAfter(TimeSpan.FromSeconds(firstByteTimeoutSec + MaxDownloadSeconds + 2.0));

                using var firstByteWatchdogCts = CancellationTokenSource.CreateLinkedTokenSource(dlCts.Token);
                var watchdogTask = Task.Run(async () =>
                {
                    try
                    {
                        long waitStart = Stopwatch.GetTimestamp();
                        while (!firstByteWatchdogCts.IsCancellationRequested && !tracker.IsCompleted)
                        {
                            await Task.Delay(150, firstByteWatchdogCts.Token).ConfigureAwait(false);
                            long dlStart = tracker.StartTimestamp;
                            if (dlStart == 0)
                            {
                                if (Stopwatch.GetElapsedTime(waitStart).TotalSeconds >= firstByteTimeoutSec)
                                {
                                    dlCts.Cancel();
                                    break;
                                }
                            }
                            else if (Stopwatch.GetElapsedTime(dlStart).TotalSeconds >= MaxDownloadSeconds)
                            {
                                tracker.MarkCompleted();
                                dlCts.Cancel();
                                break;
                            }
                        }
                    }
                    catch { }
                }, CancellationToken.None);

                try
                {
                    if (doc != null && doc.size >= ChunkSizeBytes * 2L)
                    {
                        bool usedParallel = await TryDownloadDocumentParallelAsync(
                            client, doc, tracker, onThreadsProgress, dlCts.Token).ConfigureAwait(false);
                        if (usedParallel)
                        {
                            activeWorkers = ParallelChunkWorkers;
                        }
                        else if (!tracker.IsCompleted && !dlCts.IsCancellationRequested)
                        {
                            await DownloadViaBuiltInAsync(client, doc, photo, tracker, dlCts.Token).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        await DownloadViaBuiltInAsync(client, doc, photo, tracker, dlCts.Token).ConfigureAwait(false);
                    }
                }
                catch (BurstCompletedException) { }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                finally
                {
                    firstByteWatchdogCts.Cancel();
                    try { await watchdogTask.ConfigureAwait(false); } catch { }
                    samplerCts.Cancel();
                }

                var connStats = await connStatsTask.ConfigureAwait(false);

                string destV4 = connStats.DestIpv4 != "-" ? connStats.DestIpv4 : (Volatile.Read(ref directV4) ?? "-");
                string destV6 = connStats.DestIpv6 != "-" ? connStats.DestIpv6 : (Volatile.Read(ref directV6) ?? "-");
                string destV4Host = destV4 != "-" ? FormatTgDc(destV4) : "-";
                string destV6Host = destV6 != "-" ? FormatTgDc(destV6) : "-";
                int finalDc = connStats.DcId > 0 ? connStats.DcId : (mediaDcId > 0 ? mediaDcId : Volatile.Read(ref directDc));
                string ipVer = connStats.IpVersion != "-"
                    ? connStats.IpVersion
                    : (destV4 != "-", destV6 != "-") switch
                    {
                        (true, true) => "IPv4+IPv6",
                        (true, false) => "IPv4",
                        (false, true) => "IPv6",
                        _ => "-"
                    };
                int streams = Math.Max(connStats.MaxStreams, activeWorkers);

                var (finalBytes, finalPeak, finalElapsed) = tracker.GetSnapshot();
                if (finalBytes > 102400 && finalElapsed > 0.05)
                {
                    double elapsed = Math.Max(finalElapsed, 0.2);
                    double avgMbs = Math.Round((finalBytes / elapsed) / 1048576.0, 2);
                    double peakOut = Math.Round(Math.Max(finalPeak, avgMbs), 2);
                    double totalMb = Math.Round(finalBytes / 1048576.0, 1);
                    return new(true, avgMbs, peakOut, totalMb, latencySec, finalDc, ipVer, streams,
                        destV4, destV4Host, destV6, destV6Host, "");
                }

                return new(false, 0, 0, 0, latencySec, finalDc, ipVer, streams,
                    destV4, destV4Host, destV6, destV6Host,
                    LocalizationService.Get("Detail_TgRecvTimeout"));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException)
            {
                return Failed(LocalizationService.Get("Detail_TgConnTimeout"));
            }
            catch (Exception ex)
            {
                return Failed(LocalizationService.Format("Detail_TgMtprotoErrFmt", ex.Message));
            }
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 同一メディア DC セッション上で複数チャンク（512 KB × 4 並列）をパイプライン取得して実回線帯域を計測する。
    /// CDN リダイレクトや DC 移行例外など非対応ケースでは false を返し標準 DownloadFileAsync へフォールバックする。
    /// </summary>
    private static async Task<bool> TryDownloadDocumentParallelAsync(
        Client mainClient,
        Document doc,
        BurstSpeedTracker tracker,
        Action<IReadOnlyList<TelegramThreadSpeed>, double, double>? onThreadsProgress,
        CancellationToken ct)
    {
        Client dcClient = mainClient;
        if (doc.dc_id > 0)
        {
            try
            {
                dcClient = await mainClient.GetClientForDC(-doc.dc_id, connect: true).WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return false;
            }
        }

        var location = doc.ToFileLocation();
        long maxOffset = Math.Min(doc.size, TargetMaxBytes + ChunkSizeBytes * (long)ParallelChunkWorkers);
        long nextOffset = 0;
        int eofOrAbort = 0;
        int fallbackRequired = 0;

        var threadTotals = new long[ParallelChunkWorkers];
        var threadSpeeds = new double[ParallelChunkWorkers];
        long lastThreadReportTs = 0;
        var reportLock = new Lock();

        void MaybeReportThreads(int workerIdx, int chunkBytes, double chunkSec)
        {
            if (onThreadsProgress == null) return;
            long total = Interlocked.Add(ref threadTotals[workerIdx], chunkBytes);
            double instSpeed = chunkSec > 0.01 ? (chunkBytes / 1048576.0) / chunkSec : 0;
            Volatile.Write(ref threadSpeeds[workerIdx], instSpeed);

            long nowTs = Stopwatch.GetTimestamp();
            lock (reportLock)
            {
                if (Stopwatch.GetElapsedTime(lastThreadReportTs, nowTs).TotalMilliseconds < Math.Max(250, SettingsService.UiUpdateIntervalMs))
                    return;
                lastThreadReportTs = nowTs;
            }

            var list = new List<TelegramThreadSpeed>(ParallelChunkWorkers);
            double sumMbs = 0;
            for (int i = 0; i < ParallelChunkWorkers; i++)
            {
                double sp = Math.Round(Volatile.Read(ref threadSpeeds[i]), 2);
                double mb = Math.Round(Interlocked.Read(ref threadTotals[i]) / 1048576.0, 2);
                sumMbs += sp;
                list.Add(new TelegramThreadSpeed(i + 1, sp, mb));
            }
            onThreadsProgress(list, Math.Round(sumMbs, 2), Math.Round(tracker.TotalBytes / 1048576.0, 1));
        }

        var workers = new Task[ParallelChunkWorkers];
        for (int w = 0; w < ParallelChunkWorkers; w++)
        {
            int workerIdx = w;
            workers[w] = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && !tracker.IsCompleted && Volatile.Read(ref eofOrAbort) == 0)
                {
                    long offset = Interlocked.Add(ref nextOffset, ChunkSizeBytes) - ChunkSizeBytes;
                    if (offset >= maxOffset) break;

                    long chunkStart = Stopwatch.GetTimestamp();
                    try
                    {
                        var res = await dcClient.Upload_GetFile(location, offset, ChunkSizeBytes, precise: true, cdn_supported: false)
                            .WaitAsync(ct).ConfigureAwait(false);

                        if (res is Upload_File file)
                        {
                            int len = file.bytes?.Length ?? 0;
                            if (len <= 0)
                            {
                                Volatile.Write(ref eofOrAbort, 1);
                                break;
                            }

                            double chunkSec = Stopwatch.GetElapsedTime(chunkStart).TotalSeconds;
                            bool reached = tracker.RecordBytes(len);
                            MaybeReportThreads(workerIdx, len, chunkSec);
                            if (reached || len < ChunkSizeBytes)
                            {
                                Volatile.Write(ref eofOrAbort, 1);
                                break;
                            }
                        }
                        else
                        {
                            // Upload_FileCdnRedirect 等は標準ダウンローダへフォールバック
                            Volatile.Write(ref fallbackRequired, 1);
                            Volatile.Write(ref eofOrAbort, 1);
                            break;
                        }
                    }
                    catch (RpcException) when (tracker.TotalBytes == 0)
                    {
                        // FILE_MIGRATE_X 等は標準 DownloadFileAsync に委譲
                        Volatile.Write(ref fallbackRequired, 1);
                        Volatile.Write(ref eofOrAbort, 1);
                        break;
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        if (tracker.TotalBytes == 0)
                            Volatile.Write(ref fallbackRequired, 1);
                        Volatile.Write(ref eofOrAbort, 1);
                        break;
                    }
                }
            }, CancellationToken.None);
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        return Volatile.Read(ref fallbackRequired) == 0;
    }

    private static async Task DownloadViaBuiltInAsync(
        Client client,
        Document? doc,
        Photo? photo,
        BurstSpeedTracker tracker,
        CancellationToken ct)
    {
        using var burstStream = new BurstMeasureStream(tracker, ct);
        if (doc != null)
            await client.DownloadFileAsync(doc, burstStream).WaitAsync(ct).ConfigureAwait(false);
        else if (photo != null)
            await client.DownloadFileAsync(photo, burstStream).WaitAsync(ct).ConfigureAwait(false);
    }

    private static Client CreateClient(
        int parsedApiId,
        string apiHash,
        string sessionPath,
        int localProxyPort,
        Action<string>? onStatus,
        Action<string>? onEndpointConnected,
        CancellationToken ct)
    {
        WTelegram.Helpers.Log = (_, _) => { };

        string? ConfigProvider(string what) => what switch
        {
            "api_id" => parsedApiId.ToString(),
            "api_hash" => apiHash.Trim(),
            "session_pathname" => sessionPath,
            "device_model" => "Desktop",
            "application_version" => "1.0",
            "system_lang_code" => "en",
            "lang_code" => "en",
            _ => null
        };

        var client = new Client(ConfigProvider)
        {
            MaxAutoReconnects = 2,
            FilePartSize = ChunkSizeBytes
        };

        client.TcpHandler = async (host, port) =>
        {
            string targetHost = ResolvePreferredIpHost(host);
            onStatus?.Invoke(LocalizationService.Format("Status_TgSocksConnectingFmt", targetHost, port));

            try
            {
                var tcp = await ConnectViaProxyAsync("127.0.0.1", localProxyPort, targetHost, port, ct).ConfigureAwait(false);
                onEndpointConnected?.Invoke(targetHost);
                onStatus?.Invoke(LocalizationService.Format("Status_TgHandshakeFmt", targetHost));
                return tcp;
            }
            catch (Exception) when (!ct.IsCancellationRequested && !string.Equals(targetHost, host, StringComparison.Ordinal))
            {
                // IPv6 変換接続に失敗した場合は元の宛先ホストで再試行
                onStatus?.Invoke(LocalizationService.Format("Status_TgSocksConnectingFmt", host, port));
                var tcp = await ConnectViaProxyAsync("127.0.0.1", localProxyPort, host, port, ct).ConfigureAwait(false);
                onEndpointConnected?.Invoke(host);
                onStatus?.Invoke(LocalizationService.Format("Status_TgHandshakeFmt", host));
                return tcp;
            }
        };

        return client;
    }

    private static async Task LoginInteractiveAsync(
        Client client,
        string phone,
        Func<string, string, bool, string?> promptCallback,
        Action<string>? onStatus,
        int stepTimeoutMs,
        CancellationToken ct)
    {
        string? loginInfo = phone.Trim();
        while (loginInfo != null)
        {
            ct.ThrowIfCancellationRequested();

            string? needed;
            using (var stepCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                stepCts.CancelAfter(TimeSpan.FromMilliseconds(stepTimeoutMs));
                needed = await client.Login(loginInfo).WaitAsync(stepCts.Token).ConfigureAwait(false);
            }

            if (needed == null)
                return;

            loginInfo = needed switch
            {
                "verification_code" => PromptAndReport(
                    onStatus, "認証コード入力待ち...",
                    promptCallback, LocalizationService.Get("Tg_CodeTitle"), LocalizationService.Get("Tg_CodePrompt"), isPassword: false),
                "password" => PromptAndReport(
                    onStatus, "2段階認証パスワード入力待ち...",
                    promptCallback, LocalizationService.Get("Tg_2faTitle"), LocalizationService.Get("Tg_2faPrompt"), isPassword: true),
                "name" => PromptAndReport(
                    onStatus, "氏名入力待ち...",
                    promptCallback, "Telegram", "First and last name (space separated):", isPassword: false),
                "email" => PromptAndReport(
                    onStatus, "メールアドレス入力待ち...",
                    promptCallback, "Telegram", "Email address:", isPassword: false),
                "email_verification_code" => PromptAndReport(
                    onStatus, "メール認証コード入力待ち...",
                    promptCallback, "Telegram", "Email verification code:", isPassword: false),
                _ => throw new InvalidOperationException($"未対応の Telegram 認証ステップ: {needed}")
            };

            if (string.IsNullOrWhiteSpace(loginInfo))
                throw new OperationCanceledException("Telegram 認証がキャンセルされました", ct);
        }
    }

    private static string? PromptAndReport(
        Action<string>? onStatus,
        string statusMessage,
        Func<string, string, bool, string?> promptCallback,
        string title,
        string prompt,
        bool isPassword)
    {
        onStatus?.Invoke(statusMessage);
        return promptCallback(title, prompt, isPassword);
    }

    /// <summary>SOCKS5 でプロキシ接続を試行し、プロトコル非対応等の場合は HTTP CONNECT へ自動フォールバックする。</summary>
    private static async Task<TcpClient> ConnectViaProxyAsync(
        string proxyHost,
        int proxyPort,
        string targetHost,
        int targetPort,
        CancellationToken ct)
    {
        try
        {
            return await ConnectSocks5Async(proxyHost, proxyPort, targetHost, targetPort, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return await ConnectHttpTunnelAsync(proxyHost, proxyPort, targetHost, targetPort, ct).ConfigureAwait(false);
        }
    }

    private static async Task<TcpClient> ConnectSocks5Async(
        string proxyHost,
        int proxyPort,
        string targetHost,
        int targetPort,
        CancellationToken ct)
    {
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(3000, SettingsService.MeasureTimeoutMs)));
        var token = connectCts.Token;

        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(proxyHost, proxyPort, token).ConfigureAwait(false);
            var stream = tcp.GetStream();

            // 1. SOCKS5 認証方式ネゴシエーション（認証なし: 0x00）
            await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, token).ConfigureAwait(false);
            var greet = new byte[2];
            await stream.ReadExactlyAsync(greet, token).ConfigureAwait(false);
            if (greet[0] != 0x05 || greet[1] != 0x00)
                throw new IOException($"SOCKS5 auth failed (0x{greet[0]:X2}, 0x{greet[1]:X2})");

            // 2. SOCKS5 CONNECT リクエスト（IPv4 / IPv6 / ドメイン名を RFC 1928 準拠で構築）
            byte[] req;
            if (IPAddress.TryParse(targetHost, out var ipAddr))
            {
                byte[] addrBytes = ipAddr.GetAddressBytes();
                byte atyp = ipAddr.AddressFamily == AddressFamily.InterNetworkV6 ? (byte)0x04 : (byte)0x01;
                req = new byte[4 + addrBytes.Length + 2];
                req[0] = 0x05;
                req[1] = 0x01;
                req[2] = 0x00;
                req[3] = atyp;
                Buffer.BlockCopy(addrBytes, 0, req, 4, addrBytes.Length);
                req[^2] = (byte)(targetPort >> 8);
                req[^1] = (byte)(targetPort & 0xFF);
            }
            else
            {
                byte[] hostBytes = Encoding.UTF8.GetBytes(targetHost);
                req = new byte[4 + 1 + hostBytes.Length + 2];
                req[0] = 0x05;
                req[1] = 0x01;
                req[2] = 0x00;
                req[3] = 0x03;
                req[4] = (byte)hostBytes.Length;
                Buffer.BlockCopy(hostBytes, 0, req, 5, hostBytes.Length);
                req[^2] = (byte)(targetPort >> 8);
                req[^1] = (byte)(targetPort & 0xFF);
            }

            await stream.WriteAsync(req, token).ConfigureAwait(false);

            var header = new byte[4];
            await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
            if (header[0] != 0x05 || header[1] != 0x00)
                throw new IOException($"SOCKS5 connect rejected (0x{header[1]:X2})");

            int addrLen = header[3] switch
            {
                0x01 => 4,
                0x04 => 16,
                0x03 => await ReadByteAsync(stream, token).ConfigureAwait(false),
                _ => throw new IOException($"Unsupported SOCKS5 address type (0x{header[3]:X2})")
            };

            var discard = new byte[addrLen + 2];
            await stream.ReadExactlyAsync(discard, token).ConfigureAwait(false);
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private static async Task<TcpClient> ConnectHttpTunnelAsync(
        string proxyHost,
        int proxyPort,
        string targetHost,
        int targetPort,
        CancellationToken ct)
    {
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(3000, SettingsService.MeasureTimeoutMs)));
        var token = connectCts.Token;

        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(proxyHost, proxyPort, token).ConfigureAwait(false);
            var stream = tcp.GetStream();

            string authority = targetHost.Contains(':') ? $"[{targetHost}]:{targetPort}" : $"{targetHost}:{targetPort}";
            byte[] reqBytes = Encoding.ASCII.GetBytes($"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\nProxy-Connection: Keep-Alive\r\n\r\n");
            await stream.WriteAsync(reqBytes, token).ConfigureAwait(false);

            var respBuf = new byte[4096];
            int totalRead = 0;
            while (totalRead < respBuf.Length)
            {
                int n = await stream.ReadAsync(respBuf.AsMemory(totalRead, 1), token).ConfigureAwait(false);
                if (n <= 0)
                    throw new IOException("HTTP CONNECT proxy closed connection unexpectedly");
                totalRead += n;

                if (totalRead >= 4 &&
                    respBuf[totalRead - 4] == '\r' &&
                    respBuf[totalRead - 3] == '\n' &&
                    respBuf[totalRead - 2] == '\r' &&
                    respBuf[totalRead - 1] == '\n')
                {
                    break;
                }
            }

            string headerText = Encoding.ASCII.GetString(respBuf, 0, totalRead);
            int lineEnd = headerText.IndexOf("\r\n", StringComparison.Ordinal);
            string statusLine = lineEnd >= 0 ? headerText[..lineEnd] : headerText;
            if (!statusLine.Contains(" 200", StringComparison.Ordinal))
                throw new IOException($"HTTP CONNECT rejected: {statusLine}");

            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private static async Task<int> ReadByteAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[1];
        await stream.ReadExactlyAsync(buf, ct).ConfigureAwait(false);
        return buf[0];
    }

    private static string ResolvePreferredIpHost(string host)
    {
        bool preferIpv6 = string.Equals(SettingsService.MeasureIpMode, "IPV6", StringComparison.OrdinalIgnoreCase);
        if (!preferIpv6 || host.Contains(':'))
            return host;

        int dc = InferTelegramDcFromIp(host);
        return dc switch
        {
            1 => "2001:b28:f23d:f001::a",
            2 => "2001:67c:4e8:f002::a",
            3 => "2001:b28:f23d:f003::a",
            4 => "2001:67c:4e8:f004::a",
            5 => "2001:b28:f23f:f005::a",
            _ => host
        };
    }

    private static (Document? Doc, Photo? Photo) ExtractDownloadableMedia(MessageMedia? media) => media switch
    {
        MessageMediaDocument { document: Document doc } => (doc, null),
        MessageMediaPhoto { photo: Photo photo } => (null, photo),
        _ => (null, null)
    };

    private static TelegramMeasureResult Failed(string errorDetail, double latencySec = 0)
        => new(false, 0, 0, 0, latencySec, 0, "-", 0, "-", "-", "-", "-", errorDetail);

    private static string FormatTgDc(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip) || ip == "-") return "-";
        int dc = InferTelegramDcFromIp(ip);
        return dc > 0 ? $"Telegram DC{dc}" : "Telegram";
    }

    private static async Task<(string IpVersion, int MaxStreams, int DcId, string DestIpv4, string DestIpv4Host, string DestIpv6, string DestIpv6Host)> SampleMihomoTelegramConnectionsAsync(
        HttpClient? apiClient,
        int localApiPort,
        string? nodeName,
        CancellationToken ct,
        Func<long>? getDownloadedBytes = null,
        Action<IReadOnlyList<TelegramThreadSpeed>, double, double>? onThreadsProgress = null,
        Action<string, string, string, string>? onDestIpDetected = null)
    {
        if (apiClient == null || localApiPort <= 0 || string.IsNullOrEmpty(nodeName))
            return ("-", 0, 0, "-", "-", "-", "-");

        bool activeV4 = false, activeV6 = false;
        bool anyV4 = false, anyV6 = false;
        string? activeV4Ip = null, activeV6Ip = null;
        string? anyV4Ip = null, anyV6Ip = null;
        string lastReportedV4 = "-", lastReportedV6 = "-";
        int maxActiveStreams = 0;
        int detectedDc = 0;

        var prevSamples = new Dictionary<string, (long Bytes, long Ts)>(StringComparer.Ordinal);
        var threadNoMap = new Dictionary<string, int>(StringComparer.Ordinal);
        var latestThreads = new Dictionary<int, TelegramThreadSpeed>();
        int nextThreadNo = 1;
        long prevPollTs = Stopwatch.GetTimestamp();
        long lastReportTs = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var resp = await apiClient.GetAsync($"http://127.0.0.1:{localApiPort}/connections", ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

                    if (doc.RootElement.TryGetProperty("connections", out var conns) && conns.ValueKind == JsonValueKind.Array)
                    {
                        long nowTs = Stopwatch.GetTimestamp();
                        int curActive = 0;
                        var seenThreadNos = new HashSet<int>();

                        foreach (var conn in conns.EnumerateArray())
                        {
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
                            if (string.IsNullOrEmpty(destIp) || !IPAddress.TryParse(destIp, out _)) continue;

                            string? connId = conn.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                            bool isV6 = destIp.Contains(':');
                            long dlBytes = conn.TryGetProperty("download", out var dlProp) && dlProp.TryGetInt64(out long v) ? v : 0;

                            double speedMbs = 0;
                            if (!string.IsNullOrEmpty(connId))
                            {
                                if (prevSamples.TryGetValue(connId, out var prev))
                                {
                                    double dt = Stopwatch.GetElapsedTime(prev.Ts, nowTs).TotalSeconds;
                                    long delta = Math.Max(0, dlBytes - prev.Bytes);
                                    if (dt >= 0.05) speedMbs = (delta / 1048576.0) / dt;
                                }
                                else if (dlBytes >= 32768)
                                {
                                    double initDt = Math.Max(0.25, Stopwatch.GetElapsedTime(prevPollTs, nowTs).TotalSeconds);
                                    speedMbs = (dlBytes / 1048576.0) / initDt;
                                }
                                prevSamples[connId] = (dlBytes, nowTs);
                            }

                            if (isV6) { anyV6 = true; anyV6Ip ??= destIp; }
                            else { anyV4 = true; anyV4Ip ??= destIp; }

                            int dc = InferTelegramDcFromIp(destIp);
                            if (dlBytes >= 32768)
                            {
                                curActive++;
                                if (isV6) { activeV6 = true; activeV6Ip = destIp; }
                                else { activeV4 = true; activeV4Ip = destIp; }
                                if (dc > 0) detectedDc = dc;

                                if (!string.IsNullOrEmpty(connId))
                                {
                                    if (!threadNoMap.TryGetValue(connId, out int tNo))
                                    {
                                        tNo = nextThreadNo++;
                                        threadNoMap[connId] = tNo;
                                    }
                                    seenThreadNos.Add(tNo);
                                    latestThreads[tNo] = new TelegramThreadSpeed(
                                        tNo,
                                        Math.Round(speedMbs, 2),
                                        Math.Round(dlBytes / 1048576.0, 2));
                                }
                            }
                            else if (detectedDc == 0 && dc > 0)
                            {
                                detectedDc = dc;
                            }
                        }

                        if (curActive > maxActiveStreams)
                            maxActiveStreams = curActive;

                        foreach (int tNo in latestThreads.Keys.ToList())
                        {
                            if (!seenThreadNos.Contains(tNo))
                                latestThreads[tNo] = latestThreads[tNo] with { SpeedMbs = 0 };
                        }

                        if (onDestIpDetected != null)
                        {
                            string curV4 = activeV4Ip ?? anyV4Ip ?? "-";
                            string curV6 = activeV6Ip ?? anyV6Ip ?? "-";
                            if (curV4 != lastReportedV4 || curV6 != lastReportedV6)
                            {
                                lastReportedV4 = curV4;
                                lastReportedV6 = curV6;
                                onDestIpDetected(curV4, FormatTgDc(curV4), curV6, FormatTgDc(curV6));
                            }
                        }

                        if (onThreadsProgress != null && latestThreads.Count > 0 &&
                            Stopwatch.GetElapsedTime(lastReportTs, nowTs).TotalMilliseconds >= Math.Max(250, SettingsService.UiUpdateIntervalMs))
                        {
                            lastReportTs = nowTs;
                            var ordered = latestThreads.Values.OrderBy(t => t.ThreadNo).ToList();
                            double sumSpeedMbs = Math.Round(ordered.Sum(t => t.SpeedMbs), 2);
                            long curBytes = getDownloadedBytes?.Invoke() ?? 0;
                            double totalMb = curBytes > 0
                                ? Math.Round(curBytes / 1048576.0, 1)
                                : Math.Round(ordered.Sum(t => t.DownloadedMb), 1);
                            onThreadsProgress(ordered, sumSpeedMbs, totalMb);
                        }

                        prevPollTs = nowTs;
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch { }

            try { await Task.Delay(300, ct).ConfigureAwait(false); }
            catch { break; }
        }

        string ipVer = (activeV4, activeV6) switch
        {
            (true, true) => "IPv4+IPv6",
            (true, false) => "IPv4",
            (false, true) => "IPv6",
            _ => (anyV4, anyV6) switch
            {
                (true, true) => "IPv4+IPv6",
                (true, false) => "IPv4",
                (false, true) => "IPv6",
                _ => "-"
            }
        };

        string destV4 = activeV4Ip ?? anyV4Ip ?? "-";
        string destV6 = activeV6Ip ?? anyV6Ip ?? "-";
        return (ipVer, maxActiveStreams, detectedDc, destV4, FormatTgDc(destV4), destV6, FormatTgDc(destV6));
    }

    private static int InferTelegramDcFromIp(string ip)
    {
        if (ip.StartsWith("91.108.56.", StringComparison.Ordinal) ||
            ip.StartsWith("91.108.57.", StringComparison.Ordinal) ||
            ip.StartsWith("91.108.58.", StringComparison.Ordinal) ||
            ip.StartsWith("91.108.59.", StringComparison.Ordinal) ||
            ip.StartsWith("2001:b28:f23f:f005:", StringComparison.OrdinalIgnoreCase))
            return 5;

        if (ip.StartsWith("149.154.175.5", StringComparison.Ordinal) ||
            ip.StartsWith("2001:b28:f23d:f001:", StringComparison.OrdinalIgnoreCase))
            return 1;

        if (ip.StartsWith("149.154.175.1", StringComparison.Ordinal) ||
            ip.StartsWith("2001:b28:f23d:f003:", StringComparison.OrdinalIgnoreCase))
            return 3;

        if (ip.StartsWith("149.154.167.9", StringComparison.Ordinal) ||
            ip.StartsWith("91.108.4.", StringComparison.Ordinal) ||
            ip.StartsWith("2001:67c:4e8:f004:", StringComparison.OrdinalIgnoreCase))
            return 4;

        if (ip.StartsWith("149.154.167.", StringComparison.Ordinal) ||
            ip.StartsWith("149.154.164.", StringComparison.Ordinal) ||
            ip.StartsWith("149.154.165.", StringComparison.Ordinal) ||
            ip.StartsWith("149.154.166.", StringComparison.Ordinal) ||
            ip.StartsWith("2001:67c:4e8:f002:", StringComparison.OrdinalIgnoreCase))
            return 2;

        return 0;
    }
}
