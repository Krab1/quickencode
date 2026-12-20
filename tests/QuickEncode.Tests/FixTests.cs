using Microsoft.Win32;
using QuickEncode;

namespace QuickEncode.Tests;

[TestClass]
public sealed class PublishTests
{
    private string _dir = null!;

    [TestInitialize]
    public void Init() => Directory.CreateDirectory(_dir = Path.Combine(Path.GetTempPath(), "qe-tests-" + Guid.NewGuid().ToString("N")));

    [TestCleanup]
    public void Clean() => Directory.Delete(_dir, recursive: true);

    private EncodeRequest Request() => new(Path.Combine(_dir, "a.mkv"), Preset.Small);

    private string Temp(string text = "data")
    {
        var temp = Path.Combine(_dir, "qe-x.tmp.mp4");
        File.WriteAllText(temp, text);
        return temp;
    }

    [TestMethod]
    public async Task Publish_TakesTheFirstFreeName()
    {
        File.WriteAllText(Path.Combine(_dir, "a_small.mp4"), "other");
        var temp = Temp();
        var path = await Encoder.Publish(temp, Request());
        Assert.AreEqual(Path.Combine(_dir, "a_small (2).mp4"), path);
        Assert.AreEqual("other", File.ReadAllText(Path.Combine(_dir, "a_small.mp4")));
        Assert.IsFalse(File.Exists(temp));
    }

    [TestMethod]
    public async Task Publish_WaitsOutALockOnTheFinishedFile()
    {
        var temp = Temp();
        var lockHolder = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.None);
        _ = Task.Delay(600).ContinueWith(_ => lockHolder.Dispose());
        var path = await Encoder.Publish(temp, Request(), TimeSpan.FromSeconds(10));
        Assert.IsTrue(File.Exists(path));
    }

    [TestMethod]
    public async Task Publish_StillLocked_ThrowsAndTheFileSurvives()
    {
        var temp = Temp("finished");
        using (new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.None))
            await Assert.ThrowsAsync<IOException>(() => Encoder.Publish(temp, Request(), TimeSpan.FromMilliseconds(400)));
        Assert.AreEqual("finished", File.ReadAllText(temp)); // the caller keeps it
    }
}

[TestClass]
public sealed class ExeLocationTests
{
    [TestMethod]
    [DataRow(@"\\server\share\x", false)]
    [DataRow(@"\\?\C:\x", false)]
    [DataRow(@"relative\x", false)]
    [DataRow("", false)]
    [DataRow(null, false)]
    public void IsLocal_RejectsNonDrivePaths(string? path, bool expected) => Assert.AreEqual(expected, ExeLocation.IsLocal(path));

    [TestMethod]
    public void IsLocal_AcceptsTheSystemDrive_IsDurableRejectsTemp()
    {
        Assert.IsTrue(ExeLocation.IsLocal(Environment.SystemDirectory));
        Assert.IsTrue(ExeLocation.IsDurable(Environment.SystemDirectory + @"\x.exe"));
        Assert.IsFalse(ExeLocation.IsDurable(Path.Combine(Path.GetTempPath(), "x.exe")));
    }

    [TestMethod]
    public void ShouldRepoint_OnlyWhenTheStoredExeIsGone()
    {
        var current = Environment.SystemDirectory + @"\new.exe";
        Assert.IsTrue(ExeLocation.ShouldRepoint(null, current, _ => true));
        Assert.IsTrue(ExeLocation.ShouldRepoint(@"C:\old.exe", current, _ => false));
        Assert.IsFalse(ExeLocation.ShouldRepoint(@"C:\old.exe", current, _ => true));
        Assert.IsFalse(ExeLocation.ShouldRepoint(null, @"\\server\share\x.exe", _ => false));
        Assert.IsFalse(ExeLocation.ShouldRepoint(null, Path.Combine(Path.GetTempPath(), "x.exe"), _ => false));
    }

    [TestMethod]
    [DataRow("\"C:\\Program Files\\QE\\QuickEncode.exe\" --tray", @"C:\Program Files\QE\QuickEncode.exe")]
    [DataRow(@"C:\QE\q.exe --tray", @"C:\QE\q.exe")]
    [DataRow("", null)]
    [DataRow(null, null)]
    public void Autostart_ExeOf(string? command, string? expected) => Assert.AreEqual(expected, Autostart.ExeOf(command));

