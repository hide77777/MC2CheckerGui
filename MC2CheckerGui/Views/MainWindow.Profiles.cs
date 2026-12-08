using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using MC2CheckerGui.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MC2CheckerGui.Views;

/// <summary>サブスクリプション・プロファイル管理および Mihomo 起動読込。</summary>
public partial class MainWindow
{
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
            AppDialog.Show(this, LocalizationService.Get("Dlg_MissingSubUrl"), LocalizationService.Get("Title_Info"), MessageBoxButton.OK, MessageBoxImage.Information);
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

    private async void BtnUpdateSub_Click(object sender, RoutedEventArgs e)
    {
        if (_profiles.Count == 0)
        {
            AppDialog.Show(this, LocalizationService.Get("Dlg_MissingSubUrl"), LocalizationService.Get("Title_Info"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await ExecuteProfileActionAsync(async () =>
        {
            Directory.CreateDirectory(SettingsService.YamlCacheDir);
            foreach (var profile in _profiles.ToList())
                await UpdateSingleProfileFileAsync(profile);
            SaveSettings();

            if (_activeProfile != null && _profiles.Contains(_activeProfile))
                await LoadProfileIntoMihomoAsync(_activeProfile, loadedFromCache: false, isUpdate: true);
        });
    }

    private async void ProfileCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isBusy) return;
        if (sender is FrameworkElement { DataContext: SubscriptionProfile profile })
            await ActivateProfileAsync(profile, forceUpdate: false);
    }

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

        await ExecuteProfileActionAsync(async () =>
        {
            await UpdateSingleProfileFileAsync(profile);
            SaveSettings();
            if (ReferenceEquals(profile, _activeProfile))
                await LoadProfileIntoMihomoAsync(profile, loadedFromCache: false, isUpdate: true);
        });
    }

    private void ProfileCardDelete_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_isBusy || sender is not MenuItem { CommandParameter: SubscriptionProfile profile }) return;

        bool wasActive = ReferenceEquals(profile, _activeProfile);
        _profiles.Remove(profile);
        if (wasActive)
        {
            _activeProfile = null;
            _mihomo.Stop();
            ClearNodeCollection();
            _nodesView.Refresh();
            UpdateSelectedCount();
        }
        SaveSettings();
    }

    private async Task ActivateProfileAsync(SubscriptionProfile profile, bool forceUpdate)
    {
        await ExecuteProfileActionAsync(async () =>
        {
            bool isSwitchingProfile = !ReferenceEquals(_activeProfile, profile);
            foreach (var p in _profiles) p.IsSelected = ReferenceEquals(p, profile);
            _activeProfile = profile;

            if (isSwitchingProfile && ChkShowSelectedOnly.IsChecked == true)
                ChkShowSelectedOnly.IsChecked = false;

            Directory.CreateDirectory(SettingsService.YamlCacheDir);
            var cachedYamlPath = SettingsService.GetCachedYamlPath(profile.Url);
            bool loadedFromCache = !forceUpdate && File.Exists(cachedYamlPath);

            if (!loadedFromCache)
                await UpdateSingleProfileFileAsync(profile);

            SaveSettings();
            await LoadProfileIntoMihomoAsync(profile, loadedFromCache, isUpdate: forceUpdate);
        }, stopMihomoOnError: true);
    }

    private async Task ExecuteProfileActionAsync(Func<Task> action, bool stopMihomoOnError = false)
    {
        SetUiBusy(true);
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            if (stopMihomoOnError) _mihomo.Stop();
            LblStatus.Content = LocalizationService.Get("Status_LoadError");
            var msg = LocalizationService.Format("Log_SubLoadErrorFmt", ex.Message);
            AppendLog(msg);
            AppDialog.Show(this, msg, LocalizationService.Get("Title_Error"), MessageBoxButton.OK, MessageBoxImage.Error);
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
        var mihomoPath = ToolDownloadService.ResolveMihomoPath(ResolveToolInputPath(TxtMihomoPath.Text));
        if (mihomoPath == null)
        {
            AppendLog(LocalizationService.Get("Log_AutoDownloadMihomo"));
            mihomoPath = await DownloadToolWithLogProgressAsync(
                "mihomo.exe",
                (ct, progress) => ToolDownloadService.DownloadLatestMihomoAsync(
                    s => Dispatcher.InvokeAsync(() => LblStatus.Content = s).Task, ct, progress),
                CancellationToken.None);
            TxtMihomoPath.Text = ToDisplayToolPath(mihomoPath);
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
            ? new HashSet<string>(profile.SelectedNodes, StringComparer.Ordinal)
            : null;

        _suppressSelectionUpdate = true;
        try
        {
            ClearNodeCollection();
            foreach (var item in builtNodes)
            {
                item.IsSelected = savedSet == null || savedSet.Contains(item.Name);
                item.PropertyChanged += NodeItem_PropertyChanged;
                _nodes.Add(item);
                _nodeMap[item.Name] = item;
            }
        }
        finally
        {
            _suppressSelectionUpdate = false;
        }

        SyncActiveProfileSelectedNodes();
        _nodesView.Refresh();
        SyncAllResultsFromNodeList();
        SyncNodeIpBadgesFromResults();

        if (LeftResultPane.ActiveResults.Count > 0 &&
            (!string.IsNullOrWhiteSpace(LeftResultPane.FilterText) || !string.IsNullOrWhiteSpace(LeftResultPane.ExcludeText)))
        {
            LeftResultPane.FlushFilterAndSyncSelection();
        }

        var sourceLabel = LocalizationService.Get(loadedFromCache ? "Source_LocalYaml" : (isUpdate ? "Source_Updated" : "Source_Downloaded"));
        LblStatus.Content = LocalizationService.Format("Status_LoadedFmt", sourceLabel, _nodes.Count);
        AppendLog(LocalizationService.Format("Log_NodesLoaded", $"{profile.Name} / {sourceLabel}", candidateCount - excludedCount, excludedCount));
    }

    private void ClearNodeCollection()
    {
        foreach (var n in _nodes) n.PropertyChanged -= NodeItem_PropertyChanged;
        _nodes.Clear();
        _nodeMap.Clear();
    }
}

