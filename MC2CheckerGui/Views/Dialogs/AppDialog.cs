using MC2CheckerGui.Helpers;
using MC2CheckerGui.Services;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MC2CheckerGui.Views.Dialogs;

/// <summary>オーナーウィンドウ中央表示のカスタムダークダイアログおよび共通ファイルダイアログ。</summary>
public static class AppDialog
{
    public enum SavePromptChoice { Yes, No, NoToAll, Cancel }

    public static readonly SolidColorBrush BgBrush = LatencyBrushConverter.CreateFrozenBrush(30, 30, 30);
    public static readonly SolidColorBrush PanelBrush = LatencyBrushConverter.CreateFrozenBrush(37, 37, 38);
    public static readonly SolidColorBrush InputBgBrush = LatencyBrushConverter.CreateFrozenBrush(45, 45, 48);
    public static readonly SolidColorBrush BorderBrushDark = LatencyBrushConverter.CreateFrozenBrush(75, 75, 82);
    private static readonly SolidColorBrush AccentBrush = LatencyBrushConverter.CreateFrozenBrush(14, 99, 156);
    private static readonly SolidColorBrush BtnBrush = LatencyBrushConverter.CreateFrozenBrush(58, 58, 64);

    // #1E1E1E のネイティブ GDI ブラシ（WM_ERASEBKGND 用・プロセス全体で 1 本を共有）
    private const int DarkBgColorRef = 0x001E1E1E;
    private static readonly Lazy<IntPtr> DarkNativeBrush = new(() => NativeMethods.CreateSolidBrush((uint)DarkBgColorRef));

    /// <summary>
    /// ダークタイトルバー適用に加え、初回描画完了まで DWM Cloak と WM_ERASEBKGND の暗色塗りで
    /// 起動直後・リサイズ時の白いフラッシュ描画を完全に防止する。
    /// </summary>
    public static void AttachDarkWindowChrome(Window window)
    {
        IntPtr hwnd = IntPtr.Zero;
        HwndSource? hwndSource = null;
        HwndSourceHook? eraseHook = null;
        bool uncloaked = false;

        void Uncloak()
        {
            if (uncloaked || hwnd == IntPtr.Zero) return;
            uncloaked = true;
            _ = NativeMethods.DwmFlush();
            int cloakOff = 0;
            _ = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DwmwaCloak, ref cloakOff, sizeof(int));
        }

