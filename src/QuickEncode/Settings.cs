using Microsoft.Win32;

namespace QuickEncode;

/// <summary>
/// QUICKENCODE_PROFILE=name is test mode: its own data folders, mutex and pipe, no registry writes, no update checks.
/// </summary>
internal static class Profile
{
    private static readonly string? Name = Environment.GetEnvironmentVariable("QUICKENCODE_PROFILE") is { Length: > 0 } value
        ? string.Concat(value.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        : null;

    public static bool IsTest => Name is not null;

    /// <summary>Test mode only: QUICKENCODE_NO_MPV=1 acts as if mpv were not installed.</summary>
    public static bool NoMpv => IsTest && Environment.GetEnvironmentVariable("QUICKENCODE_NO_MPV") == "1";

    /// <summary>Appended to every name the app shares with other processes or keeps on disk.</summary>
    public static string Suffix => Name is null ? "" : "-test-" + Name;

    public static string Folder(Environment.SpecialFolder root) =>
        Path.Combine(Environment.GetFolderPath(root), "QuickEncode" + Suffix);
}

/// <summary>%AppData%\QuickEncode\settings.json</summary>
internal static class SettingsStore
{
    private static readonly string FilePath =
        Path.Combine(Profile.Folder(Environment.SpecialFolder.ApplicationData), "settings.json");

    public static AppSettings Load()
    {
        try { return SettingsJson.Parse(File.ReadAllText(FilePath)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (e is not (FileNotFoundException or DirectoryNotFoundException)) Log.Write("settings", e);
            return new();
        }
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, SettingsJson.Serialize(settings));
        File.Move(temp, FilePath, overwrite: true); // never a half-written settings file
    }
}

/// <summary>Start with Windows, per user (HKCU Run).</summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static void Apply(bool enabled)
    {
        if (Profile.IsTest) return;
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue("QuickEncode", $"\"{Environment.ProcessPath}\" --tray");
        else key.DeleteValue("QuickEncode", throwOnMissingValue: false);
    }

    /// <summary>At launch: writes the entry only when it is missing or its exe is gone (moved), never for a temp or network exe.</summary>
    public static void Refresh()
    {
        if (Profile.IsTest) return;
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (ExeLocation.ShouldRepoint(ExeOf(key.GetValue("QuickEncode") as string), Environment.ProcessPath, File.Exists))
            key.SetValue("QuickEncode", $"\"{Environment.ProcessPath}\" --tray");
    }

    /// <summary>The exe in a command like "C:\App\x.exe" --tray; null when empty.</summary>
    public static string? ExeOf(string? command)
    {
        command = command?.Trim();
        if (string.IsNullOrEmpty(command)) return null;
        if (command[0] != '"') return command.Split(' ')[0];
        var end = command.IndexOf('"', 1);
        return end < 0 ? command[1..] : command[1..end];
    }
}
