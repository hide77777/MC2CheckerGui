using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using MC2CheckerGui.Services.Measurement;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace MC2CheckerGui;

/// <summary>サブスクリプション管理・プロファイルカード操作・各テストモードの実行制御。</summary>
public partial class MainWindow
{
    /// <summary>新規プロファイルを URL からインポートする（URL は即クリアしログにも出力しない）。</summary>
    private async void BtnLoadSub_Click(object sender, RoutedEventArgs e)
    {
        var subUrl = TxtSubUrl.Text.Trim();
        if (string.IsNullOrEmpty(subUrl))
        {
            if (_activeProfile != null)
            {
                await ActivateProfileAsync(_activeProfile, forceUpdate: false);
                return;
            }
            WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_MissingSubUrl"), "Info", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        TxtSubUrl.Clear();

        var existing = _profiles.FirstOrDefault(p => string.Equals(p.Url, subUrl, StringComparison.Ordinal));
        if (existing != null)
        {
            await ActivateProfileAsync(existing, forceUpdate: true);
            return;
        }

        var profile = new SubscriptionProfile
        {
            Name = $"Profile {_profiles.Count + 1}",
            Url = subUrl
        };
        _profiles.Add(profile);
        await ActivateProfileAsync(profile, forceUpdate: true);
    }

    /// <summary>保存されているすべてのプロファイルを一括更新する。</summary>
    private async void BtnUpdateSub_Click(object sender, RoutedEventArgs e)
    {
        if (_profiles.Count == 0)
        {
            WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_MissingSubUrl"), "Info", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SetUiBusy(true);
        try
        {
            Directory.CreateDirectory(SettingsService.YamlCacheDir);
            foreach (var profile in _profiles.ToList())
            {
                await UpdateSingleProfileFileAsync(profile);
            }
            SaveSettings();

            if (_activeProfile != null && _profiles.Contains(_activeProfile))
            {
                await LoadProfileIntoMihomoAsync(_activeProfile, loadedFromCache: false, isUpdate: true);
            }
        }
        catch (Exception ex)
        {
            LblStatus.Content = LocalizationService.Get("Status_LoadError");
            AppendLog(LocalizationService.Format("Log_SubLoadErrorFmt", ex.Message));
            WindowCenteredDialog.Show(this, LocalizationService.Format("Log_SubLoadErrorFmt", ex.Message), "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetUiBusy(false);
            UpdateSelectedCount();
        }
    }

    /// <summary>プロファイルカードクリックでアクティブ切替＆ノード読込。</summary>
    private async void ProfileCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isBusy) return;
        if (sender is FrameworkElement { DataContext: SubscriptionProfile profile })
        {
            await ActivateProfileAsync(profile, forceUpdate: false);
        }
    }

    /// <summary>カード右側の回転アイコンクリックで対象プロファイルのみ更新。</summary>
    private async void ProfileCardUpdate_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_isBusy) return;

        SubscriptionProfile? profile = sender switch
        {
            MenuItem { CommandParameter: SubscriptionProfile p } => p,
            Button { CommandParameter: SubscriptionProfile p } => p,
            FrameworkElement { DataContext: SubscriptionProfile p } => p,
            _ => null
        };
        if (profile == null) return;

        SetUiBusy(true);
        try
        {
            await UpdateSingleProfileFileAsync(profile);
            SaveSettings();
            if (ReferenceEquals(profile, _activeProfile))
            {
                await LoadProfileIntoMihomoAsync(profile, loadedFromCache: false, isUpdate: true);
            }
        }
        catch (Exception ex)
        {
            LblStatus.Content = LocalizationService.Get("Status_LoadError");
            AppendLog(LocalizationService.Format("Log_SubLoadErrorFmt", ex.Message));
            WindowCenteredDialog.Show(this, LocalizationService.Format("Log_SubLoadErrorFmt", ex.Message), "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetUiBusy(false);
            UpdateSelectedCount();
        }
    }

