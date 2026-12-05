using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;

namespace MC2CheckerGui;

/// <summary>ルーターグループ管理 UI および Telegram 設定入力ダイアログ。</summary>
public partial class MainWindow
{
    private static readonly SolidColorBrush DialogBgBrush = CreateFrozenBrush(30, 30, 30);
    private static readonly SolidColorBrush DialogInputBgBrush = CreateFrozenBrush(45, 45, 48);
    private static readonly SolidColorBrush DialogBorderBrush = CreateFrozenBrush(85, 85, 92);

    private readonly ObservableCollection<RouterProxyGroupItem> _routerGroups = new();
    private bool _isLoadingRouterGroups;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private TelegramConfig? LoadOrPromptTelegramConfig()
    {
        var saved = SettingsService.LoadTelegramConfig();
        if (saved != null) return saved;

        var entered = PromptTelegramConfig();
        if (entered == null) return null;

        try
        {
            SettingsService.SaveTelegramConfig(entered);
            AppendLog(LocalizationService.Format("Log_TgConfigSavedFmt", SettingsService.TgConfigPath));
        }
        catch (Exception ex)
        {
            AppendLog(LocalizationService.Format("Log_TgConfigSaveErrFmt", ex.Message));
        }
        return entered;
    }

    private TelegramConfig? PromptTelegramConfig()
    {
        var win = new Window
        {
            Title = LocalizationService.Get("Tg_SetupTitle"),
            Width = 420,
            Height = 265,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = DialogBgBrush,
            Foreground = Brushes.White
        };

        var panel = new StackPanel { Margin = new Thickness(16) };
        TextBox AddInput(string labelKey, string hintKey)
        {
            panel.Children.Add(new TextBlock { Text = LocalizationService.Get(labelKey), Margin = new Thickness(0, 0, 0, 3) });
            var tb = new TextBox
            {
                ToolTip = LocalizationService.Get(hintKey),
                Background = DialogInputBgBrush,
                Foreground = Brushes.White,
                CaretBrush = Brushes.White,
                BorderBrush = DialogBorderBrush,
                Padding = new Thickness(5, 3, 5, 3),
                Margin = new Thickness(0, 0, 0, 10)
            };
            panel.Children.Add(tb);
            return tb;
        }

        var tbApiId = AddInput("Tg_ApiIdLabel", "Tg_ApiIdHint");
        var tbApiHash = AddInput("Tg_ApiHashLabel", "Tg_ApiHashHint");
        var tbPhone = AddInput("Tg_PhoneLabel", "Tg_PhoneHint");

        var btnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 4, 0, 0) };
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
                WindowCenteredDialog.Show(win, LocalizationService.Get("Tg_FillAllFields"), "Info", MessageBoxButton.OK, MessageBoxImage.Information);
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

    private string? PromptInput(string title, string message)
    {
        var win = new Window
        {
            Title = title,
            Width = 380,
            Height = 155,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = DialogBgBrush,
            Foreground = Brushes.White
        };
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = message, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap });
        var tb = new TextBox { Padding = new Thickness(4, 2, 4, 2), Margin = new Thickness(0, 0, 0, 10) };
        panel.Children.Add(tb);
        var btn = new Button { Content = "OK", Width = 80, HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true };
        btn.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        panel.Children.Add(btn);
        win.Content = panel;
        return win.ShowDialog() == true ? tb.Text.Trim() : null;
    }

    private void GridResults_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var dep = e.OriginalSource as DependencyObject;
        while (dep != null && dep is not DataGridRow)
            dep = VisualTreeHelper.GetParent(dep);

        if (dep is DataGridRow row)
            GridResults.SelectedItem = row.Item;
    }

    private async void MenuAssignRouterGroup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string groupName } menuItem) return;
        if (GridResults.SelectedItem is not MeasureResult selectedResult)
        {
            WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_SelectRowRightClick"), "Info", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var baseUrl = TxtRouterApiUrl.Text.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl))
        {
            WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_MissingRouterUrl"), "Info", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var parentRow = selectedResult.SubOrder == 0
            ? selectedResult
            : (ActiveResults.FirstOrDefault(r => r.Index == selectedResult.Index && r.SubOrder == 0) ?? selectedResult);
        var label = menuItem.Header?.ToString() ?? groupName;

        try
        {
            var res = await RouterApiService.AssignNodeAsync(baseUrl, TxtRouterSecret.Text.Trim(), groupName, parentRow.Node);

            if (res.StatusCode == HttpStatusCode.Unauthorized)
            {
                WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_RouterAuth401"), "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (res.StatusCode == HttpStatusCode.NotFound)
            {
                WindowCenteredDialog.Show(this, LocalizationService.Format("Dlg_RouterGroupNotFoundFmt", groupName), "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (res.StatusCode == HttpStatusCode.BadRequest)
            {
                var sampleHint = res.GroupNodes.Count > 0
                    ? LocalizationService.Format("Dlg_RouterNodeSampleHeaderFmt", groupName, res.GroupNodes.Count) + string.Join("\n• ", res.GroupNodes.Take(5))
                    : "";
                WindowCenteredDialog.Show(this, LocalizationService.Format("Dlg_RouterNodeNotFoundFmt", groupName, parentRow.Node, res.ErrorBody, sampleHint),
                    "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var matchedGroup = _routerGroups.FirstOrDefault(g =>
                string.Equals(g.GroupName, groupName, StringComparison.OrdinalIgnoreCase) ||
                g.GroupName.EndsWith(" " + groupName, StringComparison.OrdinalIgnoreCase));

            if (matchedGroup != null)
            {
                _isLoadingRouterGroups = true;
                try
                {
                    matchedGroup.CurrentNode = res.ResolvedNode;
                    LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterSwitchedFmt", matchedGroup.GroupName, res.ResolvedNode);
                }
                finally { _isLoadingRouterGroups = false; }
            }

            LblStatus.Content = LocalizationService.Format("Status_RouterAssignDoneFmt", label, groupName, res.ResolvedNode);
            AppendLog(LocalizationService.Format("Log_RouterAssignFmt", label, groupName, res.ResolvedNode));
        }
        catch (Exception ex)
        {
            AppendLog(LocalizationService.Format("Log_RouterAssignErrFmt", groupName, ex.Message));
            WindowCenteredDialog.Show(this, LocalizationService.Format("Dlg_RouterConnErrFmt", ex.Message), "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void BtnRefreshRouterGroups_Click(object sender, RoutedEventArgs e)
        => await LoadRouterProxyGroupsAsync();

    private async Task LoadRouterProxyGroupsAsync()
    {
        var baseUrl = TxtRouterApiUrl.Text.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl))
        {
            LblRouterGroupStatus.Text = LocalizationService.Get("Status_RouterNoUrl");
            return;
        }

        _isLoadingRouterGroups = true;
        LblRouterGroupStatus.Text = LocalizationService.Get("Status_RouterFetching");
        try
        {
            var list = await RouterApiService.FetchProxyGroupsAsync(baseUrl, TxtRouterSecret.Text.Trim());
            _routerGroups.Clear();
            foreach (var item in list) _routerGroups.Add(item);
            LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterFetched", _routerGroups.Count);
        }
        catch (Exception ex)
        {
            LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterFetchFailFmt", ex.Message);
        }
        finally
        {
            _isLoadingRouterGroups = false;
        }
    }

    private async void CmbRouterGroupNode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingRouterGroups || e.RemovedItems.Count == 0) return;
        if (sender is not ComboBox { DataContext: RouterProxyGroupItem item }) return;
        if (!item.IsSelectable || string.IsNullOrEmpty(item.CurrentNode)) return;

        var baseUrl = TxtRouterApiUrl.Text.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl)) return;

        try
        {
            await RouterApiService.SwitchGroupNodeAsync(baseUrl, TxtRouterSecret.Text.Trim(), item.GroupName, item.CurrentNode);
            LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterSwitchedFmt", item.GroupName, item.CurrentNode);
            AppendLog(LocalizationService.Format("Log_RouterGroupSwitchFmt", item.GroupName, item.CurrentNode));
        }
        catch (Exception ex)
        {
            LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterSwitchFailFmt", ex.Message);
        }
    }
}