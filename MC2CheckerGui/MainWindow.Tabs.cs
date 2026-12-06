using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using Microsoft.Win32;
using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace MC2CheckerGui;

/// <summary>Chrome 風の測定結果タブ管理・セッション復元・JSON 保存/読込処理。</summary>
public partial class MainWindow
{
    private readonly ObservableCollection<ResultTabItem> _resultTabs = [];
    private readonly ObservableCollection<MeasureResult> _emptyResults = [];

    private ResultTabItem? _activeResultTab;
    private ResultTabItem? _runningTab;
    private bool _suppressTabSelectionChanged;
    private Point _tabDragStartPoint;
    private ResultTabItem? _draggingTab;
    private bool _isDraggingTab;

    private ObservableCollection<MeasureResult> ActiveResults => _activeResultTab?.Results ?? _emptyResults;

    /// <summary>アプリ起動時に保存済みタブを復元する（未保存なら空の初期タブを1つ生成）。</summary>
    private void InitializeResultTabs()
    {
        _resultTabs.Clear();
        var session = SettingsService.LoadTabsSession();

        if (session?.Tabs != null && session.Tabs.Count > 0)
        {
            foreach (var saved in session.Tabs)
            {
                var tab = new ResultTabItem
                {
                    Id = string.IsNullOrWhiteSpace(saved.Id) ? Guid.NewGuid().ToString("N")[..12] : saved.Id,
                    Title = string.IsNullOrWhiteSpace(saved.Title) ? LocalizationService.Get("Tab_DefaultTitle") : saved.Title,
                    TestModeTag = saved.TestModeTag ?? "",
                    TargetUrl = saved.TargetUrl ?? "",
                    Summary = saved.Summary ?? "",
                    CreatedAt = saved.CreatedAt,
                    IsDefaultEmpty = saved.IsDefaultEmpty && (saved.Results == null || saved.Results.Count == 0),
                    IsSaved = saved.IsSaved
                };
                if (saved.Results != null)
                {
                    foreach (var r in saved.Results)
                    {
                        if (r != null) tab.Results.Add(r);
                    }
                }
                _resultTabs.Add(tab);
            }

            var initial = _resultTabs.FirstOrDefault(t => t.Id == session.ActiveTabId) ?? _resultTabs[0];
            SwitchActiveResultTab(initial);
        }
        else
        {
            var initial = CreateDefaultEmptyTab();
            _resultTabs.Add(initial);
            SwitchActiveResultTab(initial);
        }
        SyncNodeIpv6BadgesFromResults();
    }

    private static ResultTabItem CreateDefaultEmptyTab() => new()
    {
        Title = LocalizationService.Get("Tab_DefaultTitle"),
        IsDefaultEmpty = true,
        IsSaved = true,
        CreatedAt = DateTime.Now
    };

    /// <summary>言語切り替え時に空の初期タブのタイトルを現在の言語に合わせる。</summary>
    private void RefreshDefaultTabTitles()
    {
        var defaultTitle = LocalizationService.Get("Tab_DefaultTitle");
        foreach (var tab in _resultTabs)
        {
            if (tab.IsDefaultEmpty && tab.Results.Count == 0)
                tab.Title = defaultTitle;
        }
    }

    /// <summary>新規測定用タブを準備する（初回空タブは再利用、2回目以降は自動で新規タブを追加）。</summary>
    private ResultTabItem PrepareTabForNewMeasurement(string modeTag, string modeLabel, string targetUrl)
    {
        var now = DateTime.Now;
        var title = $"{modeLabel} ({now:HH:mm})";

        ResultTabItem tab;
        if (_resultTabs.Count == 1 && _resultTabs[0].IsDefaultEmpty && _resultTabs[0].Results.Count == 0)
        {
            tab = _resultTabs[0];
            tab.Title = title;
            tab.TestModeTag = modeTag;
            tab.TargetUrl = targetUrl;
            tab.Summary = "";
            tab.CreatedAt = now;
            tab.IsDefaultEmpty = false;
            tab.IsSaved = false;
        }
        else
        {
            tab = new ResultTabItem
            {
                Title = title,
                TestModeTag = modeTag,
                TargetUrl = targetUrl,
                Summary = "",
                CreatedAt = now,
                IsDefaultEmpty = false,
                IsSaved = false
            };
            _resultTabs.Add(tab);
        }

        SwitchActiveResultTab(tab);
        UpdateResultIpColumnsVisibility(SettingsService.MeasureIpMode);
        TabScrollViewer?.ScrollToRightEnd();
        SaveTabsSession();
        return tab;
    }

