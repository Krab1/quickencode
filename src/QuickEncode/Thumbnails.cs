using System.Windows.Media.Imaging;

namespace QuickEncode;

/// <summary>Small pictures for the queue's rows. Owned by a window: disposing stops the work and drops them.</summary>
internal sealed class Thumbnails(Func<string?> ffmpeg) : IDisposable
{
    private readonly Dictionary<string, Task<BitmapSource?>> _pictures = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _slots = new(2); // a big drop must not start a hundred ffmpegs
    private readonly CancellationTokenSource _closed = new();

    /// <summary>Call on the UI thread. Null when there is no picture to be had.</summary>
    public Task<BitmapSource?> GetAsync(string video)
    {
        if (_pictures.TryGetValue(video, out var picture)) return picture;
        if (ToolUpdater.FfmpegUpdating || ffmpeg() is not { } exe || !Path.IsPathFullyQualified(video) || !File.Exists(video))
            return Task.FromResult<BitmapSource?>(null); // not remembered: it may work later
        var token = _closed.Token;
        return _pictures[video] = Task.Run(() => Extract(exe, video, token));
    }

    private async Task<BitmapSource?> Extract(string exe, string video, CancellationToken cancel)
    {
        try
        {
            await _slots.WaitAsync(cancel);
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel); // a stuck ffmpeg must free the slot
                limit.CancelAfter(TimeSpan.FromSeconds(15));
                foreach (var second in (int[])[1, 0]) // 0: the video is shorter than a second
                {
                    var file = TempPng();
                    var picture = await GrabAsync(exe, FfmpegArgs.Thumbnail(video, file, second), file, limit.Token);
                    if (picture is not null || limit.IsCancellationRequested) return picture;
                }
                return null;
            }
            finally
            {
                _slots.Release();
            }
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception e)
        {
            Log.Write("thumbnail", e); // the row keeps its placeholder
            return null;
        }
    }

    internal static string TempPng() => Path.Combine(Path.GetTempPath(), $"qe{Profile.Suffix}-{Guid.NewGuid():N}.png");

    /// <summary>
    /// Runs ffmpeg with <paramref name="args"/>, which write one PNG to <paramref name="tempPng"/>, and returns it as a
    /// frozen picture. The file is always deleted. Null when canceled or when nothing came out; never throws.
    /// </summary>
    internal static async Task<BitmapSource?> GrabAsync(
        string ffmpeg, IReadOnlyList<string> args, string tempPng, CancellationToken cancel)
    {
        try
        {
            await ChildProcess.RunAsync(ffmpeg, args, null, cancel);
            return cancel.IsCancellationRequested || !File.Exists(tempPng) ? null : Load(tempPng);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or System.ComponentModel.Win32Exception
            or NotSupportedException or FileFormatException)
        {
            if (e is not OperationCanceledException) Log.Write("frame", e);
            return null;
        }
        finally
        {
            try { File.Delete(tempPng); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write("frame delete", e); }
        }
    }

    private static BitmapSource Load(string file)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad; // the file is deleted right after
        image.UriSource = new Uri(file);
        image.EndInit();
        image.Freeze();
        return image;
    }

    public void Dispose() => _closed.Cancel();
}
