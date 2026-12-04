using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;

namespace MC2CheckerGui;

public partial class MainWindow
{
    private static readonly Dictionary<string, Regex> RegionRegexMap = new()
    {
        ["HK"] = new Regex(@"香港|HK|Hong\s*Kong|🇭🇰", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        ["JP"] = new Regex(@"日本|JP|Japan|东京|東京|大阪|Tokyo|Osaka|🇯🇵", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        ["TW"] = new Regex(@"台湾|台灣|TW|Taiwan|台北|臺北|🇹🇼", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        ["SG"] = new Regex(@"新加坡|狮城|獅城|SG|Singapore|🇸🇬", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        ["KR"] = new Regex(@"韩国|韓國|KR|Korea|首尔|首爾|Seoul|🇰🇷", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        ["US"] = new Regex(@"美国|美國|US|USA|United\s*States|洛杉矶|圣何塞|西雅图|纽约|硅谷|芝加哥|达拉斯|🇺🇸", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        ["SEA"] = new Regex(@"马来西亚|馬來西亞|马来|MY|Malaysia|泰国|泰國|TH|Thailand|越南|VN|Vietnam|菲律宾|菲律賓|PH|Philippines|印尼|印度尼西亚|ID|Indonesia|柬埔寨|KH|老挝|缅甸|文莱|🇲🇾|🇹🇭|🇻🇳|🇵🇭|🇮🇩", RegexOptions.Compiled | RegexOptions.IgnoreCase),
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

        // 同じ Index を持つグループ（Twitter 3行セット等）の連結テキストで判定
        var groupItems = _results.Where(r => r.Index == res.Index).ToList();
        var searchableText = string.Join(" ", groupItems.Select(r => string.Join(" ",
            r.Node,
            r.Status,
            r.RegionCode,
            r.Ipv4,
            r.Ipv6,
            r.AvgSpeed.HasValue ? $"{r.AvgSpeed.Value:F2}" : "",
            r.PeakSpeed.HasValue ? $"{r.PeakSpeed.Value:F2}" : "",
            r.TotalMb.HasValue ? $"{r.TotalMb.Value:F1}" : "",
            r.Ipv4LatencyMs.HasValue ? $"{r.Ipv4LatencyMs.Value:F0}" : "",
            r.Ipv6LatencyMs.HasValue ? $"{r.Ipv6LatencyMs.Value:F0}" : "",
            r.Detail)));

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

    private void BtnClearResults_Click(object sender, RoutedEventArgs e)
    {
        _results.Clear();
        LblSummary.Content = "";
        LblResultFilterCount.Text = "";
        UpdateExportButtonState();
    }

    private void BtnClearLog_Click(object sender, RoutedEventArgs e)
    {
        TxtLog.Clear();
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
            LblResultFilterCount.Text = LocalizationService.Format("Label_FilterShowingFmt", visibleCount, _results.Count);
        }
    }

    private void GridResults_Sorting(object sender, DataGridSortingEventArgs e)
    {
        var grid = (DataGrid)sender;
        e.Handled = true;

        // 1回目: 降順(Descending) → 2回目: 昇順(Ascending) → 3回目: 元の状態(null)
        ListSortDirection? nextDirection = e.Column.SortDirection switch
        {
            null => ListSortDirection.Descending,
            ListSortDirection.Descending => ListSortDirection.Ascending,
            ListSortDirection.Ascending => null,
            _ => ListSortDirection.Descending
        };

        UpdateSortHeaderIndicators(grid, e.Column, nextDirection);

        if (CollectionViewSource.GetDefaultView(grid.ItemsSource) is ListCollectionView view)
        {
            e.Column.SortDirection = nextDirection;
            view.SortDescriptions.Clear();

            if (nextDirection.HasValue && !string.IsNullOrEmpty(e.Column.SortMemberPath))
            {
                view.CustomSort = new NullOrDashLastComparer(e.Column.SortMemberPath, nextDirection.Value, _results);
            }
            else
            {
                // 3回目クリック時：CustomSort を解除して元の追加順（# 順）に戻す
                view.CustomSort = null;
                view.Refresh();
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int StrCmpLogicalW(string psz1, string psz2);

    private sealed class NullOrDashLastComparer : System.Collections.IComparer
    {
        private readonly string _propertyName;
        private readonly ListSortDirection _direction;
        private readonly IList<MeasureResult> _allResults;

        public NullOrDashLastComparer(string propertyName, ListSortDirection direction, IList<MeasureResult> allResults)
        {
            _propertyName = propertyName;
            _direction = direction;
            _allResults = allResults;
        }

        public int Compare(object? x, object? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is not MeasureResult resX) return 1;
            if (y is not MeasureResult resY) return -1;

            // 同一ノード内の3行（サイト → 画像 → 動画）は常に SubOrder 順を維持
            if (resX.Index == resY.Index)
            {
                return resX.SubOrder.CompareTo(resY.SubOrder);
            }

            var groupX = _allResults.Where(r => r.Index == resX.Index).ToList();
            var groupY = _allResults.Where(r => r.Index == resY.Index).ToList();
            var parentX = groupX.FirstOrDefault(r => r.SubOrder == 0) ?? resX;
            var parentY = groupY.FirstOrDefault(r => r.SubOrder == 0) ?? resY;

            // 数値系（平均速度・最高速度・受信量・IPv4応答・IPv6応答）はグループ内の最良値でブロック単位ソート
            if (_propertyName is nameof(MeasureResult.AvgSpeed)
                or nameof(MeasureResult.PeakSpeed)
                or nameof(MeasureResult.TotalMb)
                or nameof(MeasureResult.Ipv4LatencyMs)
                or nameof(MeasureResult.Ipv6LatencyMs))
            {
                double? numX = GetGroupNumericMetric(groupX, _propertyName, _direction);
                double? numY = GetGroupNumericMetric(groupY, _propertyName, _direction);

                if (!numX.HasValue && !numY.HasValue) return resX.Index.CompareTo(resY.Index);
                if (!numX.HasValue) return 1;
                if (!numY.HasValue) return -1;

                int numCmp = numX.Value.CompareTo(numY.Value);
                if (numCmp == 0) return resX.Index.CompareTo(resY.Index);
                return _direction == ListSortDirection.Ascending ? numCmp : -numCmp;
            }

            // ノード名は自然順（アルファベット順・数字順：1, 2, 10...）でソート
            if (_propertyName == nameof(MeasureResult.Node))
            {
                int nameCmp = StrCmpLogicalW(parentX.Node ?? "", parentY.Node ?? "");
                if (nameCmp == 0) return resX.Index.CompareTo(resY.Index);
                return _direction == ListSortDirection.Ascending ? nameCmp : -nameCmp;
            }

            // 判定（Status）はグループ内に OK が1つでもあれば OK 優先
            if (_propertyName == nameof(MeasureResult.Status))
            {
                string stX = GetGroupBestStatus(groupX);
                string stY = GetGroupBestStatus(groupY);
                int stCmp = string.Compare(stX, stY, StringComparison.OrdinalIgnoreCase);
                if (stCmp == 0) return resX.Index.CompareTo(resY.Index);
                return _direction == ListSortDirection.Ascending ? stCmp : -stCmp;
            }

            // その他の列（#・地域・IPv4/v6アドレス・詳細）は親行の値で比較
            var propName = _propertyName == nameof(MeasureResult.IndexText) ? nameof(MeasureResult.Index) : _propertyName;
            var prop = typeof(MeasureResult).GetProperty(propName);
            if (prop == null) return 0;

            object? valX = prop.GetValue(parentX);
            object? valY = prop.GetValue(parentY);

            bool emptyX = IsEmptyOrDash(valX);
            bool emptyY = IsEmptyOrDash(valY);

            if (emptyX && emptyY) return resX.Index.CompareTo(resY.Index);
            if (emptyX) return 1;
            if (emptyY) return -1;

            int result = (valX is IComparable compX && valY != null)
                ? compX.CompareTo(valY)
                : string.Compare(valX?.ToString(), valY?.ToString(), StringComparison.OrdinalIgnoreCase);

            if (result == 0) return resX.Index.CompareTo(resY.Index);
            return _direction == ListSortDirection.Ascending ? result : -result;
        }

        private static double? GetGroupNumericMetric(List<MeasureResult> group, string propName, ListSortDirection direction)
        {
            var values = group.Select(r => propName switch
            {
                nameof(MeasureResult.AvgSpeed) => r.AvgSpeed,
                nameof(MeasureResult.PeakSpeed) => r.PeakSpeed,
                nameof(MeasureResult.TotalMb) => r.TotalMb,
                nameof(MeasureResult.Ipv4LatencyMs) => r.Ipv4LatencyMs,
                nameof(MeasureResult.Ipv6LatencyMs) => r.Ipv6LatencyMs,
                _ => null
            })
            .Where(v => v.HasValue)
            .Select(v => v!.Value)
            .ToList();

            if (values.Count == 0) return null;
            return direction == ListSortDirection.Descending ? values.Max() : values.Min();
        }

        private static string GetGroupBestStatus(List<MeasureResult> group)
        {
            if (group.Any(r => r.Status == "OK")) return "OK";
            if (group.Any(r => r.Status == "CN")) return "CN";
            if (group.Any(r => r.Status == "NG")) return "NG";
            return group.FirstOrDefault()?.Status ?? "DEAD";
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

    private static void UpdateSortHeaderIndicators(DataGrid grid, DataGridColumn sortedColumn, ListSortDirection? direction)
    {
        foreach (var col in grid.Columns)
        {
            if (!ReferenceEquals(col, sortedColumn))
            {
                col.SortDirection = null;
            }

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