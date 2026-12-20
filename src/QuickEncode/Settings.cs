using Microsoft.Win32;

namespace QuickEncode;

/// <summary>%AppData%\QuickEncode\settings.json</summary>
internal static class SettingsStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "QuickEncode", "settings.json");

    public static AppSettings Load()
    {
        try { return SettingsJson.Parse(File.ReadAllText(FilePath)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(); }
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
    public static void Apply(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        if (enabled) key.SetValue("QuickEncode", $"\"{Environment.ProcessPath}\" --tray");
        else key.DeleteValue("QuickEncode", throwOnMissingValue: false);
    }
}
