using MC2CheckerGui.Services;
using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MC2CheckerGui.Helpers;

/// <summary>ノード名からの地域・倍率・IPv6 判定および情報ノード除外用コンパイル済み正規表現。</summary>
public static partial class RegionMatcher
{
    [GeneratedRegex(@"剩余流量|距离下次|套餐到期|二倍计费|正常计费区|不显示节点|官网|重置|到期|余额|公告|通知|网址|群组|👇|👆|👉|👈|✈️|✈|📢|⚠|🔥|💡|❗|❓|📌|-{5,}|bgp\.bet")]
    private static partial Regex ExcludeInfoRegex();

    [GeneratedRegex(@"香港|HK|Hong\s*Kong|🇭🇰", RegexOptions.IgnoreCase)]
    private static partial Regex HkRegex();

    [GeneratedRegex(@"日本|JP|Japan|东京|東京|大阪|Tokyo|Osaka|🇯🇵", RegexOptions.IgnoreCase)]
    private static partial Regex JpRegex();

    [GeneratedRegex(@"台湾|台灣|TW|Taiwan|台北|臺北|🇹🇼", RegexOptions.IgnoreCase)]
    private static partial Regex TwRegex();

    [GeneratedRegex(@"新加坡|狮城|獅城|SG|Singapore|🇸🇬", RegexOptions.IgnoreCase)]
    private static partial Regex SgRegex();

    [GeneratedRegex(@"韩国|韓國|KR|Korea|首尔|首爾|Seoul|🇰🇷", RegexOptions.IgnoreCase)]
    private static partial Regex KrRegex();

    [GeneratedRegex(@"美国|美國|US|USA|United\s*States|洛杉矶|圣何塞|西雅图|纽约|硅谷|芝加哥|达拉斯|🇺🇸", RegexOptions.IgnoreCase)]
    private static partial Regex UsRegex();

    [GeneratedRegex(@"马来西亚|馬來西亞|马来|MY|Malaysia|泰国|泰國|TH|Thailand|越南|VN|Vietnam|菲律宾|菲律賓|PH|Philippines|印尼|印度尼西亚|ID|Indonesia|柬埔寨|KH|老挝|缅甸|文莱|🇲🇾|🇹🇭|🇻🇳|🇵🇭|🇮🇩", RegexOptions.IgnoreCase)]
    private static partial Regex SeaRegex();

    [GeneratedRegex(@"(?:[×xX✕✖＊*]\s*[2２](?:\.0)?|[2２](?:\.0)?\s*[×xX✕✖＊*]|[2２]倍|二倍)(?![0-9０-９])")]
    private static partial Regex X2Regex();

    [GeneratedRegex(@"[×✕✖＊*]\s*([0-9０-９]+(?:[.．][0-9０-９]+)?)(?![0-9０-９])")]
    private static partial Regex SymbolPrefixMultRegex();

    [GeneratedRegex(@"(?<![A-Za-z])[xX]\s*([0-9０-９]+(?:[.．][0-9０-９]+)?)(?![A-Za-z0-9０-９])")]
    private static partial Regex LetterPrefixMultRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9０-９])([0-9０-９]+(?:[.．][0-9０-９]+)?)\s*[×xX✕✖＊*](?![A-Za-z0-9０-９])")]
    private static partial Regex SuffixMultRegex();

    [GeneratedRegex(@"(?<![0-9０-９])([0-9０-９]+(?:[.．][0-9０-９]+)?)\s*倍")]
    private static partial Regex KanjiNumMultRegex();

    [GeneratedRegex(@"(?:ipv6|(?<![a-zA-Z0-9])v6(?![0-9]))", RegexOptions.IgnoreCase)]
    private static partial Regex Ipv6Regex();

    public static bool IsExcludedInfoNode(string nodeName) => ExcludeInfoRegex().IsMatch(nodeName);

    /// <summary>ノード名に含まれる通信量倍率（×2, ×1.5, ×0.5, 2x, 3倍 等）を解析して返す。該当なしは 1.0。</summary>
    public static double GetTrafficMultiplier(string? nodeName)
    {
        if (string.IsNullOrWhiteSpace(nodeName))
            return 1.0;

        if (TryExtractMultiplier(SymbolPrefixMultRegex(), nodeName, out double m)) return m;
        if (TryExtractMultiplier(LetterPrefixMultRegex(), nodeName, out m)) return m;
        if (TryExtractMultiplier(SuffixMultRegex(), nodeName, out m)) return m;
        if (TryExtractMultiplier(KanjiNumMultRegex(), nodeName, out m)) return m;

        if (nodeName.Contains("二倍", StringComparison.Ordinal)) return 2.0;
        if (nodeName.Contains("三倍", StringComparison.Ordinal)) return 3.0;
        if (nodeName.Contains("半倍", StringComparison.Ordinal)) return 0.5;
        return 1.0;
    }

    public static bool HasNonUnitMultiplier(double multiplier)
        => double.IsFinite(multiplier) && multiplier > 0 && Math.Abs(multiplier - 1.0) >= 0.001;

    /// <summary>詳細表示用の通信量文字列を生成する（倍率ノード時は実消費量も併記）。</summary>
    public static string FormatDetailTraffic(double rawMb, string? nodeName, string format = "F2")
    {
        double mult = GetTrafficMultiplier(nodeName);
        string rawText = $"{rawMb.ToString(format, CultureInfo.InvariantCulture)} MB";
        if (!HasNonUnitMultiplier(mult))
            return rawText;

        string actualText = $"{(rawMb * mult).ToString(format, CultureInfo.InvariantCulture)} MB";
        return LocalizationService.Format("Detail_TrafficWithActualFmt", rawText, actualText);
    }

    private static bool TryExtractMultiplier(Regex regex, string input, out double value)
    {
        foreach (Match match in regex.Matches(input))
        {
            if (match.Groups.Count < 2) continue;
            string normalized = NormalizeDigits(match.Groups[1].Value);
            if (double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
                parsed is >= 0.1 and <= 20.0)
            {
                value = parsed;
                return true;
            }
        }
        value = 1.0;
        return false;
    }

    private static string NormalizeDigits(string text)
    {
        Span<char> buf = text.Length <= 32 ? stackalloc char[text.Length] : new char[text.Length];
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            buf[i] = c switch
            {
                >= '０' and <= '９' => (char)('0' + (c - '０')),
                '．' => '.',
                _ => c
            };
        }
        return new string(buf);
    }

    public static bool IsMatch(string nodeName, string regionKey) => regionKey switch
    {
        "HK" => HkRegex().IsMatch(nodeName),
        "JP" => JpRegex().IsMatch(nodeName),
        "TW" => TwRegex().IsMatch(nodeName),
        "SG" => SgRegex().IsMatch(nodeName),
        "KR" => KrRegex().IsMatch(nodeName),
        "US" => UsRegex().IsMatch(nodeName),
        "SEA" => SeaRegex().IsMatch(nodeName),
        "X2" => X2Regex().IsMatch(nodeName),
        "IPV6" => Ipv6Regex().IsMatch(nodeName),
        "OTHER" => !HkRegex().IsMatch(nodeName)
                && !JpRegex().IsMatch(nodeName)
                && !TwRegex().IsMatch(nodeName)
                && !SgRegex().IsMatch(nodeName)
                && !KrRegex().IsMatch(nodeName)
                && !UsRegex().IsMatch(nodeName)
                && !SeaRegex().IsMatch(nodeName),
        _ => false
    };
}

