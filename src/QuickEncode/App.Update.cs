using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace QuickEncode;

/// <summary>When to look for a new release, ask, and install. Nothing is installed while a queue runs.</summary>
internal sealed partial class App
{
    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private ReleaseInfo? _update; // found; not yet installed or declined
    private bool _askedByHand; // the check that found it was a click
    private bool _approved; // the user said yes
    private bool _checking;
    private bool _checkByHand; // of the check in flight
    private bool _installing; // asking or downloading
    private ReleaseInfo? _offered; // announced by a balloon, no window to ask in
    private int _boxes; // message boxes open

    // An answer that was promised (asked by click, or said yes to) is not lost to the idle exit.
    private bool UpdateHoldsExit => _boxes > 0 || _installing || _approved || (_askedByHand && _update is not null);

    private bool AnyWindowSeen => WindowSeen || _settingsWindow is
        { WindowState: not WindowState.Minimized, Owner: null or { WindowState: not WindowState.Minimized } };

    // A hidden one-off run (stealth right-click) never checks.
    private bool MayCheckByItself => _resident || _main.IsVisible || _settingsWindow is not null;

    private void StartUpdates()
    {
        // The first tick also gives the network time to come up after sign-in.
        _updateTimer.Tick += (_, _) =>
        {
            AutoCheck();
            ContinueUpdate();
        };
        _updateTimer.Start();
        _main.IsVisibleChanged += (_, _) =>
        {
            if (_main.IsVisible) AutoCheck();
        };
        _main.QueueFinished += () =>
        {
            if (WindowSeen) Dispatcher.BeginInvoke(ContinueUpdate);
            else
            {
                _updateTimer.Stop(); // the "Finished" notification gets its time first
                _updateTimer.Start();
            }
        };
    }

    private void AutoCheck()
    {
        if (!_settings.CheckForUpdates || !MayCheckByItself || _update is not null) return;
        if (UpdateLogic.CheckDue(_settings.LastUpdateCheck, DateTimeOffset.UtcNow)) _ = CheckAsync(byHand: false);
    }

    /// <summary>A click always gets an answer; an automatic check says nothing unless there is an update.</summary>
    private async Task CheckAsync(bool byHand)
    {
        if (_installing) // the update in hand is the answer
        {
            if (byHand)
                Notify(_boxes > 0
                    ? "An update question is already open. Answer it first."
                    : $"QuickEncode {_update?.Version} is already being downloaded.", warning: false);
            return;
        }
        _checkByHand |= byHand;
        if (_checking) return;
        _checking = true;
        _settings.LastUpdateCheck = DateTimeOffset.UtcNow;
        try { SettingsStore.Save(_settings); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

        var (status, release) = await Updater.CheckAsync(_main.ClosingToken);

        _checking = false;
        byHand = _checkByHand;
        _checkByHand = false;
        if (_main.ClosingToken.IsCancellationRequested) return;

        if (release is not null && UpdateLogic.IsNewer(release.Version, Updater.Current))
        {
            _update = release;
            _askedByHand = byHand;
            if (byHand && _main.Busy)
                Say($"QuickEncode {release.Version} is available. It will be "
                    + (_settings.AutoInstallUpdates ? "installed" : "offered") + " when encoding finishes.");
            else ContinueUpdate();
        }
        else if (byHand)
        {
            Say(status switch
            {
                CheckStatus.Ok => $"You have the latest version ({Updater.Current}).",
                CheckStatus.NoRelease => "No release has been published yet.",
                CheckStatus.Offline => "Couldn't reach GitHub. Check the connection and try again.",
                CheckStatus.RateLimited => "GitHub is limiting requests from this network. Try again later.",
                _ => "The latest release on GitHub has nothing that can be installed.",
            });
        }
    }

    private async void ContinueUpdate()
    {
        if (_update is not { } release || _installing || _main.Busy || _main.ClosingToken.IsCancellationRequested) return;
        // A one-off run whose window was closed asks nothing; it is about to exit.
        if (!_approved && !_askedByHand && !MayCheckByItself) return;
        if (!_approved && !_askedByHand)
        {
            if (_settings.AutoInstallUpdates)
            {
                if (AnyWindowSeen) return; // no restart under someone's eyes without a yes
            }
            else if (!_main.IsVisible && _settingsWindow is null)
            {
                // No window to ask in: say so once, without holding anything up. Clicking opens the question.
                if (_offered != release)
                {
                    _offered = release;
                    Notify($"QuickEncode {release.Version} is available. Click to install.", warning: false);
                }
                return;
            }
        }

        _installing = true;
        _idle.Stop();
        try
        {
            if (!_approved && (!_settings.AutoInstallUpdates || AnyWindowSeen))
            {
                var answer = Box(
                    $"QuickEncode {release.Version} is available (you have {Updater.Current}).\n\nInstall it now? QuickEncode will restart.",
                    MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes)
                {
                    _update = null;
                    return;
                }
                _approved = true;
            }

            var exe = Environment.ProcessPath!;
            await Updater.DownloadAsync(release, exe, _main.ClosingToken);
            // Files arrived, Exit was chosen or (without a yes) a window opened meanwhile: a later tick
            // or the queue's end brings us back.
            if (_main.Busy || _main.ClosingToken.IsCancellationRequested || (!_approved && AnyWindowSeen)) return;

            // No await from here to the exit: no handoff can slip in, and later ones are refused,
            // so their senders retry until the new instance takes them.
            var hidden = !(_main.IsVisible || _settingsWindow is not null);
            Updater.Install(exe, relaunch: _resident || !hidden, hidden, transient: !_resident);
            _update = null;
            _approved = false;
            Exit_();
        }
        catch (Exception e)
        {
            var tell = (_approved || _askedByHand) && !_main.ClosingToken.IsCancellationRequested;
            _update = null;
            _approved = false;
            if (tell)
            {
                var reason = e is UnauthorizedAccessException && !Updater.CanWriteBeside(Environment.ProcessPath!)
                    ? "QuickEncode can't write to its folder. Move it to a folder you can write to, "
                        + "or download the new version from github.com/Krab1/quickencode/releases."
                    : e.Message;
                Say($"The update failed; the current version keeps running.\n\n{reason}");
            }
        }
        finally
        {
            _installing = false;
            UpdateIdle();
        }
    }

    private void Say(string text) => Box(text, MessageBoxButton.OK, MessageBoxImage.Information);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);

    // Native, for MB_TOPMOST | MB_SETFOREGROUND: we are usually a background process, and a box that opens
    // behind other windows is never answered. It may take the focus while the user is typing, so a stray
    // Enter must mean No. The button, icon and result values match WPF's.
    private MessageBoxResult Box(string text, MessageBoxButton buttons, MessageBoxImage image)
    {
        var owner = _settingsWindow ?? (Window?)(_main.IsVisible ? _main : null);
        if (owner?.Owner is { } parent) Bring(parent);
        if (owner is not null) Bring(owner); // a box owned by a minimized window is invisible
        _boxes++;
        try
        {
            var handle = owner is null ? IntPtr.Zero : new WindowInteropHelper(owner).Handle;
            var type = (uint)buttons | (uint)image | 0x50000; // MB_TOPMOST | MB_SETFOREGROUND
            if (buttons == MessageBoxButton.YesNo) type |= 0x100; // MB_DEFBUTTON2
            return (MessageBoxResult)MessageBoxW(handle, text, "QuickEncode", type);
        }
        finally
        {
            _boxes--;
            UpdateIdle();
        }
    }
}
