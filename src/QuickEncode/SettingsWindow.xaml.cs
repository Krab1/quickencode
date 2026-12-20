using System.Windows;
using System.Windows.Controls;

namespace QuickEncode;

/// <summary>Every change applies and saves at once.</summary>
internal partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;

    public SettingsWindow(AppSettings settings, Action applyTheme, Func<Task> checkNow)
    {
        _settings = settings;
        InitializeComponent();
        Scroller.MaxHeight = SystemParameters.WorkArea.Height - 48; // small screens scroll

        StartWithWindows.IsChecked = settings.StartWithWindows;
        StartHidden.IsChecked = settings.StartHidden;
        Stealth.IsChecked = settings.Stealth;
        AutoCheck.IsChecked = settings.CheckForUpdates;
        AutoUpdate.IsChecked = settings.AutoInstallUpdates;
        Theme.SelectedIndex = Enum.IsDefined(settings.Theme) ? (int)settings.Theme : 0;
        StartHiddenRow.IsEnabled = settings.StartWithWindows;
        VersionText.Text = TrayIcon.Version;
        RefreshMenu();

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
            installed = null; // unknown: Remove will report the error
        }
        MenuState.Text = installed switch { true => "Installed", false => "Not installed", _ => "Unknown" };
        MenuButton.Content = installed == false ? "Add" : "Remove";
        System.Windows.Automation.AutomationProperties.SetName(MenuButton, $"{MenuButton.Content} right-click menu");
    }
}
