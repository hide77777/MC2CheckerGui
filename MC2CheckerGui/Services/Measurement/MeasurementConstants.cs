using System;
using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace MC2CheckerGui.Services.Measurement;

public delegate void SpeedProgressCallback(double avgMbs, double peakMbs, double totalMb);

public sealed record TwitterTierMetric(
    bool Ok,
    double AvgMbs,
    double PeakMbs,
    double TotalMb,
    double? TtfbMs,
    string IpVersion,
    string IpAddress,
    string Detail,
    string Host = "-",
    string Ipv4 = "-",
    string Ipv6 = "-");

/// <summary>コンパイル時生成 Regex および測定用共通定数。</summary>
public static partial class MeasurementPatterns
{
    public const double DirectMaxTimeSeconds = 12.0;
    public const double YtMaxDurationSeconds = 5.0;
    public const long YtTargetMaxBytes = 35L * 1024 * 1024;
    public const int BufferSize = 65536;

    public static readonly FrozenSet<string> GeminiBlockedCountries = new[]
    {
        "CN", "CHN", "RU", "RUS", "BY", "BLR",
        "KP", "PRK", "IR", "IRN", "SY", "SYR", "CU", "CUB"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"t\.me/([A-Za-z0-9_]+)/(\d+)", RegexOptions.IgnoreCase)]
    public static partial Regex TgLinkRegex();

    [GeneratedRegex(@"""INNERTUBE_CONTEXT_GL""\s*:\s*""([A-Z]{2})""")]
    public static partial Regex YtGlRegex1();

    [GeneratedRegex(@"""gl""\s*:\s*""([A-Z]{2})""")]
    public static partial Regex YtGlRegex2();

    [GeneratedRegex(@",2,1,200,""([A-Z]{2,3})""")]
    public static partial Regex GeminiCountryRegex1();

    [GeneratedRegex(@"""countryCode""\s*:\s*""([A-Z]{2,3})""")]
    public static partial Regex GeminiCountryRegex2();

    [GeneratedRegex(@"at\s+(?<speed>[0-9.]+)\s*(?<unit>[KMG]i?B)/s", RegexOptions.IgnoreCase)]
    public static partial Regex YtDlpSpeedRegex();
}

