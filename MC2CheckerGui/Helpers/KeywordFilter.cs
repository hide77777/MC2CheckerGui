using System;
using System.Collections.Generic;
using MC2CheckerGui.Models;

namespace MC2CheckerGui.Helpers;

/// <summary>高速・低アロケーションの AND/OR キーワード検索フィルター。</summary>
public static class KeywordFilter
{
    private static readonly char[] Separators = [' ', '\u3000'];

    /// <summary>クエリ内のいずれかのキーワードが含まれるか（OR 除外判定）。</summary>
    public static bool MatchesAny(string sourceText, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;
        var keywords = query.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < keywords.Length; i++)
        {
            if (sourceText.Contains(keywords[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>クエリ内のすべてのキーワードが含まれるか（AND 絞込判定）。</summary>
    public static bool MatchesAll(string target, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var keywords = query.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < keywords.Length; i++)
        {
            if (!target.Contains(keywords[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    /// <summary>同一 Index に属する結果グループ全体に対して文字列連結なしでフィルタ判定する。</summary>
    public static bool MatchesResultGroup(IList<MeasureResult> allResults, int index, string? includeQuery, string? excludeQuery)
    {
        var excludeKeys = string.IsNullOrWhiteSpace(excludeQuery)
            ? Array.Empty<string>()
            : excludeQuery.Split(Separators, StringSplitOptions.RemoveEmptyEntries);

        var includeKeys = string.IsNullOrWhiteSpace(includeQuery)
            ? Array.Empty<string>()
            : includeQuery.Split(Separators, StringSplitOptions.RemoveEmptyEntries);

        Span<bool> matchedInclude = includeKeys.Length <= 32
            ? stackalloc bool[includeKeys.Length]
            : new bool[includeKeys.Length];

        for (int i = 0; i < allResults.Count; i++)
        {
            var r = allResults[i];
            if (r.Index != index) continue;

            if (excludeKeys.Length > 0 && RowContainsAny(r, excludeKeys))
                return false;

            for (int k = 0; k < includeKeys.Length; k++)
            {
                if (!matchedInclude[k] && RowContains(r, includeKeys[k]))
                    matchedInclude[k] = true;
            }
        }

        for (int k = 0; k < matchedInclude.Length; k++)
        {
            if (!matchedInclude[k]) return false;
        }
        return true;
    }

    private static bool RowContainsAny(MeasureResult r, string[] keys)
    {
        for (int i = 0; i < keys.Length; i++)
        {
            if (RowContains(r, keys[i])) return true;
        }
        return false;
    }

    private static bool RowContains(MeasureResult r, string kw)
    {
        if (r.Node.Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        if (r.Status.Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        if (r.RegionCode.Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        if (r.Ipv4.Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        if (r.Ipv6.Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        if (r.Detail.Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        if (r.AvgSpeed.HasValue && $"{r.AvgSpeed.Value:F2}".Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        if (r.PeakSpeed.HasValue && $"{r.PeakSpeed.Value:F2}".Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        if (r.TotalMb.HasValue && $"{r.TotalMb.Value:F1}".Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        if (r.Ipv4LatencyMs.HasValue && $"{r.Ipv4LatencyMs.Value:F0}".Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        if (r.Ipv6LatencyMs.HasValue && $"{r.Ipv6LatencyMs.Value:F0}".Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}