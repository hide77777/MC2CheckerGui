using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MC2CheckerGui.Views.Dialogs;

/// <summary>ルーター側 MC2 プロキシグループの追加選択ダイアログ。</summary>
public static class RouterGroupPickerDialog
{
    public static List<RouterProxyGroupItem>? PromptSelect(Window owner, List<RouterProxyGroupItem> candidates)
    {
        var win = new Window
        {
            Title = LocalizationService.Get("Dlg_AddRouterGroupTitle"),
            Width = 440,
            Height = 480,
            MinWidth = 360,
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
            Text = LocalizationService.Get("Dlg_AddRouterGroupPrompt"),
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

        var checkItems = candidates.Select(g => new CheckBox
        {
            Tag = g,
            Content = $"{g.GroupName}  [{g.GroupType}]",
            Foreground = Brushes.White,
            Margin = new Thickness(4, 3, 4, 3),
            Cursor = Cursors.Hand
        }).ToList();

        var stack = new StackPanel();
        foreach (var cb in checkItems) stack.Children.Add(cb);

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
            var q = filterBox.Text.Trim();
            foreach (var cb in checkItems)
            {
                var g = (RouterProxyGroupItem)cb.Tag;
                bool visible = string.IsNullOrEmpty(q)
                    || g.GroupName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || g.GroupType.Contains(q, StringComparison.OrdinalIgnoreCase);
                cb.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            }
        };

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0)
        };
        var btnAdd = new Button
        {
            Content = LocalizationService.Get("Btn_Add"),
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

        List<RouterProxyGroupItem>? result = null;
        btnAdd.Click += (_, _) =>
        {
            result = checkItems
                .Where(cb => cb.IsChecked == true)
                .Select(cb => (RouterProxyGroupItem)cb.Tag)
                .ToList();
            win.DialogResult = true;
            win.Close();
        };

        btnPanel.Children.Add(btnAdd);
        btnPanel.Children.Add(btnCancel);
        Grid.SetRow(btnPanel, 3);
        root.Children.Add(btnPanel);

        win.Content = root;
        return win.ShowDialog() == true ? result : null;
    }
}

