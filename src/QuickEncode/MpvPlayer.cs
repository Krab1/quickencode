using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using System.Threading.Channels;

namespace QuickEncode;

/// <summary>The words mpv and this app say to each other: pure, so they can be tested without mpv.</summary>
internal static class MpvIpc
{
    public const int MaxLine = 64 * 1024;

    public enum Kind { Position, Paused, FileLoaded, Failed }

    /// <summary>What a line from mpv means. Number: seconds (Position); Flag: pause state.</summary>
    public readonly record struct Message(Kind Kind, double Number = 0, bool Flag = false);

    public const int TimePos = 1, Pause = 2;

    /// <summary>
    /// Locked down: no config, scripts, youtube-dl, network, playlists, keys or mouse. The file comes later, over the
    /// pipe, as a full path; the container is named so mpv can't be talked into another demuxer.
    /// </summary>
    public static IReadOnlyList<string> Args(nint wid, string lavfFormat, string pipeName)
    {
        if (!lavfFormat.Split(',').All(f => CutLogic.LavfFormat(f) == f) || lavfFormat.Length == 0)
            throw new ArgumentException("not a container the tools may open", nameof(lavfFormat));
        return
        [
            "--no-config", "--load-scripts=no", "--ytdl=no", "--demuxer=lavf", $"--demuxer-lavf-format={lavfFormat}",
            "--demuxer-lavf-o=protocol_whitelist=file", "--load-unsafe-playlists=no", "--idle=yes", "--keep-open=always",
            "--no-terminal", "--osc=no", "--hwdec=auto", $"--wid={(long)wid}", $@"--input-ipc-server=\\.\pipe\{pipeName}",
            "--input-default-bindings=no", "--input-vo-keyboard=no", "--input-cursor=no", "--pause", "--osd-level=0",
        ];
    }

    /// <summary>One command as one line. Built by the serializer, so no value can break out of its place.</summary>
    public static string Command(int requestId, params object[] command) =>
        JsonSerializer.Serialize(new { command, request_id = requestId }) + "\n";

    public static string SeekMode(bool exact) => exact ? "absolute+exact" : "absolute+keyframes";

    /// <summary>mpv's video-crop: "WxH+X+Y", empty for the whole picture.</summary>
    public static string CropValue(CropRect? c) => c is null ? "" : $"{c.Width}x{c.Height}+{c.X}+{c.Y}";

    /// <summary>
    /// Null for anything that isn't a time-pos or pause change, file-loaded or end-file: replies, other events and
    /// garbage are ignored, never shown. A failed end-file is the only end that matters.
    /// </summary>
    public static Message? Parse(string line)
    {
        if (line.Length is 0 or > MaxLine) return null;
        try
        {
            using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("event", out var name)
                || name.ValueKind != JsonValueKind.String)
                return null;
            switch (name.GetString())
            {
                case "file-loaded":
                    return new Message(Kind.FileLoaded);
                case "end-file":
                    return root.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String
                        && reason.GetString() == "error" ? new Message(Kind.Failed) : null;
                case "property-change":
                    if (!root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out var number)
                        || !root.TryGetProperty("data", out var data))
                        return null;
                    if (number == TimePos && data.ValueKind == JsonValueKind.Number && data.TryGetDouble(out var seconds)
                        && double.IsFinite(seconds))
                        return new Message(Kind.Position, Math.Max(seconds, 0));
                    if (number == Pause && data.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        return new Message(Kind.Paused, Flag: data.GetBoolean());
                    return null;
                default:
                    return null;
            }
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The lines of a stream, split on \n. A line longer than <paramref name="max"/> bytes is dropped whole, up to its
    /// own end, so one huge line can neither fill memory nor be read as several.
    /// </summary>
    public static async IAsyncEnumerable<string> Lines(
        Stream stream, int max, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancel)
    {
        var buffer = new byte[4096];
        var line = new MemoryStream();
        var dropping = false;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancel)) > 0)
        {
            var from = 0;
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] != (byte)'\n') continue;
                if (!dropping && line.Length + (i - from) <= max)
                {
                    line.Write(buffer, from, i - from);
                    yield return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r');
                }
                line.SetLength(0);
                dropping = false;
                from = i + 1;
            }
            if (!dropping && line.Length + (read - from) > max) dropping = true;
            if (dropping) line.SetLength(0);
            else line.Write(buffer, from, read - from);
        }
    }
}

/// <summary>mpv in a hidden child process, drawing into a window of ours, steered over a named pipe.</summary>
internal sealed class MpvPlayer : IVideoPlayer
{
    private readonly string _exe;
    private readonly Dispatcher _ui;
    private readonly CancellationTokenSource _closed = new();
    private readonly Channel<byte[]> _commands = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.Wait
    });
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ChildProcess? _child;
    private NamedPipeClientStream? _pipe;
    private int _request;
    private int _positionQueued; // 1 while a time-pos is on its way to the UI thread
    private double _position;
    private volatile bool _disposed;
    private readonly object _lifecycle = new();
    private int _failed;

    public event Action<TimeSpan>? PositionChanged;
    public event Action<bool>? PausedChanged;
    public event Action<string>? Failed;

    /// <summary>Create it on the UI thread: the events are raised there.</summary>
    public MpvPlayer(string mpvExe, Dispatcher? ui = null)
    {
        _exe = mpvExe;
        _ui = ui ?? Dispatcher.CurrentDispatcher;
    }

    internal int ProcessId { get; private set; }

    /// <summary>For the tests against a real mpv: every line mpv sends, before it is parsed. Background thread.</summary>
    internal Action<string>? RawLine;

    public async Task OpenAsync(nint wid, string file, string lavfFormat, CancellationToken cancel)
    {
        try
        {
            if (!Path.IsPathFullyQualified(file) || !File.Exists(file)) throw new FileNotFoundException("not a file", file);
            var pipeName = $"qe-mpv-{Guid.NewGuid():N}";
            lock (_lifecycle)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                cancel.ThrowIfCancellationRequested();
                if (_child is not null) throw new InvalidOperationException("already opened");
                _child = new ChildProcess(_exe, MpvIpc.Args(wid, lavfFormat, pipeName));
            }
            ProcessId = _child.Id;
            _ = _child.Completion.ContinueWith(t => { _ = t.Exception; Fail("Preview stopped"); }, TaskScheduler.Default);

            using var connecting = CancellationTokenSource.CreateLinkedTokenSource(cancel, _closed.Token);
            var connected = await Connect(pipeName, _child, connecting.Token);
            lock (_lifecycle)
            {
                if (_disposed) { connected.Dispose(); throw new OperationCanceledException(); }
                _pipe = connected;
            }
            _ = Task.Run(ReadLoop);
            _ = Task.Run(WriteLoop);
            Send("observe_property", MpvIpc.TimePos, "time-pos");
            Send("observe_property", MpvIpc.Pause, "pause");
            Send("loadfile", file, "replace");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel, _closed.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await _loaded.Task.WaitAsync(timeout.Token);
        }
        catch (Exception e)
        {
            Dispose(); // an unusable player is not left running
            if (e is OperationCanceledException && !cancel.IsCancellationRequested)
                throw new TimeoutException("The preview did not start", e);
            throw;
        }
    }

    // A native pipe may inherit the token's default owner (e.g. Administrators when elevated).
    // CurrentUserOnly accepts only the user SID. Require our exact child PID in either case.
    internal static bool IsExpectedServer(NamedPipeClientStream pipe, int childId)
    {
        if (!Program.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server) || server != childId)
            return false;
        using var identity = WindowsIdentity.GetCurrent();
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        return owner != null && (owner == identity.User || owner == identity.Owner);
    }

    // mpv creates the pipe a moment after it starts. Only a pipe made by our own child is spoken to.
    private static async Task<NamedPipeClientStream> Connect(string name, ChildProcess child, CancellationToken cancel)
    {
        var giveUp = Environment.TickCount64 + 5000;
        while (true)
        {
            var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            try
            {
                await pipe.ConnectAsync(200, cancel);
                if (!IsExpectedServer(pipe, child.Id))
                {
                    child.Kill();
                    throw new InvalidOperationException("the preview pipe is not mpv's");
                }
                return pipe;
            }
            catch (Exception e) when (e is TimeoutException or IOException)
            {
                pipe.Dispose();
                if (child.Completion.IsCompleted) throw new InvalidOperationException("mpv stopped at start", e);
                if (Environment.TickCount64 > giveUp) throw new TimeoutException("mpv did not open its pipe", e);
                await Task.Delay(50, cancel);
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }
    }

    private async Task ReadLoop()
    {
        try
        {
            await foreach (var line in MpvIpc.Lines(_pipe!, MpvIpc.MaxLine, _closed.Token))
            {
                RawLine?.Invoke(line);
                if (MpvIpc.Parse(line) is { } message) Handle(message);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            // Closed by Dispose, or mpv went away: the same outcome below.
        }
        Fail("Preview stopped");
    }

    private void Handle(MpvIpc.Message message)
    {
        switch (message.Kind)
        {
            case MpvIpc.Kind.FileLoaded:
                _loaded.TrySetResult();
                break;
            case MpvIpc.Kind.Failed:
                if (!_loaded.TrySetException(new InvalidOperationException("mpv can't play this file")))
                    Fail("Can't play this file");
                break;
            case MpvIpc.Kind.Position:
                // At most one update waits for the UI thread; it reads the newest value.
                Volatile.Write(ref _position, message.Number);
                if (Interlocked.Exchange(ref _positionQueued, 1) == 0)
                    Post(() =>
                    {
                        Interlocked.Exchange(ref _positionQueued, 0);
                        PositionChanged?.Invoke(TimeSpan.FromSeconds(Volatile.Read(ref _position)));
                    });
                break;
            case MpvIpc.Kind.Paused:
                Post(() => PausedChanged?.Invoke(message.Flag));
                break;
        }
    }

    private void Post(Action action)
    {
        if (!_disposed) _ui.BeginInvoke(() => { if (!_disposed) action(); });
    }

    private void Fail(string text)
    {
        if (_disposed || Interlocked.Exchange(ref _failed, 1) != 0) return;
        _loaded.TrySetException(new InvalidOperationException(text));
        Post(() => Failed?.Invoke(text));
    }

    internal void Send(params object[] command)
    {
        var line = Encoding.UTF8.GetBytes(MpvIpc.Command(Interlocked.Increment(ref _request), command));
        if (!_disposed && !_commands.Writer.TryWrite(line)) Fail("Preview command queue is full");
    }

    private async Task WriteLoop()
    {
        try
        {
            await foreach (var line in _commands.Reader.ReadAllAsync(_closed.Token))
                await _pipe!.WriteAsync(line, _closed.Token);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        { if (!_disposed) Fail("Preview stopped"); }
    }

    public void SetPaused(bool paused) => Send("set_property", "pause", paused);
    public void Seek(TimeSpan t, bool exact) => Send("seek", Math.Max(t.TotalSeconds, 0), MpvIpc.SeekMode(exact));
    public void Step(bool back) => Send(back ? "frame-back-step" : "frame-step");
    public void SetVolume(int percent0to100) => Send("set_property", "volume", Math.Clamp(percent0to100, 0, 100));
    public void SetCrop(CropRect? crop) => Send("set_property", "video-crop", MpvIpc.CropValue(crop));

    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _closed.Cancel();
        _commands.Writer.TryComplete();
        _loaded.TrySetCanceled();
        _pipe?.Dispose();
        _child?.Dispose(); // kills mpv
    }
}
