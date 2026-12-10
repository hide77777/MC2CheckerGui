using System;
using System.Collections.Generic;
using System.Globalization;

namespace MC2CheckerGui.Models;

/// <summary>ルーター側プロキシグループ情報。</summary>
public sealed class RouterProxyGroupItem : ObservableObject
{
    private string _groupName = "";
    private string _currentNode = "";

    public string GroupName
    {
        get => _groupName;
        set
        {
            _groupName = value ?? "";
            (DisplayIcon, DisplayTitle) = SplitLeadingIcon(_groupName);
        }
    }

    public string DisplayIcon { get; private set; } = "";
    public string DisplayTitle { get; private set; } = "";
    public bool HasDisplayIcon => !string.IsNullOrEmpty(DisplayIcon);

    public string GroupType { get; set; } = "";
    public List<string> AllNodes { get; set; } = [];
    public bool IsSelectable =>
        AllNodes.Count > 0 &&
        (string.Equals(GroupType, "Selector", StringComparison.OrdinalIgnoreCase)
         || string.Equals(GroupType, "URLTest", StringComparison.OrdinalIgnoreCase)
         || string.Equals(GroupType, "Fallback", StringComparison.OrdinalIgnoreCase)
         || string.Equals(GroupType, "LoadBalance", StringComparison.OrdinalIgnoreCase));
    public string CurrentNode { get => _currentNode; set => SetField(ref _currentNode, value); }

    /// <summary>先頭の絵文字／記号と名称テキストを分離し、異体字セレクタ付き記号（♻️ 等）でも間隔を均一表示できるようにする。</summary>
    private static (string Icon, string Title) SplitLeadingIcon(string raw)
    {
        string trimmed = raw.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return ("", "");

        var enumerator = StringInfo.GetTextElementEnumerator(trimmed);
        if (!enumerator.MoveNext())
            return ("", trimmed);

        string firstElem = enumerator.GetTextElement();
        if (!IsIconTextElement(firstElem))
            return ("", trimmed);

        string rest = trimmed[firstElem.Length..].TrimStart();
        return string.IsNullOrEmpty(rest) ? ("", trimmed) : (firstElem, rest);
    }

    private static bool IsIconTextElement(string elem)
    {
        if (string.IsNullOrEmpty(elem)) return false;
        char c0 = elem[0];
        // サロゲートペア絵文字（U+1Fxxx 等）または BMP 記号・絵文字帯（♻️ U+267B+FE0F 等）
        if (char.IsHighSurrogate(c0)) return true;
        return c0 is >= '\u2190' and <= '\u2BFF';
    }
}

