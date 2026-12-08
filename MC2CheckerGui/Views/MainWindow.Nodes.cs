using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace MC2CheckerGui.Views;

/// <summary>ノード選択・地域一括切替・絞込フィルタ・IP バッジおよび結果行選択同期。</summary>
public partial class MainWindow
{
    private void BtnSelectAll_Click(object sender, RoutedEventArgs e) => SetAllVisibleNodesSelected(true);
    private void BtnDeselectAll_Click(object sender, RoutedEventArgs e) => SetAllVisibleNodesSelected(false);
    private void BtnClearNodeFilter_Click(object sender, RoutedEventArgs e) { TxtNodeFilter.Text = ""; TxtNodeFilter.Focus(); }
    private void BtnClearNodeExclude_Click(object sender, RoutedEventArgs e) { TxtNodeExclude.Text = ""; TxtNodeExclude.Focus(); }

    private void SetAllVisibleNodesSelected(bool selected)
    {
        var visibleNodes = GetVisibleNodes().ToList();
        if (visibleNodes.Count == 0) return;

        _suppressSelectionUpdate = true;
        try
        {
            for (int i = 0; i < visibleNodes.Count; i++)
                visibleNodes[i].IsSelected = selected;
        }
        finally
        {
            _suppressSelectionUpdate = false;
        }

        if (ChkShowSelectedOnly.IsChecked == true)
            _nodesView.Refresh();
        UpdateSelectedCount();
        SyncActiveProfileSelectedNodes();
        SyncAllResultsFromNodeList();
    }

