using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace MC2CheckerGui.Views.Controls;

/// <summary>左右分割表示で共通利用する測定結果ペイン（タブバー・キャッシュ検索・ソート・DataGrid）。</summary>
public partial class ResultPaneControl : UserControl
{
    public static readonly DependencyProperty ShowSplitAndLoadButtonsProperty = DependencyProperty.Register(
        nameof(ShowSplitAndLoadButtons),
        typeof(bool),
        typeof(ResultPaneControl),
        new PropertyMetadata(false));

    public static readonly DependencyProperty ActiveTabAccentBrushProperty = DependencyProperty.Register(
        nameof(ActiveTabAccentBrush),
        typeof(Brush),
        typeof(ResultPaneControl),
        new PropertyMetadata(LatencyBrushConverter.CreateFrozenBrush(0x21, 0x96, 0xF3)));

    private readonly ObservableCollection<MeasureResult> _emptyResults = [];
    private ICollectionView? _resultsView;
    private DataGridColumn? _sortColumn;
    private ListSortDirection? _sortDirection;

    private sealed record GroupFilterEntry(
        int Index,
        string SearchText,
        int RowCount,
        double? MaxAvgSpeed,
        double? MaxPeakSpeed,
        double? MinIpv4LatencyMs,
        double? MinIpv6LatencyMs);

    private DispatcherTimer? _filterDebounceTimer;
    private DispatcherTimer? _selectionSyncTimer;
    private List<GroupFilterEntry>? _groupSearchCache;
    private int _searchCacheCount = -1;
    private HashSet<int>? _matchedIndices;
    private HashSet<int>? _knownIndices;
    private string _lastFilterKey = "";
    private int _filterVersion;
    private int _pendingSelectionSyncVersion;

    private bool _suppressTabSelection;
    private bool _suppressFilterSync;
    private bool _suppressSplitToggle;

    private MeasureResult? _contextMenuRow;
    private DataGridTextColumn? _contextMenuColumn;
    private string? _contextMenuCellText;

    public int PaneIndex { get; set; }
    public ObservableCollection<ResultTabItem> Tabs { get; } = [];
    public ResultTabItem? ActiveTab { get; private set; }
    public ObservableCollection<MeasureResult> ActiveResults => ActiveTab?.Results ?? _emptyResults;
    public Func<ResultTabItem, bool>? IsRunningTabPredicate { get; set; }

    public bool ShowSplitAndLoadButtons
    {
        get => (bool)GetValue(ShowSplitAndLoadButtonsProperty);
        set => SetValue(ShowSplitAndLoadButtonsProperty, value);
    }

    public Brush ActiveTabAccentBrush
    {
        get => (Brush)GetValue(ActiveTabAccentBrushProperty);
        set => SetValue(ActiveTabAccentBrushProperty, value);
    }

    public string FilterText
    {
        get => TxtFilter.Text;
        set
        {
            _suppressFilterSync = true;
            try { TxtFilter.Text = value; }
            finally { _suppressFilterSync = false; }
        }
    }

    public string ExcludeText
    {
        get => TxtExclude.Text;
        set
        {
            _suppressFilterSync = true;
            try { TxtExclude.Text = value; }
            finally { _suppressFilterSync = false; }
        }
    }

    public ListBox TabListBox => ListTabs;

    public event Action<ResultTabItem>? ActiveTabChanged;
    public event Action<bool>? SplitToggled;
    public event Action? LoadResultsRequested;
    public event Action<ResultPaneControl, ResultTabItem>? CloseTabRequested;
    public event Action<ResultPaneControl, List<ResultTabItem>, ResultTabItem>? CloseMultipleTabsRequested;
    public event Action<ResultPaneControl, ResultTabItem>? ClearResultsRequested;
    public event Action<HashSet<string>, bool>? NodeSelectionBatchRequested;
    public event Action<string, string, MeasureResult, ObservableCollection<MeasureResult>>? AssignRouterGroupRequested;
    public event Action<object, MouseButtonEventArgs>? TabPreviewMouseDown;
    public event Action<object, MouseEventArgs>? TabPreviewMouseMove;
    public event Action<object, MouseButtonEventArgs>? TabPreviewMouseLeftButtonUp;
    public event Action? TabsSessionDirty;

    public ResultPaneControl()
    {
        InitializeComponent();
        ListTabs.ItemsSource = Tabs;
    }

    // =========================================================================
    // 公開制御 API
    // =========================================================================

    public void SwitchActiveTab(ResultTabItem? tab)
    {
        if (tab == null) return;

        DetachActiveTab();
        ResetFilterCache();

        ActiveTab = tab;
        ActiveTab.Results.CollectionChanged += Results_CollectionChanged;

        _suppressTabSelection = true;
        _suppressFilterSync = true;
        try
        {
            ListTabs.SelectedItem = tab;
            TxtFilter.Text = tab.FilterText ?? "";
            TxtExclude.Text = tab.ExcludeText ?? "";
            SelectComboItemByTag(CmbSpeedFilter, tab.SpeedFilterKey, "AVG_SPEED");
            TxtSpeedMin.Text = tab.SpeedFilterMin ?? "";
            SelectComboItemByTag(CmbLatencyFilter, tab.LatencyFilterKey, "IPV4_LATENCY");
            TxtLatencyMax.Text = tab.LatencyFilterMax ?? "";
        }
        finally
        {
            _suppressFilterSync = false;
            _suppressTabSelection = false;
        }

        GridResults.ItemsSource = tab.Results;
        _resultsView = CollectionViewSource.GetDefaultView(tab.Results);
        _resultsView.Filter = FilterMeasureResult;

        ReapplySort();
        UpdateIpColumnsVisibility();

        if (ActiveResults.Count > 0 && HasAnyActiveFilter())
        {
            FlushFilterAndSyncSelection();
        }
        else
        {
            UpdateHeaderCheckBoxState();
            UpdateFilterCount();
        }

        ActiveTabChanged?.Invoke(tab);
    }

