using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using MC2CheckerGui.Views.Dialogs;

namespace MC2CheckerGui.Views;

/// <summary>「コネクション」タブの高速仮想化表示・バックグラウンド集計・列カスタマイズ・複数選択コピー・切断制御。</summary>
public partial class MainWindow
{
    private const string DefaultMc2ZashboardUrl = "http://192.168.50.1:9990/ui/zashboard/#/";
    private const int MaxClosedConnections = 500;

    private static readonly SolidColorBrush FrozenConnTextBrush = CreateFrozenBrush(0xE6, 0xE6, 0xE6);

    private sealed class BulkObservableCollection<T> : ObservableCollection<T>
    {
        public void ReplaceAll(IReadOnlyList<T> items)
        {
            CheckReentrancy();
            Items.Clear();
            for (int i = 0; i < items.Count; i++)
                Items.Add(items[i]);

            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    private readonly List<ConnectionItem> _masterConnections = [];
    private readonly Dictionary<string, ConnectionItem> _masterMap = new(StringComparer.Ordinal);
    private readonly BulkObservableCollection<ConnectionItem> _displayedConnections = new();
    private readonly HashSet<string> _displayedIdSet = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Download, long Upload)> _prevByteCounters = new(StringComparer.Ordinal);

    private List<string> _connectionColumnKeys = [.. ConnectionColumnsDialog.DefaultEnabledKeys];
    private DispatcherTimer? _connectionsTimer;
    private DispatcherTimer? _connSearchDebounceTimer;
    private bool _isConnectionsPaused;
    private bool _isRefreshingConnections;
    private string _connectionStateFilter = "ACTIVE"; // "ACTIVE" | "CLOSED" | "ALL"
    private HashSet<string> _selectedSourceIps = new(StringComparer.Ordinal);
    private string? _connSortKey;
    private ListSortDirection? _connSortDirection;
    private DataGridColumn? _rightClickedConnColumn;
    private DateTimeOffset _lastConnectionsSnapshotTime = DateTimeOffset.MinValue;
    private long _lastUserScrollTick;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void InitializeConnectionsTab()
    {
        GridConnections.ItemsSource = _displayedConnections;

        // スクロール操作（ホイール・スクロールバー操作）を検知し、操作中のUI更新を完全に止める
        GridConnections.PreviewMouseWheel += (_, _) => _lastUserScrollTick = Environment.TickCount64;
        GridConnections.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (e.VerticalChange != 0 || e.HorizontalChange != 0)
                _lastUserScrollTick = Environment.TickCount64;
        }));
        GridConnections.PreviewMouseRightButtonDown += GridConnections_PreviewMouseRightButtonDown;

        RebuildConnectionColumns();
        RefreshConnectionsLocalization();

        // 入力イベントより優先度の低い Background でポーリングを実行
        _connectionsTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _connectionsTimer.Tick += async (_, _) =>
        {
            if (MainTopTabControl.SelectedIndex == 1 && !_isConnectionsPaused)
            {
                await RefreshConnectionsAsync();
            }
        };
        _connectionsTimer.Start();
    }

    private void StopConnectionsTimer()
    {
        _connectionsTimer?.Stop();
        _connSearchDebounceTimer?.Stop();
    }

    private void RefreshConnectionsLocalization()
    {
        if (GridConnections == null) return;

        int activeCount = 0;
        int closedCount = 0;
        for (int i = 0; i < _masterConnections.Count; i++)
        {
            if (_masterConnections[i].IsActive) activeCount++;
            else closedCount++;
        }

        RbConnActive.Content = LocalizationService.Format("Conn_FilterActiveFmt", activeCount);
        RbConnClosed.Content = LocalizationService.Format("Conn_FilterClosedFmt", closedCount);
        RbConnAll.Content = LocalizationService.Format("Conn_FilterAllFmt", _masterConnections.Count);

        BtnConnPauseToggle.Content = _isConnectionsPaused
            ? $"▶ {LocalizationService.Get("Conn_Resume")}"
            : $"⏸ {LocalizationService.Get("Conn_Pause")}";

        UpdateIpFilterButtonText();
        UpdateConnectionSortHeaders();

        var menu = new ContextMenu();
        if (TryFindResource("DarkContextMenuStyle") is Style menuStyle)
            menu.Style = menuStyle;

        var itemStyle = TryFindResource("DarkMenuItemStyle") as Style;

        var miCopyRows = new MenuItem { Header = LocalizationService.Get("Conn_Menu_CopyRows"), Style = itemStyle };
        miCopyRows.Click += (_, _) => CopySelectedConnectionsToClipboard(hostOnly: false);
        menu.Items.Add(miCopyRows);

        var miCopyHosts = new MenuItem { Header = LocalizationService.Get("Conn_Menu_CopyHosts"), Style = itemStyle };
        miCopyHosts.Click += (_, _) => CopySelectedConnectionsToClipboard(hostOnly: true);
        menu.Items.Add(miCopyHosts);

        menu.Items.Add(new Separator());

        var miSelectAll = new MenuItem { Header = LocalizationService.Get("Conn_Menu_SelectAll"), Style = itemStyle };
        miSelectAll.Click += (_, _) => GridConnections.SelectAll();
        menu.Items.Add(miSelectAll);

        menu.Items.Add(new Separator());

        var miCloseSelected = new MenuItem { Header = LocalizationService.Get("Conn_Menu_CloseSelected"), Style = itemStyle };
        miCloseSelected.Click += async (_, _) => await CloseSelectedConnectionsAsync();
        menu.Items.Add(miCloseSelected);

        menu.Items.Add(new Separator());

        var miAutoFitCol = new MenuItem { Header = LocalizationService.Get("Conn_Menu_AutoFitColumn"), Style = itemStyle };
        miAutoFitCol.Click += (_, _) =>
        {
            if (_rightClickedConnColumn != null)
                AutoFitConnectionColumn(_rightClickedConnColumn);
        };
        menu.Items.Add(miAutoFitCol);

        var miAutoFitAllCols = new MenuItem { Header = LocalizationService.Get("Conn_Menu_AutoFitAllColumns"), Style = itemStyle };
        miAutoFitAllCols.Click += (_, _) => AutoFitAllConnectionColumns();
        menu.Items.Add(miAutoFitAllCols);

        menu.ContextMenuOpening += (_, _) =>
        {
            miAutoFitCol.IsEnabled = _rightClickedConnColumn != null;
            miAutoFitAllCols.IsEnabled = GridConnections.Columns.Count > 0;
        };

        GridConnections.ContextMenu = menu;
    }

    private void GridConnections_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        DataGridCell? cell = null;
        DataGridColumnHeader? header = null;
        var dep = e.OriginalSource as DependencyObject;

        while (dep != null && cell == null && header == null)
        {
            cell ??= dep as DataGridCell;
            header ??= dep as DataGridColumnHeader;
            dep = dep is Visual or Visual3D
                ? VisualTreeHelper.GetParent(dep)
                : LogicalTreeHelper.GetParent(dep);
        }

        _rightClickedConnColumn = cell?.Column ?? header?.Column;
    }

    private void AutoFitAllConnectionColumns()
    {
        foreach (var col in GridConnections.Columns)
            AutoFitConnectionColumn(col);
    }

    private void AutoFitConnectionColumn(DataGridColumn column)
    {
        string key = column.SortMemberPath;
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = new Typeface(
            GridConnections.FontFamily,
            GridConnections.FontStyle,
            GridConnections.FontWeight,
            GridConnections.FontStretch);
        var headerTypeface = new Typeface(
            GridConnections.FontFamily,
            GridConnections.FontStyle,
            FontWeights.SemiBold,
            GridConnections.FontStretch);

        double MeasureWidth(string text, Typeface tf)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            var ft = new FormattedText(
                text,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                tf,
                GridConnections.FontSize,
                Brushes.White,
                pixelsPerDip);
            return ft.WidthIncludingTrailingWhitespace;
        }

        // 列名 + ソート矢印（▲ / ▼）分の幅を計測
        string headerStr = column.Header?.ToString() ?? "";
        string headerWithArrow = headerStr.EndsWith('▲') || headerStr.EndsWith('▼')
            ? headerStr
            : $"{headerStr} ▲";
        double maxWidth = MeasureWidth(headerWithArrow, headerTypeface) + 24;

        if (key == "Close")
        {
            maxWidth = Math.Max(maxWidth, 46);
            column.Width = new DataGridLength(Math.Ceiling(maxWidth));
            return;
        }

        // 表示中の全アイテムから最長テキストの幅を計測
        bool hasEmoji = key is "Chains" or "Outbound";
        for (int i = 0; i < _displayedConnections.Count; i++)
        {
            string val = GetConnectionColumnText(_displayedConnections[i], key);
            if (string.IsNullOrEmpty(val)) continue;

            double w = MeasureWidth(val, typeface) + (hasEmoji ? 28 : 18);
            if (w > maxWidth) maxWidth = w;
        }

        column.Width = new DataGridLength(Math.Ceiling(Math.Clamp(maxWidth, 46, 900)));
    }

    private static string GetConnectionColumnText(ConnectionItem c, string key) => key switch
    {
        "Host" => c.HostDisplay,
        "RuleDest" => c.RuleDisplay,
        "Chains" => c.ChainsDisplay,
        "DlSpeed" => c.DownloadSpeedText,
        "UlSpeed" => c.UploadSpeedText,
        "DlTotal" => c.DownloadTotalText,
        "UlTotal" => c.UploadTotalText,
        "Duration" => c.DurationText,
        "Protocol" => c.NetworkTypeDisplay,
        "Type" => c.TypeOnlyDisplay,
        "Process" => c.ProcessDisplay,
        "RuleOnly" => c.RuleNameOnly,
        "Outbound" => c.OutboundNodeDisplay,
        "SourceIp" => c.SourceIpOnly,
        "SourcePort" => c.SourcePortOnly,
        "SourceFull" => c.SourceDisplay,
        "SniffHost" => c.SniffHostOnly,
        "DestIp" => c.DestinationIpOnly,
        "DestPort" => c.DestinationPortOnly,
        _ => ""
    };

    private void RebuildConnectionColumns()
    {
        var specMap = ConnectionColumnsDialog.AllColumns.ToDictionary(c => c.Key, StringComparer.Ordinal);
        GridConnections.Columns.Clear();

        foreach (string key in _connectionColumnKeys)
        {
            if (!specMap.TryGetValue(key, out var spec)) continue;

            string headerText = FormatConnectionHeader(key, spec.LabelKey);

            if (key == "Close")
            {
                var col = new DataGridTemplateColumn
                {
                    Header = headerText,
                    Width = 50,
                    CanUserSort = false,
                    SortMemberPath = key
                };
                var dt = new DataTemplate();
                var btn = new FrameworkElementFactory(typeof(Button));
                btn.SetValue(ContentControl.ContentProperty, "×");
                btn.SetValue(FrameworkElement.WidthProperty, 22.0);
                btn.SetValue(FrameworkElement.HeightProperty, 20.0);
                btn.SetValue(Control.PaddingProperty, new Thickness(0));
                btn.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
                btn.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
                btn.SetValue(FrameworkElement.ToolTipProperty, LocalizationService.Get("Conn_CloseSingleTip"));
                btn.AddHandler(Button.ClickEvent, new RoutedEventHandler(BtnCloseSingleConnection_Click));
                dt.VisualTree = btn;
                dt.Seal();
                col.CellTemplate = dt;
                GridConnections.Columns.Add(col);
                continue;
            }

            var (propPath, width, useEmoji) = key switch
            {
                "Host" => (nameof(ConnectionItem.HostDisplay), 250.0, false),
                "RuleDest" => (nameof(ConnectionItem.RuleDisplay), 200.0, false),
                "Chains" => (nameof(ConnectionItem.ChainsDisplay), 270.0, true),
                "DlSpeed" => (nameof(ConnectionItem.DownloadSpeedText), 95.0, false),
                "UlSpeed" => (nameof(ConnectionItem.UploadSpeedText), 95.0, false),
                "DlTotal" => (nameof(ConnectionItem.DownloadTotalText), 85.0, false),
                "UlTotal" => (nameof(ConnectionItem.UploadTotalText), 85.0, false),
                "Duration" => (nameof(ConnectionItem.DurationText), 80.0, false),
                "Protocol" => (nameof(ConnectionItem.NetworkTypeDisplay), 115.0, false),
                "Type" => (nameof(ConnectionItem.TypeOnlyDisplay), 85.0, false),
                "Process" => (nameof(ConnectionItem.ProcessDisplay), 140.0, false),
                "RuleOnly" => (nameof(ConnectionItem.RuleNameOnly), 130.0, false),
                "Outbound" => (nameof(ConnectionItem.OutboundNodeDisplay), 210.0, true),
                "SourceIp" => (nameof(ConnectionItem.SourceIpOnly), 130.0, false),
                "SourcePort" => (nameof(ConnectionItem.SourcePortOnly), 90.0, false),
                "SourceFull" => (nameof(ConnectionItem.SourceDisplay), 150.0, false),
                "SniffHost" => (nameof(ConnectionItem.SniffHostOnly), 200.0, false),
                "DestIp" => (nameof(ConnectionItem.DestinationIpOnly), 135.0, false),
                "DestPort" => (nameof(ConnectionItem.DestinationPortOnly), 85.0, false),
                _ => (nameof(ConnectionItem.HostDisplay), 150.0, false)
            };

            if (useEmoji)
            {
                // 絵文字表示が必要な列のみ軽量な DataGridTemplateColumn を使用
                var tmplCol = new DataGridTemplateColumn
                {
                    Header = headerText,
                    Width = width,
                    CanUserSort = true,
                    SortMemberPath = key,
                    SortDirection = _connSortKey == key ? _connSortDirection : null
                };

                var cellTemplate = new DataTemplate();
                var tbFactory = new FrameworkElementFactory(typeof(TextBlock));
                tbFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
                tbFactory.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
                tbFactory.SetValue(TextBlock.ForegroundProperty, FrozenConnTextBrush);
                tbFactory.SetBinding(FrameworkElement.ToolTipProperty, new Binding(propPath) { Mode = BindingMode.OneWay });
                tbFactory.SetBinding(EmojiTextHelper.TextProperty, new Binding(propPath) { Mode = BindingMode.OneWay });
                cellTemplate.VisualTree = tbFactory;
                cellTemplate.Seal();

                tmplCol.CellTemplate = cellTemplate;
                GridConnections.Columns.Add(tmplCol);
            }
            else
            {
                // 通常のテキスト列は結果一覧と同じ最軽量 DataGridTextColumn を使用
                var elemStyle = new Style(typeof(TextBlock));
                elemStyle.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
                elemStyle.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
                elemStyle.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(propPath) { Mode = BindingMode.OneWay }));
                elemStyle.Seal();

                var textCol = new DataGridTextColumn
                {
                    Header = headerText,
                    Width = width,
                    CanUserSort = true,
                    SortMemberPath = key,
                    SortDirection = _connSortKey == key ? _connSortDirection : null,
                    Binding = new Binding(propPath) { Mode = BindingMode.OneWay },
                    ElementStyle = elemStyle
                };
                GridConnections.Columns.Add(textCol);
            }
        }
    }

    private string FormatConnectionHeader(string key, string labelKey)
    {
        string baseTitle = LocalizationService.Get(labelKey);
        return (_connSortKey == key && _connSortDirection.HasValue)
            ? $"{baseTitle} {(_connSortDirection.Value == ListSortDirection.Ascending ? "▲" : "▼")}"
            : baseTitle;
    }

    private void UpdateConnectionSortHeaders()
    {
        var specMap = ConnectionColumnsDialog.AllColumns.ToDictionary(c => c.Key, StringComparer.Ordinal);
        foreach (var col in GridConnections.Columns)
        {
            string key = col.SortMemberPath;
            if (string.IsNullOrEmpty(key) || !specMap.TryGetValue(key, out var spec)) continue;
            col.Header = FormatConnectionHeader(key, spec.LabelKey);
            col.SortDirection = _connSortKey == key ? _connSortDirection : null;
        }
    }

    private void GridConnections_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        string? key = e.Column.SortMemberPath;
        if (string.IsNullOrEmpty(key)) return;

        // 1. 昇順 → 2. 降順 → 3. なし
        ListSortDirection? next;
        if (_connSortKey != key)
            next = ListSortDirection.Ascending;
        else
            next = _connSortDirection switch
            {
                ListSortDirection.Ascending => ListSortDirection.Descending,
                ListSortDirection.Descending => null,
                _ => ListSortDirection.Ascending
            };

        _connSortKey = next.HasValue ? key : null;
        _connSortDirection = next;

        UpdateConnectionSortHeaders();
        RebuildDisplayedConnections(forceReplace: true);
    }

    private async void MainTopTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != MainTopTabControl) return;
        if (MainTopTabControl.SelectedIndex == 1 && !_isConnectionsPaused)
        {
            await RefreshConnectionsAsync();
        }
    }

    private async Task RefreshConnectionsAsync()
    {
        if (_isRefreshingConnections) return;
        // ユーザーがホイール・スクロール操作中および直後 600ms はUI再描画を完全スキップ
        if (Environment.TickCount64 - _lastUserScrollTick < 600) return;

        _isRefreshingConnections = true;

        try
        {
            string baseUrl = TxtRouterApiUrl.Text.Trim();
            string secret = TxtRouterSecret.Text.Trim();
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                TxtConnSummary.Text = LocalizationService.Get("Conn_SummaryNoUrl");
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var resp = await RouterApiService.GetConnectionsAsync(baseUrl, secret);
            if (resp == null) return;

            // スクロール操作が待機中に始まった場合はUI反映を見送る
            if (Environment.TickCount64 - _lastUserScrollTick < 600) return;

            double elapsedSec = _lastConnectionsSnapshotTime == DateTimeOffset.MinValue
                ? 0
                : Math.Max(0.1, (now - _lastConnectionsSnapshotTime).TotalSeconds);

            var activeIds = new HashSet<string>(resp.Connections.Count, StringComparer.Ordinal);
            double totalDownSpeed = 0;
            double totalUpSpeed = 0;
            bool membershipChanged = false;

            // 新規アイテムの初期文字列生成をバックグラウンドスレッドで実行
            var newItemsToInit = new List<(ConnectionItem Item, double DownSpd, double UpSpd)>();
            var existingUpdates = new List<(ConnectionItem Existing, long Down, long Up, double DownSpd, double UpSpd)>(resp.Connections.Count);

            for (int i = 0; i < resp.Connections.Count; i++)
            {
                var item = resp.Connections[i];
                activeIds.Add(item.Id);

                double downSpeed = 0;
                double upSpeed = 0;
                if (elapsedSec > 0 && _prevByteCounters.TryGetValue(item.Id, out var prev))
                {
                    downSpeed = Math.Max(0, (item.Download - prev.Download) / elapsedSec);
                    upSpeed = Math.Max(0, (item.Upload - prev.Upload) / elapsedSec);
                }

                _prevByteCounters[item.Id] = (item.Download, item.Upload);
                totalDownSpeed += downSpeed;
                totalUpSpeed += upSpeed;

                if (_masterMap.TryGetValue(item.Id, out var existing))
                {
                    existingUpdates.Add((existing, item.Download, item.Upload, downSpeed, upSpeed));
                }
                else
                {
                    newItemsToInit.Add((item, downSpeed, upSpeed));
                }
            }

            if (newItemsToInit.Count > 0)
            {
                await Task.Run(() =>
                {
                    for (int i = 0; i < newItemsToInit.Count; i++)
                    {
                        var (item, downSpd, upSpd) = newItemsToInit[i];
                        item.InitializeStaticDisplay(downSpd, upSpd, now);
                    }
                });
            }

            // UI スレッドで表示中アイテムのみ PropertyChanged 発火
            for (int i = 0; i < existingUpdates.Count; i++)
            {
                var u = existingUpdates[i];
                if (!u.Existing.IsActive) membershipChanged = true;
                bool isDisplayed = _displayedIdSet.Contains(u.Existing.Id);
                u.Existing.ApplyLiveUpdate(u.Down, u.Up, u.DownSpd, u.UpSpd, isActive: true, now, notifyUi: isDisplayed);
            }

            if (newItemsToInit.Count > 0)
            {
                for (int i = 0; i < newItemsToInit.Count; i++)
                {
                    var item = newItemsToInit[i].Item;
                    _masterMap[item.Id] = item;
                    _masterConnections.Insert(0, item);
                }
                membershipChanged = true;
            }

            int closedCount = 0;
            for (int i = _masterConnections.Count - 1; i >= 0; i--)
            {
                var c = _masterConnections[i];
                if (!activeIds.Contains(c.Id))
                {
                    if (c.IsActive)
                    {
                        bool isDisplayed = _displayedIdSet.Contains(c.Id);
                        c.ApplyLiveUpdate(c.Download, c.Upload, 0, 0, isActive: false, now, notifyUi: isDisplayed);
                        _prevByteCounters.Remove(c.Id);
                        membershipChanged = true;
                    }
                    closedCount++;
                    if (closedCount > MaxClosedConnections)
                    {
                        _masterMap.Remove(c.Id);
                        _masterConnections.RemoveAt(i);
                        closedCount--;
                        membershipChanged = true;
                    }
                }
            }

            _lastConnectionsSnapshotTime = now;

            if (membershipChanged)
            {
                RebuildDisplayedConnections(forceReplace: false);
            }
            else if (_connSortKey is "DlSpeed" or "UlSpeed" or "DlTotal" or "UlTotal" or "Duration")
            {
                RebuildDisplayedConnections(forceReplace: false);
            }

            int activeCount = resp.Connections.Count;
            RbConnActive.Content = LocalizationService.Format("Conn_FilterActiveFmt", activeCount);
            RbConnClosed.Content = LocalizationService.Format("Conn_FilterClosedFmt", closedCount);
            RbConnAll.Content = LocalizationService.Format("Conn_FilterAllFmt", _masterConnections.Count);

            TxtConnSummary.Text = LocalizationService.Format(
                "Conn_SummaryFmt",
                activeCount,
                ConnectionItem.FormatBytesPerSec(totalDownSpeed),
                ConnectionItem.FormatBytesPerSec(totalUpSpeed),
                ConnectionItem.FormatBytes(resp.DownloadTotal),
                ConnectionItem.FormatBytes(resp.UploadTotal),
                ConnectionItem.FormatBytes(resp.Memory));
        }
        catch (Exception ex)
        {
            TxtConnSummary.Text = LocalizationService.Format("Conn_SummaryErrFmt", ex.Message);
        }
        finally
        {
            _isRefreshingConnections = false;
        }
    }

    /// <summary>現在のフィルタ・ソート条件に従って表示用コレクションを最小コストで同期する。</summary>
    private void RebuildDisplayedConnections(bool forceReplace)
    {
        string stateFilter = _connectionStateFilter;
        var selectedIps = _selectedSourceIps;
        string query = TxtConnSearch?.Text.Trim() ?? "";
        Regex? regex = null;
        if (!string.IsNullOrEmpty(query))
        {
            try { regex = new Regex(query, RegexOptions.IgnoreCase | RegexOptions.Compiled); }
            catch (ArgumentException) { regex = null; }
        }

        var desired = new List<ConnectionItem>(_masterConnections.Count);
        for (int i = 0; i < _masterConnections.Count; i++)
        {
            var item = _masterConnections[i];
            if (stateFilter == "ACTIVE" && !item.IsActive) continue;
            if (stateFilter == "CLOSED" && item.IsActive) continue;
            if (selectedIps.Count > 0 && !selectedIps.Contains(item.SourceIpOnly))
                continue;

            if (!string.IsNullOrEmpty(query))
            {
                bool matched = regex != null
                    ? regex.IsMatch(item.SearchTarget)
                    : item.SearchTarget.Contains(query, StringComparison.OrdinalIgnoreCase);
                if (!matched) continue;
            }

            desired.Add(item);
        }

        if (_connSortKey != null && _connSortDirection.HasValue && desired.Count > 1)
        {
            var sortKey = _connSortKey;
            var dir = _connSortDirection.Value;
            desired.Sort((a, b) => CompareConnectionItems(a, b, sortKey, dir));
        }

        // 初回・ソート切替・フィルタ切替など大規模変化時は一括置換（Reset 1回だけ）
        if (forceReplace || _displayedConnections.Count == 0 || desired.Count == 0)
        {
            _displayedConnections.ReplaceAll(desired);
            RebuildDisplayedIdSet();
            return;
        }

        // 通常ポーリング時は差分同期のみ行い、スクロール位置と選択状態を完全維持する
        var desiredSet = new HashSet<string>(desired.Count, StringComparer.Ordinal);
        for (int i = 0; i < desired.Count; i++) desiredSet.Add(desired[i].Id);

        int diffEstimate = 0;
        for (int i = 0; i < _displayedConnections.Count; i++)
        {
            if (!desiredSet.Contains(_displayedConnections[i].Id)) diffEstimate++;
        }
        for (int i = 0; i < desired.Count; i++)
        {
            if (!_displayedIdSet.Contains(desired[i].Id)) diffEstimate++;
        }

        if (diffEstimate > Math.Max(40, desired.Count / 2))
        {
            _displayedConnections.ReplaceAll(desired);
            RebuildDisplayedIdSet();
            return;
        }

        // 1. 消えた行を後ろから削除
        for (int i = _displayedConnections.Count - 1; i >= 0; i--)
        {
            var existing = _displayedConnections[i];
            if (!desiredSet.Contains(existing.Id))
            {
                _displayedConnections.RemoveAt(i);
                _displayedIdSet.Remove(existing.Id);
            }
        }

        // 2. 新規行を正しい位置へ挿入 / 既存行の順序ずれがあれば Move
        for (int targetIdx = 0; targetIdx < desired.Count; targetIdx++)
        {
            var item = desired[targetIdx];
            if (targetIdx < _displayedConnections.Count && ReferenceEquals(_displayedConnections[targetIdx], item))
                continue;

            if (_displayedIdSet.Contains(item.Id))
            {
                int curIdx = _displayedConnections.IndexOf(item);
                if (curIdx >= 0 && curIdx != targetIdx)
                    _displayedConnections.Move(curIdx, targetIdx);
            }
            else
            {
                _displayedConnections.Insert(targetIdx, item);
                _displayedIdSet.Add(item.Id);
            }
        }
    }

    private void RebuildDisplayedIdSet()
    {
        _displayedIdSet.Clear();
        for (int i = 0; i < _displayedConnections.Count; i++)
            _displayedIdSet.Add(_displayedConnections[i].Id);
    }

    private static int CompareConnectionItems(ConnectionItem a, ConnectionItem b, string key, ListSortDirection direction)
    {
        int cmp = key switch
        {
            "DlSpeed" => a.DownloadSpeedBps.CompareTo(b.DownloadSpeedBps),
            "UlSpeed" => a.UploadSpeedBps.CompareTo(b.UploadSpeedBps),
            "DlTotal" => a.Download.CompareTo(b.Download),
            "UlTotal" => a.Upload.CompareTo(b.Upload),
            "Duration" => b.Start.CompareTo(a.Start), // 開始時刻が古いほど経過時間が長い
            "SourcePort" => a.SourcePortNum.CompareTo(b.SourcePortNum),
            "DestPort" => a.DestPortNum.CompareTo(b.DestPortNum),
            "Host" => string.Compare(a.HostDisplay, b.HostDisplay, StringComparison.OrdinalIgnoreCase),
            "RuleDest" => string.Compare(a.RuleDisplay, b.RuleDisplay, StringComparison.OrdinalIgnoreCase),
            "Chains" => string.Compare(a.ChainsDisplay, b.ChainsDisplay, StringComparison.OrdinalIgnoreCase),
            "Protocol" => string.Compare(a.NetworkTypeDisplay, b.NetworkTypeDisplay, StringComparison.OrdinalIgnoreCase),
            "Type" => string.Compare(a.TypeOnlyDisplay, b.TypeOnlyDisplay, StringComparison.OrdinalIgnoreCase),
            "Process" => string.Compare(a.ProcessDisplay, b.ProcessDisplay, StringComparison.OrdinalIgnoreCase),
            "RuleOnly" => string.Compare(a.RuleNameOnly, b.RuleNameOnly, StringComparison.OrdinalIgnoreCase),
            "Outbound" => string.Compare(a.OutboundNodeDisplay, b.OutboundNodeDisplay, StringComparison.OrdinalIgnoreCase),
            "SourceIp" => string.Compare(a.SourceIpOnly, b.SourceIpOnly, StringComparison.OrdinalIgnoreCase),
            "SourceFull" => string.Compare(a.SourceDisplay, b.SourceDisplay, StringComparison.OrdinalIgnoreCase),
            "SniffHost" => string.Compare(a.SniffHostOnly, b.SniffHostOnly, StringComparison.OrdinalIgnoreCase),
            "DestIp" => string.Compare(a.DestinationIpOnly, b.DestinationIpOnly, StringComparison.OrdinalIgnoreCase),
            _ => string.Compare(a.HostDisplay, b.HostDisplay, StringComparison.OrdinalIgnoreCase)
        };

        return direction == ListSortDirection.Ascending ? cmp : -cmp;
    }

    private void UpdateIpFilterButtonText()
    {
        if (BtnConnIpFilter == null) return;
        BtnConnIpFilter.Content = _selectedSourceIps.Count == 0
            ? LocalizationService.Get("Conn_IpFilterBtn")
            : LocalizationService.Format("Conn_IpFilterBtnFmt", _selectedSourceIps.Count);
    }

    private List<string> GetAvailableSourceIps()
    {
        return _masterConnections
            .Select(c => c.SourceIpOnly)
            .Where(ip => !string.IsNullOrWhiteSpace(ip))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(ip => ip == "Inner" ? 0 : (ip.Contains(':') ? 2 : 1))
            .ThenBy(ip => ip, StringComparer.Ordinal)
            .ToList();
    }

    private void BtnConnIpFilter_Click(object sender, RoutedEventArgs e)
    {
        var selected = ConnectionIpFilterDialog.PromptSelect(this, GetAvailableSourceIps, _selectedSourceIps);
        if (selected == null) return;

        _selectedSourceIps = selected;
        UpdateIpFilterButtonText();
        RebuildDisplayedConnections(forceReplace: true);
    }

    private void ConnStateFilter_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb || rb.Tag is not string tag) return;
        _connectionStateFilter = tag;
        RebuildDisplayedConnections(forceReplace: true);
    }

    private void TxtConnSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        _connSearchDebounceTimer ??= CreateDebounceTimer(60, DispatcherPriority.Background, () =>
        {
            RebuildDisplayedConnections(forceReplace: true);
        });
        _connSearchDebounceTimer.Stop();
        _connSearchDebounceTimer.Start();
    }

    private void BtnConnClearSearch_Click(object sender, RoutedEventArgs e)
    {
        TxtConnSearch.Text = "";
        _connSearchDebounceTimer?.Stop();
        RebuildDisplayedConnections(forceReplace: true);
    }

    private void BtnConnOpenMc2_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = DefaultMc2ZashboardUrl,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppendLog($"MC2 Open Error: {ex.Message}");
        }
    }

    private void BtnConnSettings_Click(object sender, RoutedEventArgs e)
    {
        var updated = ConnectionColumnsDialog.PromptEdit(this, _connectionColumnKeys);
        if (updated == null) return;

        _connectionColumnKeys = updated;
        RebuildConnectionColumns();
        SaveSettings();
    }

    private async void BtnConnRefreshNow_Click(object sender, RoutedEventArgs e)
    {
        _lastUserScrollTick = 0; // 手動更新は即時反映
        await RefreshConnectionsAsync();
    }

    private void BtnConnPauseToggle_Click(object sender, RoutedEventArgs e)
    {
        _isConnectionsPaused = !_isConnectionsPaused;
        BtnConnPauseToggle.Content = _isConnectionsPaused
            ? $"▶ {LocalizationService.Get("Conn_Resume")}"
            : $"⏸ {LocalizationService.Get("Conn_Pause")}";
    }

    private async void BtnCloseSingleConnection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.DataContext is not ConnectionItem item) return;
        await CloseConnectionsByIdsAsync([item.Id]);
    }

    private async void BtnConnCloseSelected_Click(object sender, RoutedEventArgs e)
    {
        await CloseSelectedConnectionsAsync();
    }

    private async Task CloseSelectedConnectionsAsync()
    {
        var ids = GridConnections.SelectedItems
            .OfType<ConnectionItem>()
            .Where(c => c.IsActive)
            .Select(c => c.Id)
            .ToList();

        if (ids.Count == 0) return;
        await CloseConnectionsByIdsAsync(ids);
    }

    private async Task CloseConnectionsByIdsAsync(IEnumerable<string> ids)
    {
        string baseUrl = TxtRouterApiUrl.Text.Trim();
        string secret = TxtRouterSecret.Text.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl)) return;

        foreach (var id in ids)
        {
            try
            {
                await RouterApiService.CloseConnectionAsync(baseUrl, secret, id);
            }
            catch (Exception ex)
            {
                AppendLog(LocalizationService.Format("Conn_LogCloseErrFmt", id, ex.Message));
            }
        }

        _lastUserScrollTick = 0;
        await RefreshConnectionsAsync();
    }

    private async void BtnConnCloseAll_Click(object sender, RoutedEventArgs e)
    {
        string baseUrl = TxtRouterApiUrl.Text.Trim();
        string secret = TxtRouterSecret.Text.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl)) return;

        try
        {
            await RouterApiService.CloseAllConnectionsAsync(baseUrl, secret);
            _lastUserScrollTick = 0;
            await RefreshConnectionsAsync();
        }
        catch (Exception ex)
        {
            AppendLog(LocalizationService.Format("Conn_LogCloseAllErrFmt", ex.Message));
        }
    }

    private void GridConnections_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            CopySelectedConnectionsToClipboard(hostOnly: false);
            e.Handled = true;
        }
        else if (e.Key == Key.A && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            GridConnections.SelectAll();
            e.Handled = true;
        }
    }

    private void CopySelectedConnectionsToClipboard(bool hostOnly)
    {
        var selectedSet = new HashSet<ConnectionItem>(GridConnections.SelectedItems.OfType<ConnectionItem>());
        if (selectedSet.Count == 0) return;

        // 表示順を維持してコピー（ResultPaneControl と同一仕様）
        var ordered = new List<ConnectionItem>(selectedSet.Count);
        for (int i = 0; i < _displayedConnections.Count; i++)
        {
            var row = _displayedConnections[i];
            if (selectedSet.Contains(row))
                ordered.Add(row);
        }

        string text = hostOnly
            ? string.Join(Environment.NewLine, ordered.Select(c => c.HostDisplay))
            : string.Join(Environment.NewLine, ordered.Select(c => c.ToTsvLine()));

        try
        {
            Clipboard.SetText(text);
        }
        catch
        {
            try { Clipboard.SetDataObject(text, copy: false); } catch { }
        }
        LblStatus.Content = LocalizationService.Format("Conn_StatusCopiedFmt", ordered.Count);
    }
}