    /// <summary>右クリックメニューからプロファイルを削除する。</summary>
    private void ProfileCardDelete_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_isBusy) return;
        if (sender is MenuItem { CommandParameter: SubscriptionProfile profile })
        {
            bool wasActive = ReferenceEquals(profile, _activeProfile);
            _profiles.Remove(profile);
            if (wasActive)
            {
                _activeProfile = null;
                _mihomo.Stop();
                foreach (var old in _nodes) old.PropertyChanged -= NodeItem_PropertyChanged;
                _nodes.Clear();
                _nodesView?.Refresh();
                UpdateSelectedCount();
            }
            SaveSettings();
        }
    }

    private async Task ActivateProfileAsync(SubscriptionProfile profile, bool forceUpdate)
    {
        SetUiBusy(true);
        try
        {
            foreach (var p in _profiles) p.IsSelected = ReferenceEquals(p, profile);
            _activeProfile = profile;

            Directory.CreateDirectory(SettingsService.YamlCacheDir);
            var cachedYamlPath = SettingsService.GetCachedYamlPath(profile.Url);
            bool loadedFromCache = !forceUpdate && File.Exists(cachedYamlPath);

            if (!loadedFromCache)
            {
                await UpdateSingleProfileFileAsync(profile);
            }

            SaveSettings();
            await LoadProfileIntoMihomoAsync(profile, loadedFromCache, isUpdate: forceUpdate);
        }
        catch (Exception ex)
        {
            _mihomo.Stop();
            LblStatus.Content = LocalizationService.Get("Status_LoadError");
            AppendLog(LocalizationService.Format("Log_SubLoadErrorFmt", ex.Message));
            WindowCenteredDialog.Show(this, LocalizationService.Format("Log_SubLoadErrorFmt", ex.Message), "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetUiBusy(false);
            UpdateSelectedCount();
        }
    }

    private async Task UpdateSingleProfileFileAsync(SubscriptionProfile profile)
    {
        profile.IsUpdating = true;
        try
        {
            Directory.CreateDirectory(SettingsService.YamlCacheDir);
            LblStatus.Content = LocalizationService.Get("Status_UpdatingSub");
            AppendLog(LocalizationService.Format("Log_DownloadSubscription", profile.Name));

            var dl = await LocalMihomoService.DownloadSubscriptionAsync(profile.Url);
            if (!string.IsNullOrWhiteSpace(dl.ProfileName)) profile.Name = dl.ProfileName;
            profile.UploadBytes = dl.UploadBytes;
            profile.DownloadBytes = dl.DownloadBytes;
            profile.TotalBytes = dl.TotalBytes;
            profile.ExpireUnix = dl.ExpireUnix;
            profile.LastUpdated = DateTime.Now;

            var cachedYamlPath = SettingsService.GetCachedYamlPath(profile.Url);
            await File.WriteAllBytesAsync(cachedYamlPath, dl.Content);
            AppendLog(LocalizationService.Format("Log_SubscriptionDownloaded", profile.Name, dl.Content.Length / 1024.0));
        }
        finally
        {
            profile.IsUpdating = false;
        }
    }

    private async Task LoadProfileIntoMihomoAsync(SubscriptionProfile profile, bool loadedFromCache, bool isUpdate)
    {
        foreach (var old in _nodes) old.PropertyChanged -= NodeItem_PropertyChanged;
        _nodes.Clear();
        UpdateSelectedCount();

        var mihomoPath = ToolDownloadService.ResolveExecutablePath(TxtMihomoPath.Text.Trim());
        if (mihomoPath == null)
        {
            AppendLog(LocalizationService.Get("Log_AutoDownloadMihomo"));
            mihomoPath = await ToolDownloadService.DownloadLatestMihomoAsync(
                s => Dispatcher.InvokeAsync(() => LblStatus.Content = s).Task,
                l => Dispatcher.InvokeAsync(() => AppendLog(l)).Task,
                CancellationToken.None);
            TxtMihomoPath.Text = mihomoPath;
            RefreshToolsUpdatedDisplay();
        }

        var cachedYamlPath = SettingsService.GetCachedYamlPath(profile.Url);
        byte[] subBytes = await File.ReadAllBytesAsync(cachedYamlPath);
        if (loadedFromCache)
        {
            var lastWrite = File.GetLastWriteTime(cachedYamlPath);
            if (!profile.LastUpdated.HasValue) profile.LastUpdated = lastWrite;
            LblStatus.Content = LocalizationService.Get("Status_LoadingLocalYaml");
            AppendLog(LocalizationService.Format("Log_LocalYamlLoaded",
                profile.Name, subBytes.Length / 1024.0, $"{lastWrite:yyyy-MM-dd HH:mm:ss}"));
        }

        LblStatus.Content = LocalizationService.Get("Status_StartingMihomo");
        var rawNodes = await _mihomo.StartAndFetchNodesAsync(mihomoPath, subBytes, TimeSpan.FromSeconds(10));

        int candidateCount = 0, excludedCount = 0;
        var builtNodes = new List<NodeItem>(rawNodes.Count);
        foreach (var name in rawNodes)
        {
            if (name is "DIRECT" or "REJECT" or "GLOBAL") continue;
            candidateCount++;
            if (RegionMatcher.IsExcludedInfoNode(name))
            {
                excludedCount++;
                continue;
            }
            builtNodes.Add(new NodeItem(builtNodes.Count + 1, name, isSelected: true));
        }

        var savedSet = profile.SelectedNodes != null
            ? new System.Collections.Generic.HashSet<string>(profile.SelectedNodes, StringComparer.Ordinal)
            : null;

        _suppressSelectionUpdate = true;
        foreach (var n in _nodes) n.PropertyChanged -= NodeItem_PropertyChanged;
        _nodes.Clear();
        foreach (var item in builtNodes)
        {
            item.IsSelected = savedSet == null || savedSet.Contains(item.Name);
            item.PropertyChanged += NodeItem_PropertyChanged;
            _nodes.Add(item);
        }
        _suppressSelectionUpdate = false;
        SyncActiveProfileSelectedNodes();
        _nodesView?.Refresh();
        SyncAllResultsFromNodeList();
        SyncNodeIpv6BadgesFromResults();

        if (ActiveResults.Count > 0 &&
            (!string.IsNullOrWhiteSpace(TxtResultFilter?.Text) || !string.IsNullOrWhiteSpace(TxtResultExclude?.Text)))
        {
            FlushResultFilterAndSyncSelection();
        }

        var sourceLabel = LocalizationService.Get(loadedFromCache ? "Source_LocalYaml" : (isUpdate ? "Source_Updated" : "Source_Downloaded"));
        LblStatus.Content = LocalizationService.Format("Status_LoadedFmt", sourceLabel, _nodes.Count);
        AppendLog(LocalizationService.Format("Log_NodesLoaded", $"{profile.Name} / {sourceLabel}", candidateCount - excludedCount, excludedCount));
    }

    private async void BtnStart_Click(object sender, RoutedEventArgs e)
    {
        if (!_mihomo.IsRunning)
        {
            WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_NoSubLoaded"), "Info", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var targetNodes = GetVisibleNodes().Where(n => n.IsSelected).Select(n => (n.Index, n.Name)).ToList();
        if (targetNodes.Count == 0)
        {
            WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_NoNodeSelected"), "Info", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var modeItem = (ComboBoxItem)CmbTestMode.SelectedItem;
        var mode = modeItem.Tag?.ToString() ?? "YT_REGION";
        var modeLabel = modeItem.Content?.ToString() ?? mode;
        var targetUrl = TxtTargetUrl.Text.Trim();

        if (mode is "YT_BOTH" or "GITHUB" or "CLOUDFLARE" or "CUSTOM_URL" && string.IsNullOrEmpty(targetUrl))
        {
            WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_MissingTargetUrl"), "Info", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var runTab = PrepareTabForNewMeasurement(mode, modeLabel, targetUrl);
        _runningTab = runTab;

        SetRunningState(true);
        _pauseEvent.Set();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        try
        {
            string? ytdlpPath = null;
            if (mode == "YT_BOTH")
            {
                ytdlpPath = ToolDownloadService.ResolveYtDlpExecutablePath(TxtYtDlpPath.Text.Trim());
                if (ytdlpPath == null)
                {
                    AppendLog(LocalizationService.Get("Log_AutoDownloadYtDlp"));
                    ytdlpPath = await ToolDownloadService.DownloadLatestYtDlpAsync(
                        s => Dispatcher.InvokeAsync(() => LblStatus.Content = s).Task,
                        l => Dispatcher.InvokeAsync(() => AppendLog(l)).Task,
                        ct);
                    TxtYtDlpPath.Text = ytdlpPath;
                    RefreshToolsUpdatedDisplay();
                }
            }

            using var api = _mihomo.CreateApiClient();
            AppendLog(LocalizationService.Format("Log_TestStartedFmt", modeLabel, targetNodes.Count));

            if (mode is "YT_REGION" or "GEMINI" or "PING_204")
            {
                await RunParallelChecksAsync(api, runTab, mode, modeLabel, targetNodes, ct);
                return;
            }

            await RunSpeedTestsAsync(api, runTab, mode, modeLabel, targetUrl, ytdlpPath, targetNodes, ct);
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
            _runningTab = null;
            SaveTabsSession();
            _cts?.Dispose();
            _cts = null;
            SetRunningState(false);
            UpdateSelectedCount();
        }
    }

    private async Task RunParallelChecksAsync(
        HttpClient api,
        ResultTabItem runTab,
        string mode,
        string modeLabel,
        List<(int Index, string Name)> targetNodes,
        CancellationToken ct)
    {
        const int concurrency = LocalMihomoService.RegionCheckConcurrency;
        AppendLog(LocalizationService.Format("Log_ParallelRunningFmt", concurrency, modeLabel));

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
                await Task.Run(() => _pauseEvent.Wait(ct), ct);
                await sem.WaitAsync(ct);
                if (!slotQueue.TryDequeue(out int slot)) slot = 0;

                try
                {
                    await Task.Run(() => _pauseEvent.Wait(ct), ct);
                    ct.ThrowIfCancellationRequested();
                    string groupName = $"{LocalMihomoService.TestGroupName}_{slot}";
                    if (!await LocalMihomoService.SwitchNodeAsync(api, groupName, item.Name, ct))
                    {
                        _ = Dispatcher.InvokeAsync(() => AppendLog(LocalizationService.Format("Log_SwitchFailedFmt", item.Name)));
                        return;
                    }

                    await Task.Delay(30, ct);
                    var client = workerClients[slot];

                    if (mode == "PING_204")
                    {
                        var ping = await CheckNodeByIpModeAsync(client, ct);
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (ping.Status == "OK") okCount++; else deadCount++;
                            int done = Interlocked.Increment(ref completed);
                            LblStatus.Content = LocalizationService.Format("Status_ParallelPing", done, targetNodes.Count);
                            runTab.Results.Add(new MeasureResult(item.Index, item.Name, ping.Status, "-", ping.Ipv4, ping.Ipv4Ms, ping.Ipv6, ping.Ipv6Ms, null, null, ping.TotalMb > 0 ? ping.TotalMb : null, ping.Detail));
                            UpdateNodeIpBadges(item.Name, ping.Ipv4, ping.Ipv6);
                            var ipTag = ping.Status == "DEAD" ? "" : FormatIpLogTag(ping.Ipv4, ping.Ipv6);
                            AppendLog($"[{done}/{targetNodes.Count}] {item.Name} -> [{ping.Status}]{ipTag} {ping.Detail}");
                            UpdateTabSummary(runTab, LocalizationService.Format("Summary_PingFmt", okCount, deadCount));
                        });
                    }
                    else
                    {
                        var probeTask = mode == "YT_REGION"
                            ? NetworkProbeService.CheckYouTubeRegionAsync(client, DefaultYtRegionUrl, ct)
                            : NetworkProbeService.CheckGeminiUnlockAsync(client, DefaultGeminiUrl, ct);
                        var dualTask = CheckNodeByIpModeAsync(client, ct);
                        await Task.WhenAll(probeTask, dualTask);

                        var probe = probeTask.Result;
                        var dual = dualTask.Result;
                        double totalMb = Math.Round(probe.TotalMb + dual.TotalMb, 2);

                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (probe.Status == "OK") okCount++;
                            else if (probe.Status is "CN" or "NG") ngOrCnCount++;
                            else deadCount++;

                            int done = Interlocked.Increment(ref completed);
                            LblStatus.Content = LocalizationService.Format("Status_ParallelCheck", done, targetNodes.Count);
                            runTab.Results.Add(new MeasureResult(item.Index, item.Name, probe.Status, probe.Item2, dual.Ipv4, dual.Ipv4Ms, dual.Ipv6, dual.Ipv6Ms, null, null, totalMb > 0 ? totalMb : null, probe.Detail));
                            UpdateNodeIpBadges(item.Name, dual.Ipv4, dual.Ipv6);
                            var ipTag = probe.Status == "DEAD" ? "" : $" [v4:{dual.Ipv4} / v6:{dual.Ipv6}]";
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
        string? ytdlpPath,
        List<(int Index, string Name)> targetNodes,
        CancellationToken ct)
    {
        TelegramConfig? tgConfig = mode == "TELEGRAM" ? LoadOrPromptTelegramConfig() : null;
        if (mode == "TELEGRAM" && tgConfig == null) return;

        double timeoutSec = Math.Max(0.5, SettingsService.MeasureTimeoutMs / 1000.0);
        using var checkClient = LocalMihomoService.CreateProxyHttpClient(timeoutSec);
        using var speedClient = LocalMihomoService.CreateProxyHttpClient(MeasurementPatterns.DirectMaxTimeSeconds + 2);

        int okCount = 0, ngOrCnCount = 0, deadCount = 0, speedOkCount = 0;
        string statusMeasuring = LocalizationService.Get("Status_Measuring");
        string statusWaiting = LocalizationService.Get("Status_Waiting");

        for (int i = 0; i < targetNodes.Count; i++)
        {
            await Task.Run(() => _pauseEvent.Wait(ct), ct);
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
            MeasureResult? activeTimerRow = null;
            string activeBaseDetail = "";
            bool logLineActive = true;

            void SetTimerTarget(MeasureResult? targetRow, string baseDetail)
            {
                activeTimerRow = targetRow;
                activeBaseDetail = baseDetail;
                targetRow?.Detail = $"{baseDetail} ({(int)Math.Round(Stopwatch.GetElapsedTime(nodeStartTs).TotalSeconds)}s)";
            }

            var elapsedTimerTask = Task.Run(async () =>
            {
                using var periodicTimer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                try
                {
                    while (await periodicTimer.WaitForNextTickAsync(timerCts.Token).ConfigureAwait(false))
                    {
                        var target = activeTimerRow;
                        var text = activeBaseDetail;
                        if (target == null) continue;
                        int sec = (int)Math.Round(Stopwatch.GetElapsedTime(nodeStartTs).TotalSeconds);
                        _ = Dispatcher.InvokeAsync(() =>
                        {
                            if (target.Status == statusMeasuring)
                                target.Detail = $"{text} ({sec}s)";
                        });
                    }
                }
                catch { }
            }, timerCts.Token);

            try
            {
                switch (mode)
                {
                    case "YT_BOTH":
                        {
                            LblStatus.Content = LocalizationService.Format("Status_YtSpeedNode", i + 1, targetNodes.Count, node);
                            AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> (1/2) ... ");
                            int logPos = TxtLog.Text.TrimEnd('\r', '\n').Length;

                            string initStage = LocalizationService.Get("Stage_YtDlpStarting");
                            var row = new MeasureResult(nodeIndex, node, statusMeasuring, "-", "-", null, "-", null, null, null, null, initStage);
                            runTab.Results.Add(row);
                            if (ReferenceEquals(_activeResultTab, runTab)) GridResults.ScrollIntoView(row);
                            SetTimerTarget(row, initStage);

                            var spd = await SpeedTestService.MeasureYtDlpBurstAsync(
                                ytdlpPath!, LocalMihomoService.LocalProxyPort, targetUrl, ct,
                                onProgress: (curMbs, curMb, elapsed) =>
                                {
                                    UpdateLogSuffix(logPos, $"{curMbs:F2} MB/s ({curMb:F1} MB / {elapsed:F1}s)", () => logLineActive);
                                    _ = Dispatcher.InvokeAsync(() =>
                                    {
                                        row.AvgSpeed = elapsed > 0.05 ? Math.Round(curMb / elapsed, 2) : curMbs;
                                        if (!row.PeakSpeed.HasValue || curMbs > row.PeakSpeed.Value) row.PeakSpeed = Math.Round(curMbs, 2);
                                        row.TotalMb = Math.Round(curMb, 1);
                                        SetTimerTarget(row, LocalizationService.Format("Stage_YtReceivingFmt", curMb));
                                    });
                                },
                                onStage: stage =>
                                {
                                    UpdateLogSuffix(logPos, stage, () => logLineActive);
                                    _ = Dispatcher.InvokeAsync(() => SetTimerTarget(row, stage));
                                });

                            logLineActive = false;
                            if (!spd.Ok)
                            {
                                UpdateLogSuffix(logPos, LocalizationService.Get("Log_Timeout"));
                                deadCount++;
                                SetTimerTarget(null, "");
                                row.Status = "DEAD";
                                row.AvgSpeed = row.PeakSpeed = row.TotalMb = null;
                                row.Detail = LocalizationService.Get("Detail_YtTimeout");
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [DEAD] {row.Detail}");
                                UpdateTabSummary(runTab, LocalizationService.Format("Summary_YtBothFmt", okCount, ngOrCnCount, deadCount, speedOkCount));
                                RefreshSortIfNeeded(runTab);
                                break;
                            }

                            UpdateLogSuffix(logPos, LocalizationService.Format("Log_SpeedDoneFmt", spd.AvgMbs, spd.TotalMb));
                            speedOkCount++;
                            row.AvgSpeed = Math.Round(spd.AvgMbs, 2);
                            row.PeakSpeed = Math.Round(spd.PeakMbs, 2);
                            row.TotalMb = Math.Round(spd.TotalMb, 1);
                            SetTimerTarget(row, LocalizationService.Get("Stage_YtCheckingRegion"));

                            LblStatus.Content = LocalizationService.Format("Status_YtRegionNode", i + 1, targetNodes.Count, node);
                            AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> (2/2) ... ");
                            int regLogPos = TxtLog.Text.TrimEnd('\r', '\n').Length;

                            var regTask = NetworkProbeService.CheckYouTubeRegionAsync(checkClient, DefaultYtRegionUrl, ct);
                            var dualTask = UpdateDualStackAsync(checkClient, row, ct);
                            await Task.WhenAll(regTask, dualTask);

                            var reg = regTask.Result;
                            var dual = dualTask.Result;
                            if (reg.Status == "OK") okCount++;
                            else if (reg.Status == "CN") ngOrCnCount++;
                            else deadCount++;

                            UpdateLogSuffix(regLogPos, LocalizationService.Format("Log_RegionDoneFmt", reg.Status));
                            double combinedMb = Math.Round(spd.TotalMb + reg.TotalMb + dual.TotalMb, 1);
                            SetTimerTarget(null, "");
                            row.Status = reg.Status;
                            row.RegionCode = reg.GlCode;
                            row.TotalMb = combinedMb;
                            row.Detail = $"{reg.Detail} | {combinedMb:F1}MB";

                            var ipTag = reg.Status == "DEAD" ? "" : $" [v4:{dual.Ipv4} / v6:{dual.Ipv6}]";
                            AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [{reg.Status}]{ipTag} Avg {spd.AvgMbs:F2} MB/s | Peak {spd.PeakMbs:F2} MB/s ({row.Detail})");
                            UpdateTabSummary(runTab, LocalizationService.Format("Summary_YtBothFmt", okCount, ngOrCnCount, deadCount, speedOkCount));
                            RefreshSortIfNeeded(runTab);
                            break;
                        }

                    case "GITHUB":
                    case "CLOUDFLARE":
                    case "CUSTOM_URL":
                        {
                            AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> {modeLabel} ... ");
                            int logPos = TxtLog.Text.TrimEnd('\r', '\n').Length;

                            string initStage = LocalizationService.Get("Stage_DirectDownloading");
                            var row = new MeasureResult(nodeIndex, node, statusMeasuring, "-", "-", null, "-", null, null, null, null, initStage);
                            runTab.Results.Add(row);
                            if (ReferenceEquals(_activeResultTab, runTab)) GridResults.ScrollIntoView(row);
                            SetTimerTarget(row, initStage);

                            long directStartTs = Stopwatch.GetTimestamp();
                            long maxBytes = mode == "GITHUB" ? GitHubMaxBytes : CloudflareMaxBytes;
                            var spd = await SpeedTestService.MeasureDirectDownloadAsync(
                                speedClient, api, LocalMihomoService.LocalApiPort, node, targetUrl, maxBytes, ct,
                                (curMbs, curMb) =>
                                {
                                    UpdateLogSuffix(logPos, $"{curMbs:F2} MB/s ({curMb:F1} MB)", () => logLineActive);
                                    _ = Dispatcher.InvokeAsync(() =>
                                    {
                                        double elapsed = Math.Max(Stopwatch.GetElapsedTime(directStartTs).TotalSeconds, 0.1);
                                        row.AvgSpeed = Math.Round(curMb / elapsed, 2);
                                        if (!row.PeakSpeed.HasValue || curMbs > row.PeakSpeed.Value) row.PeakSpeed = Math.Round(curMbs, 2);
                                        row.TotalMb = Math.Round(curMb, 1);
                                    });
                                });

                            logLineActive = false;
                            SetTimerTarget(null, "");
                            if (spd.Ok)
                            {
                                speedOkCount++;
                                row.Status = "OK";
                                row.Ipv4 = spd.IpVersion == "IPv4" ? spd.IpAddress : "-";
                                row.Ipv4LatencyMs = spd.IpVersion == "IPv4" ? Math.Round(spd.LatencySec * 1000, 0) : null;
                                row.Ipv6 = spd.IpVersion == "IPv6" ? spd.IpAddress : "-";
                                row.Ipv6LatencyMs = spd.IpVersion == "IPv6" ? Math.Round(spd.LatencySec * 1000, 0) : null;
                                UpdateNodeIpBadges(node, row.Ipv4, row.Ipv6);
                                row.AvgSpeed = spd.AvgMbs;
                                row.PeakSpeed = spd.PeakMbs;
                                row.TotalMb = spd.TotalMb;
                                row.Detail = $"TTFB {spd.LatencySec:F2}s / DL {spd.DlTimeSec:F2}s";
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [{spd.IpVersion}: {spd.IpAddress}] Avg {spd.AvgMbs:F2} MB/s (Peak {spd.PeakMbs:F2} MB/s)");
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
                            RefreshSortIfNeeded(runTab);
                            break;
                        }

                    case "TWITTER":
                        {
                            LblStatus.Content = LocalizationService.Format("Status_TwitterNode", i + 1, targetNodes.Count, node);
                            AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> {modeLabel} ... ");
                            int logPos = TxtLog.Text.TrimEnd('\r', '\n').Length;

                            string twStage = LocalizationService.Get("Stage_TwConnecting");
                            var siteRow = new MeasureResult(nodeIndex, node, statusMeasuring, "-", "-", null, "-", null, null, null, null, twStage, SubOrder: 0);
                            var imgRow = new MeasureResult(nodeIndex, LocalizationService.Get("Row_TwitterImg"), statusWaiting, "-", "-", null, "-", null, null, null, null, "-", SubOrder: 1);
                            var vidRow = new MeasureResult(nodeIndex, LocalizationService.Get("Row_TwitterVid"), statusWaiting, "-", "-", null, "-", null, null, null, null, "-", SubOrder: 2);

                            runTab.Results.Add(siteRow);
                            runTab.Results.Add(imgRow);
                            runTab.Results.Add(vidRow);
                            if (ReferenceEquals(_activeResultTab, runTab)) GridResults.ScrollIntoView(vidRow);
                            SetTimerTarget(siteRow, twStage);

                            UpdateLogSuffix(logPos, LocalizationService.Get("Log_TwitterProbing"));
                            string probeUrl = string.IsNullOrWhiteSpace(targetUrl) ? DefaultTwitterUrl : targetUrl;

                            var dualTask = UpdateDualStackAsync(checkClient, siteRow, ct);
                            var twTask = SpeedTestService.MeasureTwitterThreeTierAsync(
                                speedClient, api, LocalMihomoService.LocalApiPort, node, probeUrl, ct,
                                onSiteProgress: (avg, peak, mb) => _ = Dispatcher.InvokeAsync(() => ApplyProgress(siteRow, avg, peak, mb)),
                                onImgProgress: (avg, peak, mb) => _ = Dispatcher.InvokeAsync(() =>
                                {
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
                                    if (imgRow.Status == statusMeasuring)
                                    {
                                        imgRow.Status = "OK";
                                        imgRow.Detail = LocalizationService.Get("Stage_TwImgDone");
                                    }
                                    vidRow.Status = statusMeasuring;
                                    SetTimerTarget(vidRow, LocalizationService.Get("Stage_TwMeasuringVid"));
                                    ApplyProgress(vidRow, avg, peak, mb);
                                }));

                            await Task.WhenAll(twTask, dualTask);
                            var (site, img, vid) = twTask.Result;

                            SetTimerTarget(null, "");
                            if (site.Ok || img.Ok || vid.Ok) speedOkCount++; else deadCount++;

                            ApplyTwitterTierFinal(siteRow, site, updateIp: false);
                            ApplyTwitterTierFinal(imgRow, img, updateIp: true);
                            ApplyTwitterTierFinal(vidRow, vid, updateIp: true);

                            AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [Site:{(site.Ok ? "OK" : "DEAD")} {site.AvgMbs:F2}MB/s | Img:{(img.Ok ? "OK" : "DEAD")} {img.AvgMbs:F2}MB/s | Vid:{(vid.Ok ? "OK" : "DEAD")} {vid.AvgMbs:F2}MB/s]");
                            UpdateTabSummary(runTab, LocalizationService.Format("Summary_SpeedFmt", speedOkCount, deadCount));
                            RefreshSortIfNeeded(runTab);
                            break;
                        }

                    case "TELEGRAM":
                        {
                            AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> {modeLabel} ... ");
                            int logPos = TxtLog.Text.TrimEnd('\r', '\n').Length;

                            string tgStage = LocalizationService.Get("Stage_TgConnecting");
                            var row = new MeasureResult(nodeIndex, node, statusMeasuring, "-", "-", null, "-", null, null, null, null, tgStage);
                            runTab.Results.Add(row);
                            if (ReferenceEquals(_activeResultTab, runTab)) GridResults.ScrollIntoView(row);
                            SetTimerTarget(row, tgStage);

                            var tg = await TelegramSpeedService.MeasureMediaAsync(
                                tgConfig!.ApiId, tgConfig.ApiHash, tgConfig.Phone, targetUrl,
                                SettingsService.ToolsDir, SettingsService.TgSessionPath, LocalMihomoService.LocalProxyPort,
                                (t, m) => Dispatcher.Invoke(() => PromptInput(t, m)),
                                ct, status =>
                                {
                                    UpdateLogSuffix(logPos, status, () => logLineActive);
                                    _ = Dispatcher.InvokeAsync(() => SetTimerTarget(row, status));
                                });

                            logLineActive = false;
                            SetTimerTarget(null, "");
                            if (tg.Ok)
                            {
                                speedOkCount++;
                                var ipInfo = await NetworkProbeService.DetectTestedIpInfoAsync(api, LocalMihomoService.LocalApiPort, node, ct);
                                row.Status = "OK";
                                row.RegionCode = $"DC{tg.DcId}";
                                row.Ipv4 = ipInfo.IpVersion == "IPv4" ? ipInfo.IpAddress : "-";
                                row.Ipv6 = ipInfo.IpVersion == "IPv6" ? ipInfo.IpAddress : "-";
                                UpdateNodeIpBadges(node, row.Ipv4, row.Ipv6);
                                row.AvgSpeed = tg.AvgMbs;
                                row.PeakSpeed = tg.PeakMbs;
                                row.TotalMb = tg.TotalMb;
                                row.Detail = $"DC{tg.DcId} | {tg.TotalMb:F1}MB";
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [OK] [{ipInfo.IpVersion}: {ipInfo.IpAddress}] Avg {tg.AvgMbs:F2} MB/s | Peak {tg.PeakMbs:F2} MB/s ({row.Detail})");
                            }
                            else
                            {
                                deadCount++;
                                row.Status = "DEAD";
                                row.Detail = tg.ErrorDetail;
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [DEAD] {tg.ErrorDetail}");
                            }
                            UpdateTabSummary(runTab, LocalizationService.Format("Summary_SpeedFmt", speedOkCount, deadCount));
                            RefreshSortIfNeeded(runTab);
                            break;
                        }

                    case "GOOGLE_SPEED":
                        {
                            LblStatus.Content = LocalizationService.Format("Status_GoogleNode", i + 1, targetNodes.Count, node);
                            AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> {modeLabel} ... ");
                            int logPos = TxtLog.Text.TrimEnd('\r', '\n').Length;

                            string gStage = LocalizationService.Get("Stage_GoogleMeasuring");
                            var row = new MeasureResult(nodeIndex, node, statusMeasuring, "-", "-", null, "-", null, null, null, null, gStage);
                            runTab.Results.Add(row);
                            if (ReferenceEquals(_activeResultTab, runTab)) GridResults.ScrollIntoView(row);
                            SetTimerTarget(row, gStage);

                            UpdateLogSuffix(logPos, LocalizationService.Get("Log_GoogleProbing"));
                            string probeUrl = string.IsNullOrWhiteSpace(targetUrl) ? DefaultGoogleSpeedUrl : targetUrl;

                            var gSpeedTask = SpeedTestService.MeasureGoogleSpeedAsync(
                                speedClient, probeUrl, ct,
                                (avg, peak, mb) => _ = Dispatcher.InvokeAsync(() => ApplyProgress(row, avg, peak, mb)));
                            var dualTask = UpdateDualStackAsync(checkClient, row, ct);
                            await Task.WhenAll(gSpeedTask, dualTask);

                            var gSpeed = gSpeedTask.Result;
                            var dual = dualTask.Result;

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
                                double combinedMb = Math.Round(gSpeed.TotalMb + dual.TotalMb, 2);
                                row.Status = "OK";
                                row.AvgSpeed = gSpeed.AvgMbs;
                                row.PeakSpeed = gSpeed.PeakMbs;
                                row.TotalMb = combinedMb > 0 ? combinedMb : null;
                                row.Detail = gSpeed.Detail;
                                AppendLog($"[{i + 1}/{targetNodes.Count}] {node} -> [OK] [v4:{dual.Ipv4} / v6:{dual.Ipv6}] Avg {gSpeed.AvgMbs:F2} MB/s | Peak {gSpeed.PeakMbs:F2} MB/s ({gSpeed.Detail})");
                            }
                            UpdateTabSummary(runTab, LocalizationService.Format("Summary_SpeedFmt", speedOkCount, deadCount));
                            RefreshSortIfNeeded(runTab);
                            break;
                        }
                }
            }
            finally
            {
                timerCts.Cancel();
                try { await elapsedTimerTask; } catch { }
            }
        }

        LblStatus.Content = LocalizationService.Get("Status_Ready");
        AppendLog(FormatCompletionLog(LocalizationService.Get("Log_AllTestsDone"), runTab.Results));
    }

    private static async Task<(string Status, double? Ipv4Ms, double? Ipv6Ms, double TotalMb, string Detail, string Ipv4, string Ipv6)>
        CheckNodeByIpModeAsync(HttpClient checkClient, CancellationToken ct)
    {
        var d = await NetworkProbeService.CheckNodeDualStackAsync(checkClient, ct);
        string ipMode = SettingsService.MeasureIpMode;

        if (ipMode == "IPV4")
        {
            bool ok = d.Ipv4 != "-";
            return (ok ? "OK" : "DEAD", d.Ipv4Ms, null, d.TotalMb,
                ok ? $"IPv4: {d.Ipv4Ms:F0}ms" : LocalizationService.Get("Detail_ConnTimeout"),
                d.Ipv4, "-");
        }
        if (ipMode == "IPV6")
        {
            bool ok = d.Ipv6 != "-";
            return (ok ? "OK" : "DEAD", null, d.Ipv6Ms, d.TotalMb,
                ok ? $"IPv6: {d.Ipv6Ms:F0}ms" : LocalizationService.Get("Detail_ConnTimeout"),
                "-", d.Ipv6);
        }
        return d;
    }

    private static string FormatIpLogTag(string ipv4, string ipv6)
        => SettingsService.MeasureIpMode switch
        {
            "IPV4" => $" [v4:{ipv4}]",
            "IPV6" => $" [v6:{ipv6}]",
            _ => $" [v4:{ipv4} / v6:{ipv6}]"
        };

    private async Task<(string Status, double? Ipv4Ms, double? Ipv6Ms, double TotalMb, string Detail, string Ipv4, string Ipv6)>
        UpdateDualStackAsync(HttpClient checkClient, MeasureResult row, CancellationToken ct)
    {
        var d = await CheckNodeByIpModeAsync(checkClient, ct);
        await Dispatcher.InvokeAsync(() =>
        {
            row.Ipv4 = d.Ipv4;
            row.Ipv4LatencyMs = d.Ipv4Ms;
            row.Ipv6 = d.Ipv6;
            row.Ipv6LatencyMs = d.Ipv6Ms;
            UpdateNodeIpBadges(row.Node, d.Ipv4, d.Ipv6);
        });
        return d;
    }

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
            row.Ipv4 = metric.Ok && metric.IpVersion == "IPv4" ? metric.IpAddress : "-";
            row.Ipv4LatencyMs = metric.Ok && metric.IpVersion == "IPv4" ? metric.TtfbMs : null;
            row.Ipv6 = metric.Ok && metric.IpVersion == "IPv6" ? metric.IpAddress : "-";
            row.Ipv6LatencyMs = metric.Ok && metric.IpVersion == "IPv6" ? metric.TtfbMs : null;
        }
        row.AvgSpeed = metric.Ok && metric.AvgMbs > 0 ? metric.AvgMbs : null;
        row.PeakSpeed = metric.Ok && metric.PeakMbs > 0 ? metric.PeakMbs : null;
        row.TotalMb = metric.Ok && metric.TotalMb > 0 ? metric.TotalMb : null;
        row.Detail = metric.Detail;
    }
    private void RefreshSortCacheIfNeeded()
    {
        if (_resultsView is ListCollectionView { CustomSort: ResultComparer comparer } view)
        {
            comparer.RebuildCache();
            view.Refresh();
        }
    }
}