using System;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MC2CheckerGui.Helpers;

/// <summary>
/// ドラッグ並び替え用の「開いた手 (grab)」および「掴む手 (grabbing)」カスタムカーソルを
/// ベクター描画からオンメモリ .cur 形式で生成して提供するヘルパー。
/// </summary>
public static class HandCursorHelper
{
    private static readonly Lazy<Cursor> GrabLazy = new(() => CreateCursorSafely(isGrabbing: false));
    private static readonly Lazy<Cursor> GrabbingLazy = new(() => CreateCursorSafely(isGrabbing: true));

    /// <summary>ホバー時の「開いた手」カーソル。</summary>
    public static Cursor GrabCursor => GrabLazy.Value;

    /// <summary>ドラッグ中の「掴む手」カーソル。</summary>
    public static Cursor GrabbingCursor => GrabbingLazy.Value;

    private static Cursor CreateCursorSafely(bool isGrabbing)
    {
        try
        {
            return isGrabbing
                ? RenderVectorCursor(DrawGrabbingHand, hotspotX: 16, hotspotY: 16)
                : RenderVectorCursor(DrawGrabHand, hotspotX: 16, hotspotY: 14);
        }
        catch
        {
            return Cursors.Hand;
        }
    }

    private static void DrawGrabHand(DrawingContext dc)
    {
        // 32x32 座標系で自然な「開いた手 (grab)」シルエットを描画
        var fill = Brushes.White;
        var stroke = new Pen(new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x18)), 1.6)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };

        var hand = Geometry.Parse(
            "M 11.2,16.5 L 11.2,8.4 C 11.2,7.1 13.4,7.1 13.4,8.4 L 13.4,13.6 " +
            "L 13.9,13.6 L 13.9,6.6 C 13.9,5.3 16.2,5.3 16.2,6.6 L 16.2,13.4 " +
            "L 16.7,13.4 L 16.7,7.4 C 16.7,6.1 19.0,6.1 19.0,7.4 L 19.0,13.9 " +
            "L 19.5,13.9 L 19.5,9.6 C 19.5,8.3 21.7,8.3 21.7,9.6 L 21.7,18.4 " +
            "C 21.7,22.5 19.1,25.2 15.2,25.2 C 12.1,25.2 10.1,23.8 8.7,21.5 " +
            "L 6.3,17.2 C 5.5,15.8 7.3,14.5 8.5,15.6 L 10.7,17.6 Z");

        dc.DrawGeometry(fill, stroke, hand);
    }

    private static void DrawGrabbingHand(DrawingContext dc)
    {
        // 32x32 座標系で指を丸めて握った「掴む手 (grabbing)」シルエットを描画
        var fill = Brushes.White;
        var stroke = new Pen(new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x18)), 1.6)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };

        var fist = Geometry.Parse(
            "M 10.6,15.6 L 10.6,12.2 C 10.6,10.7 13.2,10.7 13.2,12.2 L 13.2,13.5 " +
            "C 13.2,10.3 16.0,10.3 16.0,12.0 L 16.0,13.5 " +
            "C 16.0,10.7 18.8,10.7 18.8,12.3 L 18.8,13.8 " +
            "C 18.8,11.6 21.4,11.6 21.4,13.3 L 21.4,18.2 " +
            "C 21.4,22.0 19.0,24.4 15.2,24.4 C 12.1,24.4 10.1,23.1 8.8,20.9 " +
            "L 7.3,18.0 C 6.6,16.5 8.2,15.1 9.5,16.0 L 10.6,16.8 Z");

        dc.DrawGeometry(fill, stroke, fist);

        // 握り込んだ指の節を軽く表現
        var crease = new Pen(new SolidColorBrush(Color.FromRgb(0x30, 0x30, 0x30)), 1.2)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        dc.DrawLine(crease, new Point(13.2, 13.3), new Point(13.2, 16.3));
        dc.DrawLine(crease, new Point(16.0, 13.3), new Point(16.0, 16.4));
        dc.DrawLine(crease, new Point(18.8, 13.6), new Point(18.8, 16.3));
    }

    private static Cursor RenderVectorCursor(Action<DrawingContext> drawAction, ushort hotspotX, ushort hotspotY)
    {
        const int size = 32;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            drawAction(dc);
        }

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);

        int stride = size * 4;
        var pbgra = new byte[size * stride];
        rtb.CopyPixels(pbgra, stride, 0);

        byte[] curBytes = BuildCurBytes(pbgra, size, size, hotspotX, hotspotY);
        using var ms = new MemoryStream(curBytes);
        return new Cursor(ms);
    }

    private static byte[] BuildCurBytes(byte[] pbgraTopDown, int width, int height, ushort hotspotX, ushort hotspotY)
    {
        int xorSize = width * height * 4;
        int andRowBytes = ((width + 31) / 32) * 4;
        int andSize = andRowBytes * height;
        int dibSize = 40 + xorSize + andSize;

        using var ms = new MemoryStream(22 + dibSize);
        using var bw = new BinaryWriter(ms);

        // ICONDIR (6 bytes)
        bw.Write((ushort)0); // Reserved
        bw.Write((ushort)2); // Type = CUR
        bw.Write((ushort)1); // Count = 1

        // ICONDIRENTRY (16 bytes)
        bw.Write((byte)width);
        bw.Write((byte)height);
        bw.Write((byte)0);   // ColorCount
        bw.Write((byte)0);   // Reserved
        bw.Write(hotspotX);
        bw.Write(hotspotY);
        bw.Write((uint)dibSize);
        bw.Write((uint)22);  // ImageOffset

        // BITMAPINFOHEADER (40 bytes)
        bw.Write((uint)40);
        bw.Write(width);
        bw.Write(height * 2); // XOR + AND
        bw.Write((ushort)1);  // Planes
        bw.Write((ushort)32); // BitCount
        bw.Write((uint)0);    // BI_RGB
        bw.Write((uint)(xorSize + andSize));
        bw.Write(0);
        bw.Write(0);
        bw.Write((uint)0);
        bw.Write((uint)0);

        // XOR bitmap (bottom-up BGRA, un-premultiplied)
        for (int y = height - 1; y >= 0; y--)
        {
            int rowStart = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int idx = rowStart + x * 4;
                byte b = pbgraTopDown[idx];
                byte g = pbgraTopDown[idx + 1];
                byte r = pbgraTopDown[idx + 2];
                byte a = pbgraTopDown[idx + 3];

                if (a is > 0 and < 255)
                {
                    b = (byte)Math.Min(255, (b * 255 + a / 2) / a);
                    g = (byte)Math.Min(255, (g * 255 + a / 2) / a);
                    r = (byte)Math.Min(255, (r * 255 + a / 2) / a);
                }

                bw.Write(b);
                bw.Write(g);
                bw.Write(r);
                bw.Write(a);
            }
        }

        // AND mask (bottom-up, 1 = transparent, 0 = opaque)
        var andRow = new byte[andRowBytes];
        for (int y = height - 1; y >= 0; y--)
        {
            Array.Clear(andRow);
            int rowStart = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                byte a = pbgraTopDown[rowStart + x * 4 + 3];
                if (a == 0)
                    andRow[x >> 3] |= (byte)(0x80 >> (x & 7));
            }
            bw.Write(andRow);
        }

        return ms.ToArray();
    }
}

