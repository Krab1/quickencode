using Microsoft.Win32;

namespace QuickEncode;

/// <summary>Explorer right-click entries, per user (HKCU).</summary>
internal static class ShellMenu
{
    private static readonly string[] Extensions =
    [
        ".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v", ".wmv", ".m2ts", ".mts", ".flv", ".mpg", ".mpeg",
    ];

    // Older builds also added .ts (it clutters TypeScript files): still found and removed.
    private static readonly string[] RemovableExtensions = [.. Extensions, ".ts"];

    private static readonly (string Name, string Label, string Preset)[] Verbs =
    [
        ("QuickEncode.Small", "Encode: Small (H.265)", "small"),
        ("QuickEncode.Compatible", "Encode: Compatible (H.264)", "compatible"),
    ];

    private static string KeyPath(string extension, string verb) =>
        $@"Software\Classes\SystemFileAssociations\{extension}\shell\{verb}";

    public static bool IsInstalled() => RemovableExtensions.Any(extension => Verbs.Any(verb =>
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath(extension, verb.Name));
        return key is not null;
    }));

    public static void Add()
    {
        var exe = Environment.ProcessPath!;
        foreach (var extension in Extensions)
            foreach (var verb in Verbs)
            {
                using var key = Registry.CurrentUser.CreateSubKey(KeyPath(extension, verb.Name));
                key.SetValue("MUIVerb", verb.Label);
                key.SetValue("Icon", $"{exe},0");
                key.SetValue("MultiSelectModel", "Player");
                using var command = key.CreateSubKey("command");
                command.SetValue("", $"\"{exe}\" --preset {verb.Preset} \"%1\"");
            }
    }

    public static void Remove()
    {
        foreach (var extension in RemovableExtensions)
            foreach (var verb in Verbs)
                Registry.CurrentUser.DeleteSubKeyTree(KeyPath(extension, verb.Name), throwOnMissingSubKey: false);
    }
}
