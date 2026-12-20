// Update decisions, all pure: no network, files or UI.
using System.Text.Json;

namespace QuickEncode;

public sealed record ReleaseInfo(Version Version, Uri Exe, Uri Sha);

public static class UpdateLogic
{
    public const string ExeName = "QuickEncode.exe";
    public const string ShaName = ExeName + ".sha256";

    /// <summary>
    /// The releases/latest answer. Null when it can't be installed: unreadable, no vX.Y.Z tag,
    /// or the exe or its checksum is missing or not on a GitHub host.
    /// </summary>
    public static ReleaseInfo? ParseRelease(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.StartsWith('v') ? tag[1..] : tag, out var version)) return null;

            Uri? exe = null, sha = null;
            foreach (var asset in root.GetProperty("assets").EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString();
                if (name is not (ExeName or ShaName)) continue;
                if (!Uri.TryCreate(asset.GetProperty("browser_download_url").GetString(), UriKind.Absolute, out var url)
                    || !IsAllowedUrl(url)) return null;
                if (name == ExeName) exe = url;
                else sha = url;
            }
            return exe is null || sha is null ? null : new(Normalize(version), exe, sha);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            Log.Write("release answer", e);
            return null;
        }
    }

    /// <summary>https on GitHub or the hosts its release downloads redirect to.</summary>
    public static bool IsAllowedUrl(Uri url) =>
        url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort &&
        url.Host is "github.com" or "objects.githubusercontent.com" or "release-assets.githubusercontent.com";

    /// <summary>X.Y.Z, so that 1.2, 1.2.0 and 1.2.0.0 compare equal.</summary>
    public static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    public static bool IsNewer(Version candidate, Version current) => Normalize(candidate) > Normalize(current);

    /// <summary>Only a copy still named like the release asset replaces itself.</summary>
    public static bool IsUpdatableName(string exe) =>
        Path.GetFileName(exe).Equals(ExeName, StringComparison.OrdinalIgnoreCase);

    /// <summary>The exe's own version resource agrees with the release it came from.</summary>
    public static bool VersionMatches(string? fileVersion, Version release) =>
        Version.TryParse(fileVersion, out var v) && Normalize(v) == Normalize(release);

    /// <summary>The checksum file is "hex  name" (or just the hex).</summary>
    public static bool HashMatches(string shaFile, byte[] sha256)
    {
        var words = shaFile.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 0 && words[0].Equals(Convert.ToHexString(sha256), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Automatic checks: at most once a day. A time in the future (clock set back) doesn't block.</summary>
    public static bool CheckDue(DateTimeOffset? last, DateTimeOffset now) =>
        last is not { } then || then > now || now - then >= TimeSpan.FromHours(24);

    /// <summary>Removes "--wait-pid N", added when the updater relaunches the app.</summary>
    public static (int? WaitPid, string[] Args) StripWaitPid(string[] args)
    {
        var at = Array.IndexOf(args, "--wait-pid");
        if (at < 0 || at + 1 >= args.Length || !int.TryParse(args[at + 1], out var pid)) return (null, args);
        return (pid, [.. args[..at], .. args[(at + 2)..]]);
    }
}
