using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using MC2CheckerGui.Services.Measurement;
using MC2CheckerGui.Views.Dialogs;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace MC2CheckerGui.Views;

/// <summary>各テストモードの非同期測定ランナー（並列疎通・速度テスト）。</summary>
public partial class MainWindow
{
    private sealed record TimerTargetState(MeasureResult Row, string BaseDetail);

    private async void BtnStart_Click(object sender, RoutedEventArgs e)
    {
        if (!_mihomo.IsRunning)
        {
            AppDialog.Show(this, LocalizationService.Get("Dlg_NoSubLoaded"), LocalizationService.Get("Title_Info"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var targetNodes = GetVisibleNodes().Where(n => n.IsSelected).Select(n => (n.Index, n.Name)).ToList();
        if (targetNodes.Count == 0)
        {
            AppDialog.Show(this, LocalizationService.Get("Dlg_NoNodeSelected"), LocalizationService.Get("Title_Info"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (CmbTestMode.SelectedItem is not ComboBoxItem modeItem) return;
        var mode = modeItem.Tag?.ToString() ?? "YT_REGION";
        var modeLabel = modeItem.Content?.ToString() ?? mode;
        var targetUrl = TxtTargetUrl.Text.Trim();

        if (mode is "YT_SPEED" or "GITHUB" or "CLOUDFLARE" or "CUSTOM_URL" && string.IsNullOrEmpty(targetUrl))
        {
            AppDialog.Show(this, LocalizationService.Get("Dlg_MissingTargetUrl"), LocalizationService.Get("Title_Info"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var runTab = PrepareTabForNewMeasurement(mode, modeLabel, targetUrl);
        _runningTab = runTab;

        SetRunningState(true);
        _pauseGate.Resume();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        const string catchAllGroupName = "漏网之鱼";
        string routerBaseUrl = TxtRouterApiUrl.Text.Trim().TrimEnd('/');
        string routerSecret = TxtRouterSecret.Text.Trim();
        string? previousCatchAllNode = null;
        bool catchAllSwitchedToDirect = false;

        try
        {
            if (!string.IsNullOrEmpty(routerBaseUrl))
            {
                try
                {
                    previousCatchAllNode = await RouterApiService.SwitchGroupToDirectForTestAsync(
                        routerBaseUrl, routerSecret, catchAllGroupName, ct);
                    catchAllSwitchedToDirect = !string.Equals(previousCatchAllNode, "DIRECT", StringComparison.OrdinalIgnoreCase);
                    if (catchAllSwitchedToDirect)
                    {
                        AppendLog($"[{catchAllGroupName}] を一時的に DIRECT へ切り替えました（元: {previousCatchAllNode ?? "-"}）");
                        await Task.Delay(80, ct);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    AppendLog($"[{catchAllGroupName}] の DIRECT 切替をスキップしました: {ex.Message}");
                }
            }

            using var api = _mihomo.CreateApiClient();
            AppendLog(LocalizationService.Format("Log_TestStartedFmt", modeLabel, targetNodes.Count));

            if (mode is "YT_REGION" or "GEMINI" or "ANTIGRAVITY" or "PING_204")
            {
                await RunParallelChecksAsync(api, runTab, mode, modeLabel, targetUrl, targetNodes, ct);
                return;
            }

            await RunSpeedTestsAsync(api, runTab, mode, modeLabel, targetUrl, targetNodes, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            string statusMeasuring = LocalizationService.Get("Status_Measuring");
            string statusWaiting = LocalizationService.Get("Status_Waiting");
            string statusCancelled = LocalizationService.Get("Status_RowCancelled");

            foreach (var r in runTab.Results)
            {
                if (r.Status == statusMeasuring || r.Status == statusWaiting)
                {
                    r.Status = "-";
                    r.Detail = statusCancelled;
                }
            }

            LblStatus.Content = LocalizationService.Get("Status_Cancelled");
            AppendLog(FormatCompletionLog(LocalizationService.Get("Log_CancelledByUser"), runTab.Results));
        }
        catch (Exception ex)
        {
            LblStatus.Content = LocalizationService.Get("Status_ErrorExit");
            AppendLog(LocalizationService.Format("Log_ExecErrorFmt", ex.Message));
        }
        finally
        {
            if (catchAllSwitchedToDirect && !string.IsNullOrEmpty(previousCatchAllNode))
            {
                try
                {
                    await RouterApiService.RestoreGroupNodeAsync(
                        routerBaseUrl, routerSecret, catchAllGroupName, previousCatchAllNode);
                    if (!_isClosed)
                    {
                        await Dispatcher.InvokeAsync(() =>
                            AppendLog($"[{catchAllGroupName}] を元の「{previousCatchAllNode}」へ復元しました"));
                    }
                }
                catch (Exception ex)
                {
                    if (!_isClosed)
                    {
                        await Dispatcher.InvokeAsync(() =>
                            AppendLog($"[{catchAllGroupName}] の復元に失敗しました: {ex.Message}"));
                    }
                }
            }

            _runningTab = null;
            if (!_isClosed)
            {
                RefreshAfterMeasurementUpdate(runTab, syncSelectionImmediately: true);
                SaveTabsSession();
                SetRunningState(false);
                UpdateSelectedCount();
            }
            _cts?.Dispose();
            _cts = null;
        }
    }

    private async Task RunParallelChecksAsync(
        HttpClient api,
        ResultTabItem runTab,
        string mode,
        string modeLabel,
        string targetUrl,
        List<(int Index, string Name)> targetNodes,
        CancellationToken ct)
    {
        int requestedConcurrency = Math.Clamp(SettingsService.ParallelConcurrency, 1, LocalMihomoService.MaxCheckConcurrency);
        int concurrency = Math.Min(requestedConcurrency, Math.Max(1, targetNodes.Count));
        AppendLog(LocalizationService.Format("Log_ParallelRunningFmt", requestedConcurrency, modeLabel));

        double timeoutSec = Math.Max(0.5, SettingsService.MeasureTimeoutMs / 1000.0);
        var workerClients = Enumerable.Range(0, concurrency)
            .Select(w => LocalMihomoService.CreateProxyHttpClient(timeoutSec, LocalMihomoService.LocalProxyPort + 1 + w))
            .ToArray();

        var slotQueue = new ConcurrentQueue<int>(Enumerable.Range(0, concurrency));
        using var sem = new SemaphoreSlim(concurrency);
        int completed = 0, okCount = 0, ngOrCnCount = 0, deadCount = 0;

        try
        {
            var tasks = targetNodes.Select(async item =>
            {
                await _pauseGate.WaitAsync(ct);
                await sem.WaitAsync(ct);
                if (!slotQueue.TryDequeue(out int slot)) slot = 0;

                try
                {
                    await _pauseGate.WaitAsync(ct);
                    ct.ThrowIfCancellationRequested();
                    string groupName = $"{LocalMihomoService.TestGroupName}_{slot}";
                    if (!await LocalMihomoService.SwitchNodeAsync(api, groupName, item.Name, ct))
                    {
                        _ = Dispatcher.InvokeAsync(() =>
                        {
                            if (!ct.IsCancellationRequested)
                                AppendLog(LocalizationService.Format("Log_SwitchFailedFmt", item.Name));
                        });
                        return;
                    }

                    await Task.Delay(30, ct);
                    var client = workerClients[slot];

                    if (mode == "PING_204")
                    {
                        string pingUrl = string.IsNullOrWhiteSpace(targetUrl) ? DefaultPing204Url : targetUrl;
                        var ping = await NetworkProbeService.CheckGstaticPingEndpointAsync(client, pingUrl, item.Name, ct);
                        string region = ping.Status == "OK"
                            ? await NetworkProbeService.LookupNodeExitCountryAsync(client, ct)
                            : "-";

                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (ct.IsCancellationRequested) return;
                            if (ping.Status == "OK") okCount++; else deadCount++;
                            int done = ++completed;
                            LblStatus.Content = LocalizationService.Format("Status_ParallelPing", done, targetNodes.Count);
                            runTab.Results.Add(new MeasureResult(
                                item.Index, item.Name, ping.Status, region,
                                ping.Ipv4, ping.Ipv4Ms, ping.Ipv6, ping.Ipv6Ms,
                                null, null, ping.TotalMb > 0 ? ping.TotalMb : null, ping.Detail,
                                Ipv4Host: ping.Ipv4Host, Ipv6Host: ping.Ipv6Host));
                            UpdateNodeIpBadges(item.Name, ping.Ipv4, ping.Ipv6);
                            var ipTag = ping.Status == "DEAD" ? "" : FormatIpLogTag(ping.Ipv4, ping.Ipv6);
                            AppendLog($"[{done}/{targetNodes.Count}] {item.Name} -> [{ping.Status}]{ipTag} {ping.Detail}");
                            UpdateTabSummary(runTab, LocalizationService.Format("Summary_PingFmt", okCount, deadCount));
                        });
                    }
                    else
                    {
                        string checkUrl = mode switch
                        {
                            "YT_REGION" => string.IsNullOrWhiteSpace(targetUrl) ? DefaultYtRegionUrl : targetUrl,
                            "ANTIGRAVITY" => string.IsNullOrWhiteSpace(targetUrl) ? DefaultAntigravityUrl : targetUrl,
                            _ => string.IsNullOrWhiteSpace(targetUrl) ? DefaultGeminiUrl : targetUrl
                        };
                        string targetHost = Uri.TryCreate(checkUrl, UriKind.Absolute, out var cu) ? cu.Host : "-";

                        var probeTask = mode switch
                        {
                            "YT_REGION" => NetworkProbeService.CheckYouTubeRegionAsync(client, checkUrl, ct),
                            "ANTIGRAVITY" => NetworkProbeService.CheckAntigravityUnlockAsync(client, checkUrl, ct),
                            _ => NetworkProbeService.CheckGeminiUnlockAsync(client, checkUrl, ct)
                        };
                        var dohTask = NetworkProbeService.ResolveHostIpsViaProxyAsync(client, targetHost, item.Name, ct);
                        await Task.WhenAll(probeTask, dohTask);

                        var probe = probeTask.Result;
                        var (v4, v6) = dohTask.Result;

                        string outV4 = probe.Status != "DEAD" ? v4 : "-";
                        string outV6 = probe.Status != "DEAD" ? v6 : "-";
                        string outV4Host = outV4 != "-" ? targetHost : "-";
                        string outV6Host = outV6 != "-" ? targetHost : "-";

                        if (probe.Status != "DEAD" && outV4 == "-" && outV6 == "-" && targetHost != "-")
                        {
                            if (SettingsService.MeasureIpMode == "IPV6") outV6Host = targetHost;
                            else outV4Host = targetHost;
                        }

                        double? v4Ms = outV4 != "-" && probe.LatencyMs > 0 ? Math.Round(probe.LatencyMs, 0) : null;
                        double? v6Ms = outV6 != "-" && probe.LatencyMs > 0 ? Math.Round(probe.LatencyMs, 0) : null;

                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (ct.IsCancellationRequested) return;
                            if (probe.Status == "OK") okCount++;
                            else if (probe.Status is "CN" or "NG") ngOrCnCount++;
                            else deadCount++;

                            int done = ++completed;
                            LblStatus.Content = LocalizationService.Format("Status_ParallelCheck", done, targetNodes.Count);
                            runTab.Results.Add(new MeasureResult(
                                item.Index, item.Name, probe.Status, probe.Item2,
                                outV4, v4Ms, outV6, v6Ms,
                                null, null, probe.TotalMb > 0 ? probe.TotalMb : null, probe.Detail,
                                Ipv4Host: outV4Host, Ipv6Host: outV6Host));
                            UpdateNodeIpBadges(item.Name, outV4, outV6);
                            var ipTag = probe.Status == "DEAD" ? "" : FormatIpLogTag(outV4, outV6);
                            AppendLog($"[{done}/{targetNodes.Count}] {item.Name} -> [{probe.Status}]{ipTag} {probe.Detail}");
                            UpdateTabSummary(runTab, LocalizationService.Format(mode == "YT_REGION" ? "Summary_RegionFmt" : "Summary_GeminiFmt", okCount, ngOrCnCount, deadCount));
                        });
                    }
                }
                finally
                {
                    slotQueue.Enqueue(slot);
                    sem.Release();
                }
            }).ToArray();

            await Task.WhenAll(tasks);
        }
        finally
        {
            foreach (var wc in workerClients) wc.Dispose();
        }

        LblStatus.Content = LocalizationService.Get("Status_Ready");
        AppendLog(FormatCompletionLog(LocalizationService.Format("Log_ParallelDoneFmt", targetNodes.Count), runTab.Results));
    }

    private async Task RunSpeedTestsAsync(
        HttpClient api,
        ResultTabItem runTab,
        string mode,
        string modeLabel,
        string targetUrl,
        List<(int Index, string Name)> targetNodes,
        CancellationToken ct)
    {
        TelegramConfig? tgConfig = null;
        if (mode == "TELEGRAM")
        {
            tgConfig = LoadOrPromptTelegramConfig();
            if (tgConfig == null)
            {
                LblStatus.Content = LocalizationService.Get("Status_TgSetupCancelled");
                AppendLog(LocalizationService.Get("Log_TgSetupCancelled"));
                return;
            }

            if (targetNodes.Count > 0)
            {
                await LocalMihomoService.SwitchNodeAsync(api, LocalMihomoService.TestGroupName, targetNodes[0].Name, ct);
                await Task.Delay(50, ct);
                var authLog = AppendLog($"Telegram (WTelegram) 認証確認中 ({targetNodes[0].Name})...");
                var authRes = await TelegramSpeedService.EnsureAuthorizedAsync(
                    tgConfig.ApiId,
                    tgConfig.ApiHash,
                    tgConfig.Phone,
                    SettingsService.ToolsDir,
                    LocalMihomoService.LocalProxyPort,
                    (t, m, isPwd) => Dispatcher.Invoke(() => TelegramSetupDialog.PromptText(this, t, m, isPwd)),
                    ct,
                    status => UpdateLogSuffix(authLog, $" {status}"));

                if (!authRes.Ok)
                {
                    UpdateLogSuffix(authLog, $" [NG] {authRes.ErrorDetail}");
                    LblStatus.Content = authRes.ErrorDetail;
                    return;
                }
                UpdateLogSuffix(authLog, " [OK]");
            }
        }

        double timeoutSec = Math.Max(0.5, SettingsService.MeasureTimeoutMs / 1000.0);
        using var checkClient = LocalMihomoService.CreateProxyHttpClient(timeoutSec);
        using var speedClient = LocalMihomoService.CreateProxyHttpClient(MeasurementPatterns.DirectMaxTimeSeconds + 2);

        int speedOkCount = 0, deadCount = 0;
        string statusMeasuring = LocalizationService.Get("Status_Measuring");
        string statusWaiting = LocalizationService.Get("Status_Waiting");
        string effectiveTargetUrl = targetUrl;
        bool githubRedirectResolved = false;
        string? resolvedYtStreamUrl = null;
        bool ytCookieRefreshAttemptedInSession = false;

        async Task<bool> TryRefreshYtCookiesForSessionAsync(CancellationToken token)
        {
            // 同一測定セッション中に何度も自動更新やポップアップが走らないよう最大 1 回に制限
            if (ytCookieRefreshAttemptedInSession)
                return false;
            ytCookieRefreshAttemptedInSession = true;

            Action<string> logUi = msg => _ = Dispatcher.InvokeAsync(() => AppendLog(msg));

            var silent = await YouTubeCookieService.TrySilentRefreshAsync(
                this, LocalMihomoService.LocalProxyPort, token, logUi);
            if (silent.Refreshed)
                return true;

            if (!string.IsNullOrEmpty(silent.ErrorMessage))
                logUi($"[Cookie] WebView2 自動更新エラー: {silent.ErrorMessage}");

            if (silent.NeedsLogin)
            {
                return await YouTubeCookieDialog.PromptAndAcquireCookiesAsync(
                    this, LocalMihomoService.LocalProxyPort, token, logUi);
            }

            return false;
        }

        if (mode == "YT_SPEED" && targetNodes.Count > 0)
        {
            int maxPreResolveTries = Math.Min(3, targetNodes.Count);
            for (int p = 0; p < maxPreResolveTries; p++)
            {
                ct.ThrowIfCancellationRequested();
                string probeNode = targetNodes[p].Name;
                if (!await LocalMihomoService.SwitchNodeAsync(api, LocalMihomoService.TestGroupName, probeNode, ct))
                    continue;

                await Task.Delay(50, ct);
                AppendLog($"[事前解析] {probeNode} -> ストリーム直リンク解決中...");
                var ytResolved = await SpeedTestService.ResolveYouTubeStreamUrlAsync(
                    LocalMihomoService.LocalProxyPort, targetUrl, ct,
                    onLog: msg => _ = Dispatcher.InvokeAsync(() => AppendLog(msg)),
                    refreshCookiesAsync: TryRefreshYtCookiesForSessionAsync);
                if (ytResolved.Ok)
                {
                    resolvedYtStreamUrl = ytResolved.StreamUrl;
                    AppendLog($"[事前解析] ストリーム直リンク解決成功 ({probeNode}) -> 全ノードへ直接 HTTP 計測を適用");
                    AppendLog($"[Direct URL] {resolvedYtStreamUrl}");
                    break;
                }

                AppendLog($"[事前解析] 直リンク解決失敗 ({probeNode}): {ytResolved.ErrorDetail}");
                if (ytResolved.ErrorDetail.Contains("Requested format is not available", StringComparison.OrdinalIgnoreCase))
                    break;
            }
        }

        for (int i = 0; i < targetNodes.Count; i++)
        {
            await _pauseGate.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            var (nodeIndex, node) = targetNodes[i];
            LblStatus.Content = LocalizationService.Format("Status_TestingNode", i + 1, targetNodes.Count, node);

            if (!await LocalMihomoService.SwitchNodeAsync(api, LocalMihomoService.TestGroupName, node, ct))
            {
                AppendLog($"[{i + 1}/{targetNodes.Count}] {LocalizationService.Format("Log_SwitchFailedFmt", node)}");
                continue;
            }

            await Task.Delay(50, ct);

            long nodeStartTs = Stopwatch.GetTimestamp();
            using var timerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            TimerTargetState? activeTimerState = null;
            int nodeRunActive = 1;

            bool IsNodeActive() => Volatile.Read(ref nodeRunActive) == 1;

            void SetTimerTarget(MeasureResult? targetRow, string baseDetail)
            {
                Volatile.Write(ref activeTimerState, targetRow != null ? new TimerTargetState(targetRow, baseDetail) : null);
                if (targetRow != null)
                    targetRow.Detail = $"{baseDetail} ({(int)Math.Round(Stopwatch.GetElapsedTime(nodeStartTs).TotalSeconds)}s)";
            }

            var elapsedTimerTask = Task.Run(async () =>
            {
                using var periodicTimer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                try
                {
                    while (await periodicTimer.WaitForNextTickAsync(timerCts.Token).ConfigureAwait(false))
                    {
                        var state = Volatile.Read(ref activeTimerState);
                        if (state == null || !IsNodeActive()) continue;
                        int sec = (int)Math.Round(Stopwatch.GetElapsedTime(nodeStartTs).TotalSeconds);
                        _ = Dispatcher.InvokeAsync(() =>
                        {
                            if (IsNodeActive() && state.Row.Status == statusMeasuring)
                                state.Row.Detail = $"{state.BaseDetail} ({sec}s)";
                        });
                    }
                }
                catch { }
            }, CancellationToken.None);

            try
            {
                switch (mode)
                {
                    case "YT_SPEED":
                        {
                            LblStatus.Content = LocalizationService.Format("Status_YtSpeedNode", i + 1, targetNodes.Count, node);

                            string initStage = !string.IsNullOrEmpty(resolvedYtStreamUrl)
                                ? LocalizationService.Get("Stage_DirectDownloading")
                                : LocalizationService.Get("Stage_YtStarting");
                            var row = new MeasureResult(nodeIndex, node, statusMeasuring, "-", "-", null, "-", null, null, null, null, initStage);
                            runTab.Results.Add(row);
                            ScrollActiveRunRowIntoView(runTab, row);
                            SetTimerTarget(row, initStage);

                            var logLine = AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> {modeLabel} ... ");
                            var regionTask = LookupAndApplyRegionImmediateAsync(checkClient, row, ct);

                            bool usedDirectHttp = false;
                            if (!string.IsNullOrEmpty(resolvedYtStreamUrl))
                            {
                                long directStartTs = Stopwatch.GetTimestamp();
                                bool firstChunkLogged = false;
                                var direct = await SpeedTestService.MeasureDirectDownloadAsync(
                                    speedClient, api, LocalMihomoService.LocalApiPort, node, resolvedYtStreamUrl,
                                    MeasurementPatterns.YtTargetMaxBytes, ct,
                                    (curMbs, curMb) =>
                                    {
                                        UpdateLogSuffix(logLine, $"{curMbs:F2} MB/s ({curMb:F1} MB)", IsNodeActive);
                                        _ = Dispatcher.InvokeAsync(() =>
                                        {
                                            if (!IsNodeActive() || row.Status != statusMeasuring) return;
                                            if (!firstChunkLogged)
                                            {
                                                firstChunkLogged = true;
                                                row.StartupSec = Math.Round(Stopwatch.GetElapsedTime(directStartTs).TotalSeconds, 2);
                                            }
                                            double elapsed = Math.Max(Stopwatch.GetElapsedTime(directStartTs).TotalSeconds, 0.1);
                                            row.AvgSpeed = Math.Round(curMb / elapsed, 2);
                                            if (!row.PeakSpeed.HasValue || curMbs > row.PeakSpeed.Value) row.PeakSpeed = Math.Round(curMbs, 2);
                                            row.TotalMb = Math.Round(curMb, 1);
                                        });
                                    },
                                    onEndpointDetected: (ver, ip, host, ttfbMs) =>
                                        ApplyEndpointImmediate(row, ver, ip, host, ttfbMs, IsNodeActive));

                                if (direct.Ok)
                                {
                                    usedDirectHttp = true;
                                    Volatile.Write(ref nodeRunActive, 0);
                                    SetTimerTarget(null, "");
                                    double directElapsedSec = Math.Round(Stopwatch.GetElapsedTime(directStartTs).TotalSeconds, 1);
                                    row.StartupSec = Math.Round(direct.LatencySec, 2);

                                    string exitRegion = await regionTask;

                                    speedOkCount++;
                                    row.Status = "OK";
                                    if (exitRegion != "-") row.RegionCode = exitRegion;
                                    ApplyFinalSingleIp(row, direct.IpVersion, direct.IpAddress, direct.Host, Math.Round(direct.LatencySec * 1000, 0));
                                    UpdateNodeIpBadges(node, row.Ipv4, row.Ipv6);
                                    row.AvgSpeed = direct.AvgMbs;
                                    row.PeakSpeed = direct.PeakMbs;
                                    row.TotalMb = direct.TotalMb;
                                    string directTraffic = RegionMatcher.FormatDetailTraffic(direct.TotalMb, node, "F1");
                                    row.Detail = $"{FormatMeasuredIpTag(direct.IpVersion)}{directTraffic} (Direct) DL時間：{directElapsedSec:F1} s";

                                    var ipTag = FormatIpLogTag(row.Ipv4, row.Ipv6);
                                    AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [OK]{ipTag} Avg {direct.AvgMbs:F2} MB/s | Peak {direct.PeakMbs:F2} MB/s (Direct) DL時間：{directElapsedSec:F1} s");
                                    UpdateTabSummary(runTab, LocalizationService.Format("Summary_SpeedFmt", speedOkCount, deadCount));
                                    RefreshAfterMeasurementUpdate(runTab);
                                    break;
                                }

                                row.Ipv4 = "-";
                                row.Ipv4Host = "-";
                                row.Ipv4LatencyMs = null;
                                row.Ipv6 = "-";
                                row.Ipv6Host = "-";
                                row.Ipv6LatencyMs = null;
                                row.StartupSec = null;

                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> Direct 計測失敗 ({direct.ErrorDetail}) -> 個別 YouTube 計測へ切替");
                                logLine = AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> {modeLabel} (YoutubeExplode) ... ");
                                SetTimerTarget(row, LocalizationService.Get("Stage_YtStarting"));
                            }

                            if (!usedDirectHttp)
                            {
                                long ytDlStartTs = Stopwatch.GetTimestamp();
                                var ipTracker = new MeasuredIpTracker();
                                Action<string, string, string> onYtEndpoint = (ver, ip, host) =>
                                    ApplyEndpointImmediate(row, ver, ip, host, row.StartupSec.HasValue ? Math.Round(row.StartupSec.Value * 1000, 0) : null, IsNodeActive);

                                var spd = await SpeedTestService.MeasureYouTubeBurstAsync(
                                    LocalMihomoService.LocalProxyPort, targetUrl, ct,
                                    onProgress: (curMbs, curMb, elapsed) =>
                                    {
                                        ipTracker.TryProbeAsync(api, node, ct, speedClient, onDetected: onYtEndpoint);
                                        UpdateLogSuffix(logLine, $"{curMbs:F2} MB/s ({curMb:F1} MB / {elapsed:F1}s)", IsNodeActive);
                                        _ = Dispatcher.InvokeAsync(() =>
                                        {
                                            if (!IsNodeActive() || row.Status != statusMeasuring) return;
                                            row.AvgSpeed = elapsed > 0.05 ? Math.Round(curMb / elapsed, 2) : curMbs;
                                            if (!row.PeakSpeed.HasValue || curMbs > row.PeakSpeed.Value) row.PeakSpeed = Math.Round(curMbs, 2);
                                            row.TotalMb = Math.Round(curMb, 1);
                                            SetTimerTarget(row, LocalizationService.Format("Stage_YtReceivingFmt", curMb));
                                        });
                                    },
                                    onStage: stage =>
                                    {
                                        UpdateLogSuffix(logLine, stage, IsNodeActive);
                                        _ = Dispatcher.InvokeAsync(() =>
                                        {
                                            if (IsNodeActive() && row.Status == statusMeasuring)
                                                SetTimerTarget(row, stage);
                                        });
                                    },
                                    onFirstByte: sec =>
                                    {
                                        ipTracker.TryProbeAsync(api, node, ct, speedClient, onDetected: onYtEndpoint);
                                        _ = Dispatcher.InvokeAsync(() =>
                                        {
                                            if (!IsNodeActive() || row.Status != statusMeasuring) return;
                                            row.StartupSec = sec;
                                            double ms = Math.Round(sec * 1000, 0);
                                            string activeVer = ipTracker.Version ?? (SettingsService.MeasureIpMode == "IPV6" ? "IPv6" : "IPv4");
                                            if (activeVer == "IPv6") row.Ipv6LatencyMs = ms;
                                            else row.Ipv4LatencyMs = ms;
                                        });
                                    },
                                    onLog: msg => _ = Dispatcher.InvokeAsync(() => AppendLog(msg)),
                                    refreshCookiesAsync: TryRefreshYtCookiesForSessionAsync);

                                Volatile.Write(ref nodeRunActive, 0);
                                SetTimerTarget(null, "");
                                row.StartupSec = spd.StartupSec;
                                if (!spd.Ok)
                                {
                                    deadCount++;
                                    row.Status = "DEAD";
                                    row.AvgSpeed = row.PeakSpeed = row.TotalMb = null;
                                    row.Detail = spd.ErrorDetail;
                                    AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [DEAD] {spd.ErrorDetail}");
                                    UpdateTabSummary(runTab, LocalizationService.Format("Summary_SpeedFmt", speedOkCount, deadCount));
                                    RefreshAfterMeasurementUpdate(runTab);
                                    break;
                                }

                                string? measuredIpVer = ipTracker.Version;
                                string? measuredIp = ipTracker.Ip;
                                string? measuredHost = ipTracker.Host;
                                if (measuredIpVer == null || string.IsNullOrWhiteSpace(measuredIp) || measuredIp == "-")
                                {
                                    var ipInfo = await NetworkProbeService.DetectTestedIpInfoAsync(
                                        api, LocalMihomoService.LocalApiPort, node, ct, proxyClient: speedClient, expectedHost: measuredHost);
                                    measuredIpVer = ipInfo.IpVersion;
                                    measuredIp = ipInfo.IpAddress;
                                    measuredHost = string.IsNullOrWhiteSpace(ipInfo.Host) ? "-" : ipInfo.Host;
                                }

                                UpdateLogSuffix(logLine, LocalizationService.Format("Log_SpeedDoneFmt", spd.AvgMbs, spd.TotalMb));
                                string exitRegion = await regionTask;
                                double ytElapsedSec = Math.Round(Stopwatch.GetElapsedTime(ytDlStartTs).TotalSeconds, 1);

                                speedOkCount++;
                                row.Status = "OK";
                                if (exitRegion != "-") row.RegionCode = exitRegion;
                                ApplyFinalSingleIp(row, measuredIpVer ?? "-", measuredIp ?? "-", measuredHost ?? "-", Math.Round(spd.StartupSec * 1000, 0));
                                UpdateNodeIpBadges(node, row.Ipv4, row.Ipv6);
                                row.AvgSpeed = Math.Round(spd.AvgMbs, 2);
                                row.PeakSpeed = Math.Round(spd.PeakMbs, 2);
                                row.TotalMb = Math.Round(spd.TotalMb, 1);
                                string ytTraffic = RegionMatcher.FormatDetailTraffic(row.TotalMb.Value, node, "F1");
                                row.Detail = $"{FormatMeasuredIpTag(measuredIpVer)}{ytTraffic} DL時間：{ytElapsedSec:F1} s";

                                var ipTag = FormatIpLogTag(row.Ipv4, row.Ipv6);
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [OK]{ipTag} Avg {spd.AvgMbs:F2} MB/s | Peak {spd.PeakMbs:F2} MB/s");
                                UpdateTabSummary(runTab, LocalizationService.Format("Summary_SpeedFmt", speedOkCount, deadCount));
                                RefreshAfterMeasurementUpdate(runTab);
                            }
                            break;
                        }

                    case "GITHUB":
                    case "CLOUDFLARE":
                    case "CUSTOM_URL":
                        {
                            if (mode == "GITHUB" && !githubRedirectResolved &&
                                targetUrl.Contains("github.com/", StringComparison.OrdinalIgnoreCase))
                            {
                                try
                                {
                                    using var headReq = new HttpRequestMessage(HttpMethod.Head, targetUrl);
                                    using var headResp = await speedClient.SendAsync(
                                        headReq, HttpCompletionOption.ResponseHeadersRead, ct);
                                    if (headResp.RequestMessage?.RequestUri is { } finalUri)
                                    {
                                        effectiveTargetUrl = finalUri.ToString();
                                        githubRedirectResolved = true;
                                        AppendLog($"[GitHub] リダイレクト先を解決しました: {finalUri.Host}");
                                    }
                                }
                                catch { }
                            }

                            var logLine = AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> {modeLabel} ... ");

                            string initStage = LocalizationService.Get("Stage_DirectDownloading");
                            var row = new MeasureResult(nodeIndex, node, statusMeasuring, "-", "-", null, "-", null, null, null, null, initStage);
                            runTab.Results.Add(row);
                            ScrollActiveRunRowIntoView(runTab, row);
                            SetTimerTarget(row, initStage);

                            long directStartTs = Stopwatch.GetTimestamp();
                            long maxBytes = mode == "GITHUB" ? GitHubMaxBytes : CloudflareMaxBytes;
                            var spdTask = SpeedTestService.MeasureDirectDownloadAsync(
                                speedClient, api, LocalMihomoService.LocalApiPort, node, effectiveTargetUrl, maxBytes, ct,
                                (curMbs, curMb) =>
                                {
                                    UpdateLogSuffix(logLine, $"{curMbs:F2} MB/s ({curMb:F1} MB)", IsNodeActive);
                                    _ = Dispatcher.InvokeAsync(() =>
                                    {
                                        if (!IsNodeActive() || row.Status != statusMeasuring) return;
                                        double elapsed = Math.Max(Stopwatch.GetElapsedTime(directStartTs).TotalSeconds, 0.1);
                                        row.AvgSpeed = Math.Round(curMb / elapsed, 2);
                                        if (!row.PeakSpeed.HasValue || curMbs > row.PeakSpeed.Value) row.PeakSpeed = Math.Round(curMbs, 2);
                                        row.TotalMb = Math.Round(curMb, 1);
                                    });
                                },
                                onEndpointDetected: (ver, ip, host, ttfbMs) =>
                                    ApplyEndpointImmediate(row, ver, ip, host, ttfbMs, IsNodeActive));
                            var regionTask = LookupAndApplyRegionImmediateAsync(checkClient, row, ct);
                            await Task.WhenAll(spdTask, regionTask);

                            var spd = spdTask.Result;
                            string exitRegion = regionTask.Result;

                            Volatile.Write(ref nodeRunActive, 0);
                            SetTimerTarget(null, "");
                            if (spd.Ok)
                            {
                                speedOkCount++;
                                row.Status = "OK";
                                if (exitRegion != "-") row.RegionCode = exitRegion;
                                ApplyFinalSingleIp(row, spd.IpVersion, spd.IpAddress, spd.Host, Math.Round(spd.LatencySec * 1000, 0));
                                UpdateNodeIpBadges(node, row.Ipv4, row.Ipv6);
                                row.AvgSpeed = spd.AvgMbs;
                                row.PeakSpeed = spd.PeakMbs;
                                row.TotalMb = spd.TotalMb;
                                double dlMult = RegionMatcher.GetTrafficMultiplier(node);
                                string dlTrafficPart = RegionMatcher.HasNonUnitMultiplier(dlMult)
                                    ? $" ({RegionMatcher.FormatDetailTraffic(spd.TotalMb, node, "F1")})"
                                    : "";
                                row.Detail = $"{FormatMeasuredIpTag(spd.IpVersion)}TTFB {spd.LatencySec:F2}s / DL {spd.DlTimeSec:F2}s{dlTrafficPart}";
                                var ipTag = FormatIpLogTag(row.Ipv4, row.Ipv6);
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [OK]{ipTag} Avg {spd.AvgMbs:F2} MB/s (Peak {spd.PeakMbs:F2} MB/s)");
                            }
                            else
                            {
                                deadCount++;
                                row.Status = "DEAD";
                                row.AvgSpeed = row.PeakSpeed = row.TotalMb = null;
                                row.Detail = spd.ErrorDetail;
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [DEAD] {spd.ErrorDetail}");
                            }
                            UpdateTabSummary(runTab, LocalizationService.Format("Summary_SpeedFmt", speedOkCount, deadCount));
                            RefreshAfterMeasurementUpdate(runTab);
                            break;
                        }

                    case "TWITTER":
                        {
                            LblStatus.Content = LocalizationService.Format("Status_TwitterNode", i + 1, targetNodes.Count, node);
                            var logLine = AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> {modeLabel} ... ");

                            string twStage = LocalizationService.Get("Stage_TwConnecting");
                            double twMult = RegionMatcher.GetTrafficMultiplier(node);
                            double? twSubMult = RegionMatcher.HasNonUnitMultiplier(twMult) ? twMult : null;
                            var siteRow = new MeasureResult(nodeIndex, node, statusMeasuring, "-", "-", null, "-", null, null, null, null, twStage, SubOrder: 0);
                            var imgRow = new MeasureResult(nodeIndex, LocalizationService.Get("Row_TwitterImg"), statusWaiting, "-", "-", null, "-", null, null, null, null, "-", SubOrder: 1, TrafficMultiplierOverride: twSubMult);
                            var vidRow = new MeasureResult(nodeIndex, LocalizationService.Get("Row_TwitterVid"), statusWaiting, "-", "-", null, "-", null, null, null, null, "-", SubOrder: 2, TrafficMultiplierOverride: twSubMult);

                            runTab.Results.Add(siteRow);
                            runTab.Results.Add(imgRow);
                            runTab.Results.Add(vidRow);
                            ScrollActiveRunRowIntoView(runTab, vidRow);
                            SetTimerTarget(siteRow, twStage);

                            UpdateLogSuffix(logLine, LocalizationService.Get("Log_TwitterProbing"));
                            string probeUrl = string.IsNullOrWhiteSpace(targetUrl) ? DefaultTwitterUrl : targetUrl;

                            var regionTask = LookupAndApplyRegionImmediateAsync(checkClient, siteRow, ct);
                            var twTask = SpeedTestService.MeasureTwitterThreeTierAsync(
                                speedClient, api, LocalMihomoService.LocalApiPort, node, probeUrl, ct,
                                onSiteProgress: (avg, peak, mb) => _ = Dispatcher.InvokeAsync(() =>
                                {
                                    if (IsNodeActive() && siteRow.Status == statusMeasuring)
                                        ApplyProgress(siteRow, avg, peak, mb);
                                }),
                                onImgProgress: (avg, peak, mb) => _ = Dispatcher.InvokeAsync(() =>
                                {
                                    if (!IsNodeActive()) return;
                                    if (siteRow.Status == statusMeasuring)
                                    {
                                        siteRow.Status = "OK";
                                        siteRow.Detail = LocalizationService.Get("Stage_TwSiteDone");
                                    }
                                    imgRow.Status = statusMeasuring;
                                    SetTimerTarget(imgRow, LocalizationService.Get("Stage_TwMeasuringImg"));
                                    ApplyProgress(imgRow, avg, peak, mb);
                                }),
                                onVidProgress: (avg, peak, mb) => _ = Dispatcher.InvokeAsync(() =>
                                {
                                    if (!IsNodeActive()) return;
                                    if (imgRow.Status == statusMeasuring)
                                    {
                                        imgRow.Status = "OK";
                                        imgRow.Detail = LocalizationService.Get("Stage_TwImgDone");
                                    }
                                    vidRow.Status = statusMeasuring;
                                    SetTimerTarget(vidRow, LocalizationService.Get("Stage_TwMeasuringVid"));
                                    ApplyProgress(vidRow, avg, peak, mb);
                                }),
                                onSiteDone: siteMetric => _ = Dispatcher.InvokeAsync(() =>
                                {
                                    if (!IsNodeActive()) return;
                                    ApplyTwitterTierFinal(siteRow, siteMetric, updateIp: true);
                                    UpdateNodeIpBadges(node, siteRow.Ipv4, siteRow.Ipv6);
                                }),
                                onImgEndpoint: (ver, ip, host, ttfbMs) =>
                                    ApplyEndpointImmediate(imgRow, ver, ip, host, ttfbMs, IsNodeActive),
                                onVidEndpoint: (ver, ip, host, ttfbMs) =>
                                    ApplyEndpointImmediate(vidRow, ver, ip, host, ttfbMs, IsNodeActive));

                            await Task.WhenAll(twTask, regionTask);
                            var (site, img, vid) = twTask.Result;
                            string exitRegion = regionTask.Result;

                            Volatile.Write(ref nodeRunActive, 0);
                            SetTimerTarget(null, "");
                            if (site.Ok || img.Ok || vid.Ok) speedOkCount++; else deadCount++;

                            if (exitRegion != "-") siteRow.RegionCode = exitRegion;
                            ApplyTwitterTierFinal(siteRow, site, updateIp: true);
                            ApplyTwitterTierFinal(imgRow, img, updateIp: true);
                            ApplyTwitterTierFinal(vidRow, vid, updateIp: true);
                            UpdateNodeIpBadges(node, siteRow.Ipv4, siteRow.Ipv6);
                            UpdateNodeIpBadges(node, imgRow.Ipv4, imgRow.Ipv6);
                            UpdateNodeIpBadges(node, vidRow.Ipv4, vidRow.Ipv6);

                            AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [Site:{(site.Ok ? "OK" : "DEAD")} {site.AvgMbs:F2}MB/s | Img:{(img.Ok ? "OK" : "DEAD")} {img.AvgMbs:F2}MB/s | Vid:{(vid.Ok ? "OK" : "DEAD")} {vid.AvgMbs:F2}MB/s]");
                            UpdateTabSummary(runTab, LocalizationService.Format("Summary_SpeedFmt", speedOkCount, deadCount));
                            RefreshAfterMeasurementUpdate(runTab);
                            break;
                        }

                    case "TELEGRAM":
                        {
                            string logTs = DateTime.Now.ToString("HH:mm:ss");
                            string linePrefix = $"[{i + 1}/{targetNodes.Count}] {node} -> ";
                            var logLine = AppendLog(linePrefix);
                            int hasThreadBreakdown = 0;

                            string tgStage = LocalizationService.Get("Stage_TgConnecting");
                            var row = new MeasureResult(nodeIndex, node, statusMeasuring, "-", "-", null, "-", null, null, null, null, tgStage);
                            runTab.Results.Add(row);
                            ScrollActiveRunRowIntoView(runTab, row);
                            SetTimerTarget(row, tgStage);

                            double? liveTgLatencyMs = null;
                            string liveExitRegion = "-";
                            string liveDcPrefix = "";

                            var regionTask = Task.Run(async () =>
                            {
                                string reg = await NetworkProbeService.LookupNodeExitCountryAsync(checkClient, ct).ConfigureAwait(false);
                                if (reg != "-")
                                {
                                    Volatile.Write(ref liveExitRegion, reg);
                                    _ = Dispatcher.InvokeAsync(() =>
                                    {
                                        if (!IsNodeActive()) return;
                                        string dc = Volatile.Read(ref liveDcPrefix);
                                        row.RegionCode = !string.IsNullOrEmpty(dc) ? $"{dc} ({reg})" : reg;
                                    });
                                }
                                return reg;
                            }, CancellationToken.None);

                            var tg = await TelegramSpeedService.MeasureMediaAsync(
                                tgConfig!.ApiId, tgConfig.ApiHash, tgConfig.Phone, targetUrl,
                                SettingsService.ToolsDir, LocalMihomoService.LocalProxyPort,
                                (t, m, isPwd) => Dispatcher.Invoke(() => TelegramSetupDialog.PromptText(this, t, m, isPwd)),
                                ct,
                                status =>
                                {
                                    if (Volatile.Read(ref hasThreadBreakdown) == 0)
                                        UpdateLogSuffix(logLine, $"{modeLabel} ... {status}", IsNodeActive);
                                    _ = Dispatcher.InvokeAsync(() =>
                                    {
                                        if (IsNodeActive() && row.Status == statusMeasuring)
                                            SetTimerTarget(row, status);
                                    });
                                },
                                apiClient: api,
                                localApiPort: LocalMihomoService.LocalApiPort,
                                nodeName: node,
                                onProgress: (avg, peak, mb) =>
                                {
                                    if (Volatile.Read(ref hasThreadBreakdown) == 0)
                                        UpdateLogSuffix(logLine, $"{modeLabel} ... {avg:F2} MB/s ({mb:F1} MB)", IsNodeActive);
                                    _ = Dispatcher.InvokeAsync(() =>
                                    {
                                        if (IsNodeActive() && row.Status == statusMeasuring)
                                            ApplyProgress(row, avg, peak, mb);
                                    });
                                },
                                onThreadsProgress: (threads, sumSpeedMbs, totalMb) =>
                                {
                                    Volatile.Write(ref hasThreadBreakdown, 1);
                                    var lines = new List<string>(threads.Count + 1);
                                    for (int t = 0; t < threads.Count; t++)
                                    {
                                        var th = threads[t];
                                        string body = $"スレッド{th.ThreadNo}: {modeLabel} ... {th.SpeedMbs:F2} MB/s";
                                        lines.Add(t == 0 ? body : $"[{logTs}] {linePrefix}{body}");
                                    }
                                    lines.Add($"[{logTs}] {linePrefix}合計: {modeLabel} ... {sumSpeedMbs:F2} MB/s ({totalMb:F1}MB)");
                                    UpdateLogSuffix(logLine, string.Join(Environment.NewLine, lines), IsNodeActive);
                                },
                                onDestIpDetected: (destV4, destV4Host, destV6, destV6Host) =>
                                {
                                    _ = Dispatcher.InvokeAsync(() =>
                                    {
                                        if (!IsNodeActive() || row.Status != statusMeasuring) return;
                                        if (destV4 != "-")
                                        {
                                            row.Ipv4 = destV4;
                                            row.Ipv4Host = destV4Host;
                                            if (liveTgLatencyMs.HasValue) row.Ipv4LatencyMs = liveTgLatencyMs.Value;
                                            UpdateNodeIpBadges(node, destV4, null);
                                        }
                                        if (destV6 != "-")
                                        {
                                            row.Ipv6 = destV6;
                                            row.Ipv6Host = destV6Host;
                                            if (liveTgLatencyMs.HasValue) row.Ipv6LatencyMs = liveTgLatencyMs.Value;
                                            UpdateNodeIpBadges(node, null, destV6);
                                        }

                                        string hostSample = destV4Host != "-" ? destV4Host : destV6Host;
                                        if (hostSample.StartsWith("Telegram DC", StringComparison.Ordinal))
                                        {
                                            string dcShort = hostSample["Telegram ".Length..];
                                            Volatile.Write(ref liveDcPrefix, dcShort);
                                            string reg = Volatile.Read(ref liveExitRegion);
                                            row.RegionCode = reg != "-" ? $"{dcShort} ({reg})" : dcShort;
                                        }
                                    });
                                },
                                onLatencyDetected: latencyMs =>
                                {
                                    liveTgLatencyMs = latencyMs;
                                    _ = Dispatcher.InvokeAsync(() =>
                                    {
                                        if (!IsNodeActive() || row.Status != statusMeasuring) return;
                                        if (row.Ipv4 != "-") row.Ipv4LatencyMs = latencyMs;
                                        if (row.Ipv6 != "-") row.Ipv6LatencyMs = latencyMs;
                                        if (row.Ipv4 == "-" && row.Ipv6 == "-")
                                        {
                                            if (SettingsService.MeasureIpMode == "IPV6") row.Ipv6LatencyMs = latencyMs;
                                            else row.Ipv4LatencyMs = latencyMs;
                                        }
                                    });
                                });

                            Volatile.Write(ref nodeRunActive, 0);
                            SetTimerTarget(null, "");
                            if (tg.Ok)
                            {
                                speedOkCount++;
                                string exitRegion = await regionTask;

                                row.Ipv4 = tg.DestIpv4;
                                row.Ipv4Host = tg.DestIpv4Host;
                                row.Ipv6 = tg.DestIpv6;
                                row.Ipv6Host = tg.DestIpv6Host;
                                row.Ipv4LatencyMs = tg.DestIpv4 != "-" ? Math.Round(tg.LatencySec * 1000, 0) : null;
                                row.Ipv6LatencyMs = tg.DestIpv6 != "-" ? Math.Round(tg.LatencySec * 1000, 0) : null;
                                UpdateNodeIpBadges(node, row.Ipv4, row.Ipv6);

                                string dcLabel = tg.DcId > 0 ? $"DC{tg.DcId}" : "DC?";
                                string streamPart = tg.ActiveStreams > 0 ? $" x{tg.ActiveStreams}" : "";
                                string protoTag = tg.MeasuredIpVersion is "IPv4" or "IPv6" or "IPv4+IPv6"
                                    ? $"[{tg.MeasuredIpVersion}{streamPart}] "
                                    : "";

                                row.Status = "OK";
                                row.RegionCode = exitRegion != "-" ? $"{dcLabel} ({exitRegion})" : dcLabel;
                                row.AvgSpeed = tg.AvgMbs;
                                row.PeakSpeed = tg.PeakMbs;
                                row.TotalMb = tg.TotalMb;
                                string tgTraffic = RegionMatcher.FormatDetailTraffic(tg.TotalMb, node, "F1");
                                row.Detail = $"{protoTag}{dcLabel} | {tgTraffic} | 接続 {tg.LatencySec:F2}s";
                                var ipTag = FormatIpLogTag(row.Ipv4, row.Ipv6);
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [OK]{ipTag} Avg {tg.AvgMbs:F2} MB/s | Peak {tg.PeakMbs:F2} MB/s ({row.Detail})");
                            }
                            else
                            {
                                deadCount++;
                                row.Status = "DEAD";
                                row.AvgSpeed = row.PeakSpeed = row.TotalMb = null;
                                row.Detail = tg.ErrorDetail;
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [DEAD] {tg.ErrorDetail}");
                            }
                            UpdateTabSummary(runTab, LocalizationService.Format("Summary_SpeedFmt", speedOkCount, deadCount));
                            RefreshAfterMeasurementUpdate(runTab);
                            break;
                        }

                    case "GOOGLE_SPEED":
                        {
                            LblStatus.Content = LocalizationService.Format("Status_GoogleNode", i + 1, targetNodes.Count, node);
                            var logLine = AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> {modeLabel} ... ");

                            string gStage = LocalizationService.Get("Stage_GoogleMeasuring");
                            var row = new MeasureResult(nodeIndex, node, statusMeasuring, "-", "-", null, "-", null, null, null, null, gStage);
                            runTab.Results.Add(row);
                            ScrollActiveRunRowIntoView(runTab, row);
                            SetTimerTarget(row, gStage);

                            UpdateLogSuffix(logLine, LocalizationService.Get("Log_GoogleProbing"));
                            string probeUrl = string.IsNullOrWhiteSpace(targetUrl) ? DefaultGoogleSpeedUrl : targetUrl;
                            bool isDefaultGoogle = string.IsNullOrWhiteSpace(probeUrl)
                                || probeUrl.Trim().TrimEnd('/').Equals("https://www.google.com", StringComparison.OrdinalIgnoreCase);
                            string fallbackGoogleHost = isDefaultGoogle
                                ? "dl.google.com"
                                : (Uri.TryCreate(probeUrl.Trim(), UriKind.Absolute, out var gu) ? gu.Host : "-");

                            var gTask = SpeedTestService.MeasureGoogleSpeedAsync(
                                speedClient, probeUrl, node, ct,
                                onProgress: (avg, peak, mb) =>
                                    _ = Dispatcher.InvokeAsync(() =>
                                    {
                                        if (IsNodeActive() && row.Status == statusMeasuring)
                                            ApplyProgress(row, avg, peak, mb);
                                    }),
                                onEndpointDetected: (ver, ip, host, ttfbMs) =>
                                    ApplyEndpointImmediate(row, ver, ip, host == "-" ? fallbackGoogleHost : host, ttfbMs, IsNodeActive));
                            var regionTask = LookupAndApplyRegionImmediateAsync(checkClient, row, ct);
                            await Task.WhenAll(gTask, regionTask);

                            var gSpeed = gTask.Result;
                            string exitRegion = regionTask.Result;

                            Volatile.Write(ref nodeRunActive, 0);
                            SetTimerTarget(null, "");
                            if (!gSpeed.Ok)
                            {
                                deadCount++;
                                row.Status = "DEAD";
                                row.AvgSpeed = row.PeakSpeed = row.TotalMb = null;
                                row.Detail = gSpeed.Detail;
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [DEAD] {gSpeed.Detail}");
                            }
                            else
                            {
                                speedOkCount++;
                                string measuredIpVer = gSpeed.IpVersion is "IPv4" or "IPv6"
                                    ? gSpeed.IpVersion
                                    : (SettingsService.MeasureIpMode == "IPV6" ? "IPv6" : "IPv4");
                                string measuredIp = !string.IsNullOrWhiteSpace(gSpeed.IpAddress) && gSpeed.IpAddress != "-"
                                    ? gSpeed.IpAddress
                                    : (measuredIpVer == "IPv6" ? row.Ipv6 : row.Ipv4);
                                string measuredHost = !string.IsNullOrWhiteSpace(gSpeed.Host) && gSpeed.Host != "-"
                                    ? gSpeed.Host
                                    : fallbackGoogleHost;

                                row.Status = "OK";
                                if (exitRegion != "-") row.RegionCode = exitRegion;
                                ApplyFinalSingleIp(row, measuredIpVer, measuredIp, measuredHost, gSpeed.AvgLatencyMs > 0 ? gSpeed.AvgLatencyMs : null);
                                UpdateNodeIpBadges(node, row.Ipv4, row.Ipv6);
                                row.AvgSpeed = gSpeed.AvgMbs;
                                row.PeakSpeed = gSpeed.PeakMbs;
                                row.TotalMb = gSpeed.TotalMb;
                                row.Detail = $"{FormatMeasuredIpTag(measuredIpVer)}{gSpeed.Detail}";
                                var ipTag = FormatIpLogTag(row.Ipv4, row.Ipv6);
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [OK]{ipTag} Avg {gSpeed.AvgMbs:F2} MB/s | Peak {gSpeed.PeakMbs:F2} MB/s ({row.Detail})");
                            }
                            UpdateTabSummary(runTab, LocalizationService.Format("Summary_SpeedFmt", speedOkCount, deadCount));
                            RefreshAfterMeasurementUpdate(runTab);
                            break;
                        }
                }
            }
            finally
            {
                Volatile.Write(ref nodeRunActive, 0);
                timerCts.Cancel();
                try { await elapsedTimerTask; } catch { }
            }
        }

        LblStatus.Content = LocalizationService.Get("Status_Ready");
        AppendLog(FormatCompletionLog(LocalizationService.Get("Log_AllTestsDone"), runTab.Results));
    }

    private void ApplyEndpointImmediate(
        MeasureResult row,
        string ver,
        string ip,
        string host,
        double? latencyMs = null,
        Func<bool>? isActive = null)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (isActive != null && !isActive()) return;
            if (ver == "IPv4")
            {
                if (!string.IsNullOrWhiteSpace(ip) && ip != "-")
                {
                    row.Ipv4 = ip;
                    UpdateNodeIpBadges(row.Node, ip, null);
                }
                if (!string.IsNullOrWhiteSpace(host) && host != "-")
                    row.Ipv4Host = host;
                if (latencyMs is > 0)
                    row.Ipv4LatencyMs = Math.Round(latencyMs.Value, 0);
            }
            else if (ver == "IPv6")
            {
                if (!string.IsNullOrWhiteSpace(ip) && ip != "-")
                {
                    row.Ipv6 = ip;
                    UpdateNodeIpBadges(row.Node, null, ip);
                }
                if (!string.IsNullOrWhiteSpace(host) && host != "-")
                    row.Ipv6Host = host;
                if (latencyMs is > 0)
                    row.Ipv6LatencyMs = Math.Round(latencyMs.Value, 0);
            }
        });
    }

    private async Task<string> LookupAndApplyRegionImmediateAsync(HttpClient checkClient, MeasureResult row, CancellationToken ct)
    {
        string region = await NetworkProbeService.LookupNodeExitCountryAsync(checkClient, ct).ConfigureAwait(false);
        if (region != "-")
        {
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (row.RegionCode == "-")
                    row.RegionCode = region;
            });
        }
        return region;
    }

    private static void ApplyFinalSingleIp(MeasureResult row, string ipVersion, string ipAddress, string host, double? latencyMs)
    {
        row.Ipv4 = ipVersion == "IPv4" ? ipAddress : "-";
        row.Ipv4Host = ipVersion == "IPv4" ? host : "-";
        row.Ipv4LatencyMs = ipVersion == "IPv4" ? latencyMs : null;
        row.Ipv6 = ipVersion == "IPv6" ? ipAddress : "-";
        row.Ipv6Host = ipVersion == "IPv6" ? host : "-";
        row.Ipv6LatencyMs = ipVersion == "IPv6" ? latencyMs : null;
    }

    private static string FormatIpLogTag(string ipv4, string ipv6)
        => SettingsService.MeasureIpMode switch
        {
            "IPV4" => $" [v4:{ipv4}]",
            "IPV6" => $" [v6:{ipv6}]",
            _ => $" [v4:{ipv4} / v6:{ipv6}]"
        };

    private static void ApplyProgress(MeasureResult row, double avg, double peak, double mb)
    {
        row.AvgSpeed = avg > 0 ? avg : null;
        row.PeakSpeed = peak > 0 ? peak : null;
        row.TotalMb = mb > 0 ? mb : null;
    }

    private static void ApplyTwitterTierFinal(MeasureResult row, TwitterTierMetric metric, bool updateIp)
    {
        row.Status = metric.Ok ? "OK" : "DEAD";
        if (updateIp)
        {
            string v4 = metric.Ipv4 != "-" ? metric.Ipv4 : (metric.Ok && metric.IpVersion == "IPv4" ? metric.IpAddress : "-");
            string v6 = metric.Ipv6 != "-" ? metric.Ipv6 : (metric.Ok && metric.IpVersion == "IPv6" ? metric.IpAddress : "-");

            row.Ipv4 = metric.Ok ? v4 : "-";
            row.Ipv4Host = metric.Ok && (v4 != "-" || metric.IpVersion == "IPv4") ? metric.Host : "-";
            row.Ipv4LatencyMs = metric.Ok && (v4 != "-" || metric.IpVersion == "IPv4") ? metric.TtfbMs : null;

            row.Ipv6 = metric.Ok ? v6 : "-";
            row.Ipv6Host = metric.Ok && (v6 != "-" || metric.IpVersion == "IPv6") ? metric.Host : "-";
            row.Ipv6LatencyMs = metric.Ok && (v6 != "-" || metric.IpVersion == "IPv6") ? metric.TtfbMs : null;
        }
        row.AvgSpeed = metric.Ok && metric.AvgMbs > 0 ? metric.AvgMbs : null;
        row.PeakSpeed = metric.Ok && metric.PeakMbs > 0 ? metric.PeakMbs : null;
        row.TotalMb = metric.Ok && metric.TotalMb > 0 ? metric.TotalMb : null;
        row.Detail = metric.Ok ? $"{FormatMeasuredIpTag(metric.IpVersion)}{metric.Detail}" : metric.Detail;
    }

    private static string FormatMeasuredIpTag(string? ipVersion)
        => ipVersion is "IPv4" or "IPv6" ? $"[{ipVersion}] " : "";

    private sealed class MeasuredIpTracker
    {
        private int _probing;
        private int _attempts;
        private string? _version;
        private string? _ip;
        private string? _host;

        public string? Version => Volatile.Read(ref _version);
        public string? Ip => Volatile.Read(ref _ip);
        public string? Host => Volatile.Read(ref _host);

        public void TryProbeAsync(
            HttpClient api,
            string node,
            CancellationToken ct,
            HttpClient? proxyClient = null,
            string? expectedHost = null,
            Action<string, string, string>? onDetected = null)
        {
            if (Version != null || _attempts >= 3) return;
            if (Interlocked.CompareExchange(ref _probing, 1, 0) != 0) return;
            Interlocked.Increment(ref _attempts);

            _ = Task.Run(async () =>
            {
                try
                {
                    var info = await NetworkProbeService.DetectTestedIpInfoAsync(
                        api, LocalMihomoService.LocalApiPort, node, ct,
                        proxyClient: proxyClient, expectedHost: expectedHost).ConfigureAwait(false);
                    if (info.IpVersion is "IPv4" or "IPv6" && !string.IsNullOrWhiteSpace(info.IpAddress) && info.IpAddress != "-")
                    {
                        string host = string.IsNullOrWhiteSpace(info.Host) ? "-" : info.Host;
                        Interlocked.CompareExchange(ref _ip, info.IpAddress, null);
                        Interlocked.CompareExchange(ref _host, host, null);
                        if (Interlocked.CompareExchange(ref _version, info.IpVersion, null) == null)
                            onDetected?.Invoke(info.IpVersion, info.IpAddress, host);
                    }
                }
                catch { }
                finally
                {
                    Volatile.Write(ref _probing, 0);
                }
            }, CancellationToken.None);
        }
    }
}