    /// <summary>現在アクティブなタブのイベント購読と表示バインドを安全に解除する。</summary>
    public void DetachActiveTab()
    {
        if (ActiveTab != null)
        {
            ActiveTab.Results.CollectionChanged -= Results_CollectionChanged;
            ActiveTab = null;
        }

        ResetFilterCache();
        _resultsView = null;
        GridResults.ItemsSource = null;
    }

    public void SetSplitToggleChecked(bool enabled)
    {
        _suppressSplitToggle = true;
        try { BtnToggleSplit.IsChecked = enabled; }
        finally { _suppressSplitToggle = false; }
    }

    public void SetLoadButtonEnabled(bool enabled) => BtnLoadResults.IsEnabled = enabled;
    public void ScrollTabBarToRightEnd() => TabScrollViewer.ScrollToRightEnd();
    public void ScrollResultIntoView(MeasureResult row) => GridResults.ScrollIntoView(row);
    public void RefreshGridItems() => GridResults.Items.Refresh();

    public void SuppressTabSelectionChanged(bool suppress) => _suppressTabSelection = suppress;

    public void ClearActiveTabResults()
    {
        if (ActiveTab == null) return;

        ResetFilterCache();
        ActiveResults.Clear();
        ActiveTab.Summary = "";
        ActiveTab.FilterText = "";
        ActiveTab.ExcludeText = "";
        ActiveTab.SpeedFilterMin = "";
        ActiveTab.LatencyFilterMax = "";
        ActiveTab.IsSaved = true;

        _suppressFilterSync = true;
        try
        {
            TxtFilter.Text = "";
            TxtExclude.Text = "";
            TxtSpeedMin.Text = "";
            TxtLatencyMax.Text = "";
        }
        finally { _suppressFilterSync = false; }

        LblFilterCount.Text = "";
        UpdateHeaderCheckBoxState();
    }

    public void RefreshHeaders()
    {
        if (GridResults.Columns.Count < 16) return;

        GridResults.Columns[1].Header = "#";
        GridResults.Columns[2].Header = LocalizationService.Get("Col_NodeName");
        GridResults.Columns[3].Header = LocalizationService.Get("Col_Status");
        GridResults.Columns[4].Header = LocalizationService.Get("Col_Region");
        GridResults.Columns[5].Header = LocalizationService.Get("Col_Average");
        GridResults.Columns[6].Header = LocalizationService.Get("Col_Peak");
        GridResults.Columns[7].Header = LocalizationService.Get("Col_Received");
        ColIpv4.Header = LocalizationService.Get("Col_IPv4");
        ColIpv4Host.Header = "Host (v4)";
        ColIpv4Latency.Header = LocalizationService.Get("Col_Response");
        ColIpv6.Header = LocalizationService.Get("Col_IPv6");
        ColIpv6Host.Header = "Host (v6)";
        ColIpv6Latency.Header = LocalizationService.Get("Col_Response");
        ColStartup.Header = LocalizationService.Get("Col_Startup");
        GridResults.Columns[^1].Header = LocalizationService.Get("Col_Details");

        if (_sortColumn != null && _sortDirection.HasValue)
            UpdateSortHeaderIndicators(_sortColumn, _sortDirection);
    }

