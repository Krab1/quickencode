namespace QuickEncode;

/// <summary>%LocalAppData%\QuickEncode\log.txt, for what the app otherwise swallows.</summary>
internal static class Log
{
    private const long MaxBytes = 256 << 10;
    private static readonly Lock Gate = new();

    /// <summary>Set by Program. Null (as in the tests): nothing is written.</summary>
    public static string? FilePath;

    public static void Write(string where, object what)
    {
        if (FilePath is not { } path) return;
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (new FileInfo(path) is { Exists: true, Length: > MaxBytes })
                    File.Move(path, Path.ChangeExtension(path, ".old.txt"), overwrite: true);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{Environment.ProcessId}] {where}: {what}\n");
            }
        }
        // The log itself: nowhere left to report to (another instance writing at the same moment, a full disk).
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
