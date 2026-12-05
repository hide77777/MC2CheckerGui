using Microsoft.Win32;
using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace MC2CheckerGui.Helpers;

/// <summary>オーナーウィンドウ（MC2 Checker）の中心に表示されるカスタムダイアログおよびファイルダイアログ。</summary>
public static class WindowCenteredDialog
{
    private static readonly SolidColorBrush BgBrush = CreateFrozenBrush(30, 30, 30);
    private static readonly SolidColorBrush PanelBrush = CreateFrozenBrush(37, 37, 38);
    private static readonly SolidColorBrush BorderBrushDark = CreateFrozenBrush(75, 75, 82);
    private static readonly SolidColorBrush AccentBrush = CreateFrozenBrush(14, 99, 156);
    private static readonly SolidColorBrush BtnBrush = CreateFrozenBrush(58, 58, 64);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var bsh = new SolidColorBrush(Color.FromRgb(r, g, b));
        bsh.Freeze();
        return bsh;
    }

    public static MessageBoxResult Show(
        Window? owner,
        string message,
        string title = "Info",
        MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage icon = MessageBoxImage.None)
    {
        owner ??= Application.Current?.MainWindow;

        var win = new Window
        {
            Title = title,
            Icon = owner?.Icon ?? System.Windows.Media.Imaging.BitmapFrame.Create(
                new Uri("pack://application:,,,/MC2CheckerGui.ico", UriKind.Absolute)),
            SizeToContent = SizeToContent.WidthAndHeight,
            MinWidth = 340,
            MaxWidth = 540,
            MinHeight = 140,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Background = BgBrush,
            Foreground = Brushes.White
        };

        if (owner != null && owner.IsLoaded)
        {
            win.Owner = owner;
            win.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            win.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        win.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(win).Handle;
            if (hwnd != IntPtr.Zero)
            {
                int dark = 1;
                DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            }
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 上段：アイコン ＋ メッセージ
        var bodyPanel = new Grid { Margin = new Thickness(20, 18, 22, 16) };
        bodyPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bodyPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var badge = CreateIconBadge(icon);
        if (badge != null)
        {
            badge.Margin = new Thickness(0, 0, 14, 0);
            badge.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetColumn(badge, 0);
            bodyPanel.Children.Add(badge);
        }

        var msgText = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.White,
            FontSize = 13,
            LineHeight = 19,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(msgText, 1);
        bodyPanel.Children.Add(msgText);
        Grid.SetRow(bodyPanel, 0);
        root.Children.Add(bodyPanel);

        // 下段：ボタンバー
        var footer = new Border
        {
            Background = PanelBrush,
            BorderBrush = BorderBrushDark,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 10, 16, 10)
        };

        var btnStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var result = buttons switch
        {
            MessageBoxButton.OKCancel => MessageBoxResult.Cancel,
            MessageBoxButton.YesNo => MessageBoxResult.No,
            MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
            _ => MessageBoxResult.OK
        };

        Button AddBtn(string label, MessageBoxResult res, bool isPrimary, bool isCancel)
        {
            var btn = new Button
            {
                Content = label,
                MinWidth = 84,
                Height = 28,
                Padding = new Thickness(14, 2, 14, 2),
                Margin = new Thickness(8, 0, 0, 0),
                Background = isPrimary ? AccentBrush : BtnBrush,
                Foreground = Brushes.White,
                BorderBrush = BorderBrushDark,
                IsDefault = isPrimary,
                IsCancel = isCancel
            };
            btn.Click += (_, _) =>
            {
                result = res;
                win.Close();
            };
            btnStack.Children.Add(btn);
            return btn;
        }

        switch (buttons)
        {
            case MessageBoxButton.OK:
                AddBtn("OK", MessageBoxResult.OK, isPrimary: true, isCancel: true);
                break;

            case MessageBoxButton.OKCancel:
                AddBtn("OK", MessageBoxResult.OK, isPrimary: true, isCancel: false);
                AddBtn(GetLocalizedButton("Cancel"), MessageBoxResult.Cancel, isPrimary: false, isCancel: true);
                break;

            case MessageBoxButton.YesNo:
                AddBtn(GetLocalizedButton("Yes"), MessageBoxResult.Yes, isPrimary: true, isCancel: false);
                AddBtn(GetLocalizedButton("No"), MessageBoxResult.No, isPrimary: false, isCancel: true);
                break;

            case MessageBoxButton.YesNoCancel:
                AddBtn(GetLocalizedButton("Yes"), MessageBoxResult.Yes, isPrimary: true, isCancel: false);
                AddBtn(GetLocalizedButton("No"), MessageBoxResult.No, isPrimary: false, isCancel: false);
                AddBtn(GetLocalizedButton("Cancel"), MessageBoxResult.Cancel, isPrimary: false, isCancel: true);
                break;
        }

        win.PreviewKeyDown += (_, e) =>
        {
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;

            if (key == Key.Y && buttons is MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel)
            {
                result = MessageBoxResult.Yes;
                e.Handled = true;
                win.Close();
            }
            else if (key == Key.N && buttons is MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel)
            {
                result = MessageBoxResult.No;
                e.Handled = true;
                win.Close();
            }
            else if (key == Key.C && buttons is MessageBoxButton.OKCancel or MessageBoxButton.YesNoCancel)
            {
                result = MessageBoxResult.Cancel;
                e.Handled = true;
                win.Close();
            }
        };

        footer.Child = btnStack;
        Grid.SetRow(footer, 1);
        root.Children.Add(footer);

        win.Content = root;
        win.ShowDialog();
        return result;
    }

    /// <summary>OpenFileDialog / SaveFileDialog をオーナーウィンドウの中心に配置して表示する。</summary>
    public static bool? ShowCommonDialogCentered(CommonDialog dialog, Window? owner)
    {
        owner ??= Application.Current?.MainWindow;
        if (owner == null || !owner.IsLoaded)
            return dialog.ShowDialog();

        var ownerHwnd = new WindowInteropHelper(owner).Handle;
        if (ownerHwnd == IntPtr.Zero)
            return dialog.ShowDialog(owner);

        IntPtr hook = IntPtr.Zero;
        HookProc callback = (code, wParam, lParam) =>
        {
            if (code == HCBT_ACTIVATE && wParam != IntPtr.Zero && wParam != ownerHwnd)
            {
                if (GetWindowRect(ownerHwnd, out var ownerRect) && GetWindowRect(wParam, out var dlgRect))
                {
                    int dlgW = dlgRect.Right - dlgRect.Left;
                    int dlgH = dlgRect.Bottom - dlgRect.Top;
                    int x = ownerRect.Left + ((ownerRect.Right - ownerRect.Left) - dlgW) / 2;
                    int y = ownerRect.Top + ((ownerRect.Bottom - ownerRect.Top) - dlgH) / 2;
                    SetWindowPos(wParam, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                }
                if (hook != IntPtr.Zero)
                {
                    UnhookWindowsHookEx(hook);
                    hook = IntPtr.Zero;
                }
            }
            return CallNextHookEx(hook, code, wParam, lParam);
        };

        hook = SetWindowsHookEx(WH_CBT, callback, IntPtr.Zero, GetCurrentThreadId());
        try
        {
            return dialog.ShowDialog(owner);
        }
        finally
        {
            if (hook != IntPtr.Zero)
                UnhookWindowsHookEx(hook);
            GC.KeepAlive(callback);
        }
    }

    private static string GetLocalizedButton(string kind)
    {
        var applyLabel = Application.Current?.TryFindResource("Btn_Apply") as string ?? "";
        return applyLabel switch
        {
            "適用" => kind switch { "Yes" => "はい(Y)", "No" => "いいえ(N)", _ => "キャンセル(C)" },
            "应用" => kind switch { "Yes" => "是(Y)", "No" => "否(N)", _ => "取消(C)" },
            _ => kind switch { "Yes" => "Yes(Y)", "No" => "No(N)", _ => "Cancel(C)" }
        };
    }

    private static Border? CreateIconBadge(MessageBoxImage icon)
    {
        (string symbol, Color color) = icon switch
        {
            MessageBoxImage.Error => ("✕", Color.FromRgb(220, 68, 68)),
            MessageBoxImage.Warning => ("!", Color.FromRgb(230, 175, 46)),
            MessageBoxImage.Question => ("?", Color.FromRgb(55, 148, 255)),
            MessageBoxImage.Information => ("i", Color.FromRgb(55, 148, 255)),
            _ => ("", Colors.Transparent)
        };
        if (string.IsNullOrEmpty(symbol)) return null;

        var brush = new SolidColorBrush(color);
        brush.Freeze();

        return new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(15),
            Background = brush,
            Child = new TextBlock
            {
                Text = symbol,
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                FontSize = 16,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private const int WH_CBT = 5;
    private const int HCBT_ACTIVATE = 5;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}