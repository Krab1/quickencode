// App decisions, all pure: no I/O, registry or UI.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuickEncode;

public enum AppTheme { System, Light, Dark }

public sealed class AppSettings
{
    public bool StartWithWindows { get; set; }
    public bool StartHidden { get; set; }
    public bool Stealth { get; set; }
    public AppTheme Theme { get; set; } = AppTheme.System;
    public bool CheckForUpdates { get; set; } = true;
    public bool AutoInstallUpdates { get; set; }
    public DateTimeOffset? LastUpdateCheck { get; set; }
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
        try { return JsonSerializer.Deserialize<AppSettings>(json, Options) ?? new(); }
        catch (JsonException) { return new(); }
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
