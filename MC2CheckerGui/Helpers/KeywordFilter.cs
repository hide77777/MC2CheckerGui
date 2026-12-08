using MC2CheckerGui.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace MC2CheckerGui.Helpers;

/// <summary>ゼロアロケーション Span 走査を用いた AND/OR キーワード検索フィルター。</summary>
public static class KeywordFilter
{
    public static bool MatchesAny(ReadOnlySpan<char> sourceText, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;
        ReadOnlySpan<char> span = query.AsSpan();
        while (TryNextToken(ref span, out var token))
        {
            if (sourceText.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool MatchesAll(ReadOnlySpan<char> target, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        ReadOnlySpan<char> span = query.AsSpan();
        while (TryNextToken(ref span, out var token))
        {
            if (!target.Contains(token, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static bool TryNextToken(ref ReadOnlySpan<char> span, out ReadOnlySpan<char> token)
    {
        while (span.Length > 0 && (span[0] == ' ' || span[0] == '\u3000'))
            span = span[1..];

        if (span.Length == 0)
        {
            token = default;
            return false;
        }

        int end = 0;
        while (end < span.Length && span[end] != ' ' && span[end] != '\u3000')
            end++;

        token = span[..end];
        span = span[end..];
        return true;
    }

    /// <summary>検索キャッシュ構築とフォールバック判定で共通使用する検索対象テキスト生成（定型文誤爆を防ぐため Detail は除外）。</summary>
    public static void AppendSearchableText(StringBuilder sb, MeasureResult r)
    {
        sb.Append(r.Node).Append(' ')
          .Append(r.Status).Append(' ')
          .Append(r.RegionCode).Append(' ')
          .Append(r.Ipv4).Append(' ')
          .Append(r.Ipv4Host).Append(' ')
          .Append(r.Ipv6).Append(' ')
          .Append(r.Ipv6Host).Append(' ');
        if (r.AvgSpeed.HasValue) sb.Append(CultureInfo.InvariantCulture, $"{r.AvgSpeed.Value:F2} ");
        if (r.PeakSpeed.HasValue) sb.Append(CultureInfo.InvariantCulture, $"{r.PeakSpeed.Value:F2} ");
        if (r.TotalMb.HasValue) sb.Append(CultureInfo.InvariantCulture, $"{r.TotalMb.Value:F1} ");
        if (r.Ipv4LatencyMs.HasValue) sb.Append(CultureInfo.InvariantCulture, $"{r.Ipv4LatencyMs.Value:F0} ");
        if (r.Ipv6LatencyMs.HasValue) sb.Append(CultureInfo.InvariantCulture, $"{r.Ipv6LatencyMs.Value:F0} ");
    }

    public static bool MatchesResultGroup(IList<MeasureResult> allResults, int index, string? includeQuery, string? excludeQuery)
    {
        var sb = new StringBuilder(160);
        for (int i = 0; i < allResults.Count; i++)
        {
            if (allResults[i].Index == index)
                AppendSearchableText(sb, allResults[i]);
        }
        string combined = sb.ToString();
        if (!string.IsNullOrWhiteSpace(excludeQuery) && MatchesAny(combined, excludeQuery)) return false;
        return MatchesAll(combined, includeQuery);
    }
}

