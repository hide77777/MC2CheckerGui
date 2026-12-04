using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using MC2CheckerGui.Models;

namespace MC2CheckerGui;

public partial class MainWindow
{
    private static readonly Dictionary<string, Regex> RegionRegexMap = new()
    {
        ["HK"] = new Regex(@"香港|HK|Hong\s*Kong|🇭🇰", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        ["JP"] = new Regex(@"日本|JP|Japan|东京|東京|大阪|Tokyo|Osaka|🇯🇵", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        ["TW"] = new Regex(@"台湾|台灣|TW|Taiwan|台北|臺北|🇹🇼", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        ["KR"] = new Regex(@"韩国|韓國|KR|Korea|首尔|首爾|Seoul|🇰🇷", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        ["US"] = new Regex(@"美国|美國|US|USA|United\s*States|洛杉矶|圣何塞|西雅图|纽约|硅谷|芝加哥|达拉斯|🇺🇸", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        ["SEA"] = new Regex(@"新加坡|狮城|獅城|SG|Singapore|马来西亚|馬來西亞|马来|MY|Malaysia|泰国|泰國|TH|Thailand|越南|VN|Vietnam|菲律宾|菲律賓|PH|Philippines|印尼|印度尼西亚|ID|Indonesia|柬埔寨|KH|老挝|缅甸|文莱|🇸🇬|🇲🇾|🇹🇭|🇻🇳|🇵🇭|🇮🇩", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        ["X2"] = new Regex(@"(?:[×xX✕✖＊*]\s*[2２](?:\.0)?|[2２](?:\.0)?\s*[×xX✕✖＊*]|[2２]倍|二倍)(?![0-9０-９])", RegexOptions.Compiled),
        ["IPV6"] = new Regex(@"(?:ipv6|(?<![a-zA-Z0-9])v6(?![0-9]))", RegexOptions.Compiled | RegexOptions.IgnoreCase),
    };

    private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
    {
        _suppressSelectionUpdate = true;
        foreach (var node in GetVisibleNodes()) node.IsSelected = true;
        _suppressSelectionUpdate = false;
        UpdateSelectedCount();
    }

    private void BtnDeselectAll_Click(object sender, RoutedEventArgs e)
    {
        _suppressSelectionUpdate = true;
        foreach (var node in GetVisibleNodes()) node.IsSelected = false;
        _suppressSelectionUpdate = false;
        UpdateSelectedCount();
    }

    private void BtnSelectRegion_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string regionKey) return;

        var matchedNodes = GetVisibleNodes().Where(node => IsMatchRegion(node.Name, regionKey)).ToList();
        if (matchedNodes.Count == 0) return;

        bool shouldSelect = !matchedNodes.All(n => n.IsSelected);

        _suppressSelectionUpdate = true;
        foreach (var node in matchedNodes)
        {
            node.IsSelected = shouldSelect;
        }
        _suppressSelectionUpdate = false;
        UpdateSelectedCount();
    }

    private static bool IsMatchRegion(string nodeName, string regionKey)
    {
        if (regionKey == "OTHER")
        {
            return !RegionRegexMap
                .Where(kv => kv.Key is not ("X2" or "IPV6"))
                .Any(kv => kv.Value.IsMatch(nodeName));
        }
        return RegionRegexMap.TryGetValue(regionKey, out var rx) && rx.IsMatch(nodeName);
    }

    private static bool MatchesAnyKeyword(string sourceText, string? excludeQuery)
    {
        if (string.IsNullOrWhiteSpace(excludeQuery)) return false;
        var keywords = excludeQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var kw in keywords)
        {
            if (sourceText.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesAllKeywords(string target, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var keywords = query.Split(new[] { ' ', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var kw in keywords)
        {
            if (!target.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    private bool FilterNodeItem(object obj)
    {
        if (obj is not NodeItem item) return false;
        if (MatchesAnyKeyword(item.Name, TxtNodeExclude?.Text)) return false;
        return MatchesAllKeywords(item.Name, TxtNodeFilter?.Text);
    }

    private bool FilterMeasureResult(object obj)
    {
        if (obj is not MeasureResult res) return false;

        var includeQuery = TxtResultFilter?.Text;
        var excludeQuery = TxtResultExclude?.Text;
        if (string.IsNullOrWhiteSpace(includeQuery) && string.IsNullOrWhiteSpace(excludeQuery))
            return true;

        var searchableText = string.Join(" ",
            res.Node,
            res.Status,
            res.RegionCode,
            res.Ipv4,
            res.Ipv6,
            res.AvgSpeed.HasValue ? $"{res.AvgSpeed.Value:F2}" : "",
            res.PeakSpeed.HasValue ? $"{res.PeakSpeed.Value:F2}" : "",
            res.TotalMb.HasValue ? $"{res.TotalMb.Value:F1}" : "",
            res.Ipv4LatencyMs.HasValue ? $"{res.Ipv4LatencyMs.Value:F0}" : "",
            res.Ipv6LatencyMs.HasValue ? $"{res.Ipv6LatencyMs.Value:F0}" : "",
            res.Detail);

        if (MatchesAnyKeyword(searchableText, excludeQuery)) return false;
        return MatchesAllKeywords(searchableText, includeQuery);
    }

    private void BtnClearNodeFilter_Click(object sender, RoutedEventArgs e)
    {
        TxtNodeFilter.Text = "";
        TxtNodeFilter.Focus();
    }

    private void BtnClearNodeExclude_Click(object sender, RoutedEventArgs e)
    {
        TxtNodeExclude.Text = "";
        TxtNodeExclude.Focus();
    }

    private void BtnClearResultFilter_Click(object sender, RoutedEventArgs e)
    {
        TxtResultFilter.Text = "";
        TxtResultFilter.Focus();
    }

    private void BtnClearResultExclude_Click(object sender, RoutedEventArgs e)
    {
        TxtResultExclude.Text = "";
        TxtResultExclude.Focus();
    }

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

    private void UpdateResultFilterCount()
    {
        if (LblResultFilterCount == null || _resultsView == null) return;
        if (string.IsNullOrWhiteSpace(TxtResultFilter?.Text) && string.IsNullOrWhiteSpace(TxtResultExclude?.Text))
        {
            LblResultFilterCount.Text = "";
        }
        else
        {
            int visibleCount = _resultsView.Cast<object>().Count();
            LblResultFilterCount.Text = $"表示中: {visibleCount} / {_results.Count} 件";
        }
    }

    private void GridResults_Sorting(object sender, DataGridSortingEventArgs e)
    {
        var grid = (DataGrid)sender;
        var direction = (e.Column.SortDirection != ListSortDirection.Ascending)
            ? ListSortDirection.Ascending
            : ListSortDirection.Descending;

        UpdateSortHeaderIndicators(grid, e.Column, direction);

        if (CollectionViewSource.GetDefaultView(grid.ItemsSource) is ListCollectionView view &&
            !string.IsNullOrEmpty(e.Column.SortMemberPath))
        {
            e.Handled = true;
            e.Column.SortDirection = direction;
            view.SortDescriptions.Clear();
            view.CustomSort = new NullOrDashLastComparer(e.Column.SortMemberPath, direction);
        }
    }

    private sealed class NullOrDashLastComparer : System.Collections.IComparer
    {
        private readonly string _propertyName;
        private readonly ListSortDirection _direction;

        public NullOrDashLastComparer(string propertyName, ListSortDirection direction)
        {
            _propertyName = propertyName;
            _direction = direction;
        }

        public int Compare(object? x, object? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x == null) return 1;
            if (y == null) return -1;

            var prop = x.GetType().GetProperty(_propertyName);
            if (prop == null) return 0;

            object? valX = prop.GetValue(x);
            object? valY = prop.GetValue(y);

            bool emptyX = IsEmptyOrDash(valX);
            bool emptyY = IsEmptyOrDash(valY);

            if (emptyX && emptyY) return 0;
            if (emptyX) return 1;
            if (emptyY) return -1;

            int result = (valX is IComparable compX && valY != null)
                ? compX.CompareTo(valY)
                : string.Compare(valX?.ToString(), valY?.ToString(), StringComparison.OrdinalIgnoreCase);

            return _direction == ListSortDirection.Ascending ? result : -result;
        }

        private static bool IsEmptyOrDash(object? val)
        {
            if (val == null) return true;
            if (val is string s)
            {
                var trimmed = s.Trim();
                return trimmed.Length == 0 || trimmed == "-";
            }
            return false;
        }
    }

    private static void UpdateSortHeaderIndicators(DataGrid grid, DataGridColumn? sortedColumn, ListSortDirection direction)
    {
        foreach (var col in grid.Columns)
        {
            if (col.Header is string headerText)
            {
                string cleanHeader = headerText
                    .Replace(" ▲", "")
                    .Replace(" ▼", "")
                    .Replace(" ↑", "")
                    .Replace(" ↓", "");

                if (col == sortedColumn)
                {
                    string arrow = direction == ListSortDirection.Ascending ? " ▲" : " ▼";
                    col.Header = cleanHeader + arrow;
                }
                else
                {
                    col.Header = cleanHeader;
                }
            }
        }
    }
}