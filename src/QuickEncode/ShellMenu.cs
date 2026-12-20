using Microsoft.Win32;

namespace QuickEncode;

/// <summary>
/// Explorer right-click entries, per user (HKCU): one "QuickEncode" submenu per video extension, one item per verb.
/// The overloads that take a root key are for the tests.
/// </summary>
public static class ShellMenu
{
    public static readonly IReadOnlyList<string> Extensions =
    [
        ".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v", ".wmv", ".m2ts", ".mts", ".flv", ".mpg", ".mpeg",
    ];

    // Older builds also added .ts (it clutters TypeScript files): still found and removed.
    private static readonly string[] RemovableExtensions = [.. Extensions, ".ts"];

    // Older builds put these two straight into the context menu.
    private static readonly string[] FlatKeys = ["QuickEncode.Small", "QuickEncode.Compatible"];

    private const string Menu = "QuickEncode";

    private static string KeyPath(string extension, string name) =>
        $@"Software\Classes\SystemFileAssociations\{extension}\shell\{name}";

    public static bool IsInstalled() => IsInstalled(Registry.CurrentUser);

    public static void Add()
    {
        if (!Profile.IsTest) Add(Registry.CurrentUser, Environment.ProcessPath!);
    }

    public static void Remove()
    {
        if (!Profile.IsTest) Remove(Registry.CurrentUser);
    }

    /// <summary>Rewrites an installed menu; does nothing when it isn't installed.</summary>
    public static void Refresh()
    {
        if (!Profile.IsTest) Refresh(Registry.CurrentUser, Environment.ProcessPath!);
    }

    /// <summary>
    /// Rewrites an installed menu when its layout is out of date, or its exe is gone (moved) and this one is a
    /// lasting local path. Otherwise the registry is left alone.
    /// </summary>
    public static void Refresh(RegistryKey root, string exe)
    {
        if (!IsInstalled(root) || !ExeLocation.IsDurable(exe)) return;
        if (Extensions.Any(extension => IsStale(root, extension))) Add(root, exe);
    }

    private static string[] VerbKeys() => [.. Verbs.Menu.Select((verb, i) => $"{i + 1}{verb.Argument}")];

    private static bool IsStale(RegistryKey root, string extension)
    {
        using var menu = root.OpenSubKey(KeyPath(extension, Menu));
        if (menu?.GetValue("Icon") is not string icon) return true; // not there, or the old flat layout
        if (!File.Exists(icon[..Math.Max(icon.LastIndexOf(','), 0)])) return true; // "exe,0": the exe moved
        using var shell = menu.OpenSubKey("shell");
        return shell is null || !shell.GetSubKeyNames().Order(StringComparer.OrdinalIgnoreCase)
            .SequenceEqual(VerbKeys().Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsInstalled(RegistryKey root) => RemovableExtensions.Any(extension =>
        FlatKeys.Append(Menu).Any(name =>
        {
            using var key = root.OpenSubKey(KeyPath(extension, name));
            return key is not null;
        }));

    public static void Add(RegistryKey root, string exe)
    {
        foreach (var extension in Extensions)
        {
            using var menu = root.CreateSubKey(KeyPath(extension, Menu));
            Entry(menu, "QuickEncode", exe);
            menu.SetValue("SubCommands", ""); // the items are the keys under shell\
            var order = 1; // Explorer lists them by key name
            foreach (var verb in Verbs.Menu)
            {
                using var item = menu.CreateSubKey($@"shell\{order++}{verb.Argument}");
                // The cut window takes one video: with several selected, Explorer hides that item.
                Entry(item, verb.Cut ? verb.Name : $"{verb.Name} ({verb.Codec})", exe, verb.Cut ? "Single" : "Player");
                using var command = item.CreateSubKey("command");
                command.SetValue("", verb.Cut ? $"\"{exe}\" --cut \"%1\"" : $"\"{exe}\" --preset {verb.Argument} \"%1\"");
            }
            // Items of an older layout go too, but only after the current ones exist.
            using var shell = menu.OpenSubKey("shell", writable: true);
            foreach (var stale in shell!.GetSubKeyNames().Except(VerbKeys(), StringComparer.OrdinalIgnoreCase))
                shell.DeleteSubKeyTree(stale, throwOnMissingSubKey: false);
        }
        // Only now, so there is no moment without any entry.
        foreach (var extension in RemovableExtensions)
            foreach (var name in FlatKeys)
                root.DeleteSubKeyTree(KeyPath(extension, name), throwOnMissingSubKey: false);
    }

    private static void Entry(RegistryKey key, string label, string exe, string selection = "Player")
    {
        key.SetValue("MUIVerb", label);
        key.SetValue("Icon", $"{exe},0");
        key.SetValue("MultiSelectModel", selection); // Player: or Explorer hides it for more than 15 files
    }

    public static void Remove(RegistryKey root)
    {
        foreach (var extension in RemovableExtensions)
            foreach (var name in FlatKeys.Append(Menu))
                root.DeleteSubKeyTree(KeyPath(extension, name), throwOnMissingSubKey: false);
    }
}
