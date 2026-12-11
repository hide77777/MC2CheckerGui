using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace MC2CheckerGui.Helpers;

/// <summary>
/// 非絵文字文字列に対する高速ファストパスと、パース結果・描画結果キャッシュを備えたカラー絵文字描画ヘルパー。
/// 絵文字が出現するまで Emoji.Wpf アセンブリのロードおよびフォント解析を遅延する。
/// </summary>
public static class EmojiTextHelper
{
    private readonly record struct EmojiToken(bool IsEmoji, string Value);

    private const int MaxParsedCacheEntries = 2048;

    private static readonly Dictionary<string, DrawingImage> EmojiCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, EmojiToken[]> ParsedCache = new(StringComparer.Ordinal);

    private static readonly DependencyProperty LastRenderedTextProperty = DependencyProperty.RegisterAttached(
        "LastRenderedText",
        typeof(string),
        typeof(EmojiTextHelper),
        new PropertyMetadata(null));

    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text",
        typeof(string),
        typeof(EmojiTextHelper),
        new PropertyMetadata("", OnTextChanged));

    public static string GetText(DependencyObject obj) => (string)obj.GetValue(TextProperty);
    public static void SetText(DependencyObject obj, string value) => obj.SetValue(TextProperty, value);

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock tb) return;

        string text = e.NewValue as string ?? "";
        if (tb.GetValue(LastRenderedTextProperty) is string last &&
            string.Equals(last, text, StringComparison.Ordinal))
        {
            return;
        }

        tb.SetValue(LastRenderedTextProperty, text);

        if (text.Length == 0)
        {
            if (tb.Inlines.Count > 0) tb.Inlines.Clear();
            tb.Text = "";
            return;
        }

        // 絵文字候補文字を含まない行は Emoji.Wpf を一切参照せず直接描画する
        if (!ContainsPotentialEmoji(text.AsSpan()))
        {
            if (tb.Inlines.Count > 0) tb.Inlines.Clear();
            tb.Text = text;
            return;
        }

        RenderWithEmoji(tb, text);
    }

    /// <summary>サロゲートペアや絵文字記号領域が含まれるか O(n) で高速判定する。</summary>
    private static bool ContainsPotentialEmoji(ReadOnlySpan<char> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (c < 0x2000) continue; // ASCII・ラテン文字は即スキップ

            if (char.IsSurrogate(c)) return true; // 絵文字・国旗などのサロゲートペア
            if (c is >= '\u2190' and <= '\u2BFF') return true; // 矢印・記号・装飾絵文字
            if (c is '\u200D' or '\u20E3' or '\uFE0F' or '\u3030' or '\u303D' or '\u3297' or '\u3299')
                return true;
        }
        return false;
    }

    // NoInlining により Emoji.Wpf への型参照をこのメソッド内に閉じ込め、起動時ロードを完全に回避する
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RenderWithEmoji(TextBlock tb, string text)
    {
        if (!ParsedCache.TryGetValue(text, out var tokens))
        {
            var matches = Emoji.Wpf.EmojiData.MatchOne.Matches(text);
            if (matches.Count == 0)
            {
                tokens = [];
            }
            else
            {
                var list = new List<EmojiToken>(matches.Count * 2 + 1);
                int pos = 0;
                foreach (Match m in matches)
                {
                    if (m.Index > pos)
                        list.Add(new EmojiToken(false, text[pos..m.Index]));
                    list.Add(new EmojiToken(true, m.Value));
                    pos = m.Index + m.Length;
                }
                if (pos < text.Length)
                    list.Add(new EmojiToken(false, text[pos..]));
                tokens = [.. list];
            }

            if (ParsedCache.Count >= MaxParsedCacheEntries)
                ParsedCache.Clear();
            ParsedCache[text] = tokens;
        }

        if (tokens.Length == 0)
        {
            if (tb.Inlines.Count > 0) tb.Inlines.Clear();
            tb.Text = text;
            return;
        }

        tb.Inlines.Clear();
        double iconSize = Math.Max(12.0, tb.FontSize * 1.15);

        for (int i = 0; i < tokens.Length; i++)
        {
            var tok = tokens[i];
            if (!tok.IsEmoji)
            {
                tb.Inlines.Add(new Run(tok.Value));
                continue;
            }

            if (!EmojiCache.TryGetValue(tok.Value, out var imgSource))
            {
                imgSource = new DrawingImage();
                Emoji.Wpf.Image.SetSource(imgSource, tok.Value);
                if (imgSource.CanFreeze) imgSource.Freeze();
                EmojiCache[tok.Value] = imgSource;
            }

            var img = new Image
            {
                Source = imgSource,
                Width = iconSize,
                Height = iconSize,
                Margin = new Thickness(0, 0, 1, -2),
                SnapsToDevicePixels = true
            };

            tb.Inlines.Add(new InlineUIContainer(img)
            {
                BaselineAlignment = BaselineAlignment.TextBottom
            });
        }
    }
}