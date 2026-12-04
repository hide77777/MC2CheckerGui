using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using MC2CheckerGui.Models;

namespace MC2CheckerGui.Helpers;

/// <summary>DataGrid 用の高速グループ単位ソート比較器（O(1) 事前集計キャッシュ付き）。</summary>
public sealed partial class ResultComparer : IComparer
{
    private readonly string _propertyName;
    private readonly ListSortDirection _direction;
    private readonly IList<MeasureResult> _allResults;
    private readonly Dictionary<int, GroupAggregate> _groupCache = new();

    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int StrCmpLogicalW(string psz1, string psz2);

    private sealed record GroupAggregate(
        MeasureResult Parent,
        double? NumericMetric,
        string BestStatus);

    public ResultComparer(string propertyName, ListSortDirection direction, IList<MeasureResult> allResults)
    {
        _propertyName = propertyName;
        _direction = direction;
        _allResults = allResults;
        RebuildCache();
    }

    /// <summary>ソート比較前に全ノードグループの集約値を 1 パスで事前計算する。</summary>
    public void RebuildCache()
    {
        _groupCache.Clear();
        bool isNumeric = _propertyName is nameof(MeasureResult.AvgSpeed)
            or nameof(MeasureResult.PeakSpeed)
            or nameof(MeasureResult.TotalMb)
            or nameof(MeasureResult.Ipv4LatencyMs)
            or nameof(MeasureResult.Ipv6LatencyMs);

        var grouped = new Dictionary<int, List<MeasureResult>>();
        for (int i = 0; i < _allResults.Count; i++)
        {
            var r = _allResults[i];
            if (!grouped.TryGetValue(r.Index, out var list))
            {
                list = new List<MeasureResult>(3);
                grouped[r.Index] = list;
            }
            list.Add(r);
        }

        foreach (var (idx, group) in grouped)
        {
            MeasureResult parent = group[0];
            double? bestNum = null;
            int bestStatusRank = 99;
            string bestStatus = parent.Status;

            for (int i = 0; i < group.Count; i++)
            {
                var item = group[i];
                if (item.SubOrder == 0) parent = item;

                if (isNumeric)
                {
                    double? val = _propertyName switch
                    {
                        nameof(MeasureResult.AvgSpeed) => item.AvgSpeed,
                        nameof(MeasureResult.PeakSpeed) => item.PeakSpeed,
                        nameof(MeasureResult.TotalMb) => item.TotalMb,
                        nameof(MeasureResult.Ipv4LatencyMs) => item.Ipv4LatencyMs,
                        nameof(MeasureResult.Ipv6LatencyMs) => item.Ipv6LatencyMs,
                        _ => null
                    };
                    if (val.HasValue)
                    {
                        if (!bestNum.HasValue) bestNum = val.Value;
                        else if (_direction == ListSortDirection.Descending && val.Value > bestNum.Value) bestNum = val.Value;
                        else if (_direction == ListSortDirection.Ascending && val.Value < bestNum.Value) bestNum = val.Value;
                    }
                }

                int rank = item.Status switch
                {
                    "OK" => 1,
                    "CN" => 2,
                    "NG" => 3,
                    _ => 4
                };
                if (rank < bestStatusRank)
                {
                    bestStatusRank = rank;
                    bestStatus = item.Status;
                }
            }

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

        if (_propertyName is nameof(MeasureResult.AvgSpeed)
            or nameof(MeasureResult.PeakSpeed)
            or nameof(MeasureResult.TotalMb)
            or nameof(MeasureResult.Ipv4LatencyMs)
            or nameof(MeasureResult.Ipv6LatencyMs))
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
            int nameCmp = StrCmpLogicalW(aggX.Parent.Node ?? "", aggY.Parent.Node ?? "");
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

    private static string GetParentStringField(MeasureResult parent, string propName) => propName switch
    {
        nameof(MeasureResult.RegionCode) => parent.RegionCode,
        nameof(MeasureResult.Ipv4) => parent.Ipv4,
        nameof(MeasureResult.Ipv6) => parent.Ipv6,
        nameof(MeasureResult.Detail) => parent.Detail,
        _ => ""
    };
}