using MC2CheckerGui.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace MC2CheckerGui.Views.Dialogs;

/// <summary>コネクション一覧の IP アドレス（IPv4 / IPv6）複数選択フィルタダイアログ（リアルタイム更新対応）。</summary>
public static class ConnectionIpFilterDialog
{
    /// <summary>
    /// IP フィルタ選択ダイアログを表示する。
    /// 確定時は選択された IP セット（空セット = 「全て」）を返し、キャンセル時は null を返す。
    /// </summary>
    public static HashSet<string>? PromptSelect(
        Window owner,
        Func<IReadOnlyList<string>> getAvailableIps,
        IReadOnlySet<string> currentSelectedIps)
    {
        var initialIps = getAvailableIps();

        var win = new Window
        {
            Title = LocalizationService.Get("Conn_IpDlg_Title"),
            Width = 420,
            Height = 480,
            MinWidth = 340,
            MinHeight = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            Background = AppDialog.BgBrush,
            Foreground = Brushes.White
        };
        AppDialog.AttachDarkWindowChrome(win);

        var root = new Grid { Margin = new Thickness(14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var lbl = new TextBlock
        {
            Text = LocalizationService.Get("Conn_IpDlg_Prompt"),
            Margin = new Thickness(0, 0, 0, 8),
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetRow(lbl, 0);
        root.Children.Add(lbl);

        var filterBox = new TextBox
        {
            Padding = new Thickness(6, 4, 6, 4),
            Margin = new Thickness(0, 0, 0, 8),
            Background = AppDialog.InputBgBrush,
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            BorderBrush = AppDialog.BorderBrushDark
        };
        Grid.SetRow(filterBox, 1);
        root.Children.Add(filterBox);

        bool suppressEvents = false;
        bool isDefaultAll = currentSelectedIps.Count == 0 ||
                            !initialIps.Any(currentSelectedIps.Contains);

        // 選択状態に応じて青くハイライトする共通スタイル
        var normalBg = new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x26));
        var normalBorder = new SolidColorBrush(Color.FromRgb(0x3F, 0x3F, 0x46));
        var selectedBg = new SolidColorBrush(Color.FromRgb(0x1C, 0x33, 0x47));
        var selectedBorder = new SolidColorBrush(Color.FromRgb(0x21, 0x96, 0xF3));
        var hoverBorder = new SolidColorBrush(Color.FromRgb(0x11, 0x77, 0xBB));
        var selectedTextBrush = new SolidColorBrush(Color.FromRgb(0x66, 0xC2, 0xFF));

        var cbStyle = new Style(typeof(CheckBox));
        cbStyle.Setters.Add(new Setter(Control.ForegroundProperty, Brushes.White));
        var cbCheckedTrigger = new Trigger { Property = System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, Value = true };
        cbCheckedTrigger.Setters.Add(new Setter(Control.ForegroundProperty, selectedTextBrush));
        cbCheckedTrigger.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.SemiBold));
        cbStyle.Triggers.Add(cbCheckedTrigger);

