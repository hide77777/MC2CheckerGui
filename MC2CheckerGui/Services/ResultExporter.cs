using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using MC2CheckerGui.Models;

namespace MC2CheckerGui.Services;

public static class ResultExporter
{
    public static void ExportToCsv(string filePath, IReadOnlyList<MeasureResult> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#,ノード名,判定,地域,平均(MB/s),最大(MB/s),受信(MB),IPv4,IPv4応答(ms),IPv6,IPv6応答(ms),詳細");

        foreach (var r in items)
        {
            var cols = new[]
            {
                r.Index.ToString(),
                EscapeCsv(r.Node),
                EscapeCsv(r.Status),
                EscapeCsv(r.RegionCode),
                r.AvgSpeed.HasValue ? $"{r.AvgSpeed.Value:F2}" : "",
                r.PeakSpeed.HasValue ? $"{r.PeakSpeed.Value:F2}" : "",
                r.TotalMb.HasValue ? $"{r.TotalMb.Value:F1}" : "",
                EscapeCsv(r.Ipv4),
                r.Ipv4LatencyMs.HasValue ? $"{r.Ipv4LatencyMs.Value:F0}" : "",
                EscapeCsv(r.Ipv6),
                r.Ipv6LatencyMs.HasValue ? $"{r.Ipv6LatencyMs.Value:F0}" : "",
                EscapeCsv(r.Detail)
            };
            sb.AppendLine(string.Join(",", cols));
        }

        File.WriteAllText(filePath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    public static void ExportToTxt(string filePath, IReadOnlyList<MeasureResult> items, string modeText, string targetUrl, string? summary)
    {
        var sb = new StringBuilder();
        sb.AppendLine("================================================================================");
        sb.AppendLine(" MC2 Checker 測定結果レポート");
        sb.AppendLine($" 出力日時 : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($" 測定モード: {modeText}");
        sb.AppendLine($" 対象URL  : {targetUrl}");
        if (!string.IsNullOrWhiteSpace(summary))
        {
            sb.AppendLine($" 集計結果 : {summary}");
        }
        sb.AppendLine($" 出力件数 : {items.Count} 件");
        sb.AppendLine("================================================================================");
        sb.AppendLine();

        foreach (var r in items)
        {
            var avgStr = r.AvgSpeed.HasValue ? $"{r.AvgSpeed.Value:F2} MB/s" : "-";
            var peakStr = r.PeakSpeed.HasValue ? $"{r.PeakSpeed.Value:F2} MB/s" : "-";
            var totalStr = r.TotalMb.HasValue ? $"{r.TotalMb.Value:F1} MB" : "-";
            string v4Lat = r.Ipv4LatencyMs.HasValue ? $"{r.Ipv4LatencyMs.Value:F0}ms" : "-";
            string v6Lat = r.Ipv6LatencyMs.HasValue ? $"{r.Ipv6LatencyMs.Value:F0}ms" : "-";

            sb.AppendLine($"[{r.Status,-4}] ({r.RegionCode,-4}) #{r.Index} {r.Node}");
            sb.AppendLine($"       平均: {avgStr,-12} | 最大: {peakStr,-12} | 受信: {totalStr,-9} | IPv4: {r.Ipv4} ({v4Lat}) | IPv6: {r.Ipv6} ({v6Lat}) | {r.Detail}");
        }

        File.WriteAllText(filePath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value.Contains('"') || value.Contains(',') || value.Contains('\n') || value.Contains('\r'))
        {
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }
        return value;
    }
}