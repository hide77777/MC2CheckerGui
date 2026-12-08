using MC2CheckerGui.Helpers;
using MC2CheckerGui.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace MC2CheckerGui.Views.Dialogs;

/// <summary>必要時にポップアップ表示するアプリ内 YouTube ログイン・Cookie 取得ダイアログ（WebView2）。</summary>
public static class YouTubeCookieDialog
{
    private static readonly SolidColorBrush StatusPendingBrush = LatencyBrushConverter.CreateFrozenBrush(170, 170, 175);
    private static readonly SolidColorBrush StatusReadyBrush = LatencyBrushConverter.CreateFrozenBrush(78, 201, 176);
    private static readonly SolidColorBrush StatusErrorBrush = LatencyBrushConverter.CreateFrozenBrush(244, 71, 71);
    private static readonly SolidColorBrush AccentBrush = LatencyBrushConverter.CreateFrozenBrush(14, 99, 156);

    /// <summary>
    /// ユーザーへ確認ポップアップを表示し、承認された場合のみ WebView2 ログインダイアログを開く。
    /// </summary>
    public static async Task<bool> PromptAndAcquireCookiesAsync(
        Window owner,
        int? localProxyPort,
        CancellationToken ct,
        Action<string>? onLog = null)
    {
        if (!YouTubeCookieService.IsWebView2RuntimeAvailable())
        {
            await owner.Dispatcher.InvokeAsync(() =>
                AppDialog.Show(
                    owner,
                    LocalizationService.Get("YtCookie_NoRuntime"),
                    LocalizationService.Get("Title_Error"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning));
            return false;
        }

        var confirm = await owner.Dispatcher.InvokeAsync(() =>
            AppDialog.Show(
                owner,
                LocalizationService.Get("YtCookie_PromptMsg"),
                LocalizationService.Get("YtCookie_PromptTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question));

        if (confirm != MessageBoxResult.Yes)
            return false;

        await YouTubeCookieService.AcquireWebViewLockAsync(ct).ConfigureAwait(false);
        try
        {
            return await owner.Dispatcher.InvokeAsync(() => ShowLoginWindow(owner, localProxyPort, onLog));
        }
        finally
        {
            YouTubeCookieService.ReleaseWebViewLock();
        }
    }

    private static bool ShowLoginWindow(Window owner, int? localProxyPort, Action<string>? onLog)
    {
        var win = new Window
        {
            Title = LocalizationService.Get("YtCookie_WinTitle"),
            Width = 980,
            Height = 720,
            MinWidth = 720,
            MinHeight = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            ResizeMode = ResizeMode.CanResize,
            Background = AppDialog.BgBrush,
            Foreground = Brushes.White
        };
        AppDialog.AttachDarkWindowChrome(win);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 上部案内＋ログイン検知ステータスバー
        var headerBorder = new Border
        {
            Background = AppDialog.PanelBrush,
            BorderBrush = AppDialog.BorderBrushDark,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 10, 14, 10)
        };
        var headerStack = new StackPanel();
        headerStack.Children.Add(new TextBlock
        {
            Text = LocalizationService.Get("YtCookie_Guide"),
            Foreground = Brushes.White,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5
        });
        var lblStatus = new TextBlock
        {
            Text = LocalizationService.Get("YtCookie_StatusLoading"),
            Foreground = StatusPendingBrush,
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 0)
        };
        headerStack.Children.Add(lblStatus);
        headerBorder.Child = headerStack;
        Grid.SetRow(headerBorder, 0);
        root.Children.Add(headerBorder);

        // 中央 WebView2 本体
        var webView = new WebView2
        {
            DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 30, 30, 30)
        };
        Grid.SetRow(webView, 1);
        root.Children.Add(webView);

        // 下部ボタンバー
        var footerBorder = new Border
        {
            Background = AppDialog.PanelBrush,
            BorderBrush = AppDialog.BorderBrushDark,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(14, 10, 14, 10)
        };
        var footerGrid = new Grid();
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var btnSignIn = new Button
        {
            Content = LocalizationService.Get("YtCookie_BtnSignIn"),
            Padding = new Thickness(12, 5, 12, 5),
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = false
        };
        Grid.SetColumn(btnSignIn, 0);
        footerGrid.Children.Add(btnSignIn);

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var btnCancel = new Button
        {
            Content = LocalizationService.Get("Tg_BtnCancel"),
            Width = 90,
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        var btnSave = new Button
        {
            Content = LocalizationService.Get("YtCookie_BtnSave"),
            Padding = new Thickness(14, 5, 14, 5),
            IsEnabled = false
        };
        rightBtns.Children.Add(btnCancel);
        rightBtns.Children.Add(btnSave);
        Grid.SetColumn(rightBtns, 1);
        footerGrid.Children.Add(rightBtns);

        footerBorder.Child = footerGrid;
        Grid.SetRow(footerBorder, 2);
        root.Children.Add(footerBorder);
        win.Content = root;

        bool isClosed = false;
        bool isCheckingLogin = false;
        bool isSaving = false;
        bool savedSuccessfully = false;

        async Task CheckLoginStatusAsync()
        {
            if (isClosed || isCheckingLogin || webView.CoreWebView2 == null) return;
            isCheckingLogin = true;
            try
            {
                var cookies = await webView.CoreWebView2.CookieManager.GetCookiesAsync(YouTubeCookieService.YouTubeHomeUrl);
                if (isClosed) return;

                if (YouTubeCookieService.HasValidLoginCookies(cookies))
                {
                    lblStatus.Text = LocalizationService.Get("YtCookie_StatusLoggedIn");
                    lblStatus.Foreground = StatusReadyBrush;
                    btnSave.Background = AccentBrush;
                }
                else
                {
                    lblStatus.Text = LocalizationService.Get("YtCookie_StatusWaitingLogin");
                    lblStatus.Foreground = StatusPendingBrush;
                    btnSave.ClearValue(Control.BackgroundProperty);
                }
            }
            catch { }
            finally
            {
                isCheckingLogin = false;
            }
        }

        var pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        pollTimer.Tick += async (_, _) => await CheckLoginStatusAsync();

        btnSignIn.Click += (_, _) =>
        {
            if (webView.CoreWebView2 != null)
                webView.CoreWebView2.Navigate(YouTubeCookieService.YouTubeSignInUrl);
        };

        btnSave.Click += async (_, _) =>
        {
            if (isSaving || webView.CoreWebView2 == null) return;
            isSaving = true;
            btnSave.IsEnabled = false;
            try
            {
                var currentCookies = await webView.CoreWebView2.CookieManager.GetCookiesAsync(YouTubeCookieService.YouTubeHomeUrl);
                if (!YouTubeCookieService.HasValidLoginCookies(currentCookies))
                {
                    var ans = AppDialog.Show(
                        win,
                        LocalizationService.Get("YtCookie_NotLoggedInConfirm"),
                        LocalizationService.Get("Title_Info"),
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);
                    if (ans != MessageBoxResult.Yes)
                    {
                        btnSave.IsEnabled = true;
                        return;
                    }
                }

                var res = await YouTubeCookieService.ExportCookiesFromWebViewAsync(webView.CoreWebView2, requireLogin: false);
                if (!res.Saved)
                {
                    AppDialog.Show(
                        win,
                        LocalizationService.Get("YtCookie_SaveFailed"),
                        LocalizationService.Get("Title_Error"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                    btnSave.IsEnabled = true;
                    return;
                }

                savedSuccessfully = true;
                onLog?.Invoke($"[Cookie] アプリ内ログインから YouTube Cookie ({res.CookieCount} 件) を保存しました");
                win.DialogResult = true;
                win.Close();
            }
            catch (Exception ex)
            {
                AppDialog.Show(
                    win,
                    ex.Message,
                    LocalizationService.Get("Title_Error"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                btnSave.IsEnabled = true;
            }
            finally
            {
                isSaving = false;
            }
        };

        win.Loaded += async (_, _) =>
        {
            try
            {
                var env = await YouTubeCookieService.CreateEnvironmentAsync(localProxyPort);
                if (isClosed) return;
                await webView.EnsureCoreWebView2Async(env);
                if (isClosed) return;

                webView.CoreWebView2.NavigationCompleted += async (_, _) => await CheckLoginStatusAsync();
                btnSignIn.IsEnabled = true;
                btnSave.IsEnabled = true;
                webView.CoreWebView2.Navigate(YouTubeCookieService.YouTubeHomeUrl);
                pollTimer.Start();
            }
            catch (Exception ex)
            {
                if (isClosed) return;
                lblStatus.Text = $"{LocalizationService.Get("YtCookie_InitFailed")}: {ex.Message}";
                lblStatus.Foreground = StatusErrorBrush;
            }
        };

        win.Closed += (_, _) =>
        {
            isClosed = true;
            pollTimer.Stop();
            try { webView.Dispose(); } catch { }
        };

        return win.ShowDialog() == true && savedSuccessfully;
    }
}
