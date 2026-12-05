using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;

namespace MC2CheckerGui;

/// <summary>ノード選択・結果フィルタリング・3段階循環ソートの UI イベント処理。</summary>
public partial class MainWindow
{
    private DataGridColumn? _currentSortColumn;
    private ListSortDirection? _currentSortDirection;

    private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
        => SetAllVisibleNodesSelected(true);

    private void BtnDeselectAll_Click(object sender, RoutedEventArgs e)
        => SetAllVisibleNodesSelected(false);

    private void SetAllVisibleNodesSelected(bool selected)
    {
        _suppressSelectionUpdate = true;
        foreach (var node in GetVisibleNodes()) node.IsSelected = selected;
        _suppressSelectionUpdate = false;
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
        UpdateSelectedCount();
        SyncActiveProfileSelectedNodes();
        SyncAllResultsFromNodeList();
    }

    private bool FilterNodeItem(object obj)
    {
        if (obj is not NodeItem item) return false;
        if (KeywordFilter.MatchesAny(item.Name, TxtNodeExclude?.Text)) return false;
        return KeywordFilter.MatchesAll(item.Name, TxtNodeFilter?.Text);
    }

    private bool FilterMeasureResult(object obj)
    {
        if (obj is not MeasureResult res) return false;
        var inc = TxtResultFilter?.Text;
        var exc = TxtResultExclude?.Text;
        if (string.IsNullOrWhiteSpace(inc) && string.IsNullOrWhiteSpace(exc)) return true;

        return KeywordFilter.MatchesResultGroup(ActiveResults, res.Index, inc, exc);
    }

    private void BtnClearNodeFilter_Click(object sender, RoutedEventArgs e) { TxtNodeFilter.Text = ""; TxtNodeFilter.Focus(); }
    private void BtnClearNodeExclude_Click(object sender, RoutedEventArgs e) { TxtNodeExclude.Text = ""; TxtNodeExclude.Focus(); }
    private void BtnClearResultFilter_Click(object sender, RoutedEventArgs e) { TxtResultFilter.Text = ""; TxtResultFilter.Focus(); }
    private void BtnClearResultExclude_Click(object sender, RoutedEventArgs e) { TxtResultExclude.Text = ""; TxtResultExclude.Focus(); }

    private void TxtNodeFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        _nodesView?.Refresh();
        UpdateSelectedCount();
    }

    private void TxtResultFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        _resultsView?.Refresh();
        UpdateResultFilterCount();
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

    private void UpdateResultFilterCount()
    {
        if (LblResultFilterCount == null || _resultsView == null) return;
        if (string.IsNullOrWhiteSpace(TxtResultFilter?.Text) && string.IsNullOrWhiteSpace(TxtResultExclude?.Text))
        {
            LblResultFilterCount.Text = "";
            return;
        }
        int visibleCount = _resultsView.Cast<object>().Count();
        LblResultFilterCount.Text = LocalizationService.Format("Label_FilterShowingFmt", visibleCount, ActiveResults.Count);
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