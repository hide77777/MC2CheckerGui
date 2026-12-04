using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;

namespace MC2CheckerGui;

public partial class MainWindow
{
    private readonly ObservableCollection<RouterProxyGroupItem> _routerGroups = new();
    private bool _isLoadingRouterGroups = false;

    private TelegramConfig? LoadOrPromptTelegramConfig()
    {
        try
        {
            if (File.Exists(TgConfigPath))
            {
                var json = File.ReadAllText(TgConfigPath, Encoding.UTF8);
                var saved = JsonSerializer.Deserialize<TelegramConfig>(json);
                if (saved != null &&
                    !string.IsNullOrWhiteSpace(saved.ApiId) &&
                    !string.IsNullOrWhiteSpace(saved.ApiHash) &&
                    !string.IsNullOrWhiteSpace(saved.Phone))
                {
                    return saved;
                }
            }
        }
        catch { }

        var entered = PromptTelegramConfig();
        if (entered == null) return null;

        try
        {
            Directory.CreateDirectory(ToolsDir);
            var json = JsonSerializer.Serialize(entered, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(TgConfigPath, json, new UTF8Encoding(false));
            AppendLog(LocalizationService.Format("Log_TgConfigSavedFmt", TgConfigPath));
        }
        catch (Exception ex)
        {
            AppendLog(LocalizationService.Format("Log_TgConfigSaveErrFmt", ex.Message));
        }

        return entered;
    }

    private TelegramConfig? PromptTelegramConfig()
    {
        var darkBg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 30, 30));
        var inputBg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(45, 45, 48));
        var borderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(85, 85, 92));

        var win = new Window
        {
            Title = LocalizationService.Get("Tg_SetupTitle"),
            Width = 420,
            Height = 265,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = darkBg,
            Foreground = System.Windows.Media.Brushes.White
        };

        var panel = new StackPanel { Margin = new Thickness(16) };

        TextBox CreateInput(string label, string hint)
        {
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 3) });
            var tb = new TextBox
            {
                ToolTip = hint,
                Background = inputBg,
                Foreground = System.Windows.Media.Brushes.White,
                CaretBrush = System.Windows.Media.Brushes.White,
                BorderBrush = borderBrush,
                Padding = new Thickness(5, 3, 5, 3),
                Margin = new Thickness(0, 0, 0, 10)
            };
            panel.Children.Add(tb);
            return tb;
        }

        var tbApiId = CreateInput(LocalizationService.Get("Tg_ApiIdLabel"), LocalizationService.Get("Tg_ApiIdHint"));
        var tbApiHash = CreateInput(LocalizationService.Get("Tg_ApiHashLabel"), LocalizationService.Get("Tg_ApiHashHint"));
        var tbPhone = CreateInput(LocalizationService.Get("Tg_PhoneLabel"), LocalizationService.Get("Tg_PhoneHint"));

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
                MessageBox.Show(win, LocalizationService.Get("Tg_FillAllFields"), "Info", MessageBoxButton.OK, MessageBoxImage.Information);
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
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 30, 30)),
            Foreground = System.Windows.Media.Brushes.White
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

    private void GridResults_PreviewMouseRightButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var dep = e.OriginalSource as DependencyObject;
        while (dep != null && dep is not DataGridRow)
        {
            dep = System.Windows.Media.VisualTreeHelper.GetParent(dep);
        }

        if (dep is DataGridRow row)
        {
            GridResults.SelectedItem = row.Item;
        }
    }

    private async void MenuAssignRouterGroup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menuItem || menuItem.Tag is not string groupName) return;

        if (GridResults.SelectedItem is not MeasureResult selectedResult)
        {
            MessageBox.Show(LocalizationService.Get("Dlg_SelectRowRightClick"), "Info", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var baseUrl = TxtRouterApiUrl.Text.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl))
        {
            MessageBox.Show(LocalizationService.Get("Dlg_MissingRouterUrl"), "Info", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var targetResult = selectedResult.SubOrder == 0
            ? selectedResult
            : (_results.FirstOrDefault(r => r.Index == selectedResult.Index && r.SubOrder == 0) ?? selectedResult);
        var rawNode = targetResult.Node;
        var label = menuItem.Header?.ToString() ?? groupName;

        try
        {
            var handler = new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(3) };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

            var secret = TxtRouterSecret.Text.Trim();
            if (!string.IsNullOrEmpty(secret))
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            }

            var url = $"{baseUrl}/proxies/{Uri.EscapeDataString(groupName)}";
            string targetNode = rawNode;
            var groupNodes = new List<string>();

            using (var getResp = await client.GetAsync(url))
            {
                if (getResp.StatusCode == HttpStatusCode.Unauthorized)
                {
                    MessageBox.Show(LocalizationService.Get("Dlg_RouterAuth401"), "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                if (getResp.StatusCode == HttpStatusCode.NotFound)
                {
                    MessageBox.Show(LocalizationService.Format("Dlg_RouterGroupNotFoundFmt", groupName), "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (getResp.IsSuccessStatusCode)
                {
                    var groupJson = await getResp.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(groupJson);
                    if (doc.RootElement.TryGetProperty("all", out var allElem) && allElem.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in allElem.EnumerateArray())
                        {
                            var name = item.GetString();
                            if (!string.IsNullOrEmpty(name)) groupNodes.Add(name);
                        }
                    }

                    if (groupNodes.Count > 0)
                    {
                        var exact = groupNodes.FirstOrDefault(n => string.Equals(n, rawNode, StringComparison.Ordinal));
                        var suffix = exact ?? groupNodes.FirstOrDefault(n => n.EndsWith(rawNode, StringComparison.Ordinal));
                        var contains = suffix ?? groupNodes.FirstOrDefault(n => n.Contains(rawNode, StringComparison.OrdinalIgnoreCase));
                        if (contains != null) targetNode = contains;
                    }
                }
            }

            var payload = JsonSerializer.Serialize(new { name = targetNode });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await client.PutAsync(url, content);

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                MessageBox.Show(LocalizationService.Get("Dlg_RouterAuth401"), "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (resp.StatusCode == HttpStatusCode.BadRequest)
            {
                var errBody = await resp.Content.ReadAsStringAsync();
                var sampleHint = groupNodes.Count > 0
                    ? LocalizationService.Format("Dlg_RouterNodeSampleHeaderFmt", groupName, groupNodes.Count) + string.Join("\n• ", groupNodes.Take(5))
                    : "";
                MessageBox.Show(LocalizationService.Format("Dlg_RouterNodeNotFoundFmt", groupName, rawNode, errBody, sampleHint),
                    "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            resp.EnsureSuccessStatusCode();

            var matchedGroup = _routerGroups.FirstOrDefault(g =>
                string.Equals(g.GroupName, groupName, StringComparison.OrdinalIgnoreCase) ||
                g.GroupName.EndsWith(" " + groupName, StringComparison.OrdinalIgnoreCase));

            if (matchedGroup != null)
            {
                _isLoadingRouterGroups = true;
                try
                {
                    matchedGroup.CurrentNode = targetNode;
                    LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterSwitchedFmt", matchedGroup.GroupName, targetNode);
                }
                finally
                {
                    _isLoadingRouterGroups = false;
                }
            }

            LblStatus.Content = LocalizationService.Format("Status_RouterAssignDoneFmt", label, groupName, targetNode);
            AppendLog(LocalizationService.Format("Log_RouterAssignFmt", label, groupName, targetNode));
        }
        catch (Exception ex)
        {
            AppendLog(LocalizationService.Format("Log_RouterAssignErrFmt", groupName, ex.Message));
            MessageBox.Show(LocalizationService.Format("Dlg_RouterConnErrFmt", ex.Message), "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void BtnRefreshRouterGroups_Click(object sender, RoutedEventArgs e)
    {
        await LoadRouterProxyGroupsAsync();
    }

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
            var handler = new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(3) };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

            var secret = TxtRouterSecret.Text.Trim();
            if (!string.IsNullOrEmpty(secret))
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            }

            using var resp = await client.GetAsync($"{baseUrl}/proxies");
            resp.EnsureSuccessStatusCode();

            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);

            string[] targetGroups = ["总模式", "YouTube", "Google", "AI", "GitHub", "Chat", "Twitter(X)"];

            var list = new List<RouterProxyGroupItem>();
            if (doc.RootElement.TryGetProperty("proxies", out var proxiesObj) && proxiesObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in proxiesObj.EnumerateObject())
                {
                    var name = prop.Name;
                    var obj = prop.Value;
                    var type = obj.TryGetProperty("type", out var tProp) ? tProp.GetString() ?? "" : "";

                    if (type is not ("Selector" or "URLTest" or "Fallback" or "LoadBalance")) continue;

                    int targetIndex = Array.FindIndex(targetGroups, t =>
                        string.Equals(name, t, StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(" " + t, StringComparison.OrdinalIgnoreCase));

                    if (targetIndex < 0) continue;

                    var now = obj.TryGetProperty("now", out var nowProp) ? nowProp.GetString() ?? "" : "";
                    var all = new List<string>();
                    if (obj.TryGetProperty("all", out var allProp) && allProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var n in allProp.EnumerateArray())
                        {
                            var s = n.GetString();
                            if (!string.IsNullOrEmpty(s)) all.Add(s);
                        }
                    }

                    list.Add(new RouterProxyGroupItem
                    {
                        GroupName = name,
                        GroupType = type,
                        CurrentNode = now,
                        AllNodes = all
                    });
                }

                list = list.OrderBy(x =>
                {
                    int idx = Array.FindIndex(targetGroups, t =>
                        string.Equals(x.GroupName, t, StringComparison.OrdinalIgnoreCase) ||
                        x.GroupName.EndsWith(" " + t, StringComparison.OrdinalIgnoreCase));
                    return idx >= 0 ? idx : int.MaxValue;
                }).ToList();
            }

            ListRouterGroups.ItemsSource = _routerGroups;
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
        if (_isLoadingRouterGroups) return;
        if (sender is not ComboBox cmb || cmb.DataContext is not RouterProxyGroupItem item) return;
        if (!item.IsSelectable || string.IsNullOrEmpty(item.CurrentNode)) return;
        if (e.RemovedItems.Count == 0) return;

        var baseUrl = TxtRouterApiUrl.Text.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl)) return;

        try
        {
            var handler = new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(3) };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

            var secret = TxtRouterSecret.Text.Trim();
            if (!string.IsNullOrEmpty(secret))
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            }

            var url = $"{baseUrl}/proxies/{Uri.EscapeDataString(item.GroupName)}";
            var payload = JsonSerializer.Serialize(new { name = item.CurrentNode });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await client.PutAsync(url, content);
            resp.EnsureSuccessStatusCode();

            LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterSwitchedFmt", item.GroupName, item.CurrentNode);
            AppendLog(LocalizationService.Format("Log_RouterGroupSwitchFmt", item.GroupName, item.CurrentNode));
        }
        catch (Exception ex)
        {
            LblRouterGroupStatus.Text = LocalizationService.Format("Status_RouterSwitchFailFmt", ex.Message);
        }
    }
}