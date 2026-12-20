using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;

namespace QuickEncode;

internal enum RowState { Waiting, Encoding, Done, Failed, Canceled }

internal sealed class JobRow(string path, Preset preset) : INotifyPropertyChanged
{
    public string FullPath { get; } = path;
    public string Name { get; } = System.IO.Path.GetFileName(path) is { Length: > 0 } name ? name : path;
    public Preset Preset { get; } = preset;
    public RowState State { get; private set; } = RowState.Waiting;
    public string Status { get; private set; } = "Waiting";
    public string Detail { get; private set; } = path;
    public double Percent { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public override string ToString() => $"{Name}, {Status}"; // what a screen reader calls the row

    public void Set(RowState state, string status, string? detail = null, double percent = 0)
    {
        (State, Status, Detail, Percent) = (state, status, detail ?? FullPath, percent);
        PropertyChanged?.Invoke(this, new(null)); // all properties
    }
}

/// <summary>The window and the encode queue. It outlives being closed: closing only hides it.</summary>
internal partial class MainWindow : Window
{
    private sealed record Job(string Path, Preset Preset, JobRow Row);

    private readonly Encoder? _encoder;
    private readonly ObservableCollection<JobRow> _rows = [];
    private readonly Queue<Job> _pending = new();
    private Job? _current;
    private CancellationTokenSource _cancel = new();
    private Task _encoding = Task.CompletedTask;
    private bool _running;
    private bool _closing;
    private bool _asking;
    private readonly CancellationTokenSource _closingSource = new();
    private double _percent; // of the current file

    public MainWindow()
    {
        _encoder = FfmpegLocator.Find() is { } tools ? new Encoder(tools.Ffmpeg, tools.Ffprobe) : null;

        InitializeComponent();
        Warning.Visibility = _encoder is null ? Visibility.Visible : Visibility.Collapsed;
        List.ItemsSource = _rows;

        SettingsButton.Click += (_, _) => SettingsRequested?.Invoke();
        CancelButton.Click += (_, _) => CancelAll();
        DragEnter += OnDrag;
        DragOver += OnDrag;
        DragLeave += (_, _) => DragHighlight.Visibility = Visibility.Collapsed;
        Drop += (_, e) =>
        {
            DragHighlight.Visibility = Visibility.Collapsed;
            if (_encoder is not null && e.Data.GetData(DataFormats.FileDrop) is string[] files)
                TryAdd(null, files);
        };
    }

    public event Action? SettingsRequested;
    public event Action? QueueChanged;
    public event Action<JobRow>? JobFailed;
    public event Action? QueueFinished;
    public event Action? ExitReady;

    /// <summary>Canceled as soon as the app is exiting: no more files are taken.</summary>
    public CancellationToken ClosingToken => _closingSource.Token;

    public bool Busy => _running || _asking;
    public int Finished { get; private set; }
    public int Total { get; private set; }
    public int Done { get; private set; }
    public int Failed { get; private set; }
    public string? CurrentName => _current?.Row.Name;
    public double Fraction => QueueProgress.Fraction(Finished, Total, _percent);

    /// <summary>False: not taken, try again.</summary>
    public bool TryAdd(Preset? preset, IReadOnlyList<string> files)
    {
        // Refused while "Stop and exit?" is open: its answer could throw the files away.
        if (_closing || _asking) return false;
        if (files.Count == 0) return true;
        var chosen = preset ?? (Preset)PresetBox.SelectedIndex;
        if (!_running) Finished = Total = Done = Failed = 0;

        foreach (var path in files)
        {
            var duplicate = _pending.Append(_current).Any(job =>
                job is not null && job.Preset == chosen && string.Equals(job.Path, path, StringComparison.OrdinalIgnoreCase));
            if (duplicate) continue;

            var row = new JobRow(path, chosen);
            _rows.Add(row);
            Empty.Visibility = Visibility.Collapsed;
            Queue.Visibility = Visibility.Visible;
            if (_encoder is null)
            {
                row.Set(RowState.Failed, "Failed: ffmpeg not found");
                Failed++;
                QueueChanged?.Invoke();
                JobFailed?.Invoke(row);
                continue;
            }
            _pending.Enqueue(new Job(path, chosen, row));
            Total++;
        }

        if (!_running && _pending.Count > 0) RunQueue();
        else Refresh();
        return true;
    }

    /// <summary>Exit from the tray. ExitReady follows, once nothing is left to clean up.</summary>
    public void RequestExit()
    {
        if (_closing || _asking) return;
        if (_running)
        {
            _asking = true;
            const string question = "Stop and exit?";
            var answer = IsVisible
                ? MessageBox.Show(this, question, Title, MessageBoxButton.YesNo, MessageBoxImage.Question)
                : MessageBox.Show(question, Title, MessageBoxButton.YesNo, MessageBoxImage.Question);
            _asking = false;
            if (answer != MessageBoxResult.Yes)
            {
                Refresh(); // the queue may have finished while the question was open
                return;
            }
            if (_running)
            {
                StopReceiving();
                CancelAll(); // RunQueue raises ExitReady once the partial file is gone
                return;
            }
        }
        StopReceiving();
        ExitReady?.Invoke();
    }

    /// <summary>Windows is shutting down: stop ffmpeg and give the partial file a moment to be deleted.</summary>
    public void Abort()
    {
        var running = _running;
        StopReceiving();
        if (!running) return;
        CancelAll();
        _encoding.Wait(3000);
    }

    public void StopReceiving()
    {
        _closing = true;
        _closingSource.Cancel();
    }

    private async void RunQueue()
    {
        _running = true;
        while (_pending.TryDequeue(out var job))
        {
            _current = job;
            _cancel = new CancellationTokenSource();
            var token = _cancel.Token;
            _percent = 0;
            job.Row.Set(RowState.Encoding, "Encoding 0%");
            List.ScrollIntoView(job.Row);
            Refresh();

            var progress = new Progress<double>(percent =>
            {
                if (_current != job) return; // late report
                _percent = percent;
                job.Row.Set(RowState.Encoding, $"Encoding {percent:0}%", percent: percent);
                Refresh();
            });
            var encoding = Task.Run(() => _encoder!.RunAsync(job.Path, job.Preset, progress, token));
            _encoding = encoding;
            var (outcome, message) = await encoding;

            _current = null;
            _percent = 0;
            Finished++;
            var detail = message.Length > 0 ? message : null;
            switch (outcome)
            {
                case Outcome.Done:
                    Done++;
                    job.Row.Set(RowState.Done, "Done: " + Path.GetFileName(message), detail);
                    break;
                case Outcome.Canceled:
                    job.Row.Set(RowState.Canceled, "Canceled", detail);
                    break;
                default:
                    Failed++;
                    job.Row.Set(RowState.Failed, $"{outcome}: {message.ReplaceLineEndings(" ")}", detail);
                    Refresh();
                    JobFailed?.Invoke(job.Row);
                    break;
            }
        }
        _running = false;
        Refresh();
        if (_closing) ExitReady?.Invoke();
        else QueueFinished?.Invoke();
    }

    private void CancelAll()
    {
        while (_pending.TryDequeue(out var job))
        {
            job.Row.Set(RowState.Canceled, "Canceled");
            Finished++;
        }
        _cancel.Cancel();
    }

    private void Refresh()
    {
        CancelButton.IsEnabled = _running;
        Overall.Visibility = _running ? Visibility.Visible : Visibility.Hidden;
        if (_current is not null)
            OverallText.Text = $"{Math.Min(Finished + 1, Total)} of {Total} · {(int)(Fraction * 100)}%";
        OverallBar.Value = Fraction;
        QueueChanged?.Invoke();
    }

    private void OnDrag(object sender, DragEventArgs e)
    {
        var accept = _encoder is not null && e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = accept ? DragDropEffects.Copy : DragDropEffects.None;
        DragHighlight.Visibility = accept ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // The X only hides to the tray. (While the app shuts down, Cancel is ignored.)
        e.Cancel = true;
        Hide();
        base.OnClosing(e);
    }
}