    public void UpdateIpColumnsVisibility(string? overrideMode = null)
    {
        bool showIpv4, showIpv6;
        if (!string.IsNullOrEmpty(overrideMode))
        {
            showIpv4 = overrideMode != "IPV6";
            showIpv6 = overrideMode != "IPV4";
        }
        else if (ActiveResults.Count > 0)
        {
            bool hasIpv4 = ActiveResults.Any(r =>
                (!string.IsNullOrWhiteSpace(r.Ipv4) && r.Ipv4 != "-") ||
                (!string.IsNullOrWhiteSpace(r.Ipv4Host) && r.Ipv4Host != "-") ||
                r.Ipv4LatencyMs.HasValue);
            bool hasIpv6 = ActiveResults.Any(r =>
                (!string.IsNullOrWhiteSpace(r.Ipv6) && r.Ipv6 != "-") ||
                (!string.IsNullOrWhiteSpace(r.Ipv6Host) && r.Ipv6Host != "-") ||
                r.Ipv6LatencyMs.HasValue);

            if (hasIpv4 || hasIpv6)
            {
                showIpv4 = hasIpv4;
                showIpv6 = hasIpv6;
            }
            else
            {
                showIpv4 = SettingsService.MeasureIpMode != "IPV6";
                showIpv6 = SettingsService.MeasureIpMode != "IPV4";
            }
        }
        else
        {
            showIpv4 = SettingsService.MeasureIpMode != "IPV6";
            showIpv6 = SettingsService.MeasureIpMode != "IPV4";
        }

        double ipv4Width = PaneIndex == 0 ? 125 : 120;
        double ipv6Width = PaneIndex == 0 ? 210 : 190;
        double latencyWidth = PaneIndex == 0 ? 75 : 70;
        double startupWidth = PaneIndex == 0 ? 78 : 75;

        ColIpv4.Visibility = showIpv4 ? Visibility.Visible : Visibility.Collapsed;
        ColIpv4.Width = showIpv4 ? new DataGridLength(ipv4Width) : new DataGridLength(0);

        ColIpv4Host.Visibility = showIpv4 ? Visibility.Visible : Visibility.Collapsed;
        ColIpv4Host.Width = showIpv4 ? DataGridLength.Auto : new DataGridLength(0);

        ColIpv4Latency.Visibility = showIpv4 ? Visibility.Visible : Visibility.Collapsed;
        ColIpv4Latency.Width = showIpv4 ? new DataGridLength(latencyWidth) : new DataGridLength(0);

        ColIpv6.Visibility = showIpv6 ? Visibility.Visible : Visibility.Collapsed;
        ColIpv6.Width = showIpv6 ? new DataGridLength(ipv6Width) : new DataGridLength(0);

        ColIpv6Host.Visibility = showIpv6 ? Visibility.Visible : Visibility.Collapsed;
        ColIpv6Host.Width = showIpv6 ? DataGridLength.Auto : new DataGridLength(0);

        ColIpv6Latency.Visibility = showIpv6 ? Visibility.Visible : Visibility.Collapsed;
        ColIpv6Latency.Width = showIpv6 ? new DataGridLength(latencyWidth) : new DataGridLength(0);

        bool showStartup = ActiveTab?.TestModeTag == "YT_SPEED" || ActiveResults.Any(r => r.StartupSec.HasValue);
        ColStartup.Visibility = showStartup ? Visibility.Visible : Visibility.Collapsed;
        ColStartup.Width = showStartup ? new DataGridLength(startupWidth) : new DataGridLength(0);

        GridResults.UpdateLayout();
    }

    /// <summary>測定行の確定・更新時に、有効なソートおよび絞込/除外フィルタを再評価する。</summary>
    public void RefreshAfterRowUpdate(ResultTabItem targetTab, bool syncSelectionImmediately = false)
    {
        if (!ReferenceEquals(targetTab, ActiveTab)) return;

        if (_resultsView is ListCollectionView { CustomSort: ResultComparer comparer })
            comparer.RebuildCache();

        bool viewRefreshed = false;
        bool hasFilter = HasAnyActiveFilter();
        if (hasFilter)
        {
            _filterDebounceTimer?.Stop();
            var spec = GetCurrentFilterSpec();
            viewRefreshed = ApplyFilter(spec, syncSelectionImmediately);
        }
        else if (_matchedIndices != null)
        {
            _filterDebounceTimer?.Stop();
            viewRefreshed = ApplyFilter(FilterSpec.Empty, syncSelectionImmediately);
        }

        if (!viewRefreshed && _resultsView is ListCollectionView { CustomSort: not null } view)
            view.Refresh();
    }

    public void UpdateHeaderCheckBoxState()
    {
        if (ChkSelectAll == null) return;
        var primaryRows = GetVisibleRows().Where(r => r.IsPrimaryRow).ToList();
        if (primaryRows.Count == 0)
        {
            ChkSelectAll.IsChecked = false;
            return;
        }
        int checkedCount = primaryRows.Count(r => r.IsSelected);
        ChkSelectAll.IsChecked = checkedCount == primaryRows.Count ? true : (checkedCount == 0 ? false : null);
    }

    public void UpdateFilterCount(int? precomputedVisibleCount = null)
    {
        if (_resultsView == null || !HasAnyActiveFilter())
        {
            LblFilterCount.Text = "";
            return;
        }
        int visibleCount = precomputedVisibleCount ?? _resultsView.Cast<object>().Count();
        LblFilterCount.Text = LocalizationService.Format("Label_FilterShowingFmt", visibleCount, ActiveResults.Count);
    }

    public void FlushFilterAndSyncSelection()
    {
        _filterDebounceTimer?.Stop();
        _selectionSyncTimer?.Stop();
        ApplyFilter(GetCurrentFilterSpec(), syncSelectionImmediately: true);
    }

    public void ApplySavedColumnWidths(Dictionary<int, double>? widths)
    {
        if (widths is not { Count: > 0 }) return;
        foreach (var (colIdx, width) in widths)
        {
            if (colIdx >= 1 && colIdx < GridResults.Columns.Count - 1 && width >= 30)
                GridResults.Columns[colIdx].Width = new DataGridLength(width);
        }
    }

    public void CollectColumnWidths(Dictionary<int, double> dest)
    {
        for (int i = 1; i < GridResults.Columns.Count - 1; i++)
        {
            var col = GridResults.Columns[i];
            if (col.Visibility == Visibility.Visible && col.ActualWidth > 0)
                dest[i] = col.ActualWidth;
        }
    }

    // =========================================================================
    // フィルタキャッシュ・ソート内部処理
    // =========================================================================

    private IEnumerable<MeasureResult> GetVisibleRows() => _resultsView?.Cast<MeasureResult>() ?? ActiveResults;

    private readonly record struct FilterSpec(
        string Inc,
        string Exc,
        string SpeedKey,
        double? SpeedMin,
        string LatencyKey,
        double? LatencyMax,
        string FilterKey)
    {
        public static readonly FilterSpec Empty = new("", "", "AVG_SPEED", null, "IPV4_LATENCY", null, "\n\n\n\n\n");
        public bool HasAny => !string.IsNullOrEmpty(Inc) || !string.IsNullOrEmpty(Exc) || SpeedMin.HasValue || LatencyMax.HasValue;
    }