    [TestMethod]
    public void PathEntriesOnALocalDrive_AreStillFound()
    {
        var dir = Path.Combine(Path.GetTempPath(), "qe-path-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var old = Environment.GetEnvironmentVariable("PATH");
        try
        {
            File.WriteAllText(Path.Combine(dir, "qe-fake-tool.exe"), "");
            Environment.SetEnvironmentVariable("PATH", @"\\localhost\nowhere;" + dir);
            Assert.AreEqual(Path.Combine(dir, "qe-fake-tool.exe"), ToolLocator.Find("qe-fake-tool.exe", null));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", old);
            Directory.Delete(dir, recursive: true);
        }
    }
}

[TestClass]
public sealed class ChildProcessLimitTests
{
    [TestMethod]
    public async Task RunAsync_KillsAToolPastItsLimit()
    {
        var ping = Path.Combine(Environment.SystemDirectory, "ping.exe");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (code, errors) = await ChildProcess.RunAsync(
            ping, ["-n", "30", "127.0.0.1"], null, CancellationToken.None, TimeSpan.FromMilliseconds(500));
        Assert.IsLessThan(10, clock.Elapsed.TotalSeconds);
        Assert.AreEqual("timed out", errors);
        Assert.AreNotEqual(0, code);
    }
}

[TestClass]
public sealed class InstantCutMuxerTests
{
    private static readonly ProbeInfo Info = new(
        TimeSpan.FromSeconds(100), 0, false, false, [new AudioStream(1, "aac", 2, 128_000)], 1920, 1080, 30);

    private static List<string> Cut(string output) =>
        [.. FfmpegArgs.Build(new EncodeRequest("i", Preset.Small, Mode: OutputMode.InstantCut), Info, output)];

    [TestMethod]
    [DataRow(".m4v", "mp4")] // not the ipod muxer: it refuses HEVC
    [DataRow(".mp4", "mp4")]
    [DataRow(".mkv", "matroska")]
    [DataRow(".MTS", "mpegts")]
    public void NamesTheMuxer(string extension, string muxer)
    {
        var args = Cut("o.tmp" + extension);
        Assert.AreEqual(muxer, args[args.IndexOf("-f") + 1]);
    }

    [TestMethod]
    public void EveryMenuExtensionHasOne_AndPlaylistsFallBackToMkv()
    {
        foreach (var extension in ShellMenu.Extensions.Append(".ts"))
            Assert.IsTrue(FfmpegArgs.Muxers.ContainsKey(extension), extension);
        foreach (var odd in new[] { ".m3u8", ".mpd", ".txt", "" })
            Assert.AreEqual(".mkv", OutputNaming.Extension(@"D:\v\a" + odd, OutputMode.InstantCut), odd);
        Assert.AreEqual(".m4v", OutputNaming.Extension(@"D:\v\a.m4v", OutputMode.InstantCut));
    }
}

[TestClass]
public sealed class ShellMenuStaleTests
{
    private RegistryKey _scratch = null!;
    private string _path = null!;

    [TestInitialize]
    public void Init()
    {
        _path = "Software\\QuickEncode-tests-" + Guid.NewGuid().ToString("N");
        _scratch = Registry.CurrentUser.CreateSubKey(_path);
    }

    [TestCleanup]
    public void Clean()
    {
        _scratch.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_path, throwOnMissingSubKey: false);
    }

    private const string Shell = @"Software\Classes\SystemFileAssociations\.mp4\shell\QuickEncode\shell";

    private string[] Items()
    {
        using var shell = _scratch.OpenSubKey(Shell);
        return shell!.GetSubKeyNames();
    }

    [TestMethod]
    public void Add_RemovesItemsOfAnOlderLayout()
    {
        ShellMenu.Add(_scratch, @"C:\Apps\QuickEncode.exe");
        _scratch.CreateSubKey(Shell + @"\3old").Dispose();
        ShellMenu.Add(_scratch, @"C:\Apps\QuickEncode.exe");
        CollectionAssert.AreEquivalent(new[] { "1small", "2compatible", "3cut" }, Items());
    }

    [TestMethod]
    public void Refresh_LeavesAMenuWhoseExeExists_AndNeverPointsAtTemp()
    {
        var here = typeof(ShellMenuStaleTests).Assembly.Location;
        ShellMenu.Add(_scratch, here);
        ShellMenu.Refresh(_scratch, Environment.SystemDirectory + @"\other.exe");
        using (var key = _scratch.OpenSubKey(@"Software\Classes\SystemFileAssociations\.mp4\shell\QuickEncode"))
            Assert.AreEqual(here + ",0", key!.GetValue("Icon"));

        ShellMenu.Add(_scratch, @"C:\Apps\Gone\QuickEncode.exe");
        ShellMenu.Refresh(_scratch, Path.Combine(Path.GetTempPath(), "QuickEncode.exe"));
        using (var key = _scratch.OpenSubKey(@"Software\Classes\SystemFileAssociations\.mp4\shell\QuickEncode"))
            Assert.AreEqual(@"C:\Apps\Gone\QuickEncode.exe,0", key!.GetValue("Icon"));
    }
}
