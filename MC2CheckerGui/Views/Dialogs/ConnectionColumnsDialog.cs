using MC2CheckerGui.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;

namespace MC2CheckerGui.Views.Dialogs;

/// <summary>コネクション一覧のテーブル列表示・並び順カスタマイズダイアログ。</summary>
public static class ConnectionColumnsDialog
{
    public sealed record ColumnSpec(string Key, string LabelKey);

    private sealed class ColumnChipItem : INotifyPropertyChanged
    {
        private bool _isDraggingSource;

        public ColumnSpec Spec { get; }
        public string DisplayLabel => LocalizationService.Get(Spec.LabelKey);

        public bool IsDraggingSource
        {
            get => _isDraggingSource;
            set
            {
                if (_isDraggingSource == value) return;
                _isDraggingSource = value;
                OnPropertyChanged();
            }
        }

        public ColumnChipItem(ColumnSpec spec) => Spec = spec;

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public static readonly IReadOnlyList<ColumnSpec> AllColumns =
    [
        new("Host", "Conn_Col_Host"),
        new("Close", "Conn_Col_Close"),
        new("RuleDest", "Conn_Col_RuleDest"),
        new("Chains", "Conn_Col_Chains"),
        new("DlSpeed", "Conn_Col_DlSpeed"),
        new("UlSpeed", "Conn_Col_UlSpeed"),
        new("DlTotal", "Conn_Col_DlTotal"),
        new("UlTotal", "Conn_Col_UlTotal"),
        new("Duration", "Conn_Col_Duration"),
        new("Protocol", "Conn_Col_Protocol"),
        new("Type", "Conn_Col_Type"),
        new("Process", "Conn_Col_Process"),
        new("RuleOnly", "Conn_Col_RuleOnly"),
        new("Outbound", "Conn_Col_Outbound"),
        new("SourceIp", "Conn_Col_SourceIp"),
        new("SourcePort", "Conn_Col_SourcePort"),
        new("SourceFull", "Conn_Col_SourceFull"),
        new("SniffHost", "Conn_Col_SniffHost"),
        new("DestIp", "Conn_Col_DestIp"),
        new("DestPort", "Conn_Col_DestPort")
    ];

    public static readonly IReadOnlyList<string> DefaultEnabledKeys =
    [
        "Host", "Close", "RuleDest", "Chains", "DlSpeed", "UlSpeed", "DlTotal", "UlTotal", "Duration"
    ];

    public static List<string>? PromptEdit(Window owner, IReadOnlyList<string> currentEnabledKeys)
    {
        var specMap = AllColumns.ToDictionary(c => c.Key, StringComparer.Ordinal);
        var enabled = new ObservableCollection<ColumnChipItem>(
            currentEnabledKeys.Where(specMap.ContainsKey).Distinct(StringComparer.Ordinal).Select(k => new ColumnChipItem(specMap[k])));
        if (enabled.Count == 0)
        {
            foreach (var k in DefaultEnabledKeys) enabled.Add(new ColumnChipItem(specMap[k]));
        }

        var enabledSet = new HashSet<string>(enabled.Select(c => c.Spec.Key), StringComparer.Ordinal);
        var available = new ObservableCollection<ColumnChipItem>(
            AllColumns.Where(c => !enabledSet.Contains(c.Key)).Select(c => new ColumnChipItem(c)));

        var win = new Window
        {
            Title = LocalizationService.Get("Conn_Dlg_Title"),
            Width = 540,
            Height = 560,
            MinWidth = 460,
            MinHeight = 440,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            Background = AppDialog.BgBrush,
            Foreground = Brushes.White
        };
        AppDialog.AttachDarkWindowChrome(win);

        var outerLayer = new Grid();

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        outerLayer.Children.Add(root);

        var overlayCanvas = new Canvas
        {
            IsHitTestVisible = false,
            ClipToBounds = true
        };
        Panel.SetZIndex(overlayCanvas, 100);
        outerLayer.Children.Add(overlayCanvas);

        // ドロップ挿入位置を示す水平ライン
        var insertIndicator = new Border
        {
            Visibility = Visibility.Collapsed,
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            Background = new SolidColorBrush(Color.FromRgb(0x37, 0x94, 0xFF))
        };
        overlayCanvas.Children.Add(insertIndicator);

        // カーソルに追従する実物ゴーストカード
        var ghostLabel = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var ghostGrid = new Grid();
        ghostGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ghostGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var ghostGrip = new TextBlock
        {
            Text = "=",
            Foreground = new SolidColorBrush(Color.FromRgb(0x66, 0xB2, 0xFF)),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(ghostGrip, 0);
        Grid.SetColumn(ghostLabel, 1);
        ghostGrid.Children.Add(ghostGrip);
        ghostGrid.Children.Add(ghostLabel);

        var dragGhost = new Border
        {
            Visibility = Visibility.Collapsed,
            Background = new SolidColorBrush(Color.FromRgb(0x28, 0x38, 0x4A)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x37, 0x94, 0xFF)),
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 6, 12, 6),
            Opacity = 0.94,
            Child = ghostGrid,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 14,
                ShadowDepth = 4,
                Opacity = 0.65
            }
        };
        overlayCanvas.Children.Add(dragGhost);

