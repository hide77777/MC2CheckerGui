using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using MC2CheckerGui.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MC2CheckerGui.Views;

/// <summary>ログ表示・非同期ファイル書き出し連携・コピー・クリア制御。</summary>
public partial class MainWindow
{
    private async Task LoadPastLogsAsync()
    {
        var lines = await LogFileService.CleanupAndLoadRecentLinesAsync(MaxDisplayLogLines);
        if (_isClosed || lines.Count == 0) return;

        await Dispatcher.InvokeAsync(() =>
        {
            if (_isClosed) return;
            // 既に起動後のログが追記されていた場合は先頭側へ挿入して時系列を維持
            int insertPos = 0;
            for (int i = 0; i < lines.Count; i++)
                _logLines.Insert(insertPos++, new LogLineItem(lines[i]));

            TrimExcessLogLines();
            ScrollLogToEnd();
        });
    }

    private LogLineItem AppendLog(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        var item = new LogLineItem(line);
        _logLines.Add(item);

        TrimExcessLogLines();
        ScrollLogToEnd();
        LogFileService.EnqueueAppendLine(line);
        return item;
    }

    private void UpdateLogSuffix(LogLineItem logItem, string suffix, Func<bool>? isActive = null)
    {
        void Apply()
        {
            if (isActive != null && !isActive()) return;
            string updated = logItem.BaseText + suffix;
            logItem.Text = updated;
            ScrollLogToEnd();

            if (isActive == null)
                LogFileService.EnqueueReplaceLastLine(updated);
        }

        if (Dispatcher.CheckAccess())
            Apply();
        else
            _ = Dispatcher.InvokeAsync(Apply);
    }

    private void TrimExcessLogLines()
    {
        if (_logLines.Count > MaxDisplayLogLines + 300)
        {
            int removeCount = _logLines.Count - MaxDisplayLogLines;
            for (int i = 0; i < removeCount; i++)
                _logLines.RemoveAt(0);
        }
    }

    private void ScrollLogToEnd()
    {
        if (ListLog == null || _logLines.Count == 0) return;

        if (_logScrollViewer == null && VisualTreeHelper.GetChildrenCount(ListLog) > 0)
        {
            if (VisualTreeHelper.GetChild(ListLog, 0) is Decorator dec && dec.Child is ScrollViewer sv)
                _logScrollViewer = sv;
        }

        _logScrollViewer?.ScrollToEnd();
    }

    private void ListLog_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && ListLog.SelectedItems.Count > 0)
        {
            var selectedSet = new HashSet<LogLineItem>(ListLog.SelectedItems.OfType<LogLineItem>());
            var copied = string.Join(Environment.NewLine, _logLines.Where(selectedSet.Contains).Select(x => x.Text));
            if (!string.IsNullOrEmpty(copied))
                Clipboard.SetText(copied);
            e.Handled = true;
        }
    }

    private void BtnClearLog_Click(object sender, RoutedEventArgs e)
    {
        var answer = AppDialog.Show(
            this,
            LocalizationService.Get("Dlg_ClearLogConfirm"),
            LocalizationService.Get("Dlg_ClearLogTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes) return;

        _logLines.Clear();
        LogFileService.EnqueueDeleteAll();
    }

    private static string FormatDownloadSpeed(double speedMbs)
        => speedMbs >= 1.0 ? $"{speedMbs:F2} MB/s" : $"{speedMbs * 1024.0:F1} KB/s";

    private string FormatCompletionLog(string baseMessage, ObservableCollection<MeasureResult>? targetResults = null)
    {
        var list = targetResults ?? LeftResultPane.ActiveResults;
        double totalMb = 0;
        for (int i = 0; i < list.Count; i++) totalMb += list[i].BilledTotalMb ?? 0.0;
        if (totalMb <= 0) return baseMessage;

        return totalMb >= 1024.0
            ? LocalizationService.Format("Log_TotalTrafficGbFmt", baseMessage, totalMb, totalMb / 1024.0)
            : LocalizationService.Format("Log_TotalTrafficMbFmt", baseMessage, totalMb);
    }

    private TelegramConfig? LoadOrPromptTelegramConfig()
    {
        var saved = SettingsService.LoadTelegramConfig();
        if (saved != null) return saved;

        var entered = TelegramSetupDialog.PromptConfig(this);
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
}