    /// <summary>指定タブの集計ステータスを更新する。</summary>
    private void UpdateTabSummary(ResultTabItem tab, string summary)
    {
        tab.Summary = summary;
        if (ReferenceEquals(tab, _activeResultTab))
            LblSummary.Content = summary;
    }

    /// <summary>表示対象のアクティブタブを切り替え、DataGrid・フィルター・ソートを同期する。</summary>
    private void SwitchActiveResultTab(ResultTabItem? tab)
    {
        if (tab == null) return;

        _activeResultTab?.Results.CollectionChanged -= Results_CollectionChanged;

        ResetResultFilterCache();

        _activeResultTab = tab;
        _activeResultTab.Results.CollectionChanged += Results_CollectionChanged;

        _suppressTabSelectionChanged = true;
        try
        {
            ListResultTabs.SelectedItem = tab;
        }
        finally
        {
            _suppressTabSelectionChanged = false;
        }

        GridResults.ItemsSource = tab.Results;
        _resultsView = CollectionViewSource.GetDefaultView(tab.Results);
        _resultsView.Filter = FilterMeasureResult;

        ReapplyCurrentSort();
        LblSummary.Content = tab.Summary;
        UpdateResultIpColumnsVisibility();

        if (ActiveResults.Count > 0 &&
            (!string.IsNullOrWhiteSpace(TxtResultFilter?.Text) || !string.IsNullOrWhiteSpace(TxtResultExclude?.Text)))
        {
            FlushResultFilterAndSyncSelection();
        }
        else
        {
            UpdateResultHeaderCheckBoxState();
            UpdateResultFilterCount();
        }
    }

    /// <summary>全タブの現在状態をセッション JSON へ自動保存する。</summary>
    private void SaveTabsSession()
    {
        if (_resultTabs.Count == 0) return;

        var session = new TabsSessionData
        {
            ActiveTabId = _activeResultTab?.Id,
            Tabs = [.. _resultTabs.Select(t => new SavedTabState
            {
                Id = t.Id,
                Title = t.Title,
                TestModeTag = t.TestModeTag,
                TargetUrl = t.TargetUrl,
                Summary = t.Summary,
                CreatedAt = t.CreatedAt,
                IsDefaultEmpty = t.IsDefaultEmpty,
                IsSaved = t.IsSaved,
                Results = [.. t.Results]
            })]
        };

        SettingsService.SaveTabsSession(session);
    }

