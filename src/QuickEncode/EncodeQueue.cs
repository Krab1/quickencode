using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;

namespace QuickEncode;

public enum RowState { Waiting, Encoding, Done, Failed, Canceled }

/// <summary>One queued request and how it is doing; what a queue row binds to.</summary>
public sealed class Job(EncodeRequest request) : INotifyPropertyChanged
{
    public EncodeRequest Request { get; } = request;
    public string FullPath => Request.Input;
    public string Name => Path.GetFileName(FullPath) is { Length: > 0 } name ? name : FullPath;
    public string Kind => Request.Mode == OutputMode.InstantCut ? "Instant cut" : Request.Preset.ToString();
    public RowState State { get; private set; } = RowState.Waiting;
    public string Status { get; private set; } = "Waiting";
    public string Detail { get; private set; } = CutLogic.Describe(request);

    /// <summary>"0:12 – 1:54 · crop 16:9 · 1080p"; null when nothing is cut or changed.</summary>
    public string? CutText => CutLogic.Describe(Request) is var text && text != Request.Input ? text : null;
    public double Percent { get; private set; }

    /// <summary>The finished file; null until Done.</summary>
    public string? Output { get; internal set; }
    public long? InputBytes { get; internal set; }
    public long? OutputBytes { get; internal set; }
    public string Sizes => SizeText.Change(InputBytes, OutputBytes);

    /// <summary>Time left while encoding; null until it can be told.</summary>
    public TimeSpan? Eta { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public override string ToString() => $"{Name}, {Status}"; // what a screen reader calls the row

    internal void Set(RowState state, string status, string? detail = null, double percent = 0, TimeSpan? eta = null)
    {
        (State, Status, Detail, Percent, Eta) = (state, status, detail ?? CutLogic.Describe(Request), percent, eta);
        PropertyChanged?.Invoke(this, new(null)); // all properties
    }
}

/// <summary>Encodes one request. If it throws, only that job fails.</summary>
public delegate Task<(Outcome Outcome, string Message)> EncodeFunc(
    EncodeRequest request, IProgress<double> progress, CancellationToken cancel);

/// <summary>
/// Encodes one request at a time. No UI: use it from one thread (the UI's), where its events also arrive.
/// </summary>
/// <param name="unavailable">Why nothing can be encoded right now (the row then fails at once), or null.</param>
/// <param name="sizeOf">A file's size in bytes, or null. Called on the queue's thread.</param>
public sealed class EncodeQueue(EncodeFunc encode, Func<string?>? unavailable = null, Func<string, long?>? sizeOf = null)
{
    private readonly ObservableCollection<Job> _jobs = [];
    private readonly List<Job> _pending = [];
    private CancellationTokenSource? _cancel; // of Current

    /// <summary>Every job in the order added, until removed.</summary>
    public ReadOnlyObservableCollection<Job> Jobs => field ??= new(_jobs);

    public Job? Current { get; private set; }
    public bool Busy { get; private set; }

    // Counters of the current run: they restart when something is added to an idle queue.
    public int Finished { get; private set; }
    public int Total { get; private set; }
    public int Done { get; private set; }
    public int Failed { get; private set; }

    /// <summary>Whole run, 0 to 1.</summary>
    public double Fraction => QueueProgress.Fraction(Finished, Total, Current?.Percent ?? 0);

    /// <summary>Time left for the whole run; null until it can be told.</summary>
    public TimeSpan? Eta => Current is { Eta: { } eta } job
        ? QueueProgress.Remaining(eta, job.Percent, job.InputBytes ?? 0, _pending.Sum(waiting => waiting.InputBytes ?? 0))
        : null;

    /// <summary>The encode in flight, for a caller that must block until it has cleaned up.</summary>
    public Task Encoding { get; private set; } = Task.CompletedTask;

    /// <summary>Jobs, counters or progress changed.</summary>
    public event Action? Changed;
    public event Action<Job>? JobFailed;
    /// <summary>The run ended: nothing is left to encode.</summary>
    public event Action? Drained;

    /// <summary>A request already waiting or encoding is not added again.</summary>
    public void Add(IEnumerable<EncodeRequest> requests)
    {
        if (!Busy) Finished = Total = Done = Failed = 0;
        var refused = false;
        foreach (var request in requests)
        {
            if (_pending.Append(Current).Any(job => job is not null && Same(job.Request, request))) continue;
            var job = new Job(request) { InputBytes = sizeOf?.Invoke(request.Input) };
            _jobs.Add(job);
            Total++;
            if (unavailable?.Invoke() is { } why)
            {
                // Counted as finished, and reported once for the batch (by Drained), not once per file.
                job.Set(RowState.Failed, "Failed: " + why);
                (Finished, Failed, refused) = (Finished + 1, Failed + 1, true);
                continue;
            }
            _pending.Add(job);
        }
        if (!Busy && _pending.Count > 0) Run();
        else
        {
            Changed?.Invoke();
            if (refused && !Busy) Drained?.Invoke(); // otherwise the run in progress reports them when it ends
        }
    }

    private static bool Same(EncodeRequest a, EncodeRequest b) =>
        string.Equals(a.Input, b.Input, StringComparison.OrdinalIgnoreCase) && a with { Input = b.Input } == b;

    /// <summary>Stops the job if it is encoding, drops it from the run if it is waiting.</summary>
    public void Cancel(Job job)
    {
        if (job == Current) _cancel?.Cancel();
        else if (_pending.Remove(job))
        {
            job.Set(RowState.Canceled, "Canceled");
            Finished++;
            Changed?.Invoke();
        }
    }

    public void CancelAll()
    {
        _cancel?.Cancel(); // first: whatever a listener does, ffmpeg is stopped
        foreach (var job in _pending)
        {
            job.Set(RowState.Canceled, "Canceled");
            Finished++;
        }
        _pending.Clear();
        Changed?.Invoke();
    }

    /// <summary>Takes the row off the list. False for the one being encoded: cancel it first.</summary>
    public bool Remove(Job job)
    {
        if (job == Current || !_jobs.Remove(job)) return false;
        if (_pending.Remove(job)) Total--;
        Changed?.Invoke();
        return true;
    }

    /// <summary>Removes the rows that are done, failed or canceled.</summary>
    public void ClearFinished()
    {
        for (var i = _jobs.Count - 1; i >= 0; i--)
            if (_jobs[i] != Current && !_pending.Contains(_jobs[i])) _jobs.RemoveAt(i);
        Changed?.Invoke();
    }

    private async void Run()
    {
        Busy = true;
        try
        {
            while (_pending.Count > 0)
            {
                var job = _pending[0];
                _pending.RemoveAt(0);
                using var cancel = new CancellationTokenSource();
                var token = cancel.Token;
                (Current, _cancel) = (job, cancel);
                job.Set(RowState.Encoding, "Encoding 0%");
                Changed?.Invoke();

                var clock = Stopwatch.StartNew();
                var progress = new Progress<double>(percent =>
                {
                    if (Current != job) return; // late report
                    if (percent < job.Percent) clock.Restart(); // a second pass
                    job.Set(RowState.Encoding, $"Encoding {percent:0}%", percent: percent,
                        eta: QueueProgress.Eta(clock.Elapsed, percent));
                    Changed?.Invoke();
                });

                Outcome outcome;
                string message;
                try
                {
                    var encoding = Task.Run(() => encode(job.Request, progress, token));
                    Encoding = encoding;
                    (outcome, message) = await encoding;
                }
                catch (Exception e)
                {
                    Log.Write("queue", e);
                    (outcome, message) = token.IsCancellationRequested ? (Outcome.Canceled, "") : (Outcome.Failed, e.Message);
                }

                (Current, _cancel) = (null, null);
                Finished++;
                var detail = message.Length > 0 ? message : null;
                switch (outcome)
                {
                    case Outcome.Done:
                        Done++;
                        (job.Output, job.OutputBytes) = (message, sizeOf?.Invoke(message));
                        job.Set(RowState.Done, "Done: " + Path.GetFileName(message), detail);
                        break;
                    case Outcome.Canceled:
                        job.Set(RowState.Canceled, "Canceled", detail);
                        break;
                    default:
                        Failed++;
                        job.Set(RowState.Failed, $"{outcome}: {message.ReplaceLineEndings(" ")}", detail);
                        Changed?.Invoke();
                        JobFailed?.Invoke(job);
                        break;
                }
            }
        }
        finally
        {
            (Current, _cancel) = (null, null);
            Busy = false;
            Changed?.Invoke();
            Drained?.Invoke();
        }
    }
}
