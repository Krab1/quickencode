namespace QuickEncode;

public sealed record FfmpegTools(string Ffmpeg, string Ffprobe);

/// <summary>Where a program may be run from, or registered to be run from.</summary>
public static class ExeLocation
{
    /// <summary>A lettered drive that is not a network drive (no UNC or device path).</summary>
    public static bool IsLocal(string? path)
    {
        if (path is not { Length: > 2 } || !char.IsAsciiLetter(path[0]) || path[1] != ':') return false;
        try { return new DriveInfo(path[..1]).DriveType != DriveType.Network; }
        catch (Exception e) when (e is ArgumentException or IOException)
        {
            Log.Write("drive", e);
            return false;
        }
    }

    /// <summary>Local and not in the temp folder: still there after a reboot or a clean-up.</summary>
    public static bool IsDurable(string? path) =>
        IsLocal(path) && !path!.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether an entry that points at <paramref name="stored"/> (null: none) should now point at <paramref name="current"/>:
    /// only when the stored exe is gone (moved), and never to a network or temp path.
    /// </summary>
    public static bool ShouldRepoint(string? stored, string? current, Func<string, bool> exists) =>
        IsDurable(current) && (string.IsNullOrEmpty(stored) || !exists(stored));
}

/// <summary>Finds ffmpeg, ffprobe and mpv: the user's own path, PATH, then winget.</summary>
public static class ToolLocator
{
    public const string FfmpegPackage = "Gyan.FFmpeg.Essentials";
    public const string MpvPackage = "mpv-player.mpv-CI.MSVC";

    /// <summary>Both from the same folder. Null when not installed.</summary>
    public static FfmpegTools? FindFfmpeg(string? overridePath) =>
        Candidates("ffmpeg.exe", overridePath, FfmpegPackage + "_*")
            .Select(ffmpeg => new FfmpegTools(ffmpeg, Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe")))
            .FirstOrDefault(tools => File.Exists(tools.Ffprobe));

    public static string? FindMpv(string? overridePath) => Find("mpv.exe", overridePath, MpvPackage + "_*");

    /// <summary>Full path of the exe, or null.</summary>
    public static string? Find(string exe, string? overridePath, params string[] wingetPackageGlobs) =>
        Candidates(exe, overridePath, wingetPackageGlobs).FirstOrDefault();

    /// <summary>Read by running the tool, so only when it is shown. Null when it can't be told.</summary>
    public static async Task<string?> VersionAsync(string exe, CancellationToken cancel)
    {
        var flag = Path.GetFileName(exe).StartsWith("mpv", StringComparison.OrdinalIgnoreCase) ? "--version" : "-version";
        string? first = null;
        try { await ChildProcess.RunAsync(exe, [flag], line => first ??= line, cancel); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or ArgumentException)
        {
            Log.Write("version", e);
        }
        return ParseVersion(first);
    }

    /// <summary>"ffmpeg version 7.1-essentials…" or "mpv v0.40.0 …": the first word that starts like a number.</summary>
    public static string? ParseVersion(string? line) => line?.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .FirstOrDefault(word => char.IsAsciiDigit(word[0]) || (word.Length > 1 && word[0] == 'v' && char.IsAsciiDigit(word[1])));

    private static IEnumerable<string> Candidates(string exe, string? overridePath, params string[] globs)
    {
        if (ToolPath.IsValidOverride(overridePath, exe) && ExeLocation.IsLocal(overridePath) && File.Exists(overridePath))
            yield return overridePath!;
        foreach (var dir in Folders(globs))
        {
            var path = Path.Combine(dir, exe);
            if (File.Exists(path)) yield return path;
        }
    }

    private static IEnumerable<string> Folders(string[] globs)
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
                // The same rules as the override: a lettered local drive, no share.
                var dir = entry.Trim().Trim('"');
                if (Path.IsPathFullyQualified(dir) && ExeLocation.IsLocal(dir)) yield return dir;
            }

        var winget = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet");
        yield return Path.Combine(winget, "Links");
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinGet", "Links");

        foreach (var glob in globs)
            foreach (var dir in PackageFolders(Path.Combine(winget, "Packages"), glob))
                yield return dir;
    }

    // A portable package is unpacked into its folder, or into a versioned one inside it, with or without bin\.
    private static List<string> PackageFolders(string packages, string glob)
    {
        var found = new List<string>();
        try
        {
            var root = new DirectoryInfo(packages);
            if (!root.Exists) return found;
            foreach (var package in root.GetDirectories(glob))
            {
                found.Add(package.FullName);
                foreach (var version in package.GetDirectories().OrderByDescending(d => d.LastWriteTimeUtc))
                {
                    found.Add(Path.Combine(version.FullName, "bin"));
                    found.Add(version.FullName);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Write("winget folders", e);
        }
        return found;
    }
}