    private void ListResultTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTabSelectionChanged) return;
        if (ListResultTabs.SelectedItem is ResultTabItem selected && !ReferenceEquals(selected, _activeResultTab))
        {
            SwitchActiveResultTab(selected);
            SaveTabsSession();
        }
    }

    private void TabScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (TabScrollViewer == null) return;
        if (e.Delta > 0) TabScrollViewer.LineLeft();
        else TabScrollViewer.LineRight();
        e.Handled = true;
    }

    /// <summary>タブ上のマウス押下処理（中クリックで閉じる／左ドラッグ準備）。</summary>
    private void ResultTab_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ResultTabItem tab }) return;

        if (e.ChangedButton == MouseButton.Middle)
        {
            e.Handled = true;
            CloseTabWithPrompt(tab);
            return;
        }

        if (e.ChangedButton == MouseButton.Left && _resultTabs.Count > 1)
        {
            // 右端の「✕」ボタン上のクリックはドラッグ対象外にする
            DependencyObject? dep = e.OriginalSource as DependencyObject;
            while (dep != null && !ReferenceEquals(dep, sender))
            {
                if (dep is Button) return;
                dep = VisualTreeHelper.GetParent(dep);
            }

            _tabDragStartPoint = e.GetPosition(ListResultTabs);
            _draggingTab = tab;
            _isDraggingTab = false;
        }
    }

    /// <summary>タブの左右ドラッグ移動によるリアルタイム並べ替え。</summary>
    private void ResultTab_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingTab == null || e.LeftButton != MouseButtonState.Pressed) return;

        Point pos = e.GetPosition(ListResultTabs);
        if (!_isDraggingTab)
        {
            if (Math.Abs(pos.X - _tabDragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance)
                return;

            _isDraggingTab = true;
            if (sender is UIElement el) el.CaptureMouse();
        }

        int oldIndex = _resultTabs.IndexOf(_draggingTab);
        if (oldIndex < 0) return;

        for (int i = 0; i < _resultTabs.Count; i++)
        {
            if (i == oldIndex) continue;
            if (ListResultTabs.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container)
                continue;

            Point topLeft = container.TranslatePoint(new Point(0, 0), ListResultTabs);
            double midX = topLeft.X + container.ActualWidth / 2.0;

            if ((i > oldIndex && pos.X > midX) || (i < oldIndex && pos.X < midX))
            {
                _suppressTabSelectionChanged = true;
                try
                {
                    _resultTabs.Move(oldIndex, i);
                    ListResultTabs.SelectedItem = _draggingTab;
                }
                finally
                {
                    _suppressTabSelectionChanged = false;
                }
                break;
            }
        }
    }

    /// <summary>タブドラッグ終了時にマウスキャプチャを解放し、新しい並び順を保存する。</summary>
    private void ResultTab_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingTab)
        {
            if (sender is UIElement el && el.IsMouseCaptured)
                el.ReleaseMouseCapture();
            SaveTabsSession();
        }

        _draggingTab = null;
        _isDraggingTab = false;
    }

    /// <summary>タブ右側の ✕ ボタンで閉じる。</summary>
    private void BtnCloseTab_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { CommandParameter: ResultTabItem tab })
            CloseTabWithPrompt(tab);
    }

    /// <summary>右クリックメニューを開く際、「他を閉じる」「右側を閉じる」の有効状態を更新する。</summary>
    private void ResultTab_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ResultTabItem tab, ContextMenu: ContextMenu menu })
            return;

        int idx = _resultTabs.IndexOf(tab);
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            switch (item.Name)
            {
                case "MenuTabClose":
                    item.IsEnabled = !ReferenceEquals(tab, _runningTab);
                    break;
                case "MenuTabCloseOthers":
                    item.IsEnabled = _resultTabs.Count > 1;
                    break;
                case "MenuTabCloseToRight":
                    item.IsEnabled = idx >= 0 && idx < _resultTabs.Count - 1;
                    break;
            }
        }
    }

    private void TabMenuClose_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { CommandParameter: ResultTabItem tab })
            CloseTabWithPrompt(tab);
    }

    private void TabMenuCloseOthers_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { CommandParameter: ResultTabItem keepTab }) return;
        var targets = _resultTabs.Where(t => !ReferenceEquals(t, keepTab)).ToList();
        CloseMultipleTabs(targets, keepTab);
    }

    private void TabMenuCloseToRight_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { CommandParameter: ResultTabItem baseTab }) return;
        int idx = _resultTabs.IndexOf(baseTab);
        if (idx < 0 || idx >= _resultTabs.Count - 1) return;

        var targets = _resultTabs.Skip(idx + 1).ToList();
        CloseMultipleTabs(targets, baseTab);
    }

    private void CloseMultipleTabs(System.Collections.Generic.List<ResultTabItem> targets, ResultTabItem keepTab)
    {
        foreach (var target in targets)
        {
            if (ReferenceEquals(target, _runningTab))
            {
                WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_TabMeasuringCannotClose"), "Info",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                continue;
            }

            if (!CloseTabWithPrompt(target))
                break;
        }

        if (_resultTabs.Contains(keepTab))
            SwitchActiveResultTab(keepTab);

        SaveTabsSession();
    }

    /// <summary>タブを閉じる（未保存の測定結果がある場合は保存確認ダイアログを表示）。</summary>
    private bool CloseTabWithPrompt(ResultTabItem tab)
    {
        if (ReferenceEquals(tab, _runningTab))
        {
            WindowCenteredDialog.Show(this, LocalizationService.Get("Dlg_TabMeasuringCannotClose"), "Info",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        if (tab.Results.Count > 0 && !tab.IsSaved)
        {
            var answer = WindowCenteredDialog.Show(
                this,
                LocalizationService.Format("Dlg_CloseTabSavePromptFmt", tab.Title),
                LocalizationService.Get("Dlg_CloseTabSaveTitle"),
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (answer == MessageBoxResult.Cancel)
                return false;

            if (answer == MessageBoxResult.Yes)
            {
                if (!SaveTabResultWithDialog(tab))
                    return false;
            }
        }

        int oldIndex = _resultTabs.IndexOf(tab);
        if (oldIndex < 0) return true;

        bool wasActive = ReferenceEquals(tab, _activeResultTab);
        if (wasActive)
            tab.Results.CollectionChanged -= Results_CollectionChanged;

        _resultTabs.RemoveAt(oldIndex);

        if (_resultTabs.Count == 0)
        {
            var fresh = CreateDefaultEmptyTab();
            _resultTabs.Add(fresh);
            SwitchActiveResultTab(fresh);
        }
        else if (wasActive)
        {
            int nextIndex = Math.Min(oldIndex, _resultTabs.Count - 1);
            SwitchActiveResultTab(_resultTabs[nextIndex]);
        }

        SaveTabsSession();
        return true;
    }

    /// <summary>タブの測定結果を日付フォーマット [mc2checker_yyyy-MM-dd.json] で保存する。</summary>
    private bool SaveTabResultWithDialog(ResultTabItem tab)
    {
        var dlg = new SaveFileDialog
        {
            Title = LocalizationService.Get("Dlg_SaveResultTitle"),
            Filter = LocalizationService.Get("Dlg_JsonFilter"),
            FileName = $"mc2checker_{DateTime.Now:yyyy-MM-dd}.json",
            DefaultExt = ".json"
        };

        if (WindowCenteredDialog.ShowCommonDialogCentered(dlg, this) != true)
            return false;

        try
        {
            var fileData = new SavedResultFile
            {
                Title = tab.Title,
                TestModeTag = tab.TestModeTag,
                TargetUrl = tab.TargetUrl,
                Summary = tab.Summary,
                SavedAt = DateTime.Now,
                Results = [.. tab.Results]
            };

            SettingsService.SaveResultFile(dlg.FileName, fileData);
            tab.IsSaved = true;

            LblStatus.Content = LocalizationService.Format("Status_ResultSavedFmt", Path.GetFileName(dlg.FileName));
            AppendLog(LocalizationService.Format("Log_ResultSavedFmt", dlg.FileName, fileData.Results.Count));
            return true;
        }
        catch (Exception ex)
        {
            AppendLog(LocalizationService.Format("Log_ResultSaveErrFmt", ex.Message));
            WindowCenteredDialog.Show(this, LocalizationService.Format("Log_ResultSaveErrFmt", ex.Message),
                "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    /// <summary>保存済みの結果 JSON ファイルを検証してタブへ読み込む。</summary>
    private void BtnLoadResults_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = LocalizationService.Get("Dlg_LoadResultTitle"),
            Filter = LocalizationService.Get("Dlg_JsonFilter"),
            Multiselect = true
        };

        if (WindowCenteredDialog.ShowCommonDialogCentered(dlg, this) != true) return;

        foreach (var filePath in dlg.FileNames)
        {
            if (!SettingsService.TryLoadResultFile(filePath, out var loaded) || loaded == null)
            {
                AppendLog(LocalizationService.Format("Log_ResultLoadErrFmt", Path.GetFileName(filePath)));
                WindowCenteredDialog.Show(
                    this,
                    LocalizationService.Get("Dlg_InvalidResultFormat"),
                    "Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                continue;
            }

            var tabTitle = !string.IsNullOrWhiteSpace(loaded.Title)
                ? loaded.Title
                : Path.GetFileNameWithoutExtension(filePath);

            ResultTabItem targetTab;
            if (_resultTabs.Count == 1 && _resultTabs[0].IsDefaultEmpty && _resultTabs[0].Results.Count == 0)
            {
                targetTab = _resultTabs[0];
                targetTab.Results.Clear();
                targetTab.Title = tabTitle;
                targetTab.TestModeTag = loaded.TestModeTag ?? "";
                targetTab.TargetUrl = loaded.TargetUrl ?? "";
                targetTab.Summary = loaded.Summary ?? "";
                targetTab.CreatedAt = loaded.SavedAt;
                targetTab.IsDefaultEmpty = false;
                targetTab.IsSaved = true;
            }
            else
            {
                targetTab = new ResultTabItem
                {
                    Title = tabTitle,
                    TestModeTag = loaded.TestModeTag ?? "",
                    TargetUrl = loaded.TargetUrl ?? "",
                    Summary = loaded.Summary ?? "",
                    CreatedAt = loaded.SavedAt,
                    IsDefaultEmpty = false,
                    IsSaved = true
                };
                _resultTabs.Add(targetTab);
            }

            foreach (var r in loaded.Results)
                targetTab.Results.Add(r);

            SwitchActiveResultTab(targetTab);
            TabScrollViewer?.ScrollToRightEnd();

            LblStatus.Content = LocalizationService.Format("Status_ResultLoadedFmt", Path.GetFileName(filePath), loaded.Results.Count);
            AppendLog(LocalizationService.Format("Log_ResultLoadedFmt", filePath, loaded.Results.Count));
        }
        SyncNodeIpv6BadgesFromResults();
        SaveTabsSession();
    }
}