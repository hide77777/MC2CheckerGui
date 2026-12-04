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
        sb.AppendLine(LocalizationService.Get("Export_CsvHeader"));

        foreach (var r in items)
        {
            var cols = new[]
            {
                r.IndexText,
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
        sb.AppendLine(LocalizationService.Get("Export_TxtTitle"));
        sb.AppendLine(LocalizationService.Format("Export_TxtDateFmt", $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}"));
        sb.AppendLine(LocalizationService.Format("Export_TxtModeFmt", modeText));
        sb.AppendLine(LocalizationService.Format("Export_TxtUrlFmt", targetUrl));
        if (!string.IsNullOrWhiteSpace(summary))
        {
            sb.AppendLine(LocalizationService.Format("Export_TxtSummaryFmt", summary));
        }
        sb.AppendLine(LocalizationService.Format("Export_TxtCountFmt", items.Count));
        sb.AppendLine("================================================================================");
        sb.AppendLine();

        string avgLabel = LocalizationService.Get("Export_TxtAvgLabel");
        string peakLabel = LocalizationService.Get("Export_TxtPeakLabel");
        string recvLabel = LocalizationService.Get("Export_TxtRecvLabel");

        foreach (var r in items)
        {
            var avgStr = r.AvgSpeed.HasValue ? $"{r.AvgSpeed.Value:F2} MB/s" : "-";
            var peakStr = r.PeakSpeed.HasValue ? $"{r.PeakSpeed.Value:F2} MB/s" : "-";
            var totalStr = r.TotalMb.HasValue ? $"{r.TotalMb.Value:F1} MB" : "-";
            string v4Lat = r.Ipv4LatencyMs.HasValue ? $"{r.Ipv4LatencyMs.Value:F0}ms" : "-";
            string v6Lat = r.Ipv6LatencyMs.HasValue ? $"{r.Ipv6LatencyMs.Value:F0}ms" : "-";

            sb.AppendLine($"[{r.Status,-4}] ({r.RegionCode,-4}) #{r.Index} {r.Node}");
            sb.AppendLine($"       {avgLabel}: {avgStr,-12} | {peakLabel}: {peakStr,-12} | {recvLabel}: {totalStr,-9} | IPv4: {r.Ipv4} ({v4Lat}) | IPv6: {r.Ipv6} ({v6Lat}) | {r.Detail}");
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