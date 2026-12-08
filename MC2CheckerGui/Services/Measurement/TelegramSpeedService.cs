using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TdLib;
using TdLib.Bindings;

namespace MC2CheckerGui.Services.Measurement;

/// <summary>
/// Telegram 公式ライブラリ（TDLib）による実アプリ準拠のメディアダウンロード速度計測。
/// 本クラスを独立ファイルへ分離することで、Telegram 測定実行まで TDLib 関連アセンブリのロードを遅延する。
/// </summary>
public static class TelegramSpeedService
{
    private const long TargetMaxBytes = 10L * 1024 * 1024; // 目標受信量: 10 MB
    private const double MaxDownloadSeconds = 12.0;        // 最大計測時間: 12 秒
    private const double PeakWindowSeconds = 1.0;          // 1 秒移動窓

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

    /// <summary>認証フローとライフサイクルを共通管理する内部セッション。</summary>
    private sealed class TdAuthCoordinator(
        TdClient client,
        string phone,
        Func<string, string, string?> promptCallback,
        Action<string>? onStatus,
        CancellationToken ct)
    {
        private int _phoneSent;
        private int _codePrompting;
        private int _passPrompting;
        private int _interactiveAuthActive;

        public TaskCompletionSource<bool> AuthReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ProxyReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string LastAuthStateName { get; private set; } = "Init";
        public bool IsInteractiveAuthActive => Volatile.Read(ref _interactiveAuthActive) == 1;

        public void HandleAuthState(TdApi.AuthorizationState? state)
        {
            if (state == null) return;
            LastAuthStateName = state.GetType().Name;

            switch (state)
            {
                case TdApi.AuthorizationState.AuthorizationStateWaitPhoneNumber:
                    if (Interlocked.Exchange(ref _phoneSent, 1) == 0)
                    {
                        Volatile.Write(ref _interactiveAuthActive, 1);
                        onStatus?.Invoke("Telegram 認証コードを要求中...");
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await ProxyReady.Task.WaitAsync(ct).ConfigureAwait(false);
                                await client.ExecuteAsync(new TdApi.SetAuthenticationPhoneNumber
                                {
                                    PhoneNumber = phone.Trim()
                                }).ConfigureAwait(false);
                            }
                            catch (Exception ex) { AuthReady.TrySetException(ex); }
                        }, CancellationToken.None);
                    }
                    break;

                case TdApi.AuthorizationState.AuthorizationStateWaitCode:
                    if (Interlocked.Exchange(ref _codePrompting, 1) == 0)
                    {
                        Volatile.Write(ref _interactiveAuthActive, 1);
                        onStatus?.Invoke("認証コード入力待ち...");
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                string? code = promptCallback(
                                    LocalizationService.Get("Tg_CodeTitle"),
                                    LocalizationService.Get("Tg_CodePrompt"));
                                if (string.IsNullOrWhiteSpace(code))
                                {
                                    AuthReady.TrySetCanceled();
                                    return;
                                }
                                await client.ExecuteAsync(new TdApi.CheckAuthenticationCode
                                {
                                    Code = code.Trim()
                                }).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                Interlocked.Exchange(ref _codePrompting, 0);
                                AuthReady.TrySetException(ex);
                            }
                        }, CancellationToken.None);
                    }
                    break;

                case TdApi.AuthorizationState.AuthorizationStateWaitPassword:
                    if (Interlocked.Exchange(ref _passPrompting, 1) == 0)
                    {
                        Volatile.Write(ref _interactiveAuthActive, 1);
                        onStatus?.Invoke("2段階認証パスワード入力待ち...");
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                string? pass = promptCallback(
                                    LocalizationService.Get("Tg_2faTitle"),
                                    LocalizationService.Get("Tg_2faPrompt"));
                                if (string.IsNullOrWhiteSpace(pass))
                                {
                                    AuthReady.TrySetCanceled();
                                    return;
                                }
                                await client.ExecuteAsync(new TdApi.CheckAuthenticationPassword
                                {
                                    Password = pass
                                }).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                Interlocked.Exchange(ref _passPrompting, 0);
                                AuthReady.TrySetException(ex);
                            }
                        }, CancellationToken.None);
                    }
                    break;

                case TdApi.AuthorizationState.AuthorizationStateReady:
                    Volatile.Write(ref _interactiveAuthActive, 0);
                    AuthReady.TrySetResult(true);
                    break;

                case TdApi.AuthorizationState.AuthorizationStateClosed:
                    Closed.TrySetResult(true);
                    break;
            }
        }
    }

    /// <summary>測定ループ開始前に TDLib の認証状態を確認し、未認証なら初回ログイン（コード／2FA 入力）を完了させる。</summary>
    public static async Task<(bool Ok, string ErrorDetail)> EnsureAuthorizedAsync(
        string apiId,
        string apiHash,
        string phone,
        string toolsDir,
        int localProxyPort,
        Func<string, string, string?> promptCallback,
        CancellationToken ct,
        Action<string>? onStatus = null)
    {
        if (!int.TryParse(apiId?.Trim(), out int parsedApiId) || parsedApiId <= 0)
            return (false, "Invalid Telegram API ID");

        string dbDir = Path.Combine(toolsDir, "tdlib_db");
        string initFilesDir = Path.Combine(toolsDir, "tdlib_files", "_auth_init");
        Directory.CreateDirectory(dbDir);
        Directory.CreateDirectory(initFilesDir);

        using var client = new TdClient();
        client.Bindings.SetLogVerbosityLevel(TdLogLevel.Fatal);

        var auth = new TdAuthCoordinator(client, phone, promptCallback, onStatus, ct);
        string currentStep = "Init";

        client.UpdateReceived += (_, update) =>
        {
            if (update is TdApi.Update.UpdateAuthorizationState { AuthorizationState: var state })
                auth.HandleAuthState(state);
        };

        long startTs = Stopwatch.GetTimestamp();
        try
        {
            using var initCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            initCts.CancelAfter(TimeSpan.FromSeconds(15));
            var initToken = initCts.Token;

            currentStep = "InitializeClient";
            await InitializeTdClientAsync(client, parsedApiId, apiHash, dbDir, initFilesDir, localProxyPort, onStatus, initToken).ConfigureAwait(false);
            auth.ProxyReady.TrySetResult(true);

            currentStep = "GetAuthorizationState";
            onStatus?.Invoke("TDLib 認証状態確認中...");
            var curState = await client.ExecuteAsync(new TdApi.GetAuthorizationState()).WaitAsync(initToken).ConfigureAwait(false);
            auth.HandleAuthState(curState);

            currentStep = "WaitAuthReady";
            int baseTimeoutMs = Math.Max(45000, SettingsService.MeasureTimeoutMs);
            while (!auth.AuthReady.Task.IsCompleted)
            {
                ct.ThrowIfCancellationRequested();
                int limitMs = auth.IsInteractiveAuthActive ? 180_000 : baseTimeoutMs;
                if (Stopwatch.GetElapsedTime(startTs).TotalMilliseconds >= limitMs)
                    return (false, $"{LocalizationService.Get("Detail_TgConnTimeout")} (Step: {currentStep}, State: {auth.LastAuthStateName})");

                await Task.WhenAny(auth.AuthReady.Task, Task.Delay(150, ct)).ConfigureAwait(false);
            }

            await auth.AuthReady.Task.ConfigureAwait(false);
            return (true, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return (false, $"{LocalizationService.Get("Detail_TgConnTimeout")} (Step: {currentStep}, State: {auth.LastAuthStateName})");
        }
        catch (Exception ex)
        {
            return (false, $"{LocalizationService.Format("Detail_TgMtprotoErrFmt", ex.Message)} (Step: {currentStep}, State: {auth.LastAuthStateName})");
        }
        finally
        {
            await CloseClientQuietlyAsync(client, auth).ConfigureAwait(false);
        }
    }

    public static async Task<TelegramMeasureResult> MeasureMediaAsync(
        string apiId,
        string apiHash,
        string phone,
        string messageUrl,
        string toolsDir,
        int localProxyPort,
        Func<string, string, string?> promptCallback,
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
        if (!linkMatch.Success || !long.TryParse(linkMatch.Groups[2].ValueSpan, out long messageId))
            return Failed(LocalizationService.Get("Detail_TgUrlInvalid"));

        string dbDir = Path.Combine(toolsDir, "tdlib_db");
        string filesDir = Path.Combine(toolsDir, "tdlib_files", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dbDir);
        Directory.CreateDirectory(filesDir);

        var connReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dlDoneTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        int targetFileId = 0;
        long dlStartTs = 0;
        long lastDownloadedBytes = 0;
        double peakMbs = 0;
        long lastUiReportTs = 0;
        var speedWindow = new Queue<(double Sec, long Bytes)>();
        var progressLock = new Lock();

        using var client = new TdClient();
        client.Bindings.SetLogVerbosityLevel(TdLogLevel.Fatal);

        var auth = new TdAuthCoordinator(client, phone, promptCallback, onStatus: null, ct);

        client.UpdateReceived += (_, update) =>
        {
            switch (update)
            {
                case TdApi.Update.UpdateAuthorizationState { AuthorizationState: var state }:
                    auth.HandleAuthState(state);
                    break;

                case TdApi.Update.UpdateConnectionState { State: var connState }:
                    switch (connState)
                    {
                        case TdApi.ConnectionState.ConnectionStateConnectingToProxy:
                            onStatus?.Invoke(LocalizationService.Format("Status_TgSocksConnectingFmt", "127.0.0.1", localProxyPort));
                            break;
                        case TdApi.ConnectionState.ConnectionStateConnecting:
                            onStatus?.Invoke(LocalizationService.Format("Status_TgHandshakeFmt", "TDLib"));
                            break;
                        case TdApi.ConnectionState.ConnectionStateReady:
                            connReadyTcs.TrySetResult(true);
                            break;
                    }
                    break;

                case TdApi.Update.UpdateFile { File: { } file }:
                    int expectedId = Volatile.Read(ref targetFileId);
                    if (expectedId == 0 || file.Id != expectedId) break;

                    long downloaded = file.Local?.DownloadedSize ?? 0;
                    bool completed = file.Local?.IsDownloadingCompleted == true;

                    lock (progressLock)
                    {
                        if (downloaded > lastDownloadedBytes)
                        {
                            long nowTs = Stopwatch.GetTimestamp();
                            if (dlStartTs == 0) dlStartTs = nowTs;
                            Volatile.Write(ref lastDownloadedBytes, downloaded);

                            double elapsed = Stopwatch.GetElapsedTime(dlStartTs, nowTs).TotalSeconds;
                            speedWindow.Enqueue((elapsed, downloaded));
                            while (speedWindow.Count > 2 && elapsed - speedWindow.Peek().Sec > PeakWindowSeconds)
                                speedWindow.Dequeue();

                            var oldest = speedWindow.Peek();
                            double dt = elapsed - oldest.Sec;
                            if (dt >= 0.35)
                            {
                                double windowMbs = ((downloaded - oldest.Bytes) / 1048576.0) / dt;
                                if (windowMbs > peakMbs) peakMbs = windowMbs;
                            }

                            if (onProgress != null &&
                                Stopwatch.GetElapsedTime(lastUiReportTs, nowTs).TotalMilliseconds >= SettingsService.UiUpdateIntervalMs)
                            {
                                lastUiReportTs = nowTs;
                                double curMb = Math.Round(downloaded / 1048576.0, 2);
                                double curAvg = elapsed > 0.1 ? Math.Round((downloaded / 1048576.0) / elapsed, 2) : 0;
                                double curPeak = Math.Round(Math.Max(peakMbs, curAvg), 2);
                                onProgress(curAvg, curPeak, curMb);
                            }

                            if (downloaded >= TargetMaxBytes || elapsed >= MaxDownloadSeconds)
                                dlDoneTcs.TrySetResult(true);
                        }

                        if (completed)
                            dlDoneTcs.TrySetResult(true);
                    }
                    break;
            }
        };

        long connectStartTs = Stopwatch.GetTimestamp();
        int downloadedFileId = 0;

        try
        {
            onStatus?.Invoke(LocalizationService.Get("Status_TgCheckingLogin"));
            int connectTimeoutMs = Math.Max(5000, SettingsService.MeasureTimeoutMs);

            using var initCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            initCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(10000, connectTimeoutMs)));
            var initToken = initCts.Token;

            await InitializeTdClientAsync(client, parsedApiId, apiHash, dbDir, filesDir, localProxyPort, onStatus: null, initToken).ConfigureAwait(false);
            auth.ProxyReady.TrySetResult(true);

            var initialAuthState = await client.ExecuteAsync(new TdApi.GetAuthorizationState()).WaitAsync(initToken).ConfigureAwait(false);
            auth.HandleAuthState(initialAuthState);

            while (!auth.AuthReady.Task.IsCompleted)
            {
                ct.ThrowIfCancellationRequested();
                if (!auth.IsInteractiveAuthActive &&
                    Stopwatch.GetElapsedTime(connectStartTs).TotalMilliseconds >= connectTimeoutMs)
                {
                    return Failed(LocalizationService.Get("Detail_TgConnTimeout"));
                }
                await Task.WhenAny(auth.AuthReady.Task, Task.Delay(150, ct)).ConfigureAwait(false);
            }
            await auth.AuthReady.Task.ConfigureAwait(false);

            using (var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connCts.CancelAfter(TimeSpan.FromMilliseconds(connectTimeoutMs));
                try
                {
                    await connReadyTcs.Task.WaitAsync(connCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return Failed(LocalizationService.Get("Detail_TgConnTimeout"));
                }
            }

            double latencySec = Math.Round(Stopwatch.GetElapsedTime(connectStartTs).TotalSeconds, 2);
            onLatencyDetected?.Invoke(Math.Round(latencySec * 1000.0, 0));

            string channelUsername = linkMatch.Groups[1].Value;

            using var apiCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            apiCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(5000, SettingsService.MeasureTimeoutMs)));

            onStatus?.Invoke(LocalizationService.Format("Status_TgFetchingMsgFmt", channelUsername, messageId));
            var linkInfo = await client.ExecuteAsync(new TdApi.GetMessageLinkInfo { Url = trimmedUrl })
                .WaitAsync(apiCts.Token).ConfigureAwait(false);

            var file = ExtractDownloadableFile(linkInfo.Message?.Content);
            if (file == null)
                return Failed(LocalizationService.Get("Detail_TgNoMedia"), latencySec);

            downloadedFileId = file.Id;

            if ((file.Local?.DownloadedSize ?? 0) > 0 || file.Local?.IsDownloadingCompleted == true)
            {
                try { await client.ExecuteAsync(new TdApi.DeleteFile { FileId = downloadedFileId }).ConfigureAwait(false); }
                catch { }
            }

            Volatile.Write(ref targetFileId, downloadedFileId);
            onStatus?.Invoke("TDLib ダウンロード計測中...");

            using var samplerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var connStatsTask = SampleMihomoTelegramConnectionsAsync(
                apiClient, localApiPort, nodeName, samplerCts.Token,
                () => Volatile.Read(ref lastDownloadedBytes),
                onThreadsProgress,
                onDestIpDetected);

            await client.ExecuteAsync(new TdApi.DownloadFile
            {
                FileId = downloadedFileId,
                Priority = 32,
                Offset = 0,
                Limit = 0,
                Synchronous = false
            }).WaitAsync(apiCts.Token).ConfigureAwait(false);

            long waitStartTs = Stopwatch.GetTimestamp();
            double firstByteTimeoutSec = Math.Max(5.0, SettingsService.MeasureTimeoutMs / 1000.0);

            while (!dlDoneTcs.Task.IsCompleted)
            {
                ct.ThrowIfCancellationRequested();
                await Task.WhenAny(dlDoneTcs.Task, Task.Delay(150, ct)).ConfigureAwait(false);

                long curStart = Volatile.Read(ref dlStartTs);
                if (curStart == 0)
                {
                    if (Stopwatch.GetElapsedTime(waitStartTs).TotalSeconds >= firstByteTimeoutSec)
                        break;
                }
                else if (Stopwatch.GetElapsedTime(curStart).TotalSeconds >= MaxDownloadSeconds)
                {
                    break;
                }
            }

            try
            {
                await client.ExecuteAsync(new TdApi.CancelDownloadFile
                {
                    FileId = downloadedFileId,
                    OnlyIfPending = false
                }).ConfigureAwait(false);
            }
            catch { }

            samplerCts.Cancel();
            var connStats = await connStatsTask.ConfigureAwait(false);

            long finalBytes;
            double finalPeak;
            double finalElapsed;
            lock (progressLock)
            {
                finalBytes = lastDownloadedBytes;
                finalPeak = peakMbs;
                finalElapsed = dlStartTs == 0 ? 0 : Stopwatch.GetElapsedTime(dlStartTs).TotalSeconds;
            }

            if (finalBytes > 102400 && finalElapsed > 0.05)
            {
                double elapsed = Math.Max(finalElapsed, 0.2);
                double avgMbs = Math.Round((finalBytes / elapsed) / 1048576.0, 2);
                double peakOut = Math.Round(Math.Max(finalPeak, avgMbs), 2);
                double totalMb = Math.Round(finalBytes / 1048576.0, 1);
                return new(true, avgMbs, peakOut, totalMb, latencySec, connStats.DcId, connStats.IpVersion, connStats.MaxStreams,
                    connStats.DestIpv4, connStats.DestIpv4Host, connStats.DestIpv6, connStats.DestIpv6Host, "");
            }

            return new(false, 0, 0, 0, latencySec, connStats.DcId, connStats.IpVersion, connStats.MaxStreams,
                connStats.DestIpv4, connStats.DestIpv4Host, connStats.DestIpv6, connStats.DestIpv6Host,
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
        finally
        {
            if (downloadedFileId > 0)
            {
                try { await client.ExecuteAsync(new TdApi.CancelDownloadFile { FileId = downloadedFileId, OnlyIfPending = false }).ConfigureAwait(false); } catch { }
                try { await client.ExecuteAsync(new TdApi.DeleteFile { FileId = downloadedFileId }).ConfigureAwait(false); } catch { }
            }

            await CloseClientQuietlyAsync(client, auth).ConfigureAwait(false);
            try { if (Directory.Exists(filesDir)) Directory.Delete(filesDir, recursive: true); } catch { }
        }
    }

    private static TelegramMeasureResult Failed(string errorDetail, double latencySec = 0)
        => new(false, 0, 0, 0, latencySec, 0, "-", 0, "-", "-", "-", "-", errorDetail);

    private static async Task InitializeTdClientAsync(
        TdClient client,
        int parsedApiId,
        string apiHash,
        string dbDir,
        string filesDir,
        int localProxyPort,
        Action<string>? onStatus,
        CancellationToken ct)
    {
        onStatus?.Invoke("TDLib パラメータ設定中...");
        await client.ExecuteAsync(new TdApi.SetTdlibParameters
        {
            UseTestDc = false,
            DatabaseDirectory = dbDir,
            FilesDirectory = filesDir,
            DatabaseEncryptionKey = [],
            UseFileDatabase = true,
            UseChatInfoDatabase = false,
            UseMessageDatabase = false,
            UseSecretChats = false,
            ApiId = parsedApiId,
            ApiHash = apiHash.Trim(),
            SystemLanguageCode = "en",
            DeviceModel = "Desktop",
            ApplicationVersion = "1.0"
        }).WaitAsync(ct).ConfigureAwait(false);

        onStatus?.Invoke("TDLib オプション設定中...");
        bool preferIpv6 = string.Equals(SettingsService.MeasureIpMode, "IPV6", StringComparison.OrdinalIgnoreCase);
        await client.ExecuteAsync(new TdApi.SetOption
        {
            Name = "prefer_ipv6",
            Value = new TdApi.OptionValue.OptionValueBoolean { Value = preferIpv6 }
        }).WaitAsync(ct).ConfigureAwait(false);

        onStatus?.Invoke("TDLib プロキシ設定中...");
        await ConfigureSocks5ProxyAsync(client, localProxyPort, ct).ConfigureAwait(false);
    }

    private static async Task CloseClientQuietlyAsync(TdClient client, TdAuthCoordinator auth)
    {
        auth.ProxyReady.TrySetCanceled();
        try
        {
            await client.ExecuteAsync(new TdApi.Close()).ConfigureAwait(false);
            await auth.Closed.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch { }
    }

    private static async Task ConfigureSocks5ProxyAsync(TdClient client, int localProxyPort, CancellationToken ct)
    {
        int matchedId = 0;
        try
        {
            var existing = await client.ExecuteAsync(new TdApi.GetProxies()).WaitAsync(ct).ConfigureAwait(false);
            if (existing.Proxies != null)
            {
                foreach (var p in existing.Proxies)
                {
                    bool isOurs = p.Proxy != null
                        && string.Equals(p.Proxy.Server, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
                        && p.Proxy.Port == localProxyPort
                        && p.Proxy.Type is TdApi.ProxyType.ProxyTypeSocks5;

                    if (isOurs && matchedId == 0)
                    {
                        matchedId = p.Id;
                    }
                    else
                    {
                        try { await client.ExecuteAsync(new TdApi.RemoveProxy { ProxyId = p.Id }).WaitAsync(ct).ConfigureAwait(false); }
                        catch { }
                    }
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        if (matchedId > 0)
        {
            await client.ExecuteAsync(new TdApi.EnableProxy { ProxyId = matchedId }).WaitAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await client.ExecuteAsync(new TdApi.AddProxy
            {
                Proxy = new TdApi.Proxy
                {
                    Server = "127.0.0.1",
                    Port = localProxyPort,
                    Type = new TdApi.ProxyType.ProxyTypeSocks5()
                },
                Enable = true
            }).WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private static TdApi.File? ExtractDownloadableFile(TdApi.MessageContent? content) => content switch
    {
        TdApi.MessageContent.MessageDocument doc => doc.Document?.Document_,
        TdApi.MessageContent.MessageVideo vid => vid.Video?.Video_,
        TdApi.MessageContent.MessageAnimation anim => anim.Animation?.Animation_,
        TdApi.MessageContent.MessageAudio aud => aud.Audio?.Audio_,
        _ => null
    };

    private static async Task<(string IpVersion, int MaxStreams, int DcId, string DestIpv4, string DestIpv4Host, string DestIpv6, string DestIpv6Host)> SampleMihomoTelegramConnectionsAsync(
        HttpClient? apiClient,
        int localApiPort,
        string? nodeName,
        CancellationToken ct,
        Func<long>? getTdlibDownloadedBytes = null,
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

        static string FormatTgDc(string? ip)
        {
            if (string.IsNullOrWhiteSpace(ip) || ip == "-") return "-";
            int dc = InferTelegramDcFromIp(ip);
            return dc > 0 ? $"Telegram DC{dc}" : "Telegram";
        }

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
                            long tdBytes = getTdlibDownloadedBytes?.Invoke() ?? 0;
                            double totalMb = tdBytes > 0
                                ? Math.Round(tdBytes / 1048576.0, 1)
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

