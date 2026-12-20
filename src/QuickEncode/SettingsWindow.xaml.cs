using System.Windows;
using System.Windows.Controls;

namespace QuickEncode;

/// <summary>Same order as the window's navigation.</summary>
internal enum SettingsPage { General, Appearance, Explorer, Components, Updates, About }

/// <summary>Every change applies and saves at once.</summary>
internal partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly EncodeQueue _queue;
    private readonly CancellationTokenSource _closed = new();

    public SettingsWindow(
        AppSettings settings, EncodeQueue queue, Action applyTheme, Action toolsChanged, Func<Task> checkNow)
    {
        (_settings, _queue) = (settings, queue);
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height; // small screens scroll

        StartWithWindows.IsChecked = settings.StartWithWindows;
        StartHidden.IsChecked = settings.StartHidden;
        Stealth.IsChecked = settings.Stealth;
        AutoCheck.IsChecked = settings.CheckForUpdates;
        AutoUpdate.IsChecked = settings.AutoInstallUpdates;
        Theme.SelectedIndex = Enum.IsDefined(settings.Theme) ? (int)settings.Theme : 0;
        StartHiddenRow.IsEnabled = settings.StartWithWindows;
        SingleDropChoice.SelectedIndex = Enum.IsDefined(settings.SingleDrop) ? (int)settings.SingleDrop : 0;
        VersionText.Text = "Version " + TrayIcon.Version;
        OwnCopies.IsChecked = settings.FfmpegPath is not null || settings.MpvPath is not null;
        RefreshMenu();
        RefreshPaths();

        Nav.SelectionChanged += (_, _) => ShowSelected();
        Nav.SelectedIndex = 0;

        // Handlers come after the values, so loading doesn't save.
        StartWithWindows.Click += (_, _) =>
        {
            var on = StartWithWindows.IsChecked == true;
            _settings.StartWithWindows = on;
            // Saved first, so a failed save leaves the registry alone; a failed registry write is rolled back.
            if (!Save()) _settings.StartWithWindows = !on;
            else if (!Try(() => Autostart.Apply(on)))
            {
                _settings.StartWithWindows = !on;
                Save();
            }
            StartWithWindows.IsChecked = _settings.StartWithWindows;
            StartHiddenRow.IsEnabled = _settings.StartWithWindows;
        };
        Toggle(StartHidden, on => _settings.StartHidden = on);
        Toggle(Stealth, on => _settings.Stealth = on);
        Toggle(AutoCheck, on => _settings.CheckForUpdates = on);
        Toggle(AutoUpdate, on => _settings.AutoInstallUpdates = on);
        CheckNow.Click += async (_, _) =>
        {
            CheckNow.IsEnabled = false;
            await checkNow();
            CheckNow.IsEnabled = true;
        };
        SingleDropChoice.SelectionChanged += (_, _) =>
        {
            _settings.SingleDrop = (SingleDrop)SingleDropChoice.SelectedIndex;
            Save();
        };
        Theme.SelectionChanged += (_, _) =>
        {
            _settings.Theme = (AppTheme)Theme.SelectedIndex;
            applyTheme();
            Save();
        };
        MenuButton.Click += (_, _) =>
        {
            Try((string)MenuButton.Content == "Add" ? ShellMenu.Add : ShellMenu.Remove);
            RefreshMenu();
        };

        void PathsChanged()
        {
            Save();
            toolsChanged();
            RefreshPaths();
            RefreshTools();
        }
        OwnCopies.Click += (_, _) =>
        {
            if (OwnCopies.IsChecked == true) RefreshPaths(); // nothing changes until a file is picked
            else
            {
                (_settings.FfmpegPath, _settings.MpvPath) = (null, null);
                PathsChanged();
            }
        };
        FfmpegBrowse.Click += (_, _) =>
        {
            if (Browse("ffmpeg.exe", path => ToolLocator.FindFfmpeg(path)?.Ffmpeg,
                "It must be on a local drive, with ffprobe.exe in the same folder.") is not { } path) return;
            _settings.FfmpegPath = path;
            PathsChanged();
        };
        MpvBrowse.Click += (_, _) =>
        {
            if (Browse("mpv.exe", ToolLocator.FindMpv, "It must be on a local drive.") is not { } path) return;
            _settings.MpvPath = path;
            PathsChanged();
        };
        FfmpegAction.Click += (_, _) => Install(ToolLocator.FfmpegPackage, upgrade: (string)FfmpegAction.Content == "Update");
        MpvAction.Click += (_, _) => Install(ToolLocator.MpvPackage, upgrade: (string)MpvAction.Content == "Update");

        Activated += (_, _) => RefreshTools(); // winget may have finished in its console
        queue.Changed += RefreshBusy;
        Closed += (_, _) =>
        {
            queue.Changed -= RefreshBusy;
            _closed.Cancel();
        };
        RefreshBusy();
    }

    public void Show(SettingsPage page) => Nav.SelectedIndex = (int)page;

    private void ShowSelected()
    {
        for (var i = 0; i < Pages.Children.Count; i++)
            Pages.Children[i].Visibility = i == Nav.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        Scroller.ScrollToTop();
        RefreshTools();
    }

    private void RefreshBusy()
    {
        FfmpegAction.IsEnabled = MpvAction.IsEnabled = !_queue.Busy;
        BusyHint.Visibility = _queue.Busy ? Visibility.Visible : Visibility.Collapsed;
    }

    // Looked for only when the page is shown: asking a tool for its version runs it.
    private void RefreshTools()
    {
        if (Nav.SelectedIndex != (int)SettingsPage.Components) return;
        ShowTool(ToolLocator.FindFfmpeg(_settings.FfmpegPath)?.Ffmpeg, FfmpegBadge, FfmpegBadgeText, FfmpegInfo, FfmpegAction);
        ShowTool(ToolLocator.FindMpv(_settings.MpvPath), MpvBadge, MpvBadgeText, MpvInfo, MpvAction);
    }

    private async void ShowTool(string? exe, Border badge, TextBlock badgeText, TextBlock info, Button action)
    {
        badgeText.Text = exe is null ? "Not installed" : "Installed";
        badge.SetResourceReference(Border.BackgroundProperty,
            exe is null ? "SystemFillColorCautionBackgroundBrush" : "SystemFillColorSuccessBackgroundBrush");
        action.Content = exe is null ? "Install" : "Update";
        if (exe is null) action.SetResourceReference(StyleProperty, "AccentButtonStyle");
        else action.ClearValue(StyleProperty);
        action.ToolTip = "Runs winget in a console window";
        System.Windows.Automation.AutomationProperties.SetName(
            action, $"{action.Content} {(action == FfmpegAction ? "FFmpeg" : "mpv")}");
        info.ToolTip = exe;
        if (exe is null)
        {
            info.Text = "Not found on this PC";
            return;
        }
        if (info.Tag as string != exe) info.Text = exe;
        info.Tag = exe;
        if (ToolUpdater.IsRunning) return; // winget may be replacing it: don't start it
        var version = await ToolLocator.VersionAsync(exe, _closed.Token);
        if (info.Tag as string != exe || _closed.IsCancellationRequested) return; // another one by now
        info.Text = version is null ? exe : $"{version.Split('-')[0]}  ·  {exe}"; // "9.0.2-essentials_build-…"
    }

    private void Install(string package, bool upgrade)
    {
        if (ToolUpdater.Run(_queue, upgrade, package)) return;
        MessageBox.Show(this,
            $"winget could not be started. In a terminal, run:\n\nwinget {string.Join(' ', ToolUpdater.Arguments(upgrade, package))}",
            "QuickEncode", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void RefreshPaths()
    {
        OwnRows.Visibility = OwnCopies.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        FfmpegPath.Text = _settings.FfmpegPath ?? "";
        MpvPath.Text = _settings.MpvPath ?? "";
    }

    /// <summary>The picked file, or null when canceled or not usable.</summary>
    private string? Browse(string exe, Func<string, string?> find, string requirement)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Choose " + exe, Filter = $"{exe}|{exe}" };
        if (dialog.ShowDialog(this) != true) return null;
        var path = dialog.FileName;
        // The same rules the app applies when it looks for the tool.
        if (ToolPath.IsValidOverride(path, exe) && string.Equals(find(path), path, StringComparison.OrdinalIgnoreCase))
            return path;
        MessageBox.Show(this, $"This {exe} can't be used.\n\n{requirement}", "QuickEncode",
            MessageBoxButton.OK, MessageBoxImage.Warning);
        return null;
    }

    private void Toggle(CheckBox box, Action<bool> set) => box.Click += (_, _) =>
    {
        set(box.IsChecked == true);
        Save();
    };

    private bool Save() => Try(() => SettingsStore.Save(_settings));

    private bool Try(Action change)
    {
        try
        {
            change();
            return true;
        }
        catch (Exception e)
        {
            Log.Write("settings window", e);
            MessageBox.Show(this, e.Message, "QuickEncode", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private void RefreshMenu()
    {
        bool? installed;
        try { installed = ShellMenu.IsInstalled(); }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            Log.Write("right-click menu", e);
            installed = null; // unknown: Remove will report the error
        }
        MenuState.Text = installed switch { true => "Installed", false => "Not installed", _ => "Unknown" };
        MenuButton.Content = installed == false ? "Add" : "Remove";
        System.Windows.Automation.AutomationProperties.SetName(MenuButton, $"{MenuButton.Content} right-click menu");
    }
}
