// App decisions, all pure: no I/O, registry or UI.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuickEncode;

public enum AppTheme { System, Light, Dark }

/// <summary>What dropping one video on the window does.</summary>
public enum SingleDrop { Ask, Encode, Cut }

public sealed class AppSettings
{
    public bool StartWithWindows { get; set; }
    public bool StartHidden { get; set; }
    public bool Stealth { get; set; }
    public AppTheme Theme { get; set; } = AppTheme.System;
    public bool CheckForUpdates { get; set; } = true;
    public bool AutoInstallUpdates { get; set; }
    public DateTimeOffset? LastUpdateCheck { get; set; }
    public string? FfmpegPath { get; set; }
    public string? MpvPath { get; set; }
    /// <summary>For drops and for files that come without a preset.</summary>
    public Preset LastPreset { get; set; } = Preset.Small;
    public SingleDrop SingleDrop { get; set; } = SingleDrop.Ask;
}

public static class ToolPath
{
    /// <summary>A full path on a lettered drive (no UNC or device path) to the file we expect.</summary>
    public static bool IsValidOverride(string? path, string exe) =>
        path is { Length: > 3 } && char.IsAsciiLetter(path[0]) && path[1] == ':' && Path.IsPathFullyQualified(path)
        && Path.GetFileName(path).Equals(exe, StringComparison.OrdinalIgnoreCase);
}

public static class SettingsJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) },
    };

    /// <summary>Never throws: anything unreadable gives the defaults.</summary>
    public static AppSettings Parse(string? json)
    {
        if (json is null) return new();
        AppSettings settings;
        try { settings = JsonSerializer.Deserialize<AppSettings>(json, Options) ?? new(); }
        catch (JsonException e)
        {
            Log.Write("settings", e);
            return new();
        }
        // These end up being run: anything odd in the file is dropped here.
        if (!ToolPath.IsValidOverride(settings.FfmpegPath, "ffmpeg.exe")) settings.FfmpegPath = null;
        if (!ToolPath.IsValidOverride(settings.MpvPath, "mpv.exe")) settings.MpvPath = null;
        return settings;
    }

    public static string Serialize(AppSettings settings) => JsonSerializer.Serialize(settings, Options);
}

public static class Lifecycle
{
    /// <summary>Whether a launch or a handoff brings up the main window.</summary>
    /// <param name="restarted">Relaunched by the updater, which passes the tray flag only if nothing was shown.</param>
    public static bool ShouldShow(int fileCount, bool trayLaunch, AppSettings s, bool restarted = false) =>
        fileCount > 0 ? !s.Stealth : !(trayLaunch && (s.StartHidden || restarted));

    public static bool ShouldExitWhenIdle(bool resident, bool running, bool windowVisible) =>
        !resident && !running && !windowVisible;
}

public static class QueueProgress
{
    /// <summary>Whole queue, 0 to 1.</summary>
    public static double Fraction(int finished, int total, double currentPercent) =>
        total <= 0 ? 0 : Math.Clamp((finished + currentPercent / 100) / total, 0, 1);

    /// <summary>Time left for one file, assuming a steady pace. Null while there is too little to go on.</summary>
    public static TimeSpan? Eta(TimeSpan elapsed, double percent) =>
        percent is < 1 or > 100 || elapsed < TimeSpan.FromSeconds(1) ? null : elapsed * ((100 - percent) / percent);

    /// <summary>Time left for the whole queue, taking encoding time to grow with file size.</summary>
    public static TimeSpan Remaining(TimeSpan currentEta, double percent, long currentBytes, long waitingBytes)
    {
        var left = currentBytes * (100 - percent) / 100; // of the current file
        return left > 0 ? currentEta * (1 + waitingBytes / left) : currentEta;
    }

    public static string TimeText(TimeSpan left)
    {
        var minutes = (int)Math.Round(left.TotalMinutes);
        return left.TotalMinutes < 1 ? "<1 min" : minutes < 60 ? $"~{minutes} min" : $"~{minutes / 60} h {minutes % 60} min";
    }
}

public static class SizeText
{
    /// <summary>"612 MB", "4.1 GB": 1024-based, as Explorer counts.</summary>
    public static string Of(long bytes) => bytes switch
    {
        < 1L << 20 => FormattableString.Invariant($"{Math.Ceiling(bytes / 1024.0):0} KB"),
        < 1L << 30 => FormattableString.Invariant($"{bytes / (double)(1 << 20):0} MB"),
        _ => FormattableString.Invariant($"{bytes / (double)(1 << 30):0.#} GB"),
    };

    /// <summary>Before, or before → after. Empty when the size is unknown.</summary>
    public static string Change(long? before, long? after) =>
        before is not { } b ? "" : after is { } a ? $"{Of(b)} → {Of(a)}" : Of(b);
}

public static class TrayText
{
    private const int MaxLength = 127; // NotifyIcon.Text limit

    /// <summary>Name is the file being encoded, null when idle.</summary>
    public static string Tooltip(int finished, int total, double percent, string? name)
    {
        if (name is null || total <= 0) return "QuickEncode";
        var text = $"QuickEncode · {Math.Min(finished + 1, total)}/{total} · {(int)percent}%\n{name}";
        if (text.Length <= MaxLength) return text;
        var cut = MaxLength - 1;
        if (char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut] + "…";
    }
}

public static class ThemeChoice
{
    public static bool IsDark(AppTheme theme, bool systemAppsLight) =>
        theme == AppTheme.Dark || (theme == AppTheme.System && !systemAppsLight);
}
