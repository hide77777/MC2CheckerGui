using MC2CheckerGui.Models;
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;

namespace MC2CheckerGui.Helpers;

/// <summary>DataGrid 用の高速グループ単位ソート比較器（O(1) 事前集計キャッシュ付き）。</summary>
public sealed class ResultComparer : IComparer
{
    private readonly string _propertyName;
    private readonly ListSortDirection _direction;
    private readonly IList<MeasureResult> _allResults;
    private readonly bool _isNumeric;
    private readonly Dictionary<int, GroupAggregate> _groupCache;

    private readonly record struct GroupAggregate(MeasureResult Parent, double? NumericMetric, string BestStatus);

    public ResultComparer(string propertyName, ListSortDirection direction, IList<MeasureResult> allResults)
    {
        _propertyName = propertyName;
        _direction = direction;
        _allResults = allResults;
        _isNumeric = propertyName is nameof(MeasureResult.AvgSpeed)
            or nameof(MeasureResult.PeakSpeed)
            or nameof(MeasureResult.TotalMb)
            or nameof(MeasureResult.Ipv4LatencyMs)
            or nameof(MeasureResult.Ipv6LatencyMs)
            or nameof(MeasureResult.StartupSec);
        _groupCache = new Dictionary<int, GroupAggregate>(Math.Max(16, allResults.Count));
        RebuildCache();
    }

    public void RebuildCache()
    {
        _groupCache.Clear();
        int count = _allResults.Count;
        if (count == 0) return;

        for (int i = 0; i < count; i++)
        {
            var item = _allResults[i];
            int idx = item.Index;
            double? val = _isNumeric ? GetNumericField(item, _propertyName) : null;
            int rank = GetStatusRank(item.Status);

            if (!_groupCache.TryGetValue(idx, out var existing))
            {
                _groupCache[idx] = new GroupAggregate(item, val, item.Status);
                continue;
            }

            MeasureResult parent = item.SubOrder == 0 ? item : existing.Parent;
            double? bestNum = existing.NumericMetric;
            if (val.HasValue)
            {
                if (!bestNum.HasValue)
                    bestNum = val.Value;
                else if (_direction == ListSortDirection.Descending && val.Value > bestNum.Value)
                    bestNum = val.Value;
                else if (_direction == ListSortDirection.Ascending && val.Value < bestNum.Value)
                    bestNum = val.Value;
            }

            string bestStatus = rank < GetStatusRank(existing.BestStatus) ? item.Status : existing.BestStatus;
            _groupCache[idx] = new GroupAggregate(parent, bestNum, bestStatus);
        }
    }

    public int Compare(object? x, object? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is not MeasureResult resX) return 1;
        if (y is not MeasureResult resY) return -1;

        if (resX.Index == resY.Index)
            return resX.SubOrder.CompareTo(resY.SubOrder);

        if (!_groupCache.TryGetValue(resX.Index, out var aggX) || !_groupCache.TryGetValue(resY.Index, out var aggY))
            return resX.Index.CompareTo(resY.Index);

        if (_isNumeric)
        {
            if (!aggX.NumericMetric.HasValue && !aggY.NumericMetric.HasValue) return resX.Index.CompareTo(resY.Index);
            if (!aggX.NumericMetric.HasValue) return 1;
            if (!aggY.NumericMetric.HasValue) return -1;

            int numCmp = aggX.NumericMetric.Value.CompareTo(aggY.NumericMetric.Value);
            if (numCmp == 0) return resX.Index.CompareTo(resY.Index);
            return _direction == ListSortDirection.Ascending ? numCmp : -numCmp;
        }

        if (_propertyName == nameof(MeasureResult.Node))
        {
            int nameCmp = NativeMethods.StrCmpLogicalW(aggX.Parent.Node ?? "", aggY.Parent.Node ?? "");
            if (nameCmp == 0) return resX.Index.CompareTo(resY.Index);
            return _direction == ListSortDirection.Ascending ? nameCmp : -nameCmp;
        }

        if (_propertyName == nameof(MeasureResult.Status))
        {
            int stCmp = string.Compare(aggX.BestStatus, aggY.BestStatus, StringComparison.OrdinalIgnoreCase);
            if (stCmp == 0) return resX.Index.CompareTo(resY.Index);
            return _direction == ListSortDirection.Ascending ? stCmp : -stCmp;
        }

        if (_propertyName == nameof(MeasureResult.IndexText))
        {
            int idxCmp = resX.Index.CompareTo(resY.Index);
            return _direction == ListSortDirection.Ascending ? idxCmp : -idxCmp;
        }

        if (_propertyName == nameof(MeasureResult.IsSelected))
        {
            int selCmp = aggX.Parent.IsSelected.CompareTo(aggY.Parent.IsSelected);
            if (selCmp == 0) return resX.Index.CompareTo(resY.Index);
            return _direction == ListSortDirection.Ascending ? selCmp : -selCmp;
        }

        string strX = GetParentStringField(aggX.Parent, _propertyName);
        string strY = GetParentStringField(aggY.Parent, _propertyName);
        bool emptyX = strX.Length == 0 || strX == "-";
        bool emptyY = strY.Length == 0 || strY == "-";

        if (emptyX && emptyY) return resX.Index.CompareTo(resY.Index);
        if (emptyX) return 1;
        if (emptyY) return -1;

        int cmp = string.Compare(strX, strY, StringComparison.OrdinalIgnoreCase);
        if (cmp == 0) return resX.Index.CompareTo(resY.Index);
        return _direction == ListSortDirection.Ascending ? cmp : -cmp;
    }

    private static int GetStatusRank(string status) => status switch
    {
        "OK" => 1,
        "CN" => 2,
        "NG" => 3,
        _ => 4
    };

    private static double? GetNumericField(MeasureResult item, string propName) => propName switch
    {
        nameof(MeasureResult.AvgSpeed) => item.AvgSpeed,
        nameof(MeasureResult.PeakSpeed) => item.PeakSpeed,
        nameof(MeasureResult.TotalMb) => item.TotalMb,
        nameof(MeasureResult.Ipv4LatencyMs) => item.Ipv4LatencyMs,
        nameof(MeasureResult.Ipv6LatencyMs) => item.Ipv6LatencyMs,
        nameof(MeasureResult.StartupSec) => item.StartupSec,
        _ => null
    };

    private static string GetParentStringField(MeasureResult parent, string propName) => propName switch
    {
        nameof(MeasureResult.RegionCode) => parent.RegionCode,
        nameof(MeasureResult.Ipv4) => parent.Ipv4,
        nameof(MeasureResult.Ipv4Host) => parent.Ipv4Host,
        nameof(MeasureResult.Ipv6) => parent.Ipv6,
        nameof(MeasureResult.Ipv6Host) => parent.Ipv6Host,
        nameof(MeasureResult.Detail) => parent.Detail,
        _ => ""
    };
}

