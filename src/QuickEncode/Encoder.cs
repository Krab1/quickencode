using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace QuickEncode;

internal enum Outcome { Done, Failed, Skipped, Canceled }

internal sealed class Encoder(string ffmpeg, string ffprobe)
{
    /// <summary>Never throws. Message is the output path when Done, otherwise the reason.</summary>
    public async Task<(Outcome Outcome, string Message)> RunAsync(
        string input, Preset preset, IProgress<double> progress, CancellationToken cancel)
    {
        try
        {
            // The tools run in their own folder, so a relative path would point somewhere else.
            // The output name is built from the input's folder, so it is absolute too.
            if (!Path.IsPathFullyQualified(input)) return (Outcome.Skipped, "not a full path");
            if (Directory.Exists(input)) return (Outcome.Skipped, "folders are ignored");
            if (!File.Exists(input)) return (Outcome.Skipped, "file not found");

            var json = new StringBuilder();
            var probe = await Run(
                ffprobe, ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", input],
                line => json.AppendLine(line), cancel);
            if (cancel.IsCancellationRequested) return (Outcome.Canceled, "");
            if (probe.Code != 0) return (Outcome.Skipped, "not readable: " + probe.Errors);
            if (Probe.Parse(json.ToString()) is not { } info) return (Outcome.Skipped, "no video stream");

            return await Encode(input, preset, info, progress, cancel);
        }
        catch (Exception e)
        {
            return (Outcome.Failed, e.Message);
        }
    }

    private async Task<(Outcome, string)> Encode(
        string input, Preset preset, ProbeInfo info, IProgress<double> progress, CancellationToken cancel)
    {
        var output = Reserve(input, preset);
        var success = false;
        (Outcome, string) result;
        var leftover = false;
        try
        {
            // ponytail: a hard kill (Task Manager) stops ffmpeg with the app but leaves the partial file; upgrade: clean up at next start.
            var run = await Run(
                ffmpeg, FfmpegArgs.Build(preset, info, input, output),
                line => { if (Progress.Percent(line, info.Duration) is { } percent) progress.Report(percent); },
                cancel);

            success = run.Code == 0 && new FileInfo(output) is { Exists: true, Length: > 0 };
            result = success ? (Outcome.Done, output)
                : cancel.IsCancellationRequested ? (Outcome.Canceled, "")
                : run.Errors.Contains("No such filter") && info.IsHdr ? (Outcome.Failed, "HDR source: use Small")
                : (Outcome.Failed, run.Errors.Length > 0 ? run.Errors : $"ffmpeg exit code {run.Code}");
        }
        finally
        {
            if (!success) leftover = !await TryDelete(output);
        }
        return leftover ? (result.Item1, $"{result.Item2}\nPartial file left: {output}") : result;
    }

    /// <summary>Claims a free output name by creating it; ffmpeg then overwrites the empty file.</summary>
    private static string Reserve(string input, Preset preset)
    {
        foreach (var path in OutputNaming.Candidates(input, preset))
        {
            try
            {
                new FileStream(path, FileMode.CreateNew).Dispose();
                return path;
            }
            // Only "name is taken" moves on; anything else (read-only folder...) fails the file.
            catch (IOException) when (File.Exists(path)) { }
            catch (UnauthorizedAccessException) when (Directory.Exists(path)) { }
        }
        throw new UnreachableException();
    }

    private static async Task<bool> TryDelete(string path)
    {
        for (var retry = 0; ; retry++)
        {
            try
            {
                File.Delete(path);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (retry == 3) return false;
                await Task.Delay(200);
            }
        }
    }

    /// <summary>Runs a tool to completion (also when canceled, after killing it). Keeps the last stderr lines.</summary>
    private static async Task<(int Code, string Errors)> Run(
        string exe, IEnumerable<string> args, Action<string> onOutput, CancellationToken cancel)
    {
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

        using var process = Process.Start(start)!;
        // ponytail: a kill between Start and this call would orphan the tool; upgrade: CreateProcess with the job attribute.
        AssignProcessToJobObject(Job, process.SafeHandle);
        using var kill = cancel.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException) { }
        });

        // Drained concurrently so the tool can't block on a full stderr pipe.
        var errors = Task.Run(async () =>
        {
            var last = new Queue<string>();
            while (await process.StandardError.ReadLineAsync() is { } line)
            {
                last.Enqueue(line);
                if (last.Count > 10) last.Dequeue();
            }
            return string.Join('\n', last);
        });
        while (await process.StandardOutput.ReadLineAsync() is { } line) onOutput(line);
        await process.WaitForExitAsync();
        return (process.ExitCode, await errors);
    }

    // The tools die with the app however it ends: Windows closes the job's only handle, which kills its processes.
    private static readonly IntPtr Job = CreateKillOnCloseJob();

    private static IntPtr CreateKillOnCloseJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION; only LimitFlags (offset 16) is set, to KILL_ON_JOB_CLOSE.
        var limits = new byte[IntPtr.Size == 8 ? 144 : 112];
        BitConverter.GetBytes(0x2000).CopyTo(limits, 16);
        SetInformationJobObject(job, 9, limits, limits.Length);
        return job;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, byte[] info, int length);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, SafeHandle process);
}
