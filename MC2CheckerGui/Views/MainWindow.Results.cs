using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using MC2CheckerGui.Views.Controls;
using MC2CheckerGui.Views.Dialogs;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MC2CheckerGui.Views;

/// <summary>左右分割結果ペイン・タブライフサイクル・Chrome 風タブドラッグ・JSON 保存/読込。</summary>
public partial class MainWindow
{
    private IEnumerable<ResultTabItem> AllResultTabs => LeftResultPane.Tabs.Concat(RightResultPane.Tabs);

    private void WireResultPaneEvents()
    {
        void Attach(ResultPaneControl pane)
        {
            pane.IsRunningTabPredicate = t => ReferenceEquals(t, _runningTab);
            pane.CloseTabRequested += OnPaneCloseTabRequested;
            pane.CloseMultipleTabsRequested += OnPaneCloseMultipleTabsRequested;
            pane.ClearResultsRequested += OnPaneClearResultsRequested;
            pane.NodeSelectionBatchRequested += ApplyNodeSelectionBatch;
            pane.AssignRouterGroupRequested += OnPaneAssignRouterGroupRequested;
            pane.TabPreviewMouseDown += HandleTabPreviewMouseDown;
            pane.TabPreviewMouseMove += HandleTabPreviewMouseMove;
            pane.TabPreviewMouseLeftButtonUp += HandleTabPreviewMouseLeftButtonUp;
            pane.TabsSessionDirty += SaveTabsSession;
        }

        Attach(LeftResultPane);
        Attach(RightResultPane);

        LeftResultPane.ActiveTabChanged += tab => LblSummary.Content = tab.Summary;
        LeftResultPane.SplitToggled += enabled =>
        {
            SetSplitView(enabled, moveLastTabIfEmpty: true);
            SaveTabsSession();
        };
        LeftResultPane.LoadResultsRequested += OnLoadResultsRequested;
    }

    private void InitializeResultTabs()
    {
        LeftResultPane.DetachActiveTab();
        RightResultPane.DetachActiveTab();
        LeftResultPane.Tabs.Clear();
        RightResultPane.Tabs.Clear();

        var session = SettingsService.LoadTabsSession();
        if (session?.Tabs is { Count: > 0 })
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
                    FilterText = saved.FilterText ?? "",
                    ExcludeText = saved.ExcludeText ?? "",
                    SpeedFilterKey = string.IsNullOrWhiteSpace(saved.SpeedFilterKey) ? "AVG_SPEED" : saved.SpeedFilterKey,
                    SpeedFilterMin = saved.SpeedFilterMin ?? "",
                    LatencyFilterKey = string.IsNullOrWhiteSpace(saved.LatencyFilterKey) ? "IPV4_LATENCY" : saved.LatencyFilterKey,
                    LatencyFilterMax = saved.LatencyFilterMax ?? "",
                    PaneIndex = saved.PaneIndex == 1 ? 1 : 0,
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

                if (tab.PaneIndex == 1) RightResultPane.Tabs.Add(tab);
                else LeftResultPane.Tabs.Add(tab);
            }

            if (LeftResultPane.Tabs.Count == 0)
                LeftResultPane.Tabs.Add(CreateDefaultEmptyTab());

            var initial = LeftResultPane.Tabs.FirstOrDefault(t => t.Id == session.ActiveTabId) ?? LeftResultPane.Tabs[0];
            LeftResultPane.SwitchActiveTab(initial);

            if (session.IsSplitView || RightResultPane.Tabs.Count > 0)
            {
                SetSplitView(true, moveLastTabIfEmpty: false);
                var rightInitial = RightResultPane.Tabs.FirstOrDefault(t => t.Id == session.RightActiveTabId)
                                   ?? RightResultPane.Tabs.FirstOrDefault();
                if (rightInitial != null)
                    RightResultPane.SwitchActiveTab(rightInitial);
            }
        }
        else
        {
            var initial = CreateDefaultEmptyTab();
            LeftResultPane.Tabs.Add(initial);
            LeftResultPane.SwitchActiveTab(initial);
        }

        SyncNodeIpBadgesFromResults();
    }

    private static ResultTabItem CreateDefaultEmptyTab() => new()
    {
        Title = LocalizationService.Get("Tab_DefaultTitle"),
        IsDefaultEmpty = true,
        IsSaved = true,
        CreatedAt = DateTime.Now
    };

    private void RefreshDefaultTabTitles()
    {
        var defaultTitle = LocalizationService.Get("Tab_DefaultTitle");
        foreach (var tab in AllResultTabs)
        {
            if (tab.IsDefaultEmpty && tab.Results.Count == 0)
                tab.Title = defaultTitle;
        }
    }

    private ResultTabItem GetOrCreateTargetResultTab(string title, string modeTag, string targetUrl, string summary, DateTime createdAt, bool isSaved)
    {
        var leftTabs = LeftResultPane.Tabs;
        ResultTabItem tab;
        if (leftTabs.Count == 1 && leftTabs[0].IsDefaultEmpty && leftTabs[0].Results.Count == 0)
        {
            tab = leftTabs[0];
            tab.Results.Clear();
        }
        else
        {
            tab = new ResultTabItem { PaneIndex = 0 };
            leftTabs.Add(tab);
        }

        tab.Title = title;
        tab.TestModeTag = modeTag;
        tab.TargetUrl = targetUrl;
        tab.Summary = summary;
        tab.CreatedAt = createdAt;
        tab.IsDefaultEmpty = false;
        tab.IsSaved = isSaved;
        return tab;
    }

    private ResultTabItem PrepareTabForNewMeasurement(string modeTag, string modeLabel, string targetUrl)
    {
        var now = DateTime.Now;
        var tab = GetOrCreateTargetResultTab($"{modeLabel} ({now:HH:mm})", modeTag, targetUrl, "", now, isSaved: false);

        LeftResultPane.SwitchActiveTab(tab);
        LeftResultPane.UpdateIpColumnsVisibility(SettingsService.MeasureIpMode);
        LeftResultPane.ScrollTabBarToRightEnd();
        SaveTabsSession();
        return tab;
    }

    private void UpdateTabSummary(ResultTabItem tab, string summary)
    {
        tab.Summary = summary;
        if (ReferenceEquals(tab, LeftResultPane.ActiveTab))
            LblSummary.Content = summary;
    }

    private void RefreshAfterMeasurementUpdate(ResultTabItem targetTab, bool syncSelectionImmediately = false)
    {
        LeftResultPane.RefreshAfterRowUpdate(targetTab, syncSelectionImmediately);
        RightResultPane.RefreshAfterRowUpdate(targetTab, syncSelectionImmediately);
    }

    private void ScrollActiveRunRowIntoView(ResultTabItem runTab, MeasureResult row)
    {
        if (ReferenceEquals(LeftResultPane.ActiveTab, runTab))
            LeftResultPane.ScrollResultIntoView(row);
        else if (_isSplitView && ReferenceEquals(RightResultPane.ActiveTab, runTab))
            RightResultPane.ScrollResultIntoView(row);
    }

    private void SaveTabsSession()
    {
        if (LeftResultPane.Tabs.Count == 0 && RightResultPane.Tabs.Count == 0) return;

        var session = new TabsSessionData
        {
            ActiveTabId = LeftResultPane.ActiveTab?.Id,
            RightActiveTabId = RightResultPane.ActiveTab?.Id,
            IsSplitView = _isSplitView,
            Tabs = [.. AllResultTabs.Select(t => new SavedTabState
            {
                Id = t.Id,
                Title = t.Title,
                TestModeTag = t.TestModeTag,
                TargetUrl = t.TargetUrl,
                Summary = t.Summary,
                FilterText = t.FilterText,
                ExcludeText = t.ExcludeText,
                SpeedFilterKey = t.SpeedFilterKey,
                SpeedFilterMin = t.SpeedFilterMin,
                LatencyFilterKey = t.LatencyFilterKey,
                LatencyFilterMax = t.LatencyFilterMax,
                PaneIndex = t.PaneIndex,
                CreatedAt = t.CreatedAt,
                IsDefaultEmpty = t.IsDefaultEmpty,
                IsSaved = t.IsSaved,
                Results = [.. t.Results]
            })]
        };
        SettingsService.SaveTabsSession(session);
    }

    // =========================================================================
    // タブ操作（閉じる・クリア・JSON 保存/読込）
    // =========================================================================

    private void OnPaneClearResultsRequested(ResultPaneControl pane, ResultTabItem tab)
    {
        if (ReferenceEquals(tab, _runningTab))
        {
            AppDialog.Show(this, LocalizationService.Get("Dlg_TabMeasuringCannotClose"), LocalizationService.Get("Title_Info"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        pane.ClearActiveTabResults();
        if (pane.PaneIndex == 0)
            LblSummary.Content = "";
        SaveTabsSession();
    }

    private void OnPaneCloseTabRequested(ResultPaneControl pane, ResultTabItem tab)
        => CloseTabInPane(pane, tab, skipSavePrompt: false, allowNoToAll: false, out _);

    private void OnPaneCloseMultipleTabsRequested(ResultPaneControl pane, List<ResultTabItem> targets, ResultTabItem keepTab)
    {
        int unsavedCount = targets.Count(t => !ReferenceEquals(t, _runningTab) && t.Results.Count > 0 && !t.IsSaved);
        bool skipRemainingSavePrompts = false;

        foreach (var target in targets)
        {
            if (ReferenceEquals(target, _runningTab))
            {
                AppDialog.Show(this, LocalizationService.Get("Dlg_TabMeasuringCannotClose"), LocalizationService.Get("Title_Info"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                continue;
            }

            bool allowNoToAll = !skipRemainingSavePrompts && unsavedCount > 1;
            if (!CloseTabInPane(pane, target, skipRemainingSavePrompts, allowNoToAll, out bool choseNoToAll))
                break;

            if (choseNoToAll)
                skipRemainingSavePrompts = true;
            if (target.Results.Count > 0 && !target.IsSaved)
                unsavedCount--;
        }

        if (pane.Tabs.Contains(keepTab))
            pane.SwitchActiveTab(keepTab);
        SaveTabsSession();
    }

    private bool CloseTabInPane(ResultPaneControl pane, ResultTabItem tab, bool skipSavePrompt, bool allowNoToAll, out bool choseNoToAll)
    {
        choseNoToAll = false;

        if (ReferenceEquals(tab, _runningTab))
        {
            AppDialog.Show(this, LocalizationService.Get("Dlg_TabMeasuringCannotClose"), LocalizationService.Get("Title_Info"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        if (!skipSavePrompt && tab.Results.Count > 0 && !tab.IsSaved)
        {
            if (allowNoToAll)
            {
                var choice = AppDialog.ShowWithNoToAll(
                    this,
                    LocalizationService.Format("Dlg_CloseTabSavePromptFmt", tab.Title),
                    LocalizationService.Get("Dlg_CloseTabSaveTitle"),
                    MessageBoxImage.Question);

                if (choice == AppDialog.SavePromptChoice.Cancel) return false;
                if (choice == AppDialog.SavePromptChoice.NoToAll)
                    choseNoToAll = true;
                else if (choice == AppDialog.SavePromptChoice.Yes && !SaveTabResultWithDialog(tab))
                    return false;
            }
            else
            {
                var answer = AppDialog.Show(
                    this,
                    LocalizationService.Format("Dlg_CloseTabSavePromptFmt", tab.Title),
                    LocalizationService.Get("Dlg_CloseTabSaveTitle"),
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);

                if (answer == MessageBoxResult.Cancel) return false;
                if (answer == MessageBoxResult.Yes && !SaveTabResultWithDialog(tab)) return false;
            }
        }

        int oldIndex = pane.Tabs.IndexOf(tab);
        if (oldIndex < 0) return true;

        bool wasActive = ReferenceEquals(tab, pane.ActiveTab);
        if (wasActive)
            pane.DetachActiveTab();

        pane.Tabs.RemoveAt(oldIndex);

        if (pane.PaneIndex == 0)
        {
            if (pane.Tabs.Count == 0)
            {
                var fresh = CreateDefaultEmptyTab();
                pane.Tabs.Add(fresh);
                pane.SwitchActiveTab(fresh);
            }
            else if (wasActive)
            {
                pane.SwitchActiveTab(pane.Tabs[Math.Min(oldIndex, pane.Tabs.Count - 1)]);
            }
        }
        else
        {
            if (pane.Tabs.Count == 0)
                SetSplitView(false, moveLastTabIfEmpty: false);
            else if (wasActive)
                pane.SwitchActiveTab(pane.Tabs[Math.Min(oldIndex, pane.Tabs.Count - 1)]);
        }

        SaveTabsSession();
        return true;
    }

    private bool SaveTabResultWithDialog(ResultTabItem tab)
    {
        var dlg = new SaveFileDialog
        {
            Title = LocalizationService.Get("Dlg_SaveResultTitle"),
            Filter = LocalizationService.Get("Dlg_JsonFilter"),
            FileName = $"mc2checker_{DateTime.Now:yyyy-MM-dd}.json",
            DefaultExt = ".json"
        };

        if (AppDialog.ShowCommonDialogCentered(dlg, this) != true) return false;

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
            var msg = LocalizationService.Format("Log_ResultSaveErrFmt", ex.Message);
            AppendLog(msg);
            AppDialog.Show(this, msg, LocalizationService.Get("Title_Error"), MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private void OnLoadResultsRequested()
    {
        var dlg = new OpenFileDialog
        {
            Title = LocalizationService.Get("Dlg_LoadResultTitle"),
            Filter = LocalizationService.Get("Dlg_JsonFilter"),
            Multiselect = true
        };

        if (AppDialog.ShowCommonDialogCentered(dlg, this) != true) return;

        foreach (var filePath in dlg.FileNames)
        {
            if (!SettingsService.TryLoadResultFile(filePath, out var loaded) || loaded == null)
            {
                AppendLog(LocalizationService.Format("Log_ResultLoadErrFmt", Path.GetFileName(filePath)));
                AppDialog.Show(this, LocalizationService.Get("Dlg_InvalidResultFormat"),
                    LocalizationService.Get("Title_Error"), MessageBoxButton.OK, MessageBoxImage.Error);
                continue;
            }

            var tabTitle = !string.IsNullOrWhiteSpace(loaded.Title)
                ? loaded.Title
                : Path.GetFileNameWithoutExtension(filePath);

            var targetTab = GetOrCreateTargetResultTab(
                tabTitle, loaded.TestModeTag ?? "", loaded.TargetUrl ?? "", loaded.Summary ?? "", loaded.SavedAt, isSaved: true);

            foreach (var r in loaded.Results)
                targetTab.Results.Add(r);

            LeftResultPane.SwitchActiveTab(targetTab);
            LeftResultPane.ScrollTabBarToRightEnd();

            LblStatus.Content = LocalizationService.Format("Status_ResultLoadedFmt", Path.GetFileName(filePath), loaded.Results.Count);
            AppendLog(LocalizationService.Format("Log_ResultLoadedFmt", filePath, loaded.Results.Count));
        }

        SyncAllResultsFromNodeList();
        SyncNodeIpBadgesFromResults();
        SaveTabsSession();
    }

    // =========================================================================
    // 左右分割の切替・タブ移動・Chrome 風ドラッグ＆ドロップ
    // =========================================================================

    private void SetSplitView(bool enabled, bool moveLastTabIfEmpty)
    {
        _isSplitView = enabled;
        LeftResultPane.SetSplitToggleChecked(enabled);

        if (enabled)
        {
            ColResultSplitter.Width = new GridLength(8);
            ColResultRight.MinWidth = 260;
            ColResultRight.Width = new GridLength(1, GridUnitType.Star);
            ColResultLeft.Width = new GridLength(1, GridUnitType.Star);
            SplitterResultSplit.Visibility = Visibility.Visible;
            RightResultPane.Visibility = Visibility.Visible;

            if (RightResultPane.Tabs.Count == 0)
            {
                if (moveLastTabIfEmpty && LeftResultPane.Tabs.Count > 1)
                {
                    var tabToMove = LeftResultPane.Tabs[^1];
                    if (ReferenceEquals(tabToMove, LeftResultPane.ActiveTab))
                        tabToMove = LeftResultPane.Tabs[^2];
                    MoveTabBetweenPanes(tabToMove, fromPane: 0, toPane: 1);
                }
                else
                {
                    var empty = CreateDefaultEmptyTab();
                    empty.PaneIndex = 1;
                    RightResultPane.Tabs.Add(empty);
                    RightResultPane.SwitchActiveTab(empty);
                }
            }
            else if (RightResultPane.ActiveTab == null)
            {
                RightResultPane.SwitchActiveTab(RightResultPane.Tabs[0]);
            }
        }
        else
        {
            var rightTabs = RightResultPane.Tabs.ToList();
            RightResultPane.DetachActiveTab();
            RightResultPane.Tabs.Clear();

            foreach (var t in rightTabs)
            {
                if (t.IsDefaultEmpty && t.Results.Count == 0 && LeftResultPane.Tabs.Count > 0) continue;
                t.PaneIndex = 0;
                LeftResultPane.Tabs.Add(t);
            }

            ColResultSplitter.Width = new GridLength(0);
            ColResultRight.MinWidth = 0;
            ColResultRight.Width = new GridLength(0);
            ColResultLeft.Width = new GridLength(1, GridUnitType.Star);
            SplitterResultSplit.Visibility = Visibility.Collapsed;
            RightResultPane.Visibility = Visibility.Collapsed;
        }
    }

    private void MoveTabBetweenPanes(ResultTabItem tab, int fromPane, int toPane, int? insertIndex = null)
    {
        if (fromPane == toPane) return;

        var srcPane = fromPane == 0 ? LeftResultPane : RightResultPane;
        var dstPane = toPane == 0 ? LeftResultPane : RightResultPane;

        int oldIdx = srcPane.Tabs.IndexOf(tab);
        if (oldIdx < 0) return;

        bool wasSrcActive = ReferenceEquals(tab, srcPane.ActiveTab);
        if (wasSrcActive)
            srcPane.DetachActiveTab();

        srcPane.Tabs.RemoveAt(oldIdx);

        if (dstPane.Tabs.Count == 1 && dstPane.Tabs[0].IsDefaultEmpty && dstPane.Tabs[0].Results.Count == 0)
        {
            dstPane.DetachActiveTab();
            dstPane.Tabs.Clear();
        }

        tab.PaneIndex = toPane;
        int targetIdx = insertIndex.HasValue ? Math.Clamp(insertIndex.Value, 0, dstPane.Tabs.Count) : dstPane.Tabs.Count;
        dstPane.Tabs.Insert(targetIdx, tab);

        if (fromPane == 0)
        {
            if (srcPane.Tabs.Count == 0)
            {
                var fresh = CreateDefaultEmptyTab();
                fresh.PaneIndex = 0;
                srcPane.Tabs.Add(fresh);
                srcPane.SwitchActiveTab(fresh);
            }
            else if (wasSrcActive)
            {
                srcPane.SwitchActiveTab(srcPane.Tabs[Math.Min(oldIdx, srcPane.Tabs.Count - 1)]);
            }
        }
        else
        {
            if (srcPane.Tabs.Count == 0)
                SetSplitView(false, moveLastTabIfEmpty: false);
            else if (wasSrcActive)
                srcPane.SwitchActiveTab(srcPane.Tabs[Math.Min(oldIdx, srcPane.Tabs.Count - 1)]);
        }

        if (toPane == 1 && !_isSplitView)
            SetSplitView(true, moveLastTabIfEmpty: false);

        dstPane.SwitchActiveTab(tab);
        SaveTabsSession();
    }

    private void HandleTabPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ResultTabItem tab } fe) return;

        var ownerPane = RightResultPane.Tabs.Contains(tab) ? RightResultPane : LeftResultPane;
        if (e.ChangedButton == MouseButton.Middle)
        {
            e.Handled = true;
            CloseTabInPane(ownerPane, tab, skipSavePrompt: false, allowNoToAll: false, out _);
            return;
        }

        if (e.ChangedButton != MouseButton.Left) return;

        DependencyObject? dep = e.OriginalSource as DependencyObject;
        while (dep != null && !ReferenceEquals(dep, sender))
        {
            if (dep is Button) return;
            dep = VisualTreeHelper.GetParent(dep);
        }

        _draggingSourcePane = ownerPane.PaneIndex;
        _draggingTab = tab;
        _draggingTabElement = fe;
        _tabDragStartPoint = e.GetPosition(ResultSplitGrid);
        _tabDragOffsetInItem = e.GetPosition(fe);
        _isDraggingTab = false;
    }

    private void HandleTabPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingTab == null || e.LeftButton != MouseButtonState.Pressed) return;

        Point posInSplit = e.GetPosition(ResultSplitGrid);
        if (!_isDraggingTab)
        {
            double dx = Math.Abs(posInSplit.X - _tabDragStartPoint.X);
            double dy = Math.Abs(posInSplit.Y - _tabDragStartPoint.Y);
            if (dx < SystemParameters.MinimumHorizontalDragDistance &&
                dy < SystemParameters.MinimumVerticalDragDistance)
                return;

            _isDraggingTab = true;
            if (sender is UIElement el) el.CaptureMouse();

            TabDragGhostText.Text = _draggingTab.Title;
            TabDragGhost.Width = _draggingTabElement?.ActualWidth is > 60 and double w ? w : 150;
            TabDragGhost.Visibility = Visibility.Visible;
            if (_draggingTabElement != null) _draggingTabElement.Opacity = 0.28;
        }

        Canvas.SetLeft(TabDragGhost, Math.Clamp(posInSplit.X - _tabDragOffsetInItem.X, 0, Math.Max(0, ResultSplitGrid.ActualWidth - TabDragGhost.Width)));
        Canvas.SetTop(TabDragGhost, Math.Clamp(posInSplit.Y - _tabDragOffsetInItem.Y, 0, Math.Max(0, ResultSplitGrid.ActualHeight - 32)));

        int targetPane = DetectDropTargetPane(posInSplit);
        UpdateDropHighlights(targetPane);

        if (targetPane == _draggingSourcePane)
        {
            var pane = _draggingSourcePane == 0 ? LeftResultPane : RightResultPane;
            var listBox = pane.TabListBox;
            var tabs = pane.Tabs;
            Point posInList = e.GetPosition(listBox);
            int oldIdx = tabs.IndexOf(_draggingTab);
            if (oldIdx >= 0)
            {
                for (int i = 0; i < tabs.Count; i++)
                {
                    if (i == oldIdx) continue;
                    if (listBox.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container) continue;
                    Point tl = container.TranslatePoint(new Point(0, 0), listBox);
                    double midX = tl.X + container.ActualWidth / 2.0;
                    if ((i > oldIdx && posInList.X > midX) || (i < oldIdx && posInList.X < midX))
                    {
                        pane.SuppressTabSelectionChanged(true);
                        try
                        {
                            tabs.Move(oldIdx, i);
                            listBox.SelectedItem = _draggingTab;
                        }
                        finally { pane.SuppressTabSelectionChanged(false); }
                        break;
                    }
                }
            }
        }
    }

    private void HandleTabPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingTab && _draggingTab != null)
        {
            if (sender is UIElement el && el.IsMouseCaptured)
                el.ReleaseMouseCapture();

            Point posInSplit = e.GetPosition(ResultSplitGrid);
            int targetPane = DetectDropTargetPane(posInSplit);

            TabDragGhost.Visibility = Visibility.Collapsed;
            HideDropHighlights();
            if (_draggingTabElement != null) _draggingTabElement.Opacity = 1.0;

            if (targetPane != _draggingSourcePane)
                MoveTabBetweenPanes(_draggingTab, _draggingSourcePane, targetPane);
            else
                SaveTabsSession();
        }
        else if (_draggingTabElement != null)
        {
            _draggingTabElement.Opacity = 1.0;
        }

        _draggingTab = null;
        _draggingTabElement = null;
        _isDraggingTab = false;
    }

    private int DetectDropTargetPane(Point posInSplit)
    {
        double w = ResultSplitGrid.ActualWidth;
        if (w <= 0) return _draggingSourcePane;

        if (_isSplitView)
        {
            double splitX = LeftResultPane.ActualWidth + 4;
            return posInSplit.X >= splitX ? 1 : 0;
        }

        if (posInSplit.Y > 65 && posInSplit.X > w * 0.52 && LeftResultPane.Tabs.Count > 1)
            return 1;

        return 0;
    }

    private void UpdateDropHighlights(int targetPane)
    {
        HideDropHighlights();
        if (targetPane == _draggingSourcePane) return;

        if (targetPane == 1)
        {
            if (_isSplitView)
            {
                DropHighlightRight.Visibility = Visibility.Visible;
            }
            else
            {
                DropHighlightRightPreview.Width = ResultSplitGrid.ActualWidth * 0.48;
                DropHighlightRightPreview.Visibility = Visibility.Visible;
            }
        }
        else
        {
            DropHighlightLeft.Visibility = Visibility.Visible;
        }
    }

    private void HideDropHighlights()
    {
        DropHighlightLeft.Visibility = Visibility.Collapsed;
        DropHighlightRight.Visibility = Visibility.Collapsed;
        DropHighlightRightPreview.Visibility = Visibility.Collapsed;
    }
}