    private void BtnSelectRegion_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string regionKey }) return;

        var matched = new List<NodeItem>();
        bool allSelected = true;
        foreach (var node in GetVisibleNodes())
        {
            if (!RegionMatcher.IsMatch(node.Name, regionKey)) continue;
            matched.Add(node);
            if (!node.IsSelected) allSelected = false;
        }
        if (matched.Count == 0) return;

        bool nextState = !allSelected;
        _suppressSelectionUpdate = true;
        try
        {
            for (int i = 0; i < matched.Count; i++)
                matched[i].IsSelected = nextState;
        }
        finally
        {
            _suppressSelectionUpdate = false;
        }

        if (ChkShowSelectedOnly.IsChecked == true)
            _nodesView.Refresh();
        UpdateSelectedCount();
        SyncActiveProfileSelectedNodes();
        SyncAllResultsFromNodeList();
    }

    private void NodeFilterCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingSettings) return;
        _nodesView.Refresh();
        UpdateSelectedCount();
        SaveSettings();
    }

    private void TxtNodeFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TxtNodeFilter.Text) && string.IsNullOrWhiteSpace(TxtNodeExclude.Text))
        {
            _nodeFilterDebounceTimer?.Stop();
            _nodesView.Refresh();
            UpdateSelectedCount();
            return;
        }

        _nodeFilterDebounceTimer ??= CreateDebounceTimer(80, DispatcherPriority.Background, () =>
        {
            _nodesView.Refresh();
            UpdateSelectedCount();
        });
        _nodeFilterDebounceTimer.Stop();
        _nodeFilterDebounceTimer.Start();
    }

    private bool MatchesNodeTextFilter(NodeItem item)
    {
        bool filterV4 = ChkShowIpv4Only?.IsChecked == true;
        bool filterV6 = ChkShowIpv6Only?.IsChecked == true;

        if (filterV4 || filterV6)
        {
            bool effectiveV4 = _anyNodeHasIpv4 ? item.HasIpv4 : !item.HasIpv6;
            if (filterV4 && !effectiveV4) return false;
            if (filterV6 && !item.HasIpv6) return false;
        }

        if (KeywordFilter.MatchesAny(item.Name, TxtNodeExclude?.Text)) return false;
        return KeywordFilter.MatchesAll(item.Name, TxtNodeFilter?.Text);
    }

    private bool FilterNodeItem(object obj)
    {
        if (obj is not NodeItem item) return false;
        if (ChkShowSelectedOnly?.IsChecked == true && !item.IsSelected) return false;
        return MatchesNodeTextFilter(item);
    }

    private IEnumerable<NodeItem> GetVisibleNodes() => _nodesView.Cast<NodeItem>();

    private void UpdateSelectedCount()
    {
        int visible = 0, selected = 0;
        foreach (var n in _nodes)
        {
            if (!MatchesNodeTextFilter(n)) continue;
            visible++;
            if (n.IsSelected) selected++;
        }
        LblSelectedCount.Text = LocalizationService.Format("Label_SelectedCountFmt", selected, visible);
        BtnStart.IsEnabled = !_isBusy && selected > 0 && _mihomo.IsRunning;
    }

    private void NodeItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suppressSelectionUpdate || e.PropertyName != nameof(NodeItem.IsSelected)) return;

        UpdateSelectedCount();
        SyncActiveProfileSelectedNodes();
        if (sender is NodeItem node)
        {
            foreach (var tab in AllResultTabs)
            {
                foreach (var row in tab.Results)
                {
                    if (string.Equals(row.Node, node.Name, StringComparison.Ordinal))
                        row.IsSelected = node.IsSelected;
                }
            }
            UpdateAllResultHeaderCheckBoxes();
        }

        if (ChkShowSelectedOnly.IsChecked == true)
            _ = Dispatcher.InvokeAsync(() => _nodesView.Refresh(), DispatcherPriority.Background);
    }

    private void ApplyNodeSelectionBatch(HashSet<string> targetNodeNames, bool isSelected)
    {
        if (targetNodeNames.Count == 0)
        {
            UpdateAllResultHeaderCheckBoxes();
            return;
        }

        bool anyChanged = false;
        _suppressSelectionUpdate = true;
        try
        {
            foreach (var name in targetNodeNames)
            {
                if (_nodeMap.TryGetValue(name, out var node) && node.IsSelected != isSelected)
                {
                    node.IsSelected = isSelected;
                    anyChanged = true;
                }
            }

            foreach (var tab in AllResultTabs)
            {
                foreach (var row in tab.Results)
                {
                    if (targetNodeNames.Contains(row.Node) && row.IsSelected != isSelected)
                    {
                        row.IsSelected = isSelected;
                        anyChanged = true;
                    }
                }
            }
        }
        finally
        {
            _suppressSelectionUpdate = false;
        }

        if (anyChanged)
        {
            if (ChkShowSelectedOnly.IsChecked == true)
                _nodesView.Refresh();
            UpdateSelectedCount();
            SyncActiveProfileSelectedNodes();
        }
        UpdateAllResultHeaderCheckBoxes();
    }

    private void SyncAllResultsFromNodeList()
    {
        if (_nodeMap.Count == 0) return;
        foreach (var tab in AllResultTabs)
        {
            foreach (var row in tab.Results)
            {
                if (_nodeMap.TryGetValue(row.Node, out var node))
                    row.IsSelected = node.IsSelected;
            }
        }
        UpdateAllResultHeaderCheckBoxes();
    }

    private void UpdateAllResultHeaderCheckBoxes()
    {
        LeftResultPane.UpdateHeaderCheckBoxState();
        if (_isSplitView)
            RightResultPane.UpdateHeaderCheckBoxState();
    }

    private void SyncActiveProfileSelectedNodes()
    {
        if (_activeProfile == null || _nodes.Count == 0) return;
        _activeProfile.SelectedNodes = [.. _nodes.Where(n => n.IsSelected).Select(n => n.Name)];
    }

    private void SyncNodeIpBadgesFromResults()
    {
        if (_nodes.Count == 0)
        {
            _anyNodeHasIpv4 = false;
            return;
        }

        var ipv4Nodes = new HashSet<string>(StringComparer.Ordinal);
        var ipv6Nodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tab in AllResultTabs)
        {
            foreach (var row in tab.Results)
            {
                if (!string.IsNullOrWhiteSpace(row.Ipv4) && row.Ipv4 != "-" && row.Ipv4.Contains('.'))
                    ipv4Nodes.Add(row.Node);
                if (!string.IsNullOrWhiteSpace(row.Ipv6) && row.Ipv6.Contains(':'))
                    ipv6Nodes.Add(row.Node);
            }
        }

        bool anyChanged = false;
        bool anyV4 = false;
        foreach (var node in _nodes)
        {
            bool hasV4 = ipv4Nodes.Contains(node.Name);
            bool hasV6 = ipv6Nodes.Contains(node.Name);
            if (hasV4) anyV4 = true;

            if (node.HasIpv4 != hasV4) { node.HasIpv4 = hasV4; anyChanged = true; }
            if (node.HasIpv6 != hasV6) { node.HasIpv6 = hasV6; anyChanged = true; }
        }
        _anyNodeHasIpv4 = anyV4;

        if (anyChanged && (ChkShowIpv4Only.IsChecked == true || ChkShowIpv6Only.IsChecked == true))
        {
            _nodesView.Refresh();
            UpdateSelectedCount();
        }
    }

    private void UpdateNodeIpBadges(string nodeName, string? ipv4, string? ipv6)
    {
        bool validV4 = !string.IsNullOrWhiteSpace(ipv4) && ipv4 != "-" && ipv4.Contains('.');
        bool validV6 = !string.IsNullOrWhiteSpace(ipv6) && ipv6.Contains(':');
        if (!validV4 && !validV6) return;

        if (!_nodeMap.TryGetValue(nodeName, out var node)) return;

        bool changed = false;
        if (validV4 && !node.HasIpv4)
        {
            node.HasIpv4 = true;
            _anyNodeHasIpv4 = true;
            changed = true;
        }
        if (validV6 && !node.HasIpv6)
        {
            node.HasIpv6 = true;
            changed = true;
        }

        if (changed && (ChkShowIpv4Only.IsChecked == true || ChkShowIpv6Only.IsChecked == true))
        {
            _nodeBadgeRefreshTimer ??= CreateDebounceTimer(200, DispatcherPriority.Background, () =>
            {
                _nodesView.Refresh();
                UpdateSelectedCount();
            });
            if (!_nodeBadgeRefreshTimer.IsEnabled)
                _nodeBadgeRefreshTimer.Start();
        }
    }
}

