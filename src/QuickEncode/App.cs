using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace QuickEncode;

/// <summary>Composition root: owns the settings, the windows and the tray icon, and decides when to exit.</summary>
internal sealed partial class App : Application
{
    private readonly AppSettings _settings;
    private readonly MainWindow _main;
    private readonly TrayIcon _tray;
    private readonly DispatcherTimer _idle = new() { Interval = TimeSpan.FromSeconds(8) };
    private SettingsWindow? _settingsWindow;
    private bool _resident;

    public App(AppSettings settings, bool resident)
    {
        _settings = settings;
        _resident = resident;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        ApplyTheme();

        _main = new MainWindow { Icon = TrayIcon.WindowIcon() };
        _tray = new TrayIcon(
            Dispatcher,
            () => ThemeChoice.IsDark(_settings.Theme, SystemAppsLight()),
            ShowMain, ShowSettings, () => _ = CheckAsync(byHand: true), _main.RequestExit,
            balloonClicked: () =>
            {
                ShowMain();
                ContinueUpdate(); // the "Click to install" balloon
            });

        // A crash on the UI thread: stop ffmpeg and delete the partial file, then crash as before.
        DispatcherUnhandledException += (_, _) => _main.Abort();
        _main.SettingsRequested += ShowSettings;
        _main.IsVisibleChanged += (_, _) => UpdateIdle();
        _main.QueueChanged += () =>
        {
            _tray.Show(_main.Finished, _main.Total, _main.Fraction, _main.CurrentName, _main.Failed > 0);
            UpdateIdle();
        };
        _main.JobFailed += row =>
        {
            if (!WindowSeen) Notify($"{row.Name}: {row.Status}", warning: true);
        };
        _main.QueueFinished += () =>
        {
            if (WindowSeen || _main.Done + _main.Failed == 0) return;
            Notify(
                _main.Failed == 0 ? $"Finished: {_main.Done} encoded" : $"Finished: {_main.Done} encoded, {_main.Failed} failed",
                warning: _main.Failed > 0);
        };
        _main.ExitReady += Exit_;
        _idle.Tick += (_, _) =>
        {
            _idle.Stop();
            if (CanExit) Exit_();
        };

        // A moved exe would leave a stale Run entry. The registry is not touched when the option is off.
        if (_settings.StartWithWindows)
        {
            try { Autostart.Apply(true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        StartUpdates();
    }

    public CancellationToken ClosingToken => _main.ClosingToken;

    /// <summary>Files from the command line or from a second instance. False: not taken, try again.</summary>
    /// <param name="transient">A one-off run relaunched by the updater: no files, but not "started by hand".</param>
    public bool Receive(
        Preset? preset, IReadOnlyList<string> files, bool trayLaunch = false, bool restarted = false, bool transient = false)
    {
        _idle.Stop();
        if (!_main.TryAdd(preset, files)) return false;
        if (files.Count == 0 && !trayLaunch && !transient) _resident = true; // started by hand: stays until Exit
        if (Lifecycle.ShouldShow(files.Count, trayLaunch, _settings, restarted)) ShowMain();
        UpdateIdle();
        return true;
    }

    /// <summary>A sign-in launch while a right-click instance runs: stay until Exit, show nothing. False: try again.</summary>
    public bool StayResident()
    {
        if (!_main.TryAdd(null, [])) return false; // exiting: the caller takes over
        _resident = true;
        UpdateIdle();
        return true;
    }

    private void Notify(string text, bool warning)
    {
        _tray.Notify(text, warning);
        _idle.Stop();
        _idle.Interval = TimeSpan.FromSeconds(20); // exiting removes the icon, and the balloon with it
        UpdateIdle();
    }

    private bool WindowSeen => _main.IsVisible && _main.WindowState != WindowState.Minimized;

    private bool CanExit => Lifecycle.ShouldExitWhenIdle(
        _resident, _main.Busy || UpdateHoldsExit, _main.IsVisible || _settingsWindow is not null);

    private void UpdateIdle()
    {
        if (!CanExit) _idle.Stop();
        else if (!_idle.IsEnabled) _idle.Start();
    }

    // Not "Exit": that is an Application event.
    private void Exit_()
    {
        _main.StopReceiving(); // from here on the pipe refuses
        if (_boxes > 0)
        {
            // Shutdown can't unwind past an open message box's own loop: it would hang until answered.
            _tray.Dispose();
            Environment.Exit(0);
        }
        Shutdown();
    }

    private void ShowMain() => Bring(_main);

    private static void Bring(Window window)
    {
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    private void ShowSettings()
    {
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(_settings, ApplyTheme, () => CheckAsync(byHand: true)) { Icon = _main.Icon };
            if (_main.IsVisible)
            {
                _settingsWindow.Owner = _main;
                _settingsWindow.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            _settingsWindow.Closed += (_, _) =>
            {
                _settingsWindow = null;
                UpdateIdle();
            };
            UpdateIdle();
        }
        Bring(_settingsWindow);
    }

    // The only place that sets ThemeMode; setting it again switches open windows live.
    private void ApplyTheme() => ThemeMode = _settings.Theme switch
    {
        AppTheme.Light => ThemeMode.Light,
        AppTheme.Dark => ThemeMode.Dark,
        _ => ThemeMode.System,
    };

    private static bool SystemAppsLight()
    {
        try
        {
            return Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is not 0;
        }
        catch (Exception e) when (e is IOException or System.Security.SecurityException) { return true; }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        _main.Abort(); // no time to ask
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _main.StopReceiving();
        _tray.Dispose();
        base.OnExit(e);
    }
}