        var header = new TextBlock
        {
            Text = LocalizationService.Get("Conn_Dlg_CustomCols"),
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 4)
        };
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var hint = new TextBlock
        {
            Text = LocalizationService.Get("Conn_Dlg_Hint"),
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9E, 0x9E, 0x9E)),
            Margin = new Thickness(0, 0, 0, 10)
        };
        Grid.SetRow(hint, 1);
        root.Children.Add(hint);

        var columnsGrid = new Grid();
        columnsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        columnsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        columnsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(columnsGrid, 2);
        root.Children.Add(columnsGrid);

        var enabledCountBadge = new TextBlock
        {
            Text = enabled.Count.ToString(),
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White
        };
        var availableCountBadge = new TextBlock
        {
            Text = available.Count.ToString(),
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White
        };

        void UpdateBadges()
        {
            enabledCountBadge.Text = enabled.Count.ToString();
            availableCountBadge.Text = available.Count.ToString();
        }

        ColumnChipItem? activeDragItem = null;
        bool dragStartedFromEnabled = false;
        Point dragStartInOuter = default;
        Point dragOffsetInCard = default;
        bool isDraggingNow = false;
        bool? pendingDropToEnabled = null;
        int pendingDropIndex = -1;

        ItemsControl? enabledItemsControl = null;
        ItemsControl? availableItemsControl = null;
        ScrollViewer? enabledScrollViewer = null;
        ScrollViewer? availableScrollViewer = null;
        Border? enabledContainer = null;
        Border? availableContainer = null;

        var defaultBorderBrush = AppDialog.BorderBrushDark;
        var activeDropBorderBrush = new SolidColorBrush(Color.FromRgb(0x37, 0x94, 0xFF));

        void ResetDragVisuals()
        {
            if (activeDragItem != null)
            {
                activeDragItem.IsDraggingSource = false;
                activeDragItem = null;
            }
            isDraggingNow = false;
            pendingDropToEnabled = null;
            pendingDropIndex = -1;
            dragGhost.Visibility = Visibility.Collapsed;
            insertIndicator.Visibility = Visibility.Collapsed;
            if (enabledContainer != null) enabledContainer.BorderBrush = defaultBorderBrush;
            if (availableContainer != null) availableContainer.BorderBrush = defaultBorderBrush;
            if (Mouse.Captured == outerLayer)
                outerLayer.ReleaseMouseCapture();
        }

        void CommitDrop()
        {
            var item = activeDragItem;
            bool? toEnabled = pendingDropToEnabled;
            int insertIdx = pendingDropIndex;
            ResetDragVisuals();

            if (item == null || !toEnabled.HasValue || insertIdx < 0) return;

            var srcCollection = dragStartedFromEnabled ? enabled : available;
            var dstCollection = toEnabled.Value ? enabled : available;

            if (ReferenceEquals(srcCollection, dstCollection))
            {
                int oldIdx = srcCollection.IndexOf(item);
                if (oldIdx < 0) return;
                if (insertIdx > oldIdx) insertIdx--;
                insertIdx = Math.Clamp(insertIdx, 0, srcCollection.Count - 1);
                if (oldIdx != insertIdx)
                    srcCollection.Move(oldIdx, insertIdx);
            }
            else
            {
                if (dragStartedFromEnabled && enabled.Count <= 1) return;
                srcCollection.Remove(item);
                insertIdx = Math.Clamp(insertIdx, 0, dstCollection.Count);
                dstCollection.Insert(insertIdx, item);
                UpdateBadges();
            }
        }

        // ContentElement（Run等）も含めてビジュアルツリー上の祖先要素を安全に検索する
        static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
        {
            while (current != null)
            {
                if (current is T target) return target;
                current = current is Visual or Visual3D
                    ? VisualTreeHelper.GetParent(current)
                    : LogicalTreeHelper.GetParent(current);
            }
            return null;
        }

        Border BuildPane(
            string title,
            TextBlock countBadge,
            ObservableCollection<ColumnChipItem> source,
            bool isEnabledPane,
            out ItemsControl outItemsControl,
            out ScrollViewer outScrollViewer,
            out Border outContainer)
        {
            var paneGrid = new Grid();
            paneGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            paneGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var titleBar = new DockPanel { Margin = new Thickness(2, 0, 2, 6) };
            var titleText = new TextBlock
            {
                Text = title,
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC)),
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(titleText, Dock.Left);
            titleBar.Children.Add(titleText);

            var badgeBorder = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x38)),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(8, 1, 8, 1),
                Child = countBadge
            };
            DockPanel.SetDock(badgeBorder, Dock.Right);
            titleBar.Children.Add(badgeBorder);
            Grid.SetRow(titleBar, 0);
            paneGrid.Children.Add(titleBar);

            var itemsControl = new ItemsControl
            {
                ItemsSource = source
            };
            outItemsControl = itemsControl;

            var normalBg = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2E));
            var normalBorder = new SolidColorBrush(Color.FromRgb(0x3F, 0x3F, 0x46));
            var draggingBorder = new SolidColorBrush(Color.FromRgb(0x37, 0x94, 0xFF));

            var rowStyle = new Style(typeof(Border));
            rowStyle.Setters.Add(new Setter(Border.BackgroundProperty, normalBg));
            rowStyle.Setters.Add(new Setter(Border.BorderBrushProperty, normalBorder));
            rowStyle.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(1)));
            rowStyle.Setters.Add(new Setter(Border.CornerRadiusProperty, new CornerRadius(14)));
            rowStyle.Setters.Add(new Setter(Border.PaddingProperty, new Thickness(12, 6, 10, 6)));
            rowStyle.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0, 0, 0, 5)));
            rowStyle.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.SizeAll));

            var dragTrigger = new DataTrigger
            {
                Binding = new System.Windows.Data.Binding(nameof(ColumnChipItem.IsDraggingSource)),
                Value = true
            };
            dragTrigger.Setters.Add(new Setter(UIElement.OpacityProperty, 0.3));
            dragTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, draggingBorder));
            rowStyle.Triggers.Add(dragTrigger);

            var dataTemplate = new DataTemplate(typeof(ColumnChipItem));
            var rowFactory = new FrameworkElementFactory(typeof(Border));
            rowFactory.SetValue(FrameworkElement.StyleProperty, rowStyle);
            rowFactory.SetValue(FrameworkElement.TagProperty, "ChipCard");

            var innerGridFactory = new FrameworkElementFactory(typeof(Grid));
            var col0 = new FrameworkElementFactory(typeof(ColumnDefinition));
            col0.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
            var col1 = new FrameworkElementFactory(typeof(ColumnDefinition));
            col1.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
            var col2 = new FrameworkElementFactory(typeof(ColumnDefinition));
            col2.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
            innerGridFactory.AppendChild(col0);
            innerGridFactory.AppendChild(col1);
            innerGridFactory.AppendChild(col2);

            var grip = new FrameworkElementFactory(typeof(TextBlock));
            grip.SetValue(TextBlock.TextProperty, "=");
            grip.SetValue(TextBlock.ForegroundProperty, new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)));
            grip.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            grip.SetValue(Grid.ColumnProperty, 0);
            innerGridFactory.AppendChild(grip);

            var labelFactory = new FrameworkElementFactory(typeof(TextBlock));
            labelFactory.SetValue(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            labelFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            labelFactory.SetValue(TextBlock.ForegroundProperty, Brushes.White);
            labelFactory.SetValue(TextBlock.FontSizeProperty, 12.0);
            labelFactory.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(ColumnChipItem.DisplayLabel)));
            labelFactory.SetValue(Grid.ColumnProperty, 1);
            innerGridFactory.AppendChild(labelFactory);

            var actionBtn = new FrameworkElementFactory(typeof(Button));
            actionBtn.SetValue(ContentControl.ContentProperty, isEnabledPane ? "×" : "+");
            actionBtn.SetValue(FrameworkElement.WidthProperty, 20.0);
            actionBtn.SetValue(FrameworkElement.HeightProperty, 20.0);
            actionBtn.SetValue(Control.PaddingProperty, new Thickness(0));
            actionBtn.SetValue(Control.BackgroundProperty, Brushes.Transparent);
            actionBtn.SetValue(Control.BorderThicknessProperty, new Thickness(0));
            actionBtn.SetValue(Control.ForegroundProperty, new SolidColorBrush(Color.FromRgb(0xBB, 0xBB, 0xBB)));
            actionBtn.SetValue(FrameworkElement.CursorProperty, Cursors.Hand);
            actionBtn.SetValue(Grid.ColumnProperty, 2);
            actionBtn.AddHandler(Button.ClickEvent, new RoutedEventHandler((s, e) =>
            {
                e.Handled = true;
                if (s is not Button { DataContext: ColumnChipItem chip }) return;
                if (isEnabledPane)
                {
                    if (enabled.Count <= 1) return;
                    enabled.Remove(chip);
                    available.Add(chip);
                }
                else
                {
                    available.Remove(chip);
                    enabled.Add(chip);
                }
                UpdateBadges();
            }));
            innerGridFactory.AppendChild(actionBtn);

            rowFactory.AppendChild(innerGridFactory);
            dataTemplate.VisualTree = rowFactory;
            itemsControl.ItemTemplate = dataTemplate;

            itemsControl.PreviewMouseLeftButtonDown += (_, e) =>
            {
                var orig = e.OriginalSource as DependencyObject;
                // + / × ボタンのクリック時はドラッグを開始しない
                if (FindAncestor<Button>(orig) != null) return;

                var cardBorder = FindAncestor<Border>(orig);
                while (cardBorder != null && cardBorder.Tag as string != "ChipCard")
                    cardBorder = FindAncestor<Border>(VisualTreeHelper.GetParent(cardBorder));

                if (cardBorder?.DataContext is ColumnChipItem chip)
                {
                    activeDragItem = chip;
                    dragStartedFromEnabled = isEnabledPane;
                    dragStartInOuter = e.GetPosition(outerLayer);
                    dragOffsetInCard = e.GetPosition(cardBorder);
                    dragGhost.Width = cardBorder.ActualWidth > 0 ? cardBorder.ActualWidth : 210;
                    dragGhost.Height = cardBorder.ActualHeight > 0 ? cardBorder.ActualHeight : 30;
                    e.Handled = true;
                }
            };

            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = itemsControl
            };
            outScrollViewer = scroll;

            var container = new Border
            {
                Background = isEnabledPane
                    ? new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x1B))
                    : AppDialog.PanelBrush,
                BorderBrush = defaultBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8),
                Child = scroll
            };
            outContainer = container;
            Grid.SetRow(container, 1);
            paneGrid.Children.Add(container);

            var outer = new Grid();
            outer.Children.Add(paneGrid);
            return new Border { Child = outer };
        }

        var leftPane = BuildPane(LocalizationService.Get("Conn_Dlg_Enabled"), enabledCountBadge, enabled, true, out enabledItemsControl, out enabledScrollViewer, out enabledContainer);
        Grid.SetColumn(leftPane, 0);
        columnsGrid.Children.Add(leftPane);

        var rightPane = BuildPane(LocalizationService.Get("Conn_Dlg_Available"), availableCountBadge, available, false, out availableItemsControl, out availableScrollViewer, out availableContainer);
        Grid.SetColumn(rightPane, 2);
        columnsGrid.Children.Add(rightPane);

        outerLayer.PreviewMouseMove += (_, e) =>
        {
            if (activeDragItem == null) return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                CommitDrop();
                return;
            }

            Point pos = e.GetPosition(outerLayer);
            if (!isDraggingNow)
            {
                if (Math.Abs(pos.X - dragStartInOuter.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(pos.Y - dragStartInOuter.Y) < SystemParameters.MinimumVerticalDragDistance)
                    return;

                isDraggingNow = true;
                activeDragItem.IsDraggingSource = true;
                ghostLabel.Text = activeDragItem.DisplayLabel;
                dragGhost.Visibility = Visibility.Visible;
                outerLayer.CaptureMouse();
            }

            Canvas.SetLeft(dragGhost, pos.X - dragOffsetInCard.X);
            Canvas.SetTop(dragGhost, pos.Y - dragOffsetInCard.Y);

            if (enabledContainer == null || availableContainer == null ||
                enabledItemsControl == null || availableItemsControl == null ||
                enabledScrollViewer == null || availableScrollViewer == null)
                return;

            Point leftTopLeft = enabledContainer.TranslatePoint(new Point(0, 0), outerLayer);
            Point rightTopLeft = availableContainer.TranslatePoint(new Point(0, 0), outerLayer);

            bool overLeft = pos.X >= leftTopLeft.X && pos.X <= leftTopLeft.X + enabledContainer.ActualWidth &&
                            pos.Y >= leftTopLeft.Y && pos.Y <= leftTopLeft.Y + enabledContainer.ActualHeight;
            bool overRight = pos.X >= rightTopLeft.X && pos.X <= rightTopLeft.X + availableContainer.ActualWidth &&
                             pos.Y >= rightTopLeft.Y && pos.Y <= rightTopLeft.Y + availableContainer.ActualHeight;

            enabledContainer.BorderBrush = overLeft ? activeDropBorderBrush : defaultBorderBrush;
            availableContainer.BorderBrush = overRight ? activeDropBorderBrush : defaultBorderBrush;

            if (!overLeft && !overRight)
            {
                pendingDropToEnabled = null;
                pendingDropIndex = -1;
                insertIndicator.Visibility = Visibility.Collapsed;
                return;
            }

            var targetItemsControl = overLeft ? enabledItemsControl : availableItemsControl;
            var targetCollection = overLeft ? enabled : available;
            var targetContainer = overLeft ? enabledContainer : availableContainer;
            var targetScroll = overLeft ? enabledScrollViewer : availableScrollViewer;

            // 上下端付近（28px以内）なら自動スクロール
            Point posInScroll = e.GetPosition(targetScroll);
            if (posInScroll.Y < 28)
                targetScroll.ScrollToVerticalOffset(Math.Max(0, targetScroll.VerticalOffset - 10));
            else if (posInScroll.Y > targetScroll.ActualHeight - 28)
                targetScroll.ScrollToVerticalOffset(targetScroll.VerticalOffset + 10);

            // 挿入インデックスとインジケーターY座標を算出
            int insertIdx = targetCollection.Count;
            double indicatorYInOuter = targetContainer.TranslatePoint(new Point(0, 8), outerLayer).Y;

            for (int i = 0; i < targetCollection.Count; i++)
            {
                if (targetItemsControl.ItemContainerGenerator.ContainerFromIndex(i) is FrameworkElement el)
                {
                    Point elTopInOuter = el.TranslatePoint(new Point(0, 0), outerLayer);
                    double midY = elTopInOuter.Y + el.ActualHeight * 0.5;
                    if (pos.Y < midY)
                    {
                        insertIdx = i;
                        indicatorYInOuter = elTopInOuter.Y - 3;
                        break;
                    }
                    indicatorYInOuter = elTopInOuter.Y + el.ActualHeight - 1;
                }
            }

            pendingDropToEnabled = overLeft;
            pendingDropIndex = insertIdx;

            Point containerPos = targetContainer.TranslatePoint(new Point(0, 0), outerLayer);
            double clampedY = Math.Clamp(indicatorYInOuter, containerPos.Y + 6, containerPos.Y + targetContainer.ActualHeight - 8);
            insertIndicator.Width = Math.Max(40, targetContainer.ActualWidth - 24);
            Canvas.SetLeft(insertIndicator, containerPos.X + 10);
            Canvas.SetTop(insertIndicator, clampedY);
            insertIndicator.Visibility = Visibility.Visible;
        };

        outerLayer.PreviewMouseLeftButtonUp += (_, _) =>
        {
            if (isDraggingNow)
                CommitDrop();
            else
                ResetDragVisuals();
        };

        outerLayer.LostMouseCapture += (_, _) =>
        {
            if (activeDragItem != null)
                ResetDragVisuals();
        };

        var btnPanel = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var btnReset = new Button
        {
            Content = LocalizationService.Get("Conn_Dlg_Reset"),
            Padding = new Thickness(12, 0, 12, 0),
            Height = 28
        };
        btnReset.Click += (_, _) =>
        {
            enabled.Clear();
            available.Clear();
            var defSet = new HashSet<string>(DefaultEnabledKeys, StringComparer.Ordinal);
            foreach (var k in DefaultEnabledKeys) enabled.Add(new ColumnChipItem(specMap[k]));
            foreach (var c in AllColumns.Where(c => !defSet.Contains(c.Key))) available.Add(new ColumnChipItem(c));
            UpdateBadges();
        };
        DockPanel.SetDock(btnReset, Dock.Left);
        btnPanel.Children.Add(btnReset);

        var rightBtns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var btnSave = new Button
        {
            Content = LocalizationService.Get("Conn_Dlg_Save"),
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

        List<string>? result = null;
        btnSave.Click += (_, _) =>
        {
            result = enabled.Select(c => c.Spec.Key).ToList();
            win.DialogResult = true;
            win.Close();
        };

        rightBtns.Children.Add(btnSave);
        rightBtns.Children.Add(btnCancel);
        btnPanel.Children.Add(rightBtns);

        Grid.SetRow(btnPanel, 3);
        root.Children.Add(btnPanel);

        win.Content = outerLayer;
        return win.ShowDialog() == true ? result : null;
    }
}