    private static string GetSelectedTag(ComboBox? combo, string fallback)
        => (combo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? fallback;

    private static void SelectComboItemByTag(ComboBox? combo, string? key, string fallback)
    {
        if (combo == null) return;
        string target = string.IsNullOrWhiteSpace(key) ? fallback : key;
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), target, StringComparison.Ordinal))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0)
            combo.SelectedIndex = 0;
    }

    private static bool TryParseMetricThreshold(string? text, out double threshold)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            threshold = 0;
            return false;
        }
        return double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out threshold)
               && double.IsFinite(threshold);
    }

    private bool HasAnyActiveFilter()
        => !string.IsNullOrWhiteSpace(TxtFilter?.Text)
           || !string.IsNullOrWhiteSpace(TxtExclude?.Text)
           || TryParseMetricThreshold(TxtSpeedMin?.Text, out _)
           || TryParseMetricThreshold(TxtLatencyMax?.Text, out _);

    private FilterSpec GetCurrentFilterSpec()
    {
        string inc = TxtFilter?.Text.Trim() ?? "";
        string exc = TxtExclude?.Text.Trim() ?? "";
        string speedKey = GetSelectedTag(CmbSpeedFilter, "AVG_SPEED");
        double? speedMin = TryParseMetricThreshold(TxtSpeedMin?.Text, out double sVal) ? sVal : null;
        string latencyKey = GetSelectedTag(CmbLatencyFilter, "IPV4_LATENCY");
        double? latencyMax = TryParseMetricThreshold(TxtLatencyMax?.Text, out double lVal) ? lVal : null;

        string sKeyStr = speedMin.HasValue ? speedMin.Value.ToString("R", CultureInfo.InvariantCulture) : "";
        string lKeyStr = latencyMax.HasValue ? latencyMax.Value.ToString("R", CultureInfo.InvariantCulture) : "";
        return new FilterSpec(inc, exc, speedKey, speedMin, latencyKey, latencyMax,
            $"{inc}\n{exc}\n{speedKey}\n{sKeyStr}\n{latencyKey}\n{lKeyStr}");
    }

    private static double? MaxNullable(double? current, double? candidate)
    {
        if (!candidate.HasValue) return current;
        if (!current.HasValue || candidate.Value > current.Value) return candidate;
        return current;
    }

    private static double? MinNullable(double? current, double? candidate)
    {
        if (!candidate.HasValue) return current;
        if (!current.HasValue || candidate.Value < current.Value) return candidate;
        return current;
    }

    private static bool MatchesSpeedMin(double? value, double threshold)
        => value.HasValue && value.Value >= threshold;

    private static bool MatchesLatencyMax(double? value, double threshold)
        => value.HasValue && value.Value <= threshold;

    private bool FilterMeasureResult(object obj)
    {
        if (obj is not MeasureResult res) return false;
        var spec = GetCurrentFilterSpec();
        if (!spec.HasAny) return true;

        if (_matchedIndices != null && _knownIndices != null && _knownIndices.Contains(res.Index))
            return _matchedIndices.Contains(res.Index);

        if ((!string.IsNullOrEmpty(spec.Inc) || !string.IsNullOrEmpty(spec.Exc)) &&
            !KeywordFilter.MatchesResultGroup(ActiveResults, res.Index, spec.Inc, spec.Exc))
            return false;

        if (spec.SpeedMin.HasValue || spec.LatencyMax.HasValue)
        {
            double? maxSpeed = null;
            double? minLatency = null;
            for (int i = 0; i < ActiveResults.Count; i++)
            {
                var r = ActiveResults[i];
                if (r.Index != res.Index) continue;

                if (spec.SpeedMin.HasValue)
                {
                    double? sv = spec.SpeedKey == "PEAK_SPEED" ? r.PeakSpeed : r.AvgSpeed;
                    maxSpeed = MaxNullable(maxSpeed, sv);
                }
                if (spec.LatencyMax.HasValue)
                {
                    double? lv = spec.LatencyKey == "IPV6_LATENCY" ? r.Ipv6LatencyMs : r.Ipv4LatencyMs;
                    minLatency = MinNullable(minLatency, lv);
                }
            }

            if (spec.SpeedMin.HasValue && !MatchesSpeedMin(maxSpeed, spec.SpeedMin.Value))
                return false;
            if (spec.LatencyMax.HasValue && !MatchesLatencyMax(minLatency, spec.LatencyMax.Value))
                return false;
        }

        return true;
    }

    private void ResetFilterCache()
    {
        _filterDebounceTimer?.Stop();
        _selectionSyncTimer?.Stop();
        _groupSearchCache = null;
        _searchCacheCount = -1;
        _matchedIndices = null;
        _knownIndices = null;
        _lastFilterKey = "";
        _filterVersion++;
    }

    private List<GroupFilterEntry> GetOrBuildSearchCache()
    {
        bool isMeasuring = ActiveTab != null && IsRunningTabPredicate?.Invoke(ActiveTab) == true;
        if (!isMeasuring && _groupSearchCache != null && _searchCacheCount == ActiveResults.Count)
            return _groupSearchCache;

        var groups = new Dictionary<int, (StringBuilder Sb, int RowCount, double? MaxAvg, double? MaxPeak, double? MaxV4, double? MaxV6)>(ActiveResults.Count);

        for (int i = 0; i < ActiveResults.Count; i++)
        {
            var r = ActiveResults[i];
            if (!groups.TryGetValue(r.Index, out var acc))
                acc = (new StringBuilder(160), 0, null, null, null, null);

            KeywordFilter.AppendSearchableText(acc.Sb, r);
            acc.RowCount++;
            acc.MaxAvg = MaxNullable(acc.MaxAvg, r.AvgSpeed);
            acc.MaxPeak = MaxNullable(acc.MaxPeak, r.PeakSpeed);
            acc.MaxV4 = MinNullable(acc.MaxV4, r.Ipv4LatencyMs);
            acc.MaxV6 = MinNullable(acc.MaxV6, r.Ipv6LatencyMs);
            groups[r.Index] = acc;
        }

        var cache = new List<GroupFilterEntry>(groups.Count);
        foreach (var kv in groups)
        {
            var a = kv.Value;
            cache.Add(new GroupFilterEntry(kv.Key, a.Sb.ToString(), a.RowCount, a.MaxAvg, a.MaxPeak, a.MaxV4, a.MaxV6));
        }

        if (!isMeasuring)
        {
            _groupSearchCache = cache;
            _searchCacheCount = ActiveResults.Count;
        }
        else
        {
            _groupSearchCache = null;
            _searchCacheCount = -1;
        }

        return cache;
    }

    private bool ApplyFilter(FilterSpec spec, bool syncSelectionImmediately = false)
    {
        int version = ++_filterVersion;
        _lastFilterKey = spec.FilterKey;

        if (!spec.HasAny || ActiveResults.Count == 0)
        {
            _selectionSyncTimer?.Stop();
            bool hadFilter = _matchedIndices != null;
            _matchedIndices = null;
            _knownIndices = null;
            if (hadFilter) _resultsView?.Refresh();
            UpdateHeaderCheckBoxState();
            UpdateFilterCount(ActiveResults.Count);
            return hadFilter && _resultsView != null;
        }

        var cache = GetOrBuildSearchCache();
        var matched = new HashSet<int>(cache.Count);
        var known = new HashSet<int>(cache.Count);
        int visibleRowCount = 0;

        for (int i = 0; i < cache.Count; i++)
        {
            var item = cache[i];
            known.Add(item.Index);

            if (!string.IsNullOrEmpty(spec.Exc) && KeywordFilter.MatchesAny(item.SearchText, spec.Exc))
                continue;
            if (!string.IsNullOrEmpty(spec.Inc) && !KeywordFilter.MatchesAll(item.SearchText, spec.Inc))
                continue;
            if (spec.SpeedMin.HasValue)
            {
                double? sv = spec.SpeedKey == "PEAK_SPEED" ? item.MaxPeakSpeed : item.MaxAvgSpeed;
                if (!MatchesSpeedMin(sv, spec.SpeedMin.Value))
                    continue;
            }
            if (spec.LatencyMax.HasValue)
            {
                double? lv = spec.LatencyKey == "IPV6_LATENCY" ? item.MinIpv6LatencyMs : item.MinIpv4LatencyMs;
                if (!MatchesLatencyMax(lv, spec.LatencyMax.Value))
                    continue;
            }

            matched.Add(item.Index);
            visibleRowCount += item.RowCount;
        }

        bool sameAsBefore = _matchedIndices != null &&
                            _knownIndices != null &&
                            _matchedIndices.SetEquals(matched) &&
                            _knownIndices.SetEquals(known);

        _matchedIndices = matched;
        _knownIndices = known;

        bool refreshed = !sameAsBefore && _resultsView != null;
        if (refreshed)
            _resultsView!.Refresh();

        UpdateFilterCount(visibleRowCount);

        // 左ペイン（メイン）の絞り込み時のみ、除外行のノード選択連動を実行
        if (PaneIndex != 0)
        {
            UpdateHeaderCheckBoxState();
            return refreshed;
        }

        if (syncSelectionImmediately)
        {
            _selectionSyncTimer?.Stop();
            SyncFilteredOutSelection();
        }
        else
        {
            _pendingSelectionSyncVersion = version;
            _selectionSyncTimer ??= CreateDebounceTimer(400, DispatcherPriority.ContextIdle, () =>
            {
                if (_pendingSelectionSyncVersion == _filterVersion)
                    SyncFilteredOutSelection();
            });
            _selectionSyncTimer.Stop();
            _selectionSyncTimer.Start();
        }

        return refreshed;
    }

    private void SyncFilteredOutSelection()
    {
        if (ActiveResults.Count == 0 || _matchedIndices == null)
        {
            UpdateHeaderCheckBoxState();
            return;
        }

        var visibleNodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in ActiveResults)
        {
            if (_matchedIndices.Contains(row.Index))
                visibleNodes.Add(row.Node);
        }

        var excludedNodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in ActiveResults)
        {
            if (!visibleNodes.Contains(row.Node))
                excludedNodes.Add(row.Node);
        }

        NodeSelectionBatchRequested?.Invoke(excludedNodes, false);
    }

    private void ReapplySort()
    {
        if (_resultsView is not ListCollectionView view) return;

        view.SortDescriptions.Clear();
        if (_sortColumn != null && _sortDirection.HasValue && !string.IsNullOrEmpty(_sortColumn.SortMemberPath))
        {
            _sortColumn.SortDirection = _sortDirection;
            view.CustomSort = new ResultComparer(_sortColumn.SortMemberPath, _sortDirection.Value, ActiveResults);
        }
        else
        {
            view.CustomSort = null;
            view.Refresh();
        }
    }

    private void UpdateSortHeaderIndicators(DataGridColumn sortedColumn, ListSortDirection? direction)
    {
        foreach (var col in GridResults.Columns)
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

    private static DispatcherTimer CreateDebounceTimer(int intervalMs, DispatcherPriority priority, Action callback)
    {
        var timer = new DispatcherTimer(priority) { Interval = TimeSpan.FromMilliseconds(intervalMs) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            callback();
        };
        return timer;
    }

    // =========================================================================
    // UI イベントハンドラ
    // =========================================================================

    private void Results_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add &&
            _resultsView is ListCollectionView { CustomSort: ResultComparer comparer })
        {
            comparer.RebuildCache();
        }

        bool hasFilter = HasAnyActiveFilter();
        if (hasFilter)
        {
            _lastFilterKey = "";
            _filterDebounceTimer ??= CreateDebounceTimer(60, DispatcherPriority.Background, () =>
            {
                ApplyFilter(GetCurrentFilterSpec(), syncSelectionImmediately: false);
            });
            _filterDebounceTimer.Stop();
            _filterDebounceTimer.Start();
        }
        else
        {
            UpdateFilterCount();
        }
    }

    private void TxtFilter_TextChanged(object sender, TextChangedEventArgs e)
        => ScheduleFilterUpdate(immediate: false);

    private void CmbMetricFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFilterSync || !IsLoaded) return;
        ScheduleFilterUpdate(immediate: true);
    }

    private void TxtMetricThreshold_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (sender is not TextBox tb) return;
        foreach (char c in e.Text)
        {
            if (char.IsDigit(c)) continue;
            if (c == '.' && !tb.Text.Contains('.')) continue;
            e.Handled = true;
            return;
        }
    }

    private void ScheduleFilterUpdate(bool immediate)
    {
        if (_suppressFilterSync) return;

        if (ActiveTab != null)
        {
            ActiveTab.FilterText = TxtFilter.Text;
            ActiveTab.ExcludeText = TxtExclude.Text;
            ActiveTab.SpeedFilterKey = GetSelectedTag(CmbSpeedFilter, "AVG_SPEED");
            ActiveTab.SpeedFilterMin = TxtSpeedMin.Text;
            ActiveTab.LatencyFilterKey = GetSelectedTag(CmbLatencyFilter, "IPV4_LATENCY");
            ActiveTab.LatencyFilterMax = TxtLatencyMax.Text;
        }

        var spec = GetCurrentFilterSpec();
        if (string.Equals(spec.FilterKey, _lastFilterKey, StringComparison.Ordinal)) return;

        _selectionSyncTimer?.Stop();

        if (immediate || !spec.HasAny)
        {
            _filterDebounceTimer?.Stop();
            ApplyFilter(spec, syncSelectionImmediately: false);
            return;
        }

        _filterDebounceTimer ??= CreateDebounceTimer(60, DispatcherPriority.Background, () =>
        {
            ApplyFilter(GetCurrentFilterSpec(), syncSelectionImmediately: false);
        });
        _filterDebounceTimer.Stop();
        _filterDebounceTimer.Start();
    }

    private void TxtFilter_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        FlushFilterAndSyncSelection();
    }

    private void TxtFilter_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_filterDebounceTimer is { IsEnabled: true } || _selectionSyncTimer is { IsEnabled: true })
            FlushFilterAndSyncSelection();
    }

    private void BtnClearFilter_Click(object sender, RoutedEventArgs e) { TxtFilter.Text = ""; TxtFilter.Focus(); }
    private void BtnClearExclude_Click(object sender, RoutedEventArgs e) { TxtExclude.Text = ""; TxtExclude.Focus(); }
    private void BtnClearSpeedFilter_Click(object sender, RoutedEventArgs e) { TxtSpeedMin.Text = ""; TxtSpeedMin.Focus(); }
    private void BtnClearLatencyFilter_Click(object sender, RoutedEventArgs e) { TxtLatencyMax.Text = ""; TxtLatencyMax.Focus(); }

    private void ListTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTabSelection) return;
        if (ListTabs.SelectedItem is ResultTabItem selected && !ReferenceEquals(selected, ActiveTab))
        {
            SwitchActiveTab(selected);
            TabsSessionDirty?.Invoke();
        }
    }

    private void TabScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta > 0) TabScrollViewer.LineLeft();
        else TabScrollViewer.LineRight();
        e.Handled = true;
    }

    private void ResultTab_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        => TabPreviewMouseDown?.Invoke(sender, e);

    private void ResultTab_PreviewMouseMove(object sender, MouseEventArgs e)
        => TabPreviewMouseMove?.Invoke(sender, e);

    private void ResultTab_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        => TabPreviewMouseLeftButtonUp?.Invoke(sender, e);

    private void BtnCloseTab_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { CommandParameter: ResultTabItem tab })
            CloseTabRequested?.Invoke(this, tab);
    }

    private void ResultTab_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ResultTabItem tab, ContextMenu: ContextMenu menu })
            return;

        int idx = Tabs.IndexOf(tab);
        bool isRunning = IsRunningTabPredicate?.Invoke(tab) == true;
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            switch (item.Name)
            {
                case "MenuTabClose":
                    item.IsEnabled = !isRunning;
                    break;
                case "MenuTabCloseOthers":
                    item.IsEnabled = Tabs.Count > 1;
                    break;
                case "MenuTabCloseToRight":
                    item.IsEnabled = idx >= 0 && idx < Tabs.Count - 1;
                    break;
            }
        }
    }

    private void TabMenuClose_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { CommandParameter: ResultTabItem tab })
            CloseTabRequested?.Invoke(this, tab);
    }

    private void TabMenuCloseOthers_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { CommandParameter: ResultTabItem keepTab })
            CloseMultipleTabsRequested?.Invoke(this, [.. Tabs.Where(t => !ReferenceEquals(t, keepTab))], keepTab);
    }

    private void TabMenuCloseToRight_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { CommandParameter: ResultTabItem baseTab }) return;
        int idx = Tabs.IndexOf(baseTab);
        if (idx >= 0 && idx < Tabs.Count - 1)
            CloseMultipleTabsRequested?.Invoke(this, [.. Tabs.Skip(idx + 1)], baseTab);
    }

    private void BtnToggleSplit_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSplitToggle) return;
        SplitToggled?.Invoke(BtnToggleSplit.IsChecked == true);
    }

    private void BtnClearResults_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveTab != null)
            ClearResultsRequested?.Invoke(this, ActiveTab);
    }

    private void BtnLoadResults_Click(object sender, RoutedEventArgs e)
        => LoadResultsRequested?.Invoke();

    private void GridResults_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        ListSortDirection? next = e.Column.SortDirection switch
        {
            null => ListSortDirection.Descending,
            ListSortDirection.Descending => ListSortDirection.Ascending,
            ListSortDirection.Ascending => null,
            _ => ListSortDirection.Descending
        };

        _sortColumn = next.HasValue ? e.Column : null;
        _sortDirection = next;
        UpdateSortHeaderIndicators(e.Column, next);
        e.Column.SortDirection = next;
        ReapplySort();
    }

    private void GridResults_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        DataGridCell? cell = null;
        DataGridRow? row = null;
        var dep = e.OriginalSource as DependencyObject;
        while (dep != null && (cell == null || row == null))
        {
            cell ??= dep as DataGridCell;
            row ??= dep as DataGridRow;
            dep = dep is Visual or Visual3D
                ? VisualTreeHelper.GetParent(dep)
                : LogicalTreeHelper.GetParent(dep);
        }

        if (row?.Item is MeasureResult result)
        {
            // 複数行選択中で選択済みの行上を右クリックした場合は選択状態を維持する
            bool keepMultiSelection = GridResults.SelectedItems.Count > 1 && GridResults.SelectedItems.Contains(result);
            if (!keepMultiSelection)
            {
                GridResults.SelectedItems.Clear();
                GridResults.SelectedItem = result;
            }

            _contextMenuRow = result;
            _contextMenuColumn = cell?.Column as DataGridTextColumn;
            _contextMenuCellText = ExtractCellDisplayText(cell, result);
        }
        else
        {
            _contextMenuRow = null;
            _contextMenuColumn = null;
            _contextMenuCellText = null;
        }
    }

    private void GridResults_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // キーボード操作（Shift+F10 / アプリケーションキー）で開いた場合は選択状態から対象を決定する
        if (e.CursorLeft < 0 && e.CursorTop < 0)
        {
            _contextMenuRow = GridResults.SelectedItem as MeasureResult;
            _contextMenuColumn = GridResults.CurrentCell.Column as DataGridTextColumn;
            _contextMenuCellText = _contextMenuRow != null && _contextMenuColumn != null
                ? FormatColumnValue(_contextMenuColumn, _contextMenuRow)
                : null;
        }

        var selectedRows = GetSelectedRowsInDisplayOrder();
        bool isMultiSelected = selectedRows.Count > 1;

        // 複数行選択時はノード割り当てメニューと分割線を非表示にし、コピー系のみ表示する
        var assignVisibility = isMultiSelected ? Visibility.Collapsed : Visibility.Visible;
        foreach (var item in GridResultsContextMenu.Items.OfType<MenuItem>())
        {
            if (item.Tag is string)
                item.Visibility = assignVisibility;
        }
        MenuAssignSeparator.Visibility = assignVisibility;

        if (isMultiSelected)
        {
            MenuCopyCell.IsEnabled = _contextMenuColumn != null &&
                selectedRows.Any(r => !string.IsNullOrEmpty(FormatColumnValue(_contextMenuColumn, r)));
            MenuCopyRow.IsEnabled = true;
        }
        else
        {
            var targetRow = _contextMenuRow ?? selectedRows.FirstOrDefault();
            MenuCopyCell.IsEnabled = !string.IsNullOrEmpty(_contextMenuCellText);
            MenuCopyRow.IsEnabled = targetRow != null;
        }
    }

    private void MenuCopyCell_Click(object sender, RoutedEventArgs e)
    {
        var selectedRows = GetSelectedRowsInDisplayOrder();
        if (selectedRows.Count > 1)
        {
            if (_contextMenuColumn == null) return;
            var lines = selectedRows.Select(r => FormatColumnValue(_contextMenuColumn, r)).ToList();
            if (lines.Any(s => !string.IsNullOrEmpty(s)))
                TrySetClipboardText(string.Join(Environment.NewLine, lines));
            return;
        }

        if (!string.IsNullOrEmpty(_contextMenuCellText))
            TrySetClipboardText(_contextMenuCellText);
    }

    private void MenuCopyRow_Click(object sender, RoutedEventArgs e)
    {
        var selectedRows = GetSelectedRowsInDisplayOrder();
        if (selectedRows.Count == 0 && _contextMenuRow != null)
            selectedRows.Add(_contextMenuRow);
        if (selectedRows.Count == 0) return;

        var visibleColumns = GridResults.Columns
            .OrderBy(c => c.DisplayIndex)
            .Where(c => c.Visibility == Visibility.Visible && c is DataGridTextColumn)
            .ToList();
        if (visibleColumns.Count == 0) return;

        var lines = new List<string>(selectedRows.Count);
        foreach (var row in selectedRows)
        {
            var values = new List<string>(visibleColumns.Count);
            foreach (var col in visibleColumns)
                values.Add(FormatColumnValue(col, row));
            lines.Add(string.Join("\t", values));
        }

        TrySetClipboardText(string.Join(Environment.NewLine, lines));
    }

    private List<MeasureResult> GetSelectedRowsInDisplayOrder()
    {
        var selected = GridResults.SelectedItems.OfType<MeasureResult>().ToList();
        if (selected.Count <= 1)
            return selected;

        var selectedSet = new HashSet<MeasureResult>(selected);
        var ordered = new List<MeasureResult>(selected.Count);
        foreach (var row in GetVisibleRows())
        {
            if (selectedSet.Remove(row))
                ordered.Add(row);
        }

        if (selectedSet.Count > 0)
        {
            foreach (var row in selected)
            {
                if (selectedSet.Remove(row))
                    ordered.Add(row);
            }
        }

        return ordered;
    }

    private static string? ExtractCellDisplayText(DataGridCell? cell, MeasureResult row)
    {
        if (cell?.Column is not DataGridTextColumn)
            return null;

        if (cell.Content is TextBlock tb)
            return tb.Text;

        return FormatColumnValue(cell.Column, row);
    }

    private static string FormatColumnValue(DataGridColumn? column, MeasureResult row)
    {
        if (column is not DataGridTextColumn { Binding: Binding binding })
            return "";

        return binding.Path?.Path switch
        {
            nameof(MeasureResult.IndexText) => row.IndexText,
            nameof(MeasureResult.Node) => row.Node ?? "",
            nameof(MeasureResult.Status) => row.Status ?? "",
            nameof(MeasureResult.RegionCode) => row.RegionCode ?? "",
            nameof(MeasureResult.AvgSpeed) => row.AvgSpeed.HasValue ? $"{row.AvgSpeed.Value:F2} MB/s" : "-",
            nameof(MeasureResult.PeakSpeed) => row.PeakSpeed.HasValue ? $"{row.PeakSpeed.Value:F2} MB/s" : "-",
            nameof(MeasureResult.TotalMb) or nameof(MeasureResult.TotalMbDisplay) => row.TotalMbDisplay,
            nameof(MeasureResult.Ipv4) => row.Ipv4 ?? "",
            nameof(MeasureResult.Ipv4Host) => row.Ipv4Host ?? "",
            nameof(MeasureResult.Ipv4LatencyMs) => row.Ipv4LatencyMs.HasValue ? $"{row.Ipv4LatencyMs.Value:F0} ms" : "-",
            nameof(MeasureResult.Ipv6) => row.Ipv6 ?? "",
            nameof(MeasureResult.Ipv6Host) => row.Ipv6Host ?? "",
            nameof(MeasureResult.Ipv6LatencyMs) => row.Ipv6LatencyMs.HasValue ? $"{row.Ipv6LatencyMs.Value:F0} ms" : "-",
            nameof(MeasureResult.StartupSec) => row.StartupSec.HasValue ? $"{row.StartupSec.Value:F2} s" : "-",
            nameof(MeasureResult.Detail) => row.Detail ?? "",
            _ => ""
        };
    }

    private static void TrySetClipboardText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            Clipboard.SetText(text);
        }
        catch
        {
            try { Clipboard.SetDataObject(text, copy: false); } catch { }
        }
    }

    private void MenuAssignRouterGroup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string groupName } menuItem) return;
        if (GridResults.SelectedItem is not MeasureResult selectedResult)
        {
            AssignRouterGroupRequested?.Invoke(groupName, menuItem.Header?.ToString() ?? groupName, null!, ActiveResults);
            return;
        }
        AssignRouterGroupRequested?.Invoke(groupName, menuItem.Header?.ToString() ?? groupName, selectedResult, ActiveResults);
    }

    private void RowCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: MeasureResult row }) return;

        bool isChecked = row.IsSelected;
        var targetNodes = new HashSet<string>(StringComparer.Ordinal) { row.Node };

        if (GridResults.SelectedItems.Count > 1 && GridResults.SelectedItems.Contains(row))
        {
            foreach (var item in GridResults.SelectedItems)
            {
                if (item is MeasureResult selectedRow)
                    targetNodes.Add(selectedRow.Node);
            }
        }

        NodeSelectionBatchRequested?.Invoke(targetNodes, isChecked);
    }

    private void ChkSelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox headerChk) return;
        bool targetState = headerChk.IsChecked == true;
        var visibleNodes = new HashSet<string>(GetVisibleRows().Select(r => r.Node), StringComparer.Ordinal);
        NodeSelectionBatchRequested?.Invoke(visibleNodes, targetState);
    }
}

