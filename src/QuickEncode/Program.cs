using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;

namespace QuickEncode;

internal static class Program
{
    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    [DllImport("kernel32.dll")]
    private static extern bool SetDefaultDllDirectories(uint flags);

    [DllImport("kernel32.dll")]
    internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, char[] path, ref int size);

    [STAThread]
    private static void Main(string[] args)
    {
        SetDefaultDllDirectories(0x1000); // LOAD_LIBRARY_SEARCH_DEFAULT_DIRS: no DLLs from PATH or the current folder
        Log.FilePath = Path.Combine(Profile.Folder(Environment.SpecialFolder.LocalApplicationData), "log.txt");
        var (waitPid, rest) = UpdateLogic.StripWaitPid(args); // relaunched by the updater
        var trayLaunch = rest.Contains("--tray"); // the Run entry written by Autostart
        var transient = rest.Contains("--transient"); // the updater relaunching a one-off run with its window
        var (preset, cut, files) = Cli.Parse(rest.Where(a => a is not ("--tray" or "--transient")).ToArray());
        // Full paths now: the primary instance has a different current directory.
        files = files.Where(f => !string.IsNullOrWhiteSpace(f)).Select(FullPath).ToList();
        // Explorer starts us in the video's folder: don't stay there, nothing is to be picked up from it.
        Environment.CurrentDirectory = Environment.SystemDirectory;

        var sid = WindowsIdentity.GetCurrent().User!.Value;
        var pipeName = $"QuickEncode-{sid}-{Process.GetCurrentProcess().SessionId}{Profile.Suffix}";
        using var mutex = new Mutex(false, $@"Local\QuickEncode-{sid}{Profile.Suffix}");

        // Explorer starts one process per selected file: all but the first hand over and exit.
        // Exit only once the primary has accepted the files; if it goes away instead, take its place.
        var giveUp = Environment.TickCount64 + 30_000;
        var owned = waitPid is { } old && TakeOver(mutex, old);
        while (!owned && !TryTake(mutex))
        {
            // A sign-in launch hands over too: the running instance may be a right-click one that exits when done.
            var accepted = Send(pipeName, trayLaunch ? TrayMessage : cut ? CutMessage : preset?.ToString() ?? "", files);
            if (accepted == true) return;
            // Refused means alive (asking "Stop and exit?" or closing): wait as long as it takes.
            if (accepted == false) giveUp = Environment.TickCount64 + 30_000;
            else if (Environment.TickCount64 > giveUp)
            {
                System.Windows.MessageBox.Show("QuickEncode is already running but not responding.", "QuickEncode");
                return;
            }
            Thread.Sleep(200);
        }

        try
        {
            ApplicationConfiguration.Initialize();
            Updater.CleanUp(Environment.ProcessPath!);
            var app = new App(SettingsStore.Load(), resident: files.Count == 0 && !transient);
            // Queued before the listener starts, so these files are taken first.
            app.Dispatcher.BeginInvoke(() =>
            {
                if (cut) app.ReceiveCut(files);
                else app.Receive(preset, files, trayLaunch, restarted: waitPid is not null, transient);
            });
            var listener = Task.Run(() => Listen(pipeName, app));
            app.Run();
            Task.WaitAny([listener], 5000); // the pipe must be gone before the mutex is free; never throws
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static bool TryTake(Mutex mutex, int milliseconds = 0)
    {
        try { return mutex.WaitOne(milliseconds); }
        catch (AbandonedMutexException) { return true; }
    }

    // After an update: blocked on the mutex, this process gets it ahead of any waiting sender (they only poll),
    // then lets the old process end so its .old exe can be deleted.
    private static bool TakeOver(Mutex mutex, int oldProcess)
    {
        var owned = TryTake(mutex, 15_000);
        try
        {
            using var old = Process.GetProcessById(oldProcess);
            old.WaitForExit(15_000);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception) { Log.Write("old instance already gone", e); }
        return owned;
    }

    private static string FullPath(string path)
    {
        // A path that can't be resolved stays as typed, so it shows up as a skipped row.
        try { return Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException
            or System.Security.SecurityException)
        {
            Log.Write("path", e);
            return path;
        }
    }

    private const string TrayMessage = "--tray";
    private const string CutMessage = "--cut"; // open the cut window for the first file
    private const int MaxMessage = 1 << 20; // a thousand paths and more; anything bigger is not from us

    // Message: first line is the preset (may be empty), TrayMessage or CutMessage, then one path per line, then NUL.
    // Reply: one byte, 1 = accepted, 0 = refused. Null: no reply.
    private static bool? Send(string pipeName, string head, List<string> files)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            client.Connect(500);
            // The pipe's name is no secret: hand the files only to another copy of this very exe.
            if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out var server)
                || ImagePath(server) is not { } image
                || !image.Equals(ImagePath((uint)Environment.ProcessId), StringComparison.OrdinalIgnoreCase))
            {
                Log.Write("pipe", "the server is not this program; nothing was sent");
                return null;
            }
            AllowSetForegroundWindow((int)server); // lets the primary come to the front
            client.Write(Encoding.UTF8.GetBytes(string.Join('\n', files.Prepend(head)) + '\0'));
            return client.ReadByte() switch { 1 => true, 0 => false, _ => null };
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
        {
            if (e is not TimeoutException) Log.Write("handoff", e); // a timeout: the primary is still starting
            return null;
        }
    }

    private static string? ImagePath(uint processId)
    {
        using var process = OpenProcess(0x1000, false, processId); // PROCESS_QUERY_LIMITED_INFORMATION
        var path = new char[32768];
        var length = path.Length;
        return !process.IsInvalid && QueryFullProcessImageName(process, 0, path, ref length) ? new string(path, 0, length) : null;
    }

    // More than one instance allowed: a client of a closing primary may still hold the old one open.
    private static NamedPipeServerStream CreateServer(string pipeName) => new(
        pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private static async Task Listen(string pipeName, App app)
    {
        var closing = app.ClosingToken;
        while (!closing.IsCancellationRequested)
        {
            try
            {
                using var server = CreateServer(pipeName);
                await server.WaitForConnectionAsync(closing);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(closing);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var message = new MemoryStream();
                var buffer = new byte[4096];
                int read;
                do
                {
                    read = await server.ReadAsync(buffer, timeout.Token);
                    if (read == 0) throw new EndOfStreamException();
                    if (message.Length + read > MaxMessage) throw new InvalidDataException("pipe message too large");
                    message.Write(buffer, 0, read);
                } while (buffer[read - 1] != 0);

                var lines = Encoding.UTF8.GetString(message.ToArray()).TrimEnd('\0').Split('\n');
                Preset? preset = Enum.TryParse<Preset>(lines[0], out var p) ? p : null;
                var files = lines.Skip(1).Where(f => f.Length > 0).ToList();
                // Acknowledge only after the UI thread has really queued the files.
                // Stays false (refused) if the dispatcher has shut down: Invoke then runs nothing.
                var accepted = false;
                // Normal, like the BeginInvoke in Main (not the default Send): this process's own files go first.
                app.Dispatcher.Invoke(
                    () => accepted = lines[0] switch
                    {
                        TrayMessage => app.StayResident(),
                        CutMessage => app.ReceiveCut(files),
                        _ => app.Receive(preset, files),
                    },
                    DispatcherPriority.Normal);
                server.WriteByte(accepted ? (byte)1 : (byte)0);
            }
            // No reply, so the client retries. Whatever went wrong, keep listening after a pause.
            catch (Exception e)
            {
                if (!closing.IsCancellationRequested) Log.Write("pipe listener", e);
                await Task.WhenAny(Task.Delay(500, closing));
            }
        }
    }
}
