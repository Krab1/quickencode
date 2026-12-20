using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace QuickEncode;

/// <summary>A view of the queue. Made when it is to be seen, closed for good by the X: the queue lives on.</summary>
internal partial class MainWindow : Window
{
    private readonly EncodeQueue _queue;
    private readonly Func<string?> _findFfmpeg;
    private readonly Func<EncodeRequest, bool> _submit;
    private readonly Thumbnails _thumbnails;
    private bool _canEncode;
    private Job? _shown; // scrolled to
    private readonly Action<string[]> _add;
    private readonly Action<string, Action?> _openCut;
    private readonly Func<SingleDrop> _getDrop;
    private readonly Action<SingleDrop> _setDrop;

    public MainWindow(EncodeQueue queue, Preset preset, Func<string?> findFfmpeg, Action<string[]> add,
        Func<EncodeRequest, bool> submit, Action<Preset> presetChosen, Action<SettingsPage?> openSettings,
        Action<string, Action?> openCut, Func<SingleDrop> getDrop, Action<SingleDrop> setDrop)
    {
        (_queue, _findFfmpeg, _submit) = (queue, findFfmpeg, submit);
        (_add, _openCut, _getDrop, _setDrop) = (add, openCut, getDrop, setDrop);
        _thumbnails = new Thumbnails(findFfmpeg);
        InitializeComponent();
        List.ItemsSource = queue.Jobs;

        var presets = new ContextMenu { PlacementTarget = PresetChip, Placement = PlacementMode.Top };
        presets.Resources[SystemParameters.MenuPopupAnimationKey] = PopupAnimation.Fade;
        void Choose(Verb verb)
        {
            PresetText.Text = $"{verb.Name} · {verb.Codec}";
            System.Windows.Automation.AutomationProperties.SetName(PresetChip, "Preset: " + PresetText.Text);
            foreach (MenuItem item in presets.Items) item.IsChecked = (Verb)item.Tag == verb;
        }
        foreach (var verb in Verbs.All)
        {
            var item = new MenuItem { Header = $"{verb.Name} · {verb.Codec}", Tag = verb };
            item.Click += (_, _) =>
            {
                Choose(verb);
                presetChosen(verb.Preset);
            };
            presets.Items.Add(item);
        }
        Choose(Verbs.All.FirstOrDefault(v => v.Preset == preset) ?? Verbs.All[0]);
        PresetChip.Click += (_, _) => presets.IsOpen = true;

        SettingsButton.Click += (_, _) => openSettings(null);
        ComponentsButton.Click += (_, _) => openSettings(SettingsPage.Components);
        StopButton.Click += (_, _) => queue.CancelAll();
        ClearButton.Click += (_, _) => queue.ClearFinished();
        Microsoft.Win32.OpenFileDialog VideoDialog(string title, bool multiselect) => new()
        {
            Title = title,
            Multiselect = multiselect,
            Filter = $"Videos|{string.Join(';', ShellMenu.Extensions.Append(".ts").Select(extension => "*" + extension))}|All files|*.*",
        };
        AddButton.Click += (_, _) =>
        {
            var dialog = VideoDialog("Add videos", true);
            if (dialog.ShowDialog(this) == true) add(dialog.FileNames);
        };
        CutButton.Click += (_, _) =>
        {
            var dialog = VideoDialog("Choose a video to cut", false);
            if (dialog.ShowDialog(this) == true) openCut(dialog.FileName, null);
        };
        DropEncode.Click += (_, _) => Dropped(SingleDrop.Encode);
        DropCut.Click += (_, _) => Dropped(SingleDrop.Cut);
        DropMenu.Opened += (_, _) =>
        {
            DropDim.Visibility = Visibility.Visible;
            DropEncode.Focus();
        };
        DropMenu.Closed += (_, _) => DropDim.Visibility = Visibility.Collapsed;
        DropMenu.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) DropMenu.IsOpen = false;
        };

        DragEnter += (_, e) =>
        {
            CheckTools(); // it may have been installed meanwhile
            OnDrag(e);
        };
        DragOver += (_, e) => OnDrag(e);
        DragLeave += (_, _) => DragHighlight.Visibility = Visibility.Collapsed;
        Drop += (_, e) =>
        {
            DragHighlight.Visibility = Visibility.Collapsed;
            CheckTools();
            if (!_canEncode || e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
            // One file (not a folder) may be cut first: by the setting, or asked once.
            if (files.Length != 1 || Directory.Exists(files[0]) || _getDrop() == SingleDrop.Encode) add(files);
            else if (_getDrop() == SingleDrop.Cut) openCut(files[0], null);
            else AskDrop(files[0], e.GetPosition(Root));
        };
        Activated += (_, _) => CheckTools();

        // Right-click, Shift+F10 and the menu key; the row's "…" button opens the same menu.
        List.ContextMenu = new ContextMenu();
        List.ContextMenuOpening += (_, e) =>
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is Job job) Fill(List.ContextMenu, job);
            else if (List.SelectedItem is Job selected) Fill(List.ContextMenu, selected);
            else e.Handled = true;
        };
        List.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Delete && List.SelectedItem is Job job) CancelOrRemove(job);
        };

        queue.Changed += Refresh;
        Closed += (_, _) =>
        {
            queue.Changed -= Refresh; // or the queue would keep the window alive
            _thumbnails.Dispose();
        };
        CheckTools();
        Refresh();
    }

    private string _dropped = "";

    // The flyout opens at the drop point, kept inside the window.
    private void AskDrop(string file, Point at)
    {
        _dropped = file;
        DropName.Text = Path.GetFileName(file) + " · 1 video";
        DropEncodeHint.Text = $"{PresetText.Text} · straight to the queue";
        DropAlways.IsChecked = false;
        DropMenu.HorizontalOffset = Math.Max(0, Math.Min(at.X - 150, Root.ActualWidth - 332));
        DropMenu.VerticalOffset = Math.Max(0, Math.Min(at.Y - 40, Root.ActualHeight - 220));
        DropMenu.IsOpen = true;
    }

    private void Dropped(SingleDrop choice)
    {
        DropMenu.IsOpen = false;
        if (DropAlways.IsChecked == true) _setDrop(choice);
        if (choice == SingleDrop.Cut) _openCut(_dropped, null);
        else _add([_dropped]);
    }

    private void CheckTools()
    {
        _canEncode = _findFfmpeg() is not null;
        Warning.Visibility = _canEncode ? Visibility.Collapsed : Visibility.Visible;
        AddButton.IsEnabled = CutButton.IsEnabled = _canEncode;
        EmptyTitle.Text = _canEncode ? "Drop videos here" : "Nothing to drop yet";
        EmptyHint.Text = _canEncode ? "or add them with +, or right-click a video in Explorer" : "Install FFmpeg first.";
    }

    private void Refresh()
    {
        var count = _queue.Jobs.Count;
        Empty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        List.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        CountText.Text = count == 0 ? ""
            : (count == 1 ? "1 video" : $"{count} videos") + (_queue.Current is null ? "" : " · 1 encoding");
        StopButton.IsEnabled = _queue.Busy;
        ClearButton.IsEnabled = _queue.Jobs.Any(job => job.State is RowState.Done or RowState.Failed or RowState.Canceled);
        Overall.Visibility = _queue.Busy ? Visibility.Visible : Visibility.Hidden;
        if (_queue.Current is { } current)
        {
            OverallText.Text = $"{Math.Min(_queue.Finished + 1, _queue.Total)} of {_queue.Total}"
                + (_queue.Eta is { } left ? " · " + QueueProgress.TimeText(left) : "");
            if (current != _shown) List.ScrollIntoView(_shown = current);
        }
        OverallBar.Value = _queue.Fraction;
    }

    private void OnDrag(DragEventArgs e)
    {
        var accept = _canEncode && e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = accept ? DragDropEffects.Copy : DragDropEffects.None;
        DragHighlight.Visibility = accept ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    // Both: a new row is loaded, a recycled one only gets another job.
    private void Picture_Loaded(object sender, RoutedEventArgs e) => ShowPicture((Image)sender);
    private void Picture_Changed(object sender, DependencyPropertyChangedEventArgs e) => ShowPicture((Image)sender);

    private async void ShowPicture(Image image)
    {
        if (image.DataContext is not Job job) return;
        image.Source = null;
        var picture = await _thumbnails.GetAsync(job.FullPath);
        if (image.DataContext == job) image.Source = picture;
    }

    private void Primary_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not Job job) return;
        if (job.State == RowState.Done) ShowInFolder(job);
        else if (job.State is RowState.Failed or RowState.Canceled) Retry(job);
        else CancelOrRemove(job);
    }

    // The new request replaces this row, unless it has started encoding by then.
    private void Cut_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not Job job) return;
        _openCut(job.FullPath, () =>
        {
            if (job.State == RowState.Waiting) _queue.Remove(job);
        });
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        var button = (FrameworkElement)sender;
        if (button.DataContext is not Job job) return;
        List.SelectedItem = job; // keeps the row lit, and its button there, while the menu is open
        // The placement button uses an icon font; menu labels need the queue's text font.
        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom,
            FontFamily = List.FontFamily, FontSize = List.FontSize };
        Fill(menu, job);
        menu.IsOpen = true;
    }

    private void Fill(ContextMenu menu, Job job)
    {
        menu.Items.Clear();
        void Item(string text, Action click)
        {
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => click();
            menu.Items.Add(item);
        }
        Item("Show in folder", () => ShowInFolder(job));
        if (job.State == RowState.Done) Item("Open output", () => Open(job));
        if (job.State is RowState.Failed or RowState.Canceled) Item("Try again", () => Retry(job));
        Item(job.State is RowState.Waiting or RowState.Encoding ? "Cancel this file" : "Remove from list", () => CancelOrRemove(job));
    }

    private void CancelOrRemove(Job job)
    {
        if (job.State is RowState.Waiting or RowState.Encoding) _queue.Cancel(job);
        else _queue.Remove(job);
    }

    private void Retry(Job job)
    {
        if (job.State is RowState.Failed or RowState.Canceled && _submit(job.Request)) _queue.Remove(job);
    }

    // The finished file when there is one, else the source.
    private static void ShowInFolder(Job job) => Start(new ProcessStartInfo(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
        $"/select,\"{job.Output ?? job.FullPath}\"")); // explorer's own syntax; a path can't hold a quote

    private static void Open(Job job)
    {
        if (job.Output is { } output) Start(new ProcessStartInfo(output) { UseShellExecute = true });
    }

    private static void Start(ProcessStartInfo start)
    {
        try { Process.Start(start)?.Dispose(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            Log.Write("open", e); // moved or deleted meanwhile, or nothing opens mp4
            MessageBox.Show(e.Message, "QuickEncode", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