        window.SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int dark = 1;
            int captionColor = DarkBgColorRef;
            int cloakOn = 1;
            _ = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
            _ = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DwmwaCaptionColor, ref captionColor, sizeof(int));
            _ = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DwmwaCloak, ref cloakOn, sizeof(int));

            hwndSource = HwndSource.FromHwnd(hwnd);
            if (hwndSource != null)
            {
                eraseHook = (IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                {
                    if (msg == NativeMethods.WmEraseBkgnd && wParam != IntPtr.Zero)
                    {
                        if (NativeMethods.GetClientRect(h, out var rect))
                        {
                            _ = NativeMethods.FillRect(wParam, ref rect, DarkNativeBrush.Value);
                            handled = true;
                            return (IntPtr)1;
                        }
                    }
                    return IntPtr.Zero;
                };
                hwndSource.AddHook(eraseHook);
            }
        };

        window.ContentRendered += (_, _) => Uncloak();

        // 最小化起動など ContentRendered が遅延・未発火となる場合の保険
        window.Loaded += (_, _) =>
            _ = window.Dispatcher.InvokeAsync(Uncloak, System.Windows.Threading.DispatcherPriority.ContextIdle);

        window.Closed += (_, _) =>
        {
            if (hwndSource != null && eraseHook != null)
                hwndSource.RemoveHook(eraseHook);
        };
    }

    public static MessageBoxResult Show(
        Window? owner,
        string message,
        string title = "Info",
        MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage icon = MessageBoxImage.None)
    {
        var (yesLabel, noLabel, cancelLabel) = LocalizationService.GetDialogButtons();
        var defaultResult = buttons switch
        {
            MessageBoxButton.OKCancel or MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
            MessageBoxButton.YesNo => MessageBoxResult.No,
            _ => MessageBoxResult.OK
        };

        var specs = new List<(string Label, MessageBoxResult Value, bool IsPrimary, bool IsCancel, Key? Shortcut)>(3);
        switch (buttons)
        {
            case MessageBoxButton.OK:
                specs.Add(("OK", MessageBoxResult.OK, true, true, null));
                break;
            case MessageBoxButton.OKCancel:
                specs.Add(("OK", MessageBoxResult.OK, true, false, null));
                specs.Add((cancelLabel, MessageBoxResult.Cancel, false, true, Key.C));
                break;
            case MessageBoxButton.YesNo:
                specs.Add((yesLabel, MessageBoxResult.Yes, true, false, Key.Y));
                specs.Add((noLabel, MessageBoxResult.No, false, true, Key.N));
                break;
            case MessageBoxButton.YesNoCancel:
                specs.Add((yesLabel, MessageBoxResult.Yes, true, false, Key.Y));
                specs.Add((noLabel, MessageBoxResult.No, false, false, Key.N));
                specs.Add((cancelLabel, MessageBoxResult.Cancel, false, true, Key.C));
                break;
        }

        return ShowDialogCore(owner, message, title, icon, minWidth: 340, maxWidth: 540, defaultResult, specs);
    }

    public static SavePromptChoice ShowWithNoToAll(
        Window? owner,
        string message,
        string title = "Info",
        MessageBoxImage icon = MessageBoxImage.Question)
    {
        var (yesLabel, noLabel, cancelLabel) = LocalizationService.GetDialogButtons();
        string noToAllLabel = LocalizationService.GetNoToAllButton();

        var specs = new List<(string Label, SavePromptChoice Value, bool IsPrimary, bool IsCancel, Key? Shortcut)>
        {
            (yesLabel, SavePromptChoice.Yes, true, false, Key.Y),
            (noLabel, SavePromptChoice.No, false, false, Key.N),
            (noToAllLabel, SavePromptChoice.NoToAll, false, false, Key.L),
            (cancelLabel, SavePromptChoice.Cancel, false, true, Key.C)
        };

        return ShowDialogCore(owner, message, title, icon, minWidth: 360, maxWidth: 560, SavePromptChoice.Cancel, specs);
    }

    public static bool? ShowCommonDialogCentered(CommonDialog dialog, Window? owner)
    {
        owner ??= Application.Current?.MainWindow;
        if (owner is not { IsLoaded: true })
            return dialog.ShowDialog();

        var ownerHwnd = new WindowInteropHelper(owner).Handle;
        if (ownerHwnd == IntPtr.Zero)
            return dialog.ShowDialog(owner);

        IntPtr hook = IntPtr.Zero;
        NativeMethods.HookProc callback = (code, wParam, lParam) =>
        {
            IntPtr currentHook = hook;
            if (code == NativeMethods.HcbtActivate && wParam != IntPtr.Zero && wParam != ownerHwnd)
            {
                if (NativeMethods.GetWindowRect(ownerHwnd, out var ownerRect) &&
                    NativeMethods.GetWindowRect(wParam, out var dlgRect))
                {
                    int dlgW = dlgRect.Right - dlgRect.Left;
                    int dlgH = dlgRect.Bottom - dlgRect.Top;
                    int x = ownerRect.Left + ((ownerRect.Right - ownerRect.Left) - dlgW) / 2;
                    int y = ownerRect.Top + ((ownerRect.Bottom - ownerRect.Top) - dlgH) / 2;
                    _ = NativeMethods.SetWindowPos(
                        wParam, IntPtr.Zero, x, y, 0, 0,
                        NativeMethods.SwpNoSize | NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
                }

                if (hook != IntPtr.Zero)
                {
                    _ = NativeMethods.UnhookWindowsHookEx(hook);
                    hook = IntPtr.Zero;
                }
            }
            return NativeMethods.CallNextHookEx(currentHook, code, wParam, lParam);
        };

        hook = NativeMethods.SetWindowsHookExW(NativeMethods.WhCbt, callback, IntPtr.Zero, NativeMethods.GetCurrentThreadId());
        try
        {
            return dialog.ShowDialog(owner);
        }
        finally
        {
            if (hook != IntPtr.Zero)
                _ = NativeMethods.UnhookWindowsHookEx(hook);
            GC.KeepAlive(callback);
        }
    }

    private static TResult ShowDialogCore<TResult>(
        Window? owner,
        string message,
        string title,
        MessageBoxImage icon,
        double minWidth,
        double maxWidth,
        TResult defaultResult,
        List<(string Label, TResult Value, bool IsPrimary, bool IsCancel, Key? Shortcut)> buttons)
    {
        owner ??= Application.Current?.MainWindow;

        var win = new Window
        {
            Title = title,
            Icon = owner?.Icon ?? BitmapFrame.Create(new Uri("pack://application:,,,/MC2CheckerGui.ico", UriKind.Absolute)),
            SizeToContent = SizeToContent.WidthAndHeight,
            MinWidth = minWidth,
            MaxWidth = maxWidth,
            MinHeight = 140,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Background = BgBrush,
            Foreground = Brushes.White
        };

        if (owner is { IsLoaded: true })
        {
            win.Owner = owner;
            win.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            win.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        AttachDarkWindowChrome(win);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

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

        TResult result = defaultResult;
        foreach (var spec in buttons)
        {
            var captured = spec.Value;
            var btn = new Button
            {
                Content = spec.Label,
                MinWidth = 84,
                Height = 28,
                Padding = new Thickness(14, 2, 14, 2),
                Margin = new Thickness(8, 0, 0, 0),
                Background = spec.IsPrimary ? AccentBrush : BtnBrush,
                Foreground = Brushes.White,
                BorderBrush = BorderBrushDark,
                IsDefault = spec.IsPrimary,
                IsCancel = spec.IsCancel
            };
            btn.Click += (_, _) =>
            {
                result = captured;
                win.Close();
            };
            btnStack.Children.Add(btn);
        }

        win.PreviewKeyDown += (_, e) =>
        {
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            foreach (var spec in buttons)
            {
                if (spec.Shortcut == key)
                {
                    result = spec.Value;
                    e.Handled = true;
                    win.Close();
                    return;
                }
            }
        };

        footer.Child = btnStack;
        Grid.SetRow(footer, 1);
        root.Children.Add(footer);

        win.Content = root;
        win.ShowDialog();
        return result;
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

        return new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(15),
            Background = LatencyBrushConverter.CreateFrozenBrush(color.R, color.G, color.B),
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
}

