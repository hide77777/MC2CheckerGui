using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using MC2CheckerGui.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace MC2CheckerGui.Views;

/// <summary>ルーター側 MC2 プロキシグループの取得・追加・削除・ノード切替操作。</summary>
public partial class MainWindow
{
    private async void BtnRefreshRouterGroups_Click(object sender, RoutedEventArgs e)
        => await LoadRouterProxyGroupsAsync();

    private async void BtnAddRouterGroup_Click(object sender, RoutedEventArgs e)
    {
        var baseUrl = TxtRouterApiUrl.Text.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl))
        {
            AppDialog.Show(this, LocalizationService.Get("Dlg_MissingRouterUrl"),
                LocalizationService.Get("Title_Info"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        BtnAddRouterGroup.IsEnabled = false;
        try
        {
            var allGroups = await RouterApiService.FetchAllProxyGroupsAsync(baseUrl, TxtRouterSecret.Text.Trim());
            var existing = new HashSet<string>(_routerGroups.Select(g => g.GroupName), StringComparer.OrdinalIgnoreCase);
            var candidates = allGroups
                .Where(g => !existing.Contains(g.GroupName))
                .OrderBy(g => g.GroupName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (candidates.Count == 0)
            {
                AppDialog.Show(this, LocalizationService.Get("Dlg_NoMoreRouterGroups"),
                    LocalizationService.Get("Title_Info"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var selected = RouterGroupPickerDialog.PromptSelect(this, candidates);
            if (selected == null || selected.Count == 0) return;

            _isLoadingRouterGroups = true;
            try
            {
                foreach (var g in selected)
                    _routerGroups.Add(g);
            }
            finally { _isLoadingRouterGroups = false; }

            _customRouterGroupNames = [.. _routerGroups.Select(g => g.GroupName)];
            LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterFetched", _routerGroups.Count);
            SaveSettings();
        }
        catch (Exception ex)
        {
            AppDialog.Show(this, LocalizationService.Format("Dlg_RouterConnErrFmt", ex.Message),
                LocalizationService.Get("Title_Error"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            BtnAddRouterGroup.IsEnabled = true;
        }
    }

    private void BtnRemoveRouterGroup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { CommandParameter: RouterProxyGroupItem item }) return;
        if (!_routerGroups.Remove(item)) return;

        _customRouterGroupNames = [.. _routerGroups.Select(g => g.GroupName)];
        LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterFetched", _routerGroups.Count);
        SaveSettings();
    }

    private async Task LoadRouterProxyGroupsAsync()
    {
        var baseUrl = TxtRouterApiUrl.Text.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl))
        {
            LblRouterGroupStatus.Text = LocalizationService.Get("Status_RouterNoUrl");
            return;
        }

        _isLoadingRouterGroups = true;
        LblRouterGroupStatus.Text = LocalizationService.Get("Status_RouterFetching");
        try
        {
            var list = await RouterApiService.FetchProxyGroupsAsync(baseUrl, TxtRouterSecret.Text.Trim(), _customRouterGroupNames);
            if (_isClosed) return;
            _routerGroups.Clear();
            foreach (var item in list) _routerGroups.Add(item);
            LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterFetched", _routerGroups.Count);
        }
        catch (Exception ex)
        {
            if (!_isClosed)
                LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterFetchFailFmt", ex.Message);
        }
        finally
        {
            _isLoadingRouterGroups = false;
        }
    }

    private async void CmbRouterGroupNode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingRouterGroups || e.RemovedItems.Count == 0) return;
        if (sender is not ComboBox { DataContext: RouterProxyGroupItem item }) return;
        if (!item.IsSelectable || string.IsNullOrEmpty(item.CurrentNode)) return;

        var baseUrl = TxtRouterApiUrl.Text.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl)) return;

        try
        {
            var secret = TxtRouterSecret.Text.Trim();
            await RouterApiService.SwitchGroupNodeAsync(baseUrl, secret, item.GroupName, item.CurrentNode);

            int closedCount = 0;
            try { closedCount = await RouterApiService.CloseGroupConnectionsAsync(baseUrl, secret, item.GroupName); }
            catch { }

            string closeSuffix = closedCount > 0 ? LocalizationService.Format("Status_ClosedConnSuffixFmt", closedCount) : "";
            LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterSwitchedFmt", item.GroupName, item.CurrentNode) + closeSuffix;
            AppendLog(LocalizationService.Format("Log_RouterGroupSwitchFmt", item.GroupName, item.CurrentNode) +
                      LocalizationService.Format("Status_ClosedConnSuffixFmt", closedCount));
        }
        catch (Exception ex)
        {
            LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterSwitchFailFmt", ex.Message);
        }
    }

    private async void OnPaneAssignRouterGroupRequested(
        string groupName,
        string menuLabel,
        MeasureResult? selectedResult,
        ObservableCollection<MeasureResult> sourceResults)
    {
        if (selectedResult == null)
        {
            AppDialog.Show(this, LocalizationService.Get("Dlg_SelectRowRightClick"), LocalizationService.Get("Title_Info"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var baseUrl = TxtRouterApiUrl.Text.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl))
        {
            AppDialog.Show(this, LocalizationService.Get("Dlg_MissingRouterUrl"), LocalizationService.Get("Title_Info"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var parentRow = selectedResult.SubOrder == 0
            ? selectedResult
            : (sourceResults.FirstOrDefault(r => r.Index == selectedResult.Index && r.SubOrder == 0) ?? selectedResult);

        try
        {
            var secret = TxtRouterSecret.Text.Trim();
            var res = await RouterApiService.AssignNodeAsync(baseUrl, secret, groupName, parentRow.Node);

            if (res.StatusCode == HttpStatusCode.Unauthorized)
            {
                AppDialog.Show(this, LocalizationService.Get("Dlg_RouterAuth401"), LocalizationService.Get("Title_Warning"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (res.StatusCode == HttpStatusCode.NotFound)
            {
                AppDialog.Show(this, LocalizationService.Format("Dlg_RouterGroupNotFoundFmt", groupName), LocalizationService.Get("Title_Warning"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (res.StatusCode == HttpStatusCode.BadRequest)
            {
                var sampleHint = res.GroupNodes.Count > 0
                    ? LocalizationService.Format("Dlg_RouterNodeSampleHeaderFmt", groupName, res.GroupNodes.Count) + string.Join("\n• ", res.GroupNodes.Take(5))
                    : "";
                AppDialog.Show(this, LocalizationService.Format("Dlg_RouterNodeNotFoundFmt", groupName, parentRow.Node, res.ErrorBody, sampleHint),
                    LocalizationService.Get("Title_Warning"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var matchedGroup = _routerGroups.FirstOrDefault(g => RouterApiService.IsGroupMatch(g.GroupName, groupName));

            int closedCount = 0;
            try
            {
                closedCount = await RouterApiService.CloseGroupConnectionsAsync(
                    baseUrl, secret, matchedGroup?.GroupName ?? groupName);
            }
            catch { }

            string closeSuffix = closedCount > 0 ? LocalizationService.Format("Status_ClosedConnSuffixFmt", closedCount) : "";

            if (matchedGroup != null)
            {
                _isLoadingRouterGroups = true;
                try
                {
                    matchedGroup.CurrentNode = res.ResolvedNode;
                    LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterSwitchedFmt", matchedGroup.GroupName, res.ResolvedNode) + closeSuffix;
                }
                finally { _isLoadingRouterGroups = false; }
            }

            LblStatus.Content = LocalizationService.Format("Status_RouterAssignDoneFmt", menuLabel, groupName, res.ResolvedNode) + closeSuffix;
            AppendLog(LocalizationService.Format("Log_RouterAssignFmt", menuLabel, groupName, res.ResolvedNode) +
                      LocalizationService.Format("Status_ClosedConnSuffixFmt", closedCount));
        }
        catch (Exception ex)
        {
            AppendLog(LocalizationService.Format("Log_RouterAssignErrFmt", groupName, ex.Message));
            AppDialog.Show(this, LocalizationService.Format("Dlg_RouterConnErrFmt", ex.Message), LocalizationService.Get("Title_Error"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}

