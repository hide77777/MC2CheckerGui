using System.Text.RegularExpressions;

namespace MC2CheckerGui.Helpers;

/// <summary>ノード名からの地域・倍率・IPv6判定および情報ノード除外用コンパイル済み正規表現。</summary>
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

    [GeneratedRegex(@"(?:ipv6|(?<![a-zA-Z0-9])v6(?![0-9]))", RegexOptions.IgnoreCase)]
    private static partial Regex Ipv6Regex();

    /// <summary>残量表示や案内用のダミーノードかどうかを判定する。</summary>
    public static bool IsExcludedInfoNode(string nodeName) => ExcludeInfoRegex().IsMatch(nodeName);

    /// <summary>指定された地域キー（HK/JP/TW/SG/KR/US/SEA/OTHER/X2/IPV6）にノード名が一致するか判定する。</summary>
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