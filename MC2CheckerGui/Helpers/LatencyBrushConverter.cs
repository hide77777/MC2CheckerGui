using MC2CheckerGui.Services;
using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace MC2CheckerGui.Helpers;

/// <summary>応答時間（ms）を黄色・赤色閾値に応じて緑・黄・赤のブラシへ変換する。</summary>
public sealed class LatencyBrushConverter : IValueConverter
{
    private static readonly Brush DefaultBrush = CreateFrozenBrush(0xE6, 0xE6, 0xE6);
    private static readonly Brush GreenBrush = CreateFrozenBrush(0x4E, 0xC9, 0xB0); // 緑（黄色閾値未満）
    private static readonly Brush YellowBrush = CreateFrozenBrush(0xFF, 0xD5, 0x4F); // 黄（黄色閾値以上〜赤色閾値未満）
    private static readonly Brush RedBrush = CreateFrozenBrush(0xF4, 0x47, 0x47); // 赤（赤色閾値以上）

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double ms || double.IsNaN(ms) || ms < 0)
            return DefaultBrush;

        int yellow = SettingsService.YellowThresholdMs;
        int red = Math.Max(yellow, SettingsService.RedThresholdMs);

        if (ms < yellow) return GreenBrush;
        if (ms < red) return YellowBrush;
        return RedBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}