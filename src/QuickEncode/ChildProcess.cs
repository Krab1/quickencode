using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace QuickEncode;

/// <summary>
/// A hidden tool (ffmpeg, ffprobe, mpv): started by full path, dies with this app, stdout and stderr always drained.
/// </summary>
internal sealed class ChildProcess : IDisposable
{
    private readonly Process _process;

    /// <summary>Ends when the process has: exit code and the last stderr lines.</summary>
    public Task<(int Code, string Errors)> Completion { get; }

    public int Id => _process.Id;

    /// <param name="onOutput">Gets each stdout line, on a background thread.</param>
    public ChildProcess(string exe, IEnumerable<string> args, Action<string>? onOutput = null)
    {
        if (!Path.IsPathFullyQualified(exe)) throw new ArgumentException($"not a full path: {exe}", nameof(exe));
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe), // not the video's folder
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);

        _process = Process.Start(start)!;
        // ponytail: a kill between Start and this call would orphan the tool; upgrade: CreateProcess with the job attribute.
        // Not tied to the app means it could outlive it: fail the job instead.
        if (Job == IntPtr.Zero || !AssignProcessToJobObject(Job, _process.SafeHandle))
        {
            var error = Marshal.GetLastWin32Error();
            Kill();
            _process.Dispose();
            throw new Win32Exception(error, "could not tie the tool to this app");
        }
        Completion = Drain(onOutput);
    }

    private async Task<(int, string)> Drain(Action<string>? onOutput)
    {
        // Both pipes are read at once so the tool can't block on a full one.
        var errors = Task.Run(async () =>
        {
            var last = new Queue<string>();
            while (await _process.StandardError.ReadLineAsync() is { } line)
            {
                last.Enqueue(line);
                if (last.Count > 10) last.Dequeue();
            }
            return string.Join('\n', last);
        });
        try
        {
            while (await _process.StandardOutput.ReadLineAsync() is { } line) onOutput?.Invoke(line);
        }
        catch
        {
            Kill(); // nobody reads it any more
            throw;
        }
        await _process.WaitForExitAsync();
        return (_process.ExitCode, await errors);
    }

    /// <summary>Kills the whole process tree. Harmless once it has ended.</summary>
    public void Kill()
    {
        try { _process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException)
        {
            Log.Write("kill", e);
        }
    }

    public void Dispose()
    {
        if (!Completion.IsCompleted) Kill();
        _process.Dispose();
    }

    /// <summary>
    /// Runs to completion, also when canceled (after killing it). Past <paramref name="limit"/> it is killed too,
    /// and the errors say "timed out".
    /// </summary>
    public static async Task<(int Code, string Errors)> RunAsync(
        string exe, IEnumerable<string> args, Action<string>? onOutput, CancellationToken cancel, TimeSpan? limit = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        if (limit is { } span) timeout.CancelAfter(span);
        using var child = new ChildProcess(exe, args, onOutput);
        using var kill = timeout.Token.Register(child.Kill);
        var (code, errors) = await child.Completion;
        return timeout.IsCancellationRequested && !cancel.IsCancellationRequested ? (code, "timed out") : (code, errors);
    }

    // The tools die with the app however it ends: Windows closes the job's only handle, which kills its processes.
    // Zero when the job could not be set up: no tool is started then.
    private static readonly IntPtr Job = CreateKillOnCloseJob();

    private static IntPtr CreateKillOnCloseJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION; only LimitFlags (offset 16) is set, to KILL_ON_JOB_CLOSE.
        var limits = new byte[IntPtr.Size == 8 ? 144 : 112];
        BitConverter.GetBytes(0x2000).CopyTo(limits, 16);
        if (job != IntPtr.Zero && SetInformationJobObject(job, 9, limits, limits.Length)) return job;
        Log.Write("job", new Win32Exception(Marshal.GetLastWin32Error()));
        return IntPtr.Zero;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, byte[] info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, SafeHandle process);
}
