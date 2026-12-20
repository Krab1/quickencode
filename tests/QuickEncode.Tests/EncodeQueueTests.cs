using System.Threading.Channels;
using QuickEncode;

namespace QuickEncode.Tests;

[TestClass]
public sealed class EncodeQueueTests
{
    private sealed record Call(
        EncodeRequest Request, IProgress<double> Progress, TaskCompletionSource<(Outcome, string)> Result);

    // Stands in for the app's UI thread: the queue's continuations and progress run where they are posted.
    private sealed class Inline : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try { callback(state); }
            finally { SetSynchronizationContext(previous); }
        }
    }

    private readonly Channel<Call> _calls = Channel.CreateUnbounded<Call>();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<string> _failed = [];
    private readonly EncodeQueue _queue;

    public EncodeQueueTests()
    {
        _queue = new EncodeQueue((request, progress, cancel) =>
        {
            var result = new TaskCompletionSource<(Outcome, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
            cancel.Register(() => result.TrySetResult((Outcome.Canceled, "")));
            _calls.Writer.TryWrite(new Call(request, progress, result));
            return result.Task;
        });
        _queue.JobFailed += job => _failed.Add(job.Name);
        _queue.Drained += () => _drained.TrySetResult();
    }

    private static EncodeRequest R(string name) => new($@"C:\v\{name}.mp4", Preset.Small);

    [TestMethod]
    public void Job_ShowsTheCutOnlyWhenThereIsOne()
    {
        var plain = new Job(R("a"));
        Assert.IsNull(plain.CutText);
        Assert.AreEqual(@"C:\v\a.mp4", plain.Detail);
        var cut = new Job(R("b") with { End = TimeSpan.FromSeconds(30) });
        Assert.AreEqual("0:00 – 0:30", cut.CutText);
        Assert.AreEqual("0:00 – 0:30", cut.Detail);
    }

    private void Add(EncodeQueue queue, params EncodeRequest[] requests)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new Inline());
        try { queue.Add(requests); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private Task<Call> Next() => _calls.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    private Task Drained() => _drained.Task.WaitAsync(TimeSpan.FromSeconds(5));

    private RowState[] States() => [.. _queue.Jobs.Select(j => j.State)];

    [TestMethod]
    public async Task RunsOneAtATimeInOrder_CountsAndReports()
    {
        Add(_queue, R("a"), R("b"));
        var a = await Next();
        Assert.AreEqual(R("a"), a.Request);
        Assert.IsTrue(_queue.Busy);
        Assert.AreEqual(2, _queue.Total);
        CollectionAssert.AreEqual(new[] { RowState.Encoding, RowState.Waiting }, States());

        a.Progress.Report(50);
        Assert.AreEqual(50, _queue.Jobs[0].Percent);
        Assert.AreEqual("Encoding 50%", _queue.Jobs[0].Status);
        Assert.AreEqual(0.25, _queue.Fraction);

        a.Result.SetResult((Outcome.Done, @"C:\v\a_small.mp4"));
        var b = await Next();
        Assert.AreEqual(1, _queue.Done);
        Assert.AreEqual("Done: a_small.mp4", _queue.Jobs[0].Status);
        a.Progress.Report(80); // late
        Assert.AreEqual(0, _queue.Jobs[0].Percent);

        b.Result.SetResult((Outcome.Failed, "line one\nline two"));
        await Drained();
        Assert.IsFalse(_queue.Busy);
        Assert.IsNull(_queue.Current);
        Assert.AreEqual(2, _queue.Finished);
        Assert.AreEqual(1, _queue.Failed);
        Assert.AreEqual("Failed: line one line two", _queue.Jobs[1].Status);
        CollectionAssert.AreEqual(new[] { "b.mp4" }, _failed);

        Add(_queue, R("c"));
        Assert.AreEqual(1, _queue.Total, "counters restart with a new run");
        Assert.AreEqual(0, _queue.Failed);
    }

    [TestMethod]
    public async Task SameRequestWaitingOrEncoding_IsNotAddedTwice()
    {
        Add(_queue, R("a"), R("A"), R("b"));
        Add(_queue, R("a"), R("b"), R("b") with { Start = TimeSpan.FromSeconds(1) });
        await Next();
        Assert.HasCount(3, _queue.Jobs);
    }

    [TestMethod]
    public async Task Cancel_OneWaiting_ThenTheCurrent()
    {
        Add(_queue, R("a"), R("b"), R("c"));
        await Next();
        _queue.Cancel(_queue.Jobs[1]);
        Assert.AreEqual(RowState.Canceled, _queue.Jobs[1].State);
        _queue.Cancel(_queue.Jobs[0]);
        var c = await Next();
        Assert.AreEqual(R("c"), c.Request);
        c.Result.SetResult((Outcome.Done, "x"));
        await Drained();
        CollectionAssert.AreEqual(new[] { RowState.Canceled, RowState.Canceled, RowState.Done }, States());
        Assert.AreEqual(3, _queue.Finished);
        Assert.AreEqual(0, _queue.Failed);
    }

    [TestMethod]
    public async Task CancelAll_StopsEverything()
    {
        Add(_queue, R("a"), R("b"), R("c"));
        await Next();
        _queue.CancelAll();
        await Drained();
        CollectionAssert.AreEqual(new[] { RowState.Canceled, RowState.Canceled, RowState.Canceled }, States());
        Assert.AreEqual(3, _queue.Finished);
        Assert.IsFalse(_calls.Reader.TryRead(out _));
    }

    [TestMethod]
    public async Task AThrowingEncode_FailsThatJobOnly()
    {
        Add(_queue, R("a"), R("b"));
        (await Next()).Result.SetException(new InvalidOperationException("boom"));
        var b = await Next();
        Assert.AreEqual("Failed: boom", _queue.Jobs[0].Status);
        b.Result.SetResult((Outcome.Done, "x"));
        await Drained();
        Assert.AreEqual(1, _queue.Done);
        Assert.AreEqual(1, _queue.Failed);
    }

    [TestMethod]
    public async Task RemoveAndClearFinished_LeaveTheCurrentAlone()
    {
        Add(_queue, R("a"), R("b"), R("c"));
        var a = await Next();
        Assert.IsFalse(_queue.Remove(_queue.Jobs[0]), "the one being encoded stays");
        Assert.IsTrue(_queue.Remove(_queue.Jobs[1]));
        Assert.AreEqual(2, _queue.Total);
        a.Result.SetResult((Outcome.Done, "x"));
        await Next();
        _queue.ClearFinished();
        Assert.AreEqual(R("c"), _queue.Jobs.Single().Request);
    }

    [TestMethod]
    public void Unavailable_FailsAtOnce_NothingRuns()
    {
        var queue = new EncodeQueue((_, _, _) => throw new AssertFailedException("must not run"), () => "no tool");
        var (failed, drained) = (0, 0);
        queue.JobFailed += _ => failed++;
        queue.Drained += () => drained++;
        Add(queue, R("a"), R("b"));
        Assert.IsFalse(queue.Busy);
        Assert.AreEqual(0, failed); // no balloon per file
        Assert.AreEqual(1, drained); // one summary for the batch
        Assert.AreEqual(2, queue.Failed);
        Assert.AreEqual(2, queue.Total);
        Assert.AreEqual(2, queue.Finished);
        Assert.AreEqual("Failed: no tool", queue.Jobs[0].Status);
    }
}