        Border WrapCheckBoxRow(CheckBox cb, Thickness margin)
        {
            cb.HorizontalAlignment = HorizontalAlignment.Stretch;
            cb.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            cb.VerticalContentAlignment = VerticalAlignment.Center;
            cb.Cursor = Cursors.Hand;
            cb.Style = cbStyle;

            var borderStyle = new Style(typeof(Border));
            borderStyle.Setters.Add(new Setter(Border.BackgroundProperty, normalBg));
            borderStyle.Setters.Add(new Setter(Border.BorderBrushProperty, normalBorder));
            borderStyle.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(1)));
            borderStyle.Setters.Add(new Setter(Border.CornerRadiusProperty, new CornerRadius(4)));
            borderStyle.Setters.Add(new Setter(Border.PaddingProperty, new Thickness(8, 5, 8, 5)));
            borderStyle.Setters.Add(new Setter(FrameworkElement.MarginProperty, margin));

            var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hoverTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, hoverBorder));
            borderStyle.Triggers.Add(hoverTrigger);

            var checkedDataTrigger = new DataTrigger
            {
                Binding = new Binding(nameof(CheckBox.IsChecked)) { Source = cb },
                Value = true
            };
            checkedDataTrigger.Setters.Add(new Setter(Border.BackgroundProperty, selectedBg));
            checkedDataTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, selectedBorder));
            borderStyle.Triggers.Add(checkedDataTrigger);

            return new Border
            {
                Style = borderStyle,
                Child = cb
            };
        }

        var chkAll = new CheckBox
        {
            Content = LocalizationService.Get("Conn_IpAll"),
            IsChecked = isDefaultAll
        };
        var allRowBorder = WrapCheckBoxRow(chkAll, new Thickness(2, 2, 2, 4));

        var ipRows = new List<(string Ip, CheckBox CheckBox, Border Row)>();
        var knownIps = new HashSet<string>(StringComparer.Ordinal);

        var stack = new StackPanel();
        stack.Children.Add(allRowBorder);
        stack.Children.Add(new Separator
        {
            Margin = new Thickness(2, 3, 2, 5),
            Background = AppDialog.BorderBrushDark
        });

        static int CompareIpEntry(string a, string b)
        {
            int rankA = a == "Inner" ? 0 : (a.Contains(':') ? 2 : 1);
            int rankB = b == "Inner" ? 0 : (b.Contains(':') ? 2 : 1);
            int cmp = rankA.CompareTo(rankB);
            return cmp != 0 ? cmp : string.Compare(a, b, StringComparison.Ordinal);
        }

        (string Ip, CheckBox CheckBox, Border Row) CreateIpRow(string ip, bool isChecked)
        {
            var cb = new CheckBox
            {
                Tag = ip,
                Content = ip,
                IsChecked = isChecked
            };

            cb.Checked += (_, _) =>
            {
                if (suppressEvents) return;
                suppressEvents = true;
                try { chkAll.IsChecked = false; }
                finally { suppressEvents = false; }
            };

            cb.Unchecked += (_, _) =>
            {
                if (suppressEvents) return;
                if (!ipRows.Any(x => x.CheckBox.IsChecked == true))
                {
                    suppressEvents = true;
                    try { chkAll.IsChecked = true; }
                    finally { suppressEvents = false; }
                }
            };

            var row = WrapCheckBoxRow(cb, new Thickness(2, 2, 2, 2));
            string q = filterBox.Text.Trim();
            if (!string.IsNullOrEmpty(q) && !ip.Contains(q, StringComparison.OrdinalIgnoreCase))
                row.Visibility = Visibility.Collapsed;

            return (ip, cb, row);
        }

        void SyncAvailableIps(IReadOnlyList<string> latestIps)
        {
            for (int i = 0; i < latestIps.Count; i++)
            {
                string ip = latestIps[i];
                if (string.IsNullOrWhiteSpace(ip) || !knownIps.Add(ip)) continue;

                bool initialChecked = !isDefaultAll && chkAll.IsChecked != true && currentSelectedIps.Contains(ip);
                var entry = CreateIpRow(ip, initialChecked);

                int insertIdx = 0;
                while (insertIdx < ipRows.Count && CompareIpEntry(ipRows[insertIdx].Ip, ip) < 0)
                    insertIdx++;

                ipRows.Insert(insertIdx, entry);
                // stack の先頭2要素は「全て」行と区切り線
                stack.Children.Insert(insertIdx + 2, entry.Row);
            }
        }

        SyncAvailableIps(initialIps);

        chkAll.Checked += (_, _) =>
        {
            if (suppressEvents) return;
            suppressEvents = true;
            try
            {
                foreach (var item in ipRows)
                    item.CheckBox.IsChecked = false;
            }
            finally
            {
                suppressEvents = false;
            }
        };

        chkAll.Unchecked += (_, _) =>
        {
            if (suppressEvents) return;
            if (!ipRows.Any(x => x.CheckBox.IsChecked == true))
            {
                suppressEvents = true;
                try { chkAll.IsChecked = true; }
                finally { suppressEvents = false; }
            }
        };

        var scroll = new ScrollViewer
        {
            Content = stack,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = AppDialog.PanelBrush,
            Padding = new Thickness(6)
        };
        var listBorder = new Border
        {
            Child = scroll,
            BorderBrush = AppDialog.BorderBrushDark,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3)
        };
        Grid.SetRow(listBorder, 2);
        root.Children.Add(listBorder);

        filterBox.TextChanged += (_, _) =>
        {
            string q = filterBox.Text.Trim();
            foreach (var item in ipRows)
            {
                item.Row.Visibility = string.IsNullOrEmpty(q) || item.Ip.Contains(q, StringComparison.OrdinalIgnoreCase)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        };

        // ダイアログ表示中も1秒ごとに最新IP一覧を取り込み、新規IPをリアルタイム追加する
        var refreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        refreshTimer.Tick += (_, _) => SyncAvailableIps(getAvailableIps());
        refreshTimer.Start();
        win.Closed += (_, _) => refreshTimer.Stop();

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0)
        };
        var btnConfirm = new Button
        {
            Content = LocalizationService.Get("Conn_IpDlg_Confirm"),
            Width = 90,
            Height = 28,
            Margin = new Thickness(0, 0, 8, 0),
            IsDefault = true
        };
        var btnCancel = new Button
        {
            Content = LocalizationService.Get("Tg_BtnCancel"),
            Width = 90,
            Height = 28,
            IsCancel = true
        };

        HashSet<string>? result = null;
        btnConfirm.Click += (_, _) =>
        {
            if (chkAll.IsChecked == true)
            {
                result = new HashSet<string>(StringComparer.Ordinal);
            }
            else
            {
                result = ipRows
                    .Where(x => x.CheckBox.IsChecked == true)
                    .Select(x => x.Ip)
                    .ToHashSet(StringComparer.Ordinal);
            }
            win.DialogResult = true;
            win.Close();
        };

        btnPanel.Children.Add(btnConfirm);
        btnPanel.Children.Add(btnCancel);
        Grid.SetRow(btnPanel, 3);
        root.Children.Add(btnPanel);

        win.Content = root;
        return win.ShowDialog() == true ? result : null;
    }
}