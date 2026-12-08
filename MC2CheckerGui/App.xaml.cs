using MC2CheckerGui.Services;
using MC2CheckerGui.Views;
using MC2CheckerGui.Views.Dialogs;
using System;
using System.Windows;
using System.Windows.Threading;

namespace MC2CheckerGui;

/// <summary>アプリケーション起動初期化・未処理例外ガード・終了時フラッシュ。</summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        var savedSettings = SettingsService.LoadAppSettings();
        LocalizationService.SetLanguage(savedSettings?.Language ?? "ja");

        var mainWindow = new MainWindow(savedSettings);
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        LogFileService.FlushOnShutdown();
        base.OnExit(e);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        AppDialog.Show(
            Current?.MainWindow,
            LocalizationService.Format("Log_ExecErrorFmt", e.Exception.Message),
            LocalizationService.Get("Title_Error"),
            MessageBoxButton.OK,
            MessageBoxImage.Error);
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            LogFileService.AppendLineImmediate($"[{DateTime.Now:HH:mm:ss}] [FATAL] {ex}");
    }
}