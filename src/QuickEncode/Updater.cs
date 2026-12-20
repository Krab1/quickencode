using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace QuickEncode;

public enum CheckStatus { Ok, NoRelease, Offline, RateLimited, Unusable }

/// <summary>
/// Self-update from GitHub releases. The new exe is downloaded next to the running one and verified;
/// then the running exe is renamed to .old (Windows allows that) and the new one takes its place.
/// </summary>
public static class Updater
{
    private const string Api = "https://api.github.com/repos/Krab1/quickencode/releases/latest";
    private const long MaxExeBytes = 100L << 20;

    // The timeout and buffer limit cover the small answers; the exe is streamed with its own.
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = 1 << 20,
        DefaultRequestHeaders = { { "User-Agent", "QuickEncode" } },
    };

    public static Version Current => UpdateLogic.Normalize(typeof(Updater).Assembly.GetName().Version!);

    /// <summary>Never throws. The release is set when the status is Ok, newer or not.</summary>
    public static async Task<(CheckStatus Status, ReleaseInfo? Release)> CheckAsync(CancellationToken cancel)
    {
        try
        {
            using var response = await Http.GetAsync(Api, cancel);
            if (response.StatusCode == HttpStatusCode.NotFound) return (CheckStatus.NoRelease, null);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                return (CheckStatus.RateLimited, null);
            response.EnsureSuccessStatusCode();
            var release = UpdateLogic.ParseRelease(await response.Content.ReadAsStringAsync(cancel));
            return (release is null ? CheckStatus.Unusable : CheckStatus.Ok, release);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
        {
            Log.Write("update check", e);
            return (CheckStatus.Offline, null);
        }
    }

    /// <summary>Leaves the verified new exe at exe + ".new". Throws otherwise, leaving nothing.</summary>
    public static async Task DownloadAsync(ReleaseInfo release, string exe, CancellationToken cancel)
    {
        if (!UpdateLogic.IsUpdatableName(exe))
            throw new InvalidOperationException($"This copy isn't named {UpdateLogic.ExeName}, so it doesn't update itself. "
                + "Rename it back, or download the new version from github.com/Krab1/quickencode/releases.");
        var next = exe + ".new";
        using var sha = await Http.GetAsync(release.Sha, cancel);
        var checksum = await Allowed(sha).Content.ReadAsStringAsync(cancel);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var verified = false;
        try
        {
            using var response = await Http.GetAsync(release.Exe, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            await using (var file = File.Create(next))
            await using (var body = await Allowed(response).Content.ReadAsStreamAsync(timeout.Token))
                await CopyCappedAsync(body, file, MaxExeBytes, timeout.Token);
            await using (var file = File.OpenRead(next))
                if (!UpdateLogic.HashMatches(checksum, await SHA256.HashDataAsync(file, timeout.Token)))
                    throw new InvalidDataException("The download doesn't match its checksum.");
            if (!UpdateLogic.VersionMatches(FileVersionInfo.GetVersionInfo(next).FileVersion, release.Version))
                throw new InvalidDataException($"The downloaded file isn't version {release.Version}.");
            verified = true;
        }
        finally
        {
            if (!verified) TryDelete(next);
        }
    }

    // The answer after redirects: successful and still from GitHub.
    private static HttpResponseMessage Allowed(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        if (!UpdateLogic.IsAllowedUrl(response.RequestMessage!.RequestUri!))
            throw new InvalidDataException("The download was redirected away from GitHub.");
        return response;
    }

    public static async Task CopyCappedAsync(Stream from, Stream to, long max, CancellationToken cancel)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await from.ReadAsync(buffer, cancel)) > 0)
        {
            if ((total += read) > max) throw new InvalidDataException("The download is too large.");
            await to.WriteAsync(buffer.AsMemory(0, read), cancel);
        }
    }

    /// <summary>Puts the downloaded exe in place and starts it. Throws with the old exe back in place.</summary>
    public static void Install(string exe, bool relaunch, bool hidden, bool transient)
    {
        Swap(exe, exe + ".new");
        if (!relaunch) return;

        var start = new ProcessStartInfo(exe) { UseShellExecute = false };
        start.ArgumentList.Add("--wait-pid");
        start.ArgumentList.Add(Environment.ProcessId.ToString());
        if (hidden) start.ArgumentList.Add("--tray");
        if (transient) start.ArgumentList.Add("--transient");
        try { Process.Start(start)?.Dispose(); }
        catch
        {
            File.Move(exe + ".old", exe, overwrite: true);
            throw;
        }
    }

    public static void Swap(string exe, string next)
    {
        TryDelete(exe + ".old");
        File.Move(exe, exe + ".old", overwrite: true);
        try { File.Move(next, exe); }
        catch
        {
            File.Move(exe + ".old", exe);
            throw;
        }
    }

    /// <summary>Whether a file can be created in the exe's folder.</summary>
    public static bool CanWriteBeside(string exe)
    {
        try
        {
            var probe = Path.Combine(Path.GetDirectoryName(exe)!, Path.GetRandomFileName());
            using var file = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("folder not writable", e);
            return false;
        }
    }

    /// <summary>Removes what an earlier update left behind.</summary>
    public static void CleanUp(string exe)
    {
        TryDelete(exe + ".old");
        TryDelete(exe + ".new");
    }

    private static void TryDelete(string path)
    {
        // Still in use, or a read-only folder: the next start tries again.
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write("update cleanup", e); }
    }
}
