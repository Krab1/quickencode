using System.Diagnostics;

namespace QuickEncode;

/// <summary>Installs or upgrades ffmpeg and mpv with winget, in a console the user can watch.</summary>
public static class ToolUpdater
{
    public static string Winget => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");

    public static string[] Arguments(bool upgrade, string id) =>
        [upgrade ? "upgrade" : "install", "--id", id, "--exact", "--source", "winget"];

    /// <summary>Only our two packages, only while nothing is encoding, never in test mode.</summary>
    public static bool MayRun(bool queueBusy, string id) =>
        !queueBusy && !Profile.IsTest && id is ToolLocator.FfmpegPackage or ToolLocator.MpvPackage;

    private static Process? _winget; // the one we started, while it runs
    private static string? _package;

    /// <summary>winget is running: the tools may be half replaced, so nothing starts them (encode, thumbnails, versions).</summary>
    public static bool IsRunning
    {
        get
        {
            if (_winget is { } process && HasExited(process))
            {
                process.Dispose();
                _winget = null;
            }
            return _winget is not null;
        }
    }

    public static bool FfmpegUpdating => IsRunning && _package == ToolLocator.FfmpegPackage;

    private static bool HasExited(Process process)
    {
        try { return process.HasExited; }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Write("winget", e);
            return true;
        }
    }

    /// <summary>False: not started.</summary>
    public static bool Run(EncodeQueue queue, bool upgrade, string id)
    {
        if (IsRunning) return true; // one at a time; the console is already there
        if (!MayRun(queue.Busy, id) || !File.Exists(Winget)) return false;
        // Not through ChildProcess: it has its own visible console and must survive the app.
        var start = new ProcessStartInfo(Winget) { UseShellExecute = false };
        foreach (var arg in Arguments(upgrade, id)) start.ArgumentList.Add(arg);
        try
        {
            (_winget, _package) = (Process.Start(start), id);
            return true;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            Log.Write("winget", e);
            return false;
        }
    }
}
