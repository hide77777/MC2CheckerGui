using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

namespace MC2CheckerGui;

/// <summary>ノード選択・結果フィルタリング・3段階循環ソートの UI イベント処理。</summary>
public partial class MainWindow
{
    private DataGridColumn? _currentSortColumn;
    private ListSortDirection? _currentSortDirection;
    private DispatcherTimer? _nodeFilterDebounceTimer;
    private DispatcherTimer? _resultFilterDebounceTimer;
    private DispatcherTimer? _resultSelectionSyncTimer;

    private List<(int Index, string SearchText, int RowCount)>? _resultGroupSearchCache;
    private int _resultSearchCacheCount = -1;
    private HashSet<int>? _matchedResultIndices;
    private HashSet<int>? _knownResultIndices;
    private string _lastResultFilterKey = "";
    private int _resultFilterVersion;
    private int _pendingSelectionSyncVersion;
    private bool _anyNodeHasIpv4;

    private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
        => SetAllVisibleNodesSelected(true);

    private void BtnDeselectAll_Click(object sender, RoutedEventArgs e)
        => SetAllVisibleNodesSelected(false);

    private void SetAllVisibleNodesSelected(bool selected)
    {
        var visibleNodes = GetVisibleNodes().ToList();
        if (visibleNodes.Count == 0) return;

        _suppressSelectionUpdate = true;
        for (int i = 0; i < visibleNodes.Count; i++)
            visibleNodes[i].IsSelected = selected;
        _suppressSelectionUpdate = false;

        if (ChkShowSelectedOnly?.IsChecked == true)
            _nodesView?.Refresh();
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
        for (int i = 0; i < matched.Count; i++) matched[i].IsSelected = nextState;
        _suppressSelectionUpdate = false;

        if (ChkShowSelectedOnly?.IsChecked == true)
            _nodesView?.Refresh();
        UpdateSelectedCount();
        SyncActiveProfileSelectedNodes();
        SyncAllResultsFromNodeList();
    }

    private bool MatchesNodeTextFilter(NodeItem item)
    {
        bool filterV4 = ChkShowIpv4Only?.IsChecked == true;
        bool filterV6 = ChkShowIpv6Only?.IsChecked == true;

        if (filterV4 || filterV6)
        {
            // IPv4測定結果がある場合は HasIpv4 で判定し、IPv6測定のみ実施済みの場合は !HasIpv6 で代替判定する
            bool effectiveV4 = _anyNodeHasIpv4 ? item.HasIpv4 : !item.HasIpv6;

            if (filterV4 && filterV6)
            {
                if (!effectiveV4 || !item.HasIpv6) return false;
            }
            else if (filterV4)
            {
                if (!effectiveV4) return false;
            }
            else if (filterV6)
            {
                if (!item.HasIpv6) return false;
            }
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

    private void ChkShowSelectedOnly_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingSettings) return;
        _nodesView?.Refresh();
        UpdateSelectedCount();
        SaveSettings();
    }

    private void ChkShowIpv4Only_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingSettings) return;
        _nodesView?.Refresh();
        UpdateSelectedCount();
        SaveSettings();
    }

    private void ChkShowIpv6Only_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingSettings) return;
        _nodesView?.Refresh();
        UpdateSelectedCount();
        SaveSettings();
    }

    /// <summary>保持している測定結果タブの IPv4 / IPv6 取得実績から、ノード一覧の状態・IPv6 バッジを同期する。</summary>
    private void SyncNodeIpv6BadgesFromResults()
    {
        if (_nodes.Count == 0)
        {
            _anyNodeHasIpv4 = false;
            return;
        }

        var ipv4SupportedNodes = new HashSet<string>(StringComparer.Ordinal);
        var ipv6SupportedNodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tab in _resultTabs)
        {
            foreach (var row in tab.Results)
            {
                if (!string.IsNullOrWhiteSpace(row.Ipv4) && row.Ipv4 != "-" && row.Ipv4.Contains('.'))
                    ipv4SupportedNodes.Add(row.Node);
                if (!string.IsNullOrWhiteSpace(row.Ipv6) && row.Ipv6.Contains(':'))
                    ipv6SupportedNodes.Add(row.Node);
            }
        }

        bool anyChanged = false;
        bool anyV4 = false;
        foreach (var node in _nodes)
        {
            bool hasV4 = ipv4SupportedNodes.Contains(node.Name);
            bool hasV6 = ipv6SupportedNodes.Contains(node.Name);
            if (hasV4) anyV4 = true;

            if (node.HasIpv4 != hasV4)
            {
                node.HasIpv4 = hasV4;
                anyChanged = true;
            }
            if (node.HasIpv6 != hasV6)
            {
                node.HasIpv6 = hasV6;
                anyChanged = true;
            }
        }
        _anyNodeHasIpv4 = anyV4;

        if (anyChanged && (ChkShowIpv4Only?.IsChecked == true || ChkShowIpv6Only?.IsChecked == true))
        {
            _nodesView?.Refresh();
            UpdateSelectedCount();
        }
    }

    /// <summary>測定中に有効な IPv4 / IPv6 アドレスを取得したノードへ即座に反映する。</summary>
    private void UpdateNodeIpBadges(string nodeName, string? ipv4, string? ipv6)
    {
        bool validV4 = !string.IsNullOrWhiteSpace(ipv4) && ipv4 != "-" && ipv4.Contains('.');
        bool validV6 = !string.IsNullOrWhiteSpace(ipv6) && ipv6.Contains(':');
        if (!validV4 && !validV6) return;

        var node = _nodes.FirstOrDefault(n => string.Equals(n.Name, nodeName, StringComparison.Ordinal));
        if (node == null) return;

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

        if (changed && (ChkShowIpv4Only?.IsChecked == true || ChkShowIpv6Only?.IsChecked == true))
        {
            _nodesView?.Refresh();
            UpdateSelectedCount();
        }
    }

    private void UpdateNodeIpv6Badge(string nodeName, string? ipv6)
        => UpdateNodeIpBadges(nodeName, null, ipv6);

    private bool FilterMeasureResult(object obj)
    {
        if (obj is not MeasureResult res) return false;
        var inc = TxtResultFilter?.Text;
        var exc = TxtResultExclude?.Text;
        if (string.IsNullOrWhiteSpace(inc) && string.IsNullOrWhiteSpace(exc)) return true;

        // 事前計算済みの Index なら O(1) で即判定
        if (_matchedResultIndices != null && _knownResultIndices != null && _knownResultIndices.Contains(res.Index))
            return _matchedResultIndices.Contains(res.Index);

        return KeywordFilter.MatchesResultGroup(ActiveResults, res.Index, inc, exc);
    }

    private void BtnClearNodeFilter_Click(object sender, RoutedEventArgs e) { TxtNodeFilter.Text = ""; TxtNodeFilter.Focus(); }
    private void BtnClearNodeExclude_Click(object sender, RoutedEventArgs e) { TxtNodeExclude.Text = ""; TxtNodeExclude.Focus(); }
    private void BtnClearResultFilter_Click(object sender, RoutedEventArgs e) { TxtResultFilter.Text = ""; TxtResultFilter.Focus(); }
    private void BtnClearResultExclude_Click(object sender, RoutedEventArgs e) { TxtResultExclude.Text = ""; TxtResultExclude.Focus(); }

    private void TxtNodeFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TxtNodeFilter?.Text) && string.IsNullOrWhiteSpace(TxtNodeExclude?.Text))
        {
            _nodeFilterDebounceTimer?.Stop();
            _nodesView?.Refresh();
            UpdateSelectedCount();
            return;
        }

        if (_nodeFilterDebounceTimer == null)
        {
            _nodeFilterDebounceTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(80)
            };
            _nodeFilterDebounceTimer.Tick += (_, _) =>
            {
                _nodeFilterDebounceTimer.Stop();
                _nodesView?.Refresh();
                UpdateSelectedCount();
            };
        }

        _nodeFilterDebounceTimer.Stop();
        _nodeFilterDebounceTimer.Start();
    }

    private void TxtResultFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        var inc = (TxtResultFilter?.Text ?? "").Trim();
        var exc = (TxtResultExclude?.Text ?? "").Trim();
        var key = $"{inc}\n{exc}";

        // 末尾スペース入力など実質条件が変わっていない場合は何もしない
        if (string.Equals(key, _lastResultFilterKey, StringComparison.Ordinal))
            return;

        // 入力が続く間は重いチェック解除同期タイマーをリセット
        _resultSelectionSyncTimer?.Stop();

        if (string.IsNullOrEmpty(inc) && string.IsNullOrEmpty(exc))
        {
            _resultFilterDebounceTimer?.Stop();
            ApplyResultFilter(inc, exc, key, syncSelectionImmediately: false);
            return;
        }

        if (_resultFilterDebounceTimer == null)
        {
            _resultFilterDebounceTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(60)
            };
            _resultFilterDebounceTimer.Tick += (_, _) =>
            {
                _resultFilterDebounceTimer.Stop();
                var curInc = (TxtResultFilter?.Text ?? "").Trim();
                var curExc = (TxtResultExclude?.Text ?? "").Trim();
                ApplyResultFilter(curInc, curExc, $"{curInc}\n{curExc}", syncSelectionImmediately: false);
            };
        }

        _resultFilterDebounceTimer.Stop();
        _resultFilterDebounceTimer.Start();
    }

    private void TxtResultFilter_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        FlushResultFilterAndSyncSelection();
    }

    private void TxtResultFilter_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_resultFilterDebounceTimer is { IsEnabled: true } || _resultSelectionSyncTimer is { IsEnabled: true })
            FlushResultFilterAndSyncSelection();
    }

    private void FlushResultFilterAndSyncSelection()
    {
        _resultFilterDebounceTimer?.Stop();
        _resultSelectionSyncTimer?.Stop();
        var inc = (TxtResultFilter?.Text ?? "").Trim();
        var exc = (TxtResultExclude?.Text ?? "").Trim();
        ApplyResultFilter(inc, exc, $"{inc}\n{exc}", syncSelectionImmediately: true);
    }

    /// <summary>タブ切替時や結果クリア時に検索キャッシュとタイマーをリセットする。</summary>
    private void ResetResultFilterCache()
    {
        _resultFilterDebounceTimer?.Stop();
        _resultSelectionSyncTimer?.Stop();
        _resultGroupSearchCache = null;
        _resultSearchCacheCount = -1;
        _matchedResultIndices = null;
        _knownResultIndices = null;
        _lastResultFilterKey = "";
        _resultFilterVersion++;
    }

    /// <summary>現在タブの検索用グループキャッシュを取得・構築する（測定中は常に最新行から生成）。</summary>
    private List<(int Index, string SearchText, int RowCount)> GetOrBuildResultSearchCache()
    {
        bool isActiveTabMeasuring = _activeResultTab != null && ReferenceEquals(_activeResultTab, _runningTab);
        if (!isActiveTabMeasuring &&
            _resultGroupSearchCache != null &&
            _resultSearchCacheCount == ActiveResults.Count)
        {
            return _resultGroupSearchCache;
        }

        var groups = new Dictionary<int, StringBuilder>(ActiveResults.Count);
        var rowCounts = new Dictionary<int, int>(ActiveResults.Count);

        for (int i = 0; i < ActiveResults.Count; i++)
        {
            var r = ActiveResults[i];
            if (!groups.TryGetValue(r.Index, out var sb))
            {
                sb = new StringBuilder(128);
                groups[r.Index] = sb;
                rowCounts[r.Index] = 0;
            }
            sb.Append(r.Node).Append(' ')
              .Append(r.Status).Append(' ')
              .Append(r.RegionCode).Append(' ')
              .Append(r.Ipv4).Append(' ')
              .Append(r.Ipv6).Append(' ')
              .Append(r.Detail).Append(' ');
            rowCounts[r.Index]++;
        }

        var cache = new List<(int Index, string SearchText, int RowCount)>(groups.Count);
        foreach (var kv in groups)
        {
            cache.Add((kv.Key, kv.Value.ToString(), rowCounts[kv.Key]));
        }

        if (!isActiveTabMeasuring)
        {
            _resultGroupSearchCache = cache;
            _resultSearchCacheCount = ActiveResults.Count;
        }
        else
        {
            _resultGroupSearchCache = null;
            _resultSearchCacheCount = -1;
        }

        return cache;
    }

    /// <summary>事前キャッシュを使って同期 0.1ms 未満で即座に一覧を絞り込み、チェック解除だけ遅延実行する。</summary>
    private void ApplyResultFilter(string inc, string exc, string key, bool syncSelectionImmediately = false)
    {
        int version = ++_resultFilterVersion;
        _lastResultFilterKey = key;

        bool hasFilter = !string.IsNullOrEmpty(inc) || !string.IsNullOrEmpty(exc);
        if (!hasFilter || ActiveResults.Count == 0)
        {
            _resultSelectionSyncTimer?.Stop();
            bool hadFilter = _matchedResultIndices != null;
            _matchedResultIndices = null;
            _knownResultIndices = null;
            if (hadFilter) _resultsView?.Refresh();
            UpdateResultHeaderCheckBoxState();
            UpdateResultFilterCount(ActiveResults.Count);
            return;
        }

        var cache = GetOrBuildResultSearchCache();
        var matched = new HashSet<int>(cache.Count);
        var known = new HashSet<int>(cache.Count);
        int visibleRowCount = 0;

        for (int i = 0; i < cache.Count; i++)
        {
            var item = cache[i];
            known.Add(item.Index);

            if (!string.IsNullOrEmpty(exc) && KeywordFilter.MatchesAny(item.SearchText, exc))
                continue;
            if (!string.IsNullOrEmpty(inc) && !KeywordFilter.MatchesAll(item.SearchText, inc))
                continue;

            matched.Add(item.Index);
            visibleRowCount += item.RowCount;
        }

        bool sameAsBefore = _matchedResultIndices != null &&
                            _knownResultIndices != null &&
                            _matchedResultIndices.SetEquals(matched) &&
                            _knownResultIndices.SetEquals(known);

        _matchedResultIndices = matched;
        _knownResultIndices = known;

        if (!sameAsBefore)
            _resultsView?.Refresh();

        UpdateResultFilterCount(visibleRowCount);

        // 重いチェック解除と ListNodes 同期は Enter/フォーカス離脱時に即時、通常入力中は 400ms 停止後に実行
        if (syncSelectionImmediately)
        {
            _resultSelectionSyncTimer?.Stop();
            SyncFilteredOutResultsSelection();
        }
        else
        {
            ScheduleSelectionSync(version);
        }
    }

    private void ScheduleSelectionSync(int targetVersion)
    {
        _pendingSelectionSyncVersion = targetVersion;

        if (_resultSelectionSyncTimer == null)
        {
            _resultSelectionSyncTimer = new DispatcherTimer(DispatcherPriority.ContextIdle)
            {
                Interval = TimeSpan.FromMilliseconds(400)
            };
            _resultSelectionSyncTimer.Tick += (_, _) =>
            {
                _resultSelectionSyncTimer.Stop();
                if (_pendingSelectionSyncVersion == _resultFilterVersion)
                    SyncFilteredOutResultsSelection();
            };
        }

        _resultSelectionSyncTimer.Stop();
        _resultSelectionSyncTimer.Start();
    }

    /// <summary>結果欄の絞り込み・排除で非表示になった行のチェックを外し、ノード一覧・全タブにも同期する。</summary>
    private void SyncFilteredOutResultsSelection()
    {
        if (ActiveResults.Count == 0 || _matchedResultIndices == null)
        {
            UpdateResultHeaderCheckBoxState();
            return;
        }

        var visibleNodeNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in ActiveResults)
        {
            if (_matchedResultIndices.Contains(row.Index))
                visibleNodeNames.Add(row.Node);
        }

        var excludedNodeNames = new HashSet<string>(StringComparer.Ordinal);
        bool anyChanged = false;
        _suppressSelectionUpdate = true;
        try
        {
            foreach (var row in ActiveResults)
            {
                if (!visibleNodeNames.Contains(row.Node))
                {
                    excludedNodeNames.Add(row.Node);
                    if (row.IsSelected)
                    {
                        row.IsSelected = false;
                        anyChanged = true;
                    }
                }
            }

            if (excludedNodeNames.Count > 0)
            {
                foreach (var node in _nodes)
                {
                    if (node.IsSelected && excludedNodeNames.Contains(node.Name))
                    {
                        node.IsSelected = false;
                        anyChanged = true;
                    }
                }

                foreach (var tab in _resultTabs)
                {
                    if (ReferenceEquals(tab, _activeResultTab)) continue;
                    foreach (var otherRow in tab.Results)
                    {
                        if (otherRow.IsSelected && excludedNodeNames.Contains(otherRow.Node))
                        {
                            otherRow.IsSelected = false;
                            anyChanged = true;
                        }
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
            if (ChkShowSelectedOnly?.IsChecked == true)
                _nodesView?.Refresh();

            UpdateSelectedCount();
            SyncActiveProfileSelectedNodes();
        }
        UpdateResultHeaderCheckBoxState();
    }

    private void UpdateResultFilterCount(int? precomputedVisibleCount = null)
    {
        if (LblResultFilterCount == null || _resultsView == null) return;
        if (string.IsNullOrWhiteSpace(TxtResultFilter?.Text) && string.IsNullOrWhiteSpace(TxtResultExclude?.Text))
        {
            LblResultFilterCount.Text = "";
            return;
        }
        int visibleCount = precomputedVisibleCount ?? _resultsView.Cast<object>().Count();
        LblResultFilterCount.Text = LocalizationService.Format("Label_FilterShowingFmt", visibleCount, ActiveResults.Count);
    }

    private void BtnClearResults_Click(object sender, RoutedEventArgs e)
    {
        if (_activeResultTab == null) return;
        if (ReferenceEquals(_activeResultTab, _runningTab))
        {
            WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_TabMeasuringCannotClose"), "Info",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ResetResultFilterCache();
        ActiveResults.Clear();
        _activeResultTab.Summary = "";
        _activeResultTab.IsSaved = true;
        LblSummary.Content = "";
        LblResultFilterCount.Text = "";
        SaveTabsSession();
    }

    private void BtnClearLog_Click(object sender, RoutedEventArgs e)
    {
        var answer = WindowCenteredDialog.Show(
            this,
            LocalizationService.Get("Dlg_ClearLogConfirm"),
            LocalizationService.Get("Dlg_ClearLogTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes) return;

        TxtLog.Clear();
        SettingsService.DeleteAllLogFiles();
    }

    private void GridResults_Sorting(object sender, DataGridSortingEventArgs e)
    {
        var grid = (DataGrid)sender;
        e.Handled = true;

        ListSortDirection? nextDirection = e.Column.SortDirection switch
        {
            null => ListSortDirection.Descending,
            ListSortDirection.Descending => ListSortDirection.Ascending,
            ListSortDirection.Ascending => null,
            _ => ListSortDirection.Descending
        };

        _currentSortColumn = nextDirection.HasValue ? e.Column : null;
        _currentSortDirection = nextDirection;

        UpdateSortHeaderIndicators(grid, e.Column, nextDirection);
        e.Column.SortDirection = nextDirection;
        ReapplyCurrentSort();
    }

    /// <summary>タブ切替後やソート変更時に、現在選択中のソート条件をアクティブタブへ再適用する。</summary>
    private void ReapplyCurrentSort()
    {
        if (_resultsView is not ListCollectionView view) return;

        view.SortDescriptions.Clear();
        if (_currentSortColumn != null &&
            _currentSortDirection.HasValue &&
            !string.IsNullOrEmpty(_currentSortColumn.SortMemberPath))
        {
            _currentSortColumn.SortDirection = _currentSortDirection;
            view.CustomSort = new ResultComparer(_currentSortColumn.SortMemberPath, _currentSortDirection.Value, ActiveResults);
        }
        else
        {
            view.CustomSort = null;
            view.Refresh();
        }
    }

    /// <summary>測定完了時にアクティブタブがソート中であれば、新しい値で並び順を更新する。</summary>
    private void RefreshSortIfNeeded(ResultTabItem targetTab)
    {
        if (!ReferenceEquals(targetTab, _activeResultTab)) return;
        if (_resultsView is ListCollectionView { CustomSort: ResultComparer comparer } view)
        {
            comparer.RebuildCache();
            view.Refresh();
        }
    }

    private static void UpdateSortHeaderIndicators(DataGrid grid, DataGridColumn sortedColumn, ListSortDirection? direction)
    {
        foreach (var col in grid.Columns)
        {
            if (!ReferenceEquals(col, sortedColumn)) col.SortDirection = null;

            if (col.Header is string rawHeader)
            {
                string clean = rawHeader.TrimEnd(' ', '▲', '▼');
                col.Header = ReferenceEquals(col, sortedColumn) && direction.HasValue
                    ? $"{clean} {(direction.Value == ListSortDirection.Ascending ? "▲" : "▼")}"
                    : clean;
            }
        }
    }
}