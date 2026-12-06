using MC2CheckerGui.Helpers;
using MC2CheckerGui.Services;
using System;
using System.Windows;
using System.Windows.Threading;

namespace MC2CheckerGui;

/// <summary>アプリケーション起動初期化および未処理例外ガード。</summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        var saved = SettingsService.LoadAppSettings();
        LocalizationService.SetLanguage(saved?.Language ?? "ja");

        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        WindowCenteredDialog.Show(
            Current?.MainWindow,
            LocalizationService.Format("Log_ExecErrorFmt", e.Exception.Message),
            LocalizationService.Get("Title_Error"),
            MessageBoxButton.OK,
            MessageBoxImage.Error);
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            SettingsService.AppendDailyLogLine($"[{DateTime.Now:HH:mm:ss}] [FATAL] {ex}");
    }
}