namespace QuickEncode;

internal static class FfmpegLocator
{
    public static (string Ffmpeg, string Ffprobe)? Find()
    {
        foreach (var dir in Folders())
        {
            var ffmpeg = Path.Combine(dir, "ffmpeg.exe");
            var ffprobe = Path.Combine(dir, "ffprobe.exe");
            if (File.Exists(ffmpeg) && File.Exists(ffprobe)) return (ffmpeg, ffprobe);
        }
        return null;
    }

    private static IEnumerable<string> Folders()
    {
        // User and Machine PATH are re-read so a fresh install is seen before Explorer is restarted.
        string?[] paths =
        [
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine),
        ];
        foreach (var path in paths)
            foreach (var entry in (path ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                // Relative entries would resolve against the video's folder: never run an exe from there.
                var dir = entry.Trim().Trim('"');
                if (Path.IsPathFullyQualified(dir)) yield return dir;
            }

        var winget = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet");
        yield return Path.Combine(winget, "Links");
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinGet", "Links");

        string[] bins;
        try
        {
            var packages = new DirectoryInfo(Path.Combine(winget, "Packages"));
            if (!packages.Exists) yield break;
            bins = packages.GetDirectories("Gyan.FFmpeg.Essentials_*")
                .SelectMany(package => package.GetDirectories())
                .OrderByDescending(version => version.LastWriteTimeUtc)
                .Select(version => Path.Combine(version.FullName, "bin"))
                .ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            yield break;
        }
        foreach (var bin in bins)
            yield return bin;
    }
}
