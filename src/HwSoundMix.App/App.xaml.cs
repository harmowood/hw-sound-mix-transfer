using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using HwSoundMix.App.Core;
using HwSoundMix.App.Demo;
using HwSoundMix.App.Theme;
using Microsoft.Win32;

namespace HwSoundMix.App;

public partial class App : Application
{
    private DemoRuntime? demoRuntime;
    private AppController? appController;
    private MainWindow? mainWindow;
    private IAppSettingsStore? settingsStore;
    private ThemePreference currentThemePreference = ThemePreference.System;
    private int unhandledExceptionHandled;
    private int shutdownStarted;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        SessionEnding += OnSessionEnding;

        bool isDemo = e.Args.Any(a => string.Equals(a, "--demo", StringComparison.OrdinalIgnoreCase));

        if (isDemo)
        {
            demoRuntime = new DemoRuntime(populateMockLayout: true, autoFeedAudio: true);
            appController = demoRuntime.Controller;
            settingsStore = demoRuntime.SettingsStore;
        }
        else
        {
            appController = new AppController();
            settingsStore = new LocalFileAppSettingsStore();
        }

        currentThemePreference = settingsStore.Load().Theme;
        ThemeManager.Apply(Resources, currentThemePreference);
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;

        mainWindow = new MainWindow(
            appController,
            isDemoMode: isDemo,
            ownsController: false,
            onShutdownRequestedAsync: PerformCleanShutdownAsync,
            settingsStore: settingsStore,
            initialThemePreference: currentThemePreference,
            folderPicker: demoRuntime?.FolderPicker);
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    internal async Task PerformCleanShutdownAsync()
    {
        if (Interlocked.Exchange(ref shutdownStarted, 1) != 0)
            return;

        UnsubscribeSystemEvents();

        AppController? ctrl = appController;
        DemoRuntime? demo = demoRuntime;
        MainWindow? win = mainWindow;
        appController = null;
        demoRuntime = null;

        try
        {
            ctrl?.BeginShutdown();
            ctrl?.StopAll();
        }
        catch { }

        // Wait bounded time (up to 6s) off the UI thread so stops, pending settings saves, and demo cleanup finish without hanging!
        Task disposeTask = Task.Run(() =>
        {
            try { win?.WaitForSettingsSave(TimeSpan.FromMilliseconds(1500)); } catch { }

            if (demo is not null)
            {
                try { demo.Dispose(); } catch { }
            }
            else if (ctrl is not null)
            {
                try { ctrl.Dispose(); } catch { }
            }
        });

        await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromSeconds(6)));
        Shutdown(0);
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        // Windows logoff/shutdown: stop audio and clean up with bounded wait.
        UnsubscribeSystemEvents();
        MainWindow? win = mainWindow;
        mainWindow?.StopPollingForShutdown();
        AppController? ctrl = appController;
        DemoRuntime? demo = demoRuntime;
        appController = null;
        demoRuntime = null;

        try
        {
            ctrl?.BeginShutdown();
            ctrl?.StopAll();
        }
        catch { }
        Task disposeTask = Task.Run(() =>
        {
            try { win?.WaitForSettingsSave(TimeSpan.FromMilliseconds(1000)); } catch { }

            if (demo is not null)
            {
                try { demo.Dispose(); } catch { }
            }
            else if (ctrl is not null)
            {
                try { ctrl.Dispose(); } catch { }
            }
        });
        disposeTask.Wait(TimeSpan.FromSeconds(4));
    }

    private void UnsubscribeSystemEvents()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Accessibility or UserPreferenceCategory.Color)
            Dispatcher.BeginInvoke(HandleSystemPreferenceChanged);
    }

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SystemParameters.HighContrast) or null)
            Dispatcher.BeginInvoke(HandleSystemPreferenceChanged);
    }

    private void HandleSystemPreferenceChanged()
    {
        if (mainWindow is not null)
        {
            mainWindow.HandleSystemPreferenceChanged();
            currentThemePreference = mainWindow.CurrentThemePreference;
        }
        else
        {
            ThemeManager.Apply(Resources, currentThemePreference);
        }
    }

    internal static string FormatUnhandledExceptionMessage(AppSnapshot? snapshot) =>
        snapshot is null || snapshot.IsStopping || snapshot.Mode == AppMode.Error
            ? "画面の処理で予期しないエラーが起きました。停止を要求しました。相手へ音が届いていないか確かめてください。アプリを開き直してください。"
            : "画面の処理で予期しないエラーが起きたため、音声を停止しました。アプリを開き直してください。";

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;

        // Guard against re-entrant dialogs (e.g. repeated 50 ms timer exceptions): stop timer & audio immediately and notify ONCE!
        if (Interlocked.Exchange(ref unhandledExceptionHandled, 1) != 0)
            return;

        mainWindow?.StopPollingForShutdown();
        try
        {
            appController?.BeginShutdown();
            appController?.StopAll();
        }
        catch { }

        AppSnapshot? snap = null;
        try { snap = appController?.GetSnapshot(); } catch { }

        MessageBox.Show(
            FormatUnhandledExceptionMessage(snap),
            "HW Sound Mix & Transfer",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);

        _ = PerformCleanShutdownAsync();
    }
}
