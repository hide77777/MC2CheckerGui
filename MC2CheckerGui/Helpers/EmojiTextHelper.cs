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
/// 非絵文字文字列に対する高速ファストパスを備えたカラー絵文字描画ヘルパー。
/// 絵文字が出現するまで Emoji.Wpf アセンブリのロードおよびフォント解析を遅延する。
/// </summary>
public static class EmojiTextHelper
{
    private static readonly Dictionary<string, DrawingImage> EmojiCache = new(StringComparer.Ordinal);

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
        if (text.Length == 0)
        {
            tb.Inlines.Clear();
            return;
        }

        // 絵文字候補文字を含まない行は Emoji.Wpf を一切参照せず直接描画する
        if (!ContainsPotentialEmoji(text.AsSpan()))
        {
            tb.Inlines.Clear();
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
        tb.Inlines.Clear();

        var matches = Emoji.Wpf.EmojiData.MatchOne.Matches(text);
        if (matches.Count == 0)
        {
            tb.Text = text;
            return;
        }

        int pos = 0;
        double iconSize = Math.Max(12.0, tb.FontSize * 1.15);

        foreach (Match m in matches)
        {
            if (m.Index > pos)
                tb.Inlines.Add(new Run(text[pos..m.Index]));

            string emoji = m.Value;
            if (!EmojiCache.TryGetValue(emoji, out var imgSource))
            {
                imgSource = new DrawingImage();
                Emoji.Wpf.Image.SetSource(imgSource, emoji);
                if (imgSource.CanFreeze) imgSource.Freeze();
                EmojiCache[emoji] = imgSource;
            }

            var img = new Image
            {
                Source = imgSource,
                Width = iconSize,
                Height = iconSize,
                Margin = new Thickness(0, 0, 1, -2),
                SnapsToDevicePixels = true
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

            tb.Inlines.Add(new InlineUIContainer(img)
            {
                BaselineAlignment = BaselineAlignment.TextBottom
            });

            pos = m.Index + m.Length;
        }

        if (pos < text.Length)
            tb.Inlines.Add(new Run(text[pos..]));
    }
}

