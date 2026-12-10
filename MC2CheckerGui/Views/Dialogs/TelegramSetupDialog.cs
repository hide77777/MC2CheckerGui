using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MC2CheckerGui.Views.Dialogs;

/// <summary>Telegram 初期設定および認証コード／2FA パスワード入力ダイアログ。</summary>
public static class TelegramSetupDialog
{
    public static TelegramConfig? PromptConfig(Window owner)
    {
        var win = new Window
        {
            Title = LocalizationService.Get("Tg_SetupTitle"),
            Width = 420,
            Height = 265,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            ResizeMode = ResizeMode.NoResize,
            Background = AppDialog.BgBrush,
            Foreground = Brushes.White
        };
        AppDialog.AttachDarkWindowChrome(win);

        var panel = new StackPanel { Margin = new Thickness(16) };
        TextBox AddInput(string labelKey, string hintKey)
        {
            panel.Children.Add(new TextBlock { Text = LocalizationService.Get(labelKey), Margin = new Thickness(0, 0, 0, 3) });
            var tb = new TextBox
            {
                ToolTip = LocalizationService.Get(hintKey),
                Background = AppDialog.InputBgBrush,
                Foreground = Brushes.White,
                CaretBrush = Brushes.White,
                BorderBrush = AppDialog.BorderBrushDark,
                Padding = new Thickness(5, 3, 5, 3),
                Margin = new Thickness(0, 0, 0, 10)
            };
            panel.Children.Add(tb);
            return tb;
        }

        var tbApiId = AddInput("Tg_ApiIdLabel", "Tg_ApiIdHint");
        var tbApiHash = AddInput("Tg_ApiHashLabel", "Tg_ApiHashHint");
        var tbPhone = AddInput("Tg_PhoneLabel", "Tg_PhoneHint");

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 4, 0, 0)
        };
        var btnCancel = new Button { Content = LocalizationService.Get("Tg_BtnCancel"), Width = 85, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var btnOk = new Button { Content = LocalizationService.Get("Tg_BtnSaveStart"), Width = 100, IsDefault = true };

        TelegramConfig? result = null;
        btnOk.Click += (_, _) =>
        {
            var id = tbApiId.Text.Trim();
            var hash = tbApiHash.Text.Trim();
            var phone = tbPhone.Text.Trim();
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(hash) || string.IsNullOrEmpty(phone))
            {
                AppDialog.Show(win, LocalizationService.Get("Tg_FillAllFields"), LocalizationService.Get("Title_Info"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            result = new TelegramConfig(id, hash, phone);
            win.DialogResult = true;
            win.Close();
        };

        btnPanel.Children.Add(btnCancel);
        btnPanel.Children.Add(btnOk);
        panel.Children.Add(btnPanel);
        win.Content = panel;
        return win.ShowDialog() == true ? result : null;
    }

    public static string? PromptText(Window owner, string title, string message, bool isPassword = false)
    {
        var win = new Window
        {
            Title = title,
            Width = 390,
            Height = 165,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            ResizeMode = ResizeMode.NoResize,
            Background = AppDialog.BgBrush,
            Foreground = Brushes.White
        };
        AppDialog.AttachDarkWindowChrome(win);

        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = message, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap });

        TextBox? tb = null;
        PasswordBox? pb = null;
        if (isPassword)
        {
            pb = new PasswordBox
            {
                Background = AppDialog.InputBgBrush,
                Foreground = Brushes.White,
                CaretBrush = Brushes.White,
                BorderBrush = AppDialog.BorderBrushDark,
                Padding = new Thickness(5, 3, 5, 3),
                Margin = new Thickness(0, 0, 0, 12)
            };
            panel.Children.Add(pb);
            win.Loaded += (_, _) => pb.Focus();
        }
        else
        {
            tb = new TextBox
            {
                Background = AppDialog.InputBgBrush,
                Foreground = Brushes.White,
                CaretBrush = Brushes.White,
                BorderBrush = AppDialog.BorderBrushDark,
                Padding = new Thickness(5, 3, 5, 3),
                Margin = new Thickness(0, 0, 0, 12)
            };
            panel.Children.Add(tb);
            win.Loaded += (_, _) => tb.Focus();
        }

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var btnCancel = new Button
        {
            Content = LocalizationService.Get("Tg_BtnCancel"),
            Width = 85,
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        var btnOk = new Button
        {
            Content = "OK",
            Width = 80,
            IsDefault = true
        };
        btnOk.Click += (_, _) => { win.DialogResult = true; win.Close(); };

        btnPanel.Children.Add(btnCancel);
        btnPanel.Children.Add(btnOk);
        panel.Children.Add(btnPanel);
        win.Content = panel;

        if (win.ShowDialog() != true)
            return null;

        return isPassword ? pb!.Password : tb!.Text.Trim();
    }
}
