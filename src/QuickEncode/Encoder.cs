using System.Text;

namespace QuickEncode;

public enum Outcome { Done, Failed, Skipped, Canceled }

internal sealed class Encoder(string ffmpeg, string ffprobe)
{
    /// <summary>What ffprobe says about the file. Info is null with the reason when it can't be used.</summary>
    public async Task<(ProbeInfo? Info, string Error)> ProbeAsync(string input, CancellationToken cancel)
    {
        var json = new StringBuilder();
        var (code, errors) = await ChildProcess.RunAsync(
            ffprobe, FfmpegArgs.Probe(input), line => json.AppendLine(line), cancel, TimeSpan.FromSeconds(60));
        if (code != 0) return (null, "not readable: " + errors);
        return Probe.Parse(json.ToString()) is { } info ? (info, "") : (null, "no video stream");
    }

    /// <summary>Never throws. Message is the output path when Done, otherwise the reason.</summary>
    public async Task<(Outcome Outcome, string Message)> RunAsync(
        EncodeRequest request, IProgress<double> progress, CancellationToken cancel)
    {
        try
        {
            var input = request.Input;
            // The tools run in their own folder, so a relative path would point somewhere else.
            // The output name is built from the input's folder, so it is absolute too.
            if (!Path.IsPathFullyQualified(input)) return (Outcome.Skipped, "not a full path");
            if (Directory.Exists(input)) return (Outcome.Skipped, "folders are ignored");
            if (!File.Exists(input)) return (Outcome.Skipped, "file not found");

            var (info, error) = await ProbeAsync(input, cancel);
            if (cancel.IsCancellationRequested) return (Outcome.Canceled, "");
            if (info is null) return (Outcome.Skipped, error);

            return await Encode(request, info, progress, cancel);
        }
        catch (Exception e)
        {
            Log.Write("encode", e);
            return (Outcome.Failed, e.Message);
        }
    }

    private async Task<(Outcome, string)> Encode(
        EncodeRequest request, ProbeInfo info, IProgress<double> progress, CancellationToken cancel)
    {
        // Encoded under a random name, so an existing file is never overwritten and a half one never looks finished.
        var temp = Path.Combine(Path.GetDirectoryName(request.Input)!,
            $"qe-{Guid.NewGuid():N}.tmp{OutputNaming.Extension(request.Input, request.Mode)}");
        var duration = FfmpegArgs.Duration(request, info);
        var keep = false; // a finished encode is never deleted
        var leftover = false;
        (Outcome, string) result;

        Task<(int Code, string Errors)> Attempt(double videoScale) => ChildProcess.RunAsync(
            ffmpeg, FfmpegArgs.Build(request, info, temp, videoScale),
            line => { if (Progress.Percent(line, duration) is { } percent) progress.Report(percent); },
            cancel);
        long Size() => new FileInfo(temp) is { Exists: true } file ? file.Length : 0;

        try
        {
            // ponytail: a hard kill (Task Manager) stops ffmpeg with the app but leaves the temp file; upgrade: clean up at next start.
            var run = await Attempt(1);
            if (run.Code == 0 && request.TargetBytes is { } target && Size() is var size && size > target
                && !cancel.IsCancellationRequested
                && await TryDelete(temp)) // -n: ffmpeg won't write over it; if it stays, the first result is published
                run = await Attempt(0.95 * target / size); // once; a second miss is kept

            if (run.Code == 0 && Size() > 0)
            {
                keep = true; // whatever the rename does, ffmpeg finished this file
                try { result = (Outcome.Done, await Publish(temp, request)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.Write("rename", e);
                    result = (Outcome.Failed, $"could not rename the result ({e.Message})\nKept as {temp}");
                }
            }
            else
                result = cancel.IsCancellationRequested
                    ? (Outcome.Canceled, "")
                    : (Outcome.Failed, FfmpegArgs.Reason(run.Errors, run.Code, info));
        }
        finally
        {
            if (!keep) leftover = !await TryDelete(temp);
        }
        return leftover ? (result.Item1, $"{result.Item2}\nPartial file left: {temp}") : result;
    }

    /// <summary>
    /// Renames the finished file to the first free output name. A lock on it (a scanner, the indexer) is waited out
    /// for <paramref name="retryFor"/>; then the IOException or UnauthorizedAccessException is thrown.
    /// </summary>
    internal static async Task<string> Publish(string temp, EncodeRequest request, TimeSpan? retryFor = null)
    {
        var deadline = Environment.TickCount64 + (long)(retryFor ?? TimeSpan.FromSeconds(8)).TotalMilliseconds;
        foreach (var path in OutputNaming.Candidates(request.Input, request.Preset, request.Mode))
            while (!File.Exists(path) && !Directory.Exists(path))
            {
                try
                {
                    File.Move(temp, path); // never overwrites
                    return path;
                }
                // Taken meanwhile: the next name.
                catch (IOException) when (File.Exists(path) || Directory.Exists(path)) { }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && Environment.TickCount64 < deadline)
                {
                    await Task.Delay(250);
                }
            }
        throw new System.Diagnostics.UnreachableException();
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
                if (retry == 3)
                {
                    Log.Write("delete", e);
                    return false;
                }
                await Task.Delay(200);
            }
        }
    }
}
