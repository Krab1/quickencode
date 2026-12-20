using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace QuickEncode;

/// <summary>Composition root: owns the settings, the queue, the windows and the tray icon, and decides when to exit.</summary>
internal sealed partial class App : Application
{
    private const string NoFfmpeg = "ffmpeg not found";

    private readonly AppSettings _settings;
    private readonly EncodeQueue _queue;
    private readonly CancellationTokenSource _closing = new(); // canceled: exiting, nothing more is taken
    private readonly TrayIcon _tray;
    private readonly DispatcherTimer _idle = new() { Interval = TimeSpan.FromSeconds(8) };
    private MainWindow? _main; // only while it is open
    private SettingsWindow? _settingsWindow;
    private int _pendingCuts;
    private readonly List<CutWindow> _cuts = []; // open cut windows, one per file
    private volatile FfmpegTools? _tools;
    private bool _resident;
    private bool _asking; // "Stop and exit?" is open

    public App(AppSettings settings, bool resident)
    {
        _settings = settings;
        _resident = resident;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        ApplyTheme();

        _queue = new EncodeQueue(
            (request, progress, cancel) => Tools() is { } tools
                ? new Encoder(tools.Ffmpeg, tools.Ffprobe).RunAsync(request, progress, cancel)
                : Task.FromResult((Outcome.Failed, NoFfmpeg)),
            () => ToolUpdater.FfmpegUpdating ? "FFmpeg is updating" : Tools() is null ? NoFfmpeg : null,
            FileSize);
        _tray = new TrayIcon(
            Dispatcher,
            () => ThemeChoice.IsDark(_settings.Theme, SystemAppsLight()),
            ShowMain, () => ShowSettings(), () => _ = CheckAsync(byHand: true), RequestExit,
            balloonClicked: () =>
            {
                ShowMain();
                ContinueUpdate(); // the "Click to install" balloon
            });

        // A crash on the UI thread: stop ffmpeg and delete the partial file, then crash as before.
        DispatcherUnhandledException += (_, e) =>
        {
            Log.Write("crash", e.Exception);
            Abort();
        };
        _queue.Changed += () =>
        {
            _tray.Show(_queue.Finished, _queue.Total, _queue.Fraction, _queue.Current?.Name, _queue.Failed > 0);
            UpdateIdle();
        };
        _queue.JobFailed += job =>
        {
            if (!WindowSeen) Notify($"{job.Name}: {job.Status}", warning: true);
        };
        _queue.Drained += () =>
        {
            if (_closing.IsCancellationRequested)
            {
                Exit_(); // the partial file is gone
                return;
            }
            if (WindowSeen || _queue.Done + _queue.Failed == 0) return;
            Notify(
                _queue.Failed == 0 ? $"Finished: {_queue.Done} encoded" : $"Finished: {_queue.Done} encoded, {_queue.Failed} failed",
                warning: _queue.Failed > 0);
        };
        _idle.Tick += (_, _) =>
        {
            StopIdle();
            if (CanExit) Exit_();
        };

        // A moved exe would leave a stale Run entry. Touched only when the option is on and the entry is stale.
        if (_settings.StartWithWindows)
        {
            try { Autostart.Refresh(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                Log.Write("autostart", e);
            }
        }
        // An installed menu follows this exe and this version's layout.
        try { ShellMenu.Refresh(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Write("right-click menu", e);
        }
        StartUpdates();
    }

    public CancellationToken ClosingToken => _closing.Token;

    private bool Busy => _queue.Busy || _asking;

    /// <summary>Queues the requests. False: not taken, try again.</summary>
    public bool Submit(IReadOnlyList<EncodeRequest> requests)
    {
        // Refused while "Stop and exit?" is open: its answer could throw them away.
        if (_closing.IsCancellationRequested || _asking) return false;
        if (requests.Count > 0) _queue.Add(requests);
        return true;
    }

    private bool Submit(Preset? preset, IReadOnlyList<string> files) =>
        Submit([.. files.Select(file => new EncodeRequest(file, preset ?? _settings.LastPreset))]);

    /// <summary>Files from the command line or from a second instance. False: not taken, try again.</summary>
    /// <param name="transient">A one-off run relaunched by the updater: no files, but not "started by hand".</param>
    public bool Receive(
        Preset? preset, IReadOnlyList<string> files, bool trayLaunch = false, bool restarted = false, bool transient = false)
    {
        StopIdle();
        if (!Submit(preset, files)) return false;
        if (files.Count == 0 && !trayLaunch && !transient) _resident = true; // started by hand: stays until Exit
        if (Lifecycle.ShouldShow(files.Count, trayLaunch, _settings, restarted)) ShowMain();
        UpdateIdle();
        return true;
    }

    /// <summary>The Explorer "Cut &amp; encode…" verb: opens the cut window for the first file. False: not taken, try again.</summary>
    public bool ReceiveCut(IReadOnlyList<string> files)
    {
        StopIdle();
        if (_closing.IsCancellationRequested || _asking) return false;
        if (files.Count > 0) _ = OpenCut(files[0]);
        UpdateIdle();
        return true;
    }

    /// <param name="submitted">Runs once the window has queued its job.</param>
    private async Task OpenCut(string path, Action? submitted = null)
    {
        _pendingCuts++;
        StopIdle();
        try
        {
            if (FindCut(path) is { } open)
            {
                Bring(open);
                return;
            }
            if (Tools() is not { } tools)
            {
                Say("FFmpeg is not installed. Install it under Settings, Components.");
                return;
            }
            var name = Path.GetFileName(path);
            var (info, error) = await new Encoder(tools.Ffmpeg, tools.Ffprobe).ProbeAsync(path, _closing.Token);
            if (_closing.IsCancellationRequested) return;
            if (FindCut(path) is { } meanwhile) // a second request while this one was being probed
            {
                Bring(meanwhile);
                return;
            }
            if (info is null || CutLogic.LavfFormat(info.FormatName) is null || info.Duration <= TimeSpan.Zero)
            {
                Say($"{name} can't be cut here: " + (info is null ? error : "its format or length isn't supported") + ".");
                return;
            }

            var window = new CutWindow(path, info, FileSize(path) ?? 0, tools.Ffmpeg,
                () => ToolUpdater.IsRunning || Profile.NoMpv || ToolLocator.FindMpv(_settings.MpvPath) is not { } mpv ? null : new MpvPlayer(mpv),
                request =>
                {
                    if (!Submit([request])) return false;
                    submitted?.Invoke();
                    if (!_settings.Stealth) ShowMain();
                    return true;
                },
                InstallMpv);
            window.Closed += (_, _) =>
            {
                _cuts.Remove(window);
                UpdateIdle();
                Dispatcher.InvokeAsync(() => GC.Collect(), DispatcherPriority.ApplicationIdle);
            };
            _cuts.Add(window);
            Bring(window);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Log.Write("cut", e);
            Say($"{Path.GetFileName(path)} can't be cut here: {e.Message}");
        }
        finally
        {
            _pendingCuts--;
            UpdateIdle();
        }
    }

    private CutWindow? FindCut(string path) =>
        _cuts.FirstOrDefault(cut => string.Equals(cut.FilePath, path, StringComparison.OrdinalIgnoreCase));

    private void InstallMpv()
    {
        if (ToolUpdater.Run(_queue, false, ToolLocator.MpvPackage)) return;
        Say($"winget could not be started. In a terminal, run:\n\nwinget {string.Join(' ', ToolUpdater.Arguments(false, ToolLocator.MpvPackage))}");
    }

    /// <summary>A sign-in launch while a right-click instance runs: stay until Exit, show nothing. False: try again.</summary>
    public bool StayResident()
    {
        if (!Submit([])) return false; // exiting: the caller takes over
        _resident = true;
        UpdateIdle();
        return true;
    }

    /// <summary>ffmpeg as found last time, looked for again when it is missing or gone.</summary>
    private FfmpegTools? Tools() =>
        _tools is { } tools && File.Exists(tools.Ffmpeg) && File.Exists(tools.Ffprobe)
            ? tools
            : _tools = ToolLocator.FindFfmpeg(_settings.FfmpegPath);

    // ponytail: asked on the UI thread; a dead network share could stall it for a moment.
    private static long? FileSize(string path)
    {
        try { return new FileInfo(path) is { Exists: true } file ? file.Length : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Security.SecurityException)
        {
            Log.Write("file size", e);
            return null;
        }
    }

    private void Notify(string text, bool warning)
    {
        _tray.Notify(text, warning);
        _idle.Stop();
        _idle.Interval = TimeSpan.FromSeconds(20); // exiting removes the icon, and the balloon with it
        UpdateIdle();
    }

    private bool MainVisible => _main?.IsVisible == true;

    private bool WindowSeen => MainVisible && _main!.WindowState != WindowState.Minimized;

    private bool CanExit => Lifecycle.ShouldExitWhenIdle(
        _resident, Busy || UpdateHoldsExit, MainVisible || _settingsWindow is not null || _cuts.Count > 0 || _pendingCuts > 0);

    private void UpdateIdle()
    {
        if (!CanExit) StopIdle();
        else if (!_idle.IsEnabled) _idle.Start();
    }

    // Also ends a balloon wait: the next idle period is the usual 8 s again.
    private void StopIdle()
    {
        _idle.Stop();
        _idle.Interval = TimeSpan.FromSeconds(8);
    }

    /// <summary>Exit from the tray.</summary>
    private void RequestExit()
    {
        if (_closing.IsCancellationRequested || _asking) return;
        if (_queue.Busy)
        {
            _asking = true;
            const string question = "Stop and exit?";
            var answer = MainVisible
                ? MessageBox.Show(_main!, question, "QuickEncode", MessageBoxButton.YesNo, MessageBoxImage.Question)
                : MessageBox.Show(question, "QuickEncode", MessageBoxButton.YesNo, MessageBoxImage.Question);
            _asking = false;
            if (answer != MessageBoxResult.Yes)
            {
                UpdateIdle(); // the queue may have finished while the question was open
                return;
            }
            if (_queue.Busy)
            {
                _closing.Cancel();
                _queue.CancelAll(); // Drained exits once the partial file is gone
                return;
            }
        }
        Exit_();
    }

    /// <summary>Windows is shutting down, or a crash: stop ffmpeg and give the partial file a moment to be deleted.</summary>
    private void Abort()
    {
        // Idle: nothing to stop, and the session end may still be vetoed: stay usable (a kill takes us anyway).
        // Busy: Drained then exits.
        if (!_queue.Busy) return;
        _closing.Cancel();
        _queue.CancelAll();
        try { _queue.Encoding.Wait(3000); }
        catch (AggregateException e) { Log.Write("abort", e); }
    }

    // Not "Exit": that is an Application event.
    private void Exit_()
    {
        _closing.Cancel(); // from here on the pipe refuses
        if (_boxes > 0)
        {
            // Shutdown can't unwind past an open message box's own loop: it would hang until answered.
            _tray.Dispose();
            Environment.Exit(0);
        }
        Shutdown();
    }

    private void ShowMain()
    {
        if (_main is null)
        {
            var window = new MainWindow(_queue, _settings.LastPreset, () => Tools()?.Ffmpeg,
                files => Submit(null, files), request => Submit([request]), ChoosePreset, ShowSettings,
                (path, submitted) => _ = OpenCut(path, submitted), () => _settings.SingleDrop, ChooseSingleDrop);
            window.IsVisibleChanged += (_, _) =>
            {
                UpdateIdle();
                if (window.IsVisible) AutoCheck();
            };
            // Closing a window closes the ones it owns: Settings stays.
            window.Closing += (_, _) =>
            {
                if (_settingsWindow is not null) _settingsWindow.Owner = null;
            };
            window.Closed += (_, _) =>
            {
                _main = null;
                UpdateIdle();
                // An app idling in the tray allocates nothing, so nothing else would collect the window.
                Dispatcher.InvokeAsync(() => GC.Collect(), DispatcherPriority.ApplicationIdle);
            };
            _main = window;
        }
        Bring(_main);
    }

    private static void Bring(Window window)
    {
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    private void ShowSettings(SettingsPage? page = null)
    {
        _tools = null; // looked for again
        Tools();
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(
                _settings, _queue, ApplyTheme, () => _tools = null, () => CheckAsync(byHand: true));
            if (MainVisible)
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
        if (page is { } wanted) _settingsWindow.Show(wanted);
        Bring(_settingsWindow);
    }

    private void ChoosePreset(Preset preset)
    {
        _settings.LastPreset = preset;
        SaveSettings();
    }

    private void ChooseSingleDrop(SingleDrop choice)
    {
        _settings.SingleDrop = choice;
        SaveSettings();
    }

    private void SaveSettings()
    {
        try { SettingsStore.Save(_settings); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write("save settings", e); }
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
        catch (Exception e) when (e is IOException or System.Security.SecurityException)
        {
            Log.Write("theme", e);
            return true;
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        Abort(); // no time to ask
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _closing.Cancel();
        _tray.Dispose();
        base.OnExit(e);
    }
}
