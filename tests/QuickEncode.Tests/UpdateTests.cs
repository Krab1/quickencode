using System.Security.Cryptography;
using System.Text.Json;
using QuickEncode;

namespace QuickEncode.Tests;

[TestClass]
public sealed class UpdateTests
{
    private const string Base = "https://github.com/Krab1/quickencode/releases/download/v1.2.3/";

    private static string Release(string tag, params (string Name, string Url)[] assets) => JsonSerializer.Serialize(new
    {
        tag_name = tag,
        assets = assets.Select(a => new { name = a.Name, browser_download_url = a.Url }),
    });

    private static (string, string) Exe => ("QuickEncode.exe", Base + "QuickEncode.exe");
    private static (string, string) Sha => ("QuickEncode.exe.sha256", Base + "QuickEncode.exe.sha256");

    [TestMethod]
    [DataRow("v1.2.3", "1.2.3")]
    [DataRow("1.2.3", "1.2.3")]
    [DataRow("v1.2", "1.2.0")]
    public void ParseRelease_Good(string tag, string version)
    {
        var r = UpdateLogic.ParseRelease(Release(tag, ("notes.txt", "http://example.com/n"), Exe, Sha));
        Assert.IsNotNull(r);
        Assert.AreEqual(Version.Parse(version), r.Version);
        Assert.AreEqual(Base + "QuickEncode.exe", r.Exe.AbsoluteUri);
        Assert.AreEqual(Base + "QuickEncode.exe.sha256", r.Sha.AbsoluteUri);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("garbage")]
    [DataRow("[]")]
    [DataRow("null")]
    [DataRow("{\"message\":\"Not Found\"}")]
    [DataRow("{\"tag_name\":5,\"assets\":[]}")]
    [DataRow("{\"tag_name\":\"v1.0.0\",\"assets\":{}}")]
    [DataRow("{\"tag_name\":\"v1.0.0\",\"assets\":[1]}")]
    public void ParseRelease_Unreadable_IsNull(string json) => Assert.IsNull(UpdateLogic.ParseRelease(json));

    [TestMethod]
    public void ParseRelease_NotInstallable_IsNull()
    {
        Assert.IsNull(UpdateLogic.ParseRelease(Release("v1.2.3", Exe)), "no checksum");
        Assert.IsNull(UpdateLogic.ParseRelease(Release("v1.2.3", Sha)), "no exe");
        Assert.IsNull(UpdateLogic.ParseRelease(Release("nightly", Exe, Sha)), "no version");
        Assert.IsNull(UpdateLogic.ParseRelease(Release("v1.2.3", ("QuickEncode.exe", "https://evil.example/QuickEncode.exe"), Sha)));
        Assert.IsNull(UpdateLogic.ParseRelease(Release("v1.2.3", Exe, ("QuickEncode.exe.sha256", "http://github.com/x"))));
    }

    [TestMethod]
    [DataRow("https://github.com/a/b", true)]
    [DataRow("https://objects.githubusercontent.com/a", true)]
    [DataRow("https://release-assets.githubusercontent.com/a?sig=1", true)]
    [DataRow("http://github.com/a", false)]
    [DataRow("https://github.com:8443/a", false)]
    [DataRow("https://github.com.evil.example/a", false)]
    [DataRow("https://github.com@evil.example/a", false)]
    [DataRow("https://raw.githubusercontent.com/a", false)]
    [DataRow("file:///C:/a", false)]
    public void IsAllowedUrl_Table(string url, bool expected) =>
        Assert.AreEqual(expected, UpdateLogic.IsAllowedUrl(new Uri(url)));

    [TestMethod]
    [DataRow("1.0.1", "1.0.0", true)]
    [DataRow("1.10.0", "1.9.0", true)]
    [DataRow("1.0.0", "1.0.0", false)]
    [DataRow("1.0", "1.0.0.0", false)]
    [DataRow("0.9.9", "1.0.0", false)]
    public void IsNewer_Table(string candidate, string current, bool expected) =>
        Assert.AreEqual(expected, UpdateLogic.IsNewer(Version.Parse(candidate), Version.Parse(current)));

    [TestMethod]
    public void HashMatches_HexWithOrWithoutName()
    {
        var hash = SHA256.HashData([1, 2, 3]);
        var hex = Convert.ToHexString(hash);
        Assert.IsTrue(UpdateLogic.HashMatches(hex, hash));
        Assert.IsTrue(UpdateLogic.HashMatches(hex.ToLowerInvariant() + "  QuickEncode.exe\r\n", hash));
        Assert.IsFalse(UpdateLogic.HashMatches("", hash));
        Assert.IsFalse(UpdateLogic.HashMatches("   \n", hash));
        Assert.IsFalse(UpdateLogic.HashMatches(hex[..^1], hash));
        Assert.IsFalse(UpdateLogic.HashMatches("QuickEncode.exe  " + hex, hash));
        Assert.IsFalse(UpdateLogic.HashMatches(hex, SHA256.HashData([1, 2, 4])));
    }

    [TestMethod]
    [DataRow(@"C:\a\QuickEncode.exe", true)]
    [DataRow(@"C:\a\quickencode.EXE", true)]
    [DataRow(@"C:\a\QuickEncode (1).exe", false)]
    [DataRow(@"C:\a\dotnet.exe", false)]
    public void IsUpdatableName_Table(string path, bool expected) =>
        Assert.AreEqual(expected, UpdateLogic.IsUpdatableName(path));

    [TestMethod]
    [DataRow("1.2.3.0", true)]
    [DataRow("1.2.3", true)]
    [DataRow("1.2.4.0", false)]
    [DataRow("", false)]
    [DataRow(null, false)]
    public void VersionMatches_Table(string? fileVersion, bool expected) =>
        Assert.AreEqual(expected, UpdateLogic.VersionMatches(fileVersion, new Version(1, 2, 3)));

    [TestMethod]
    public void CanWriteBeside_LeavesNothing_FalseForAMissingFolder()
    {
        InTemp(exe =>
        {
            Assert.IsTrue(Updater.CanWriteBeside(exe));
            Assert.IsEmpty(Directory.GetFiles(Path.GetDirectoryName(exe)!));
            Assert.IsFalse(Updater.CanWriteBeside(Path.Combine(exe, "missing", "x.exe")));
        });
    }

    [TestMethod]
    public void CheckDue_OncePerDay()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        Assert.IsTrue(UpdateLogic.CheckDue(null, now));
        Assert.IsFalse(UpdateLogic.CheckDue(now, now));
        Assert.IsFalse(UpdateLogic.CheckDue(now.AddHours(-23.9), now));
        Assert.IsTrue(UpdateLogic.CheckDue(now.AddHours(-24), now));
        Assert.IsTrue(UpdateLogic.CheckDue(now.AddHours(1), now), "clock set back");
    }

    [TestMethod]
    public void StripWaitPid_RemovesThePair_BeforeCliSeesIt()
    {
        var (pid, args) = UpdateLogic.StripWaitPid(["--wait-pid", "42", "--tray"]);
        Assert.AreEqual(42, pid);
        CollectionAssert.AreEqual(new[] { "--tray" }, args);

        (pid, args) = UpdateLogic.StripWaitPid(["a.mp4"]);
        Assert.IsNull(pid);
        CollectionAssert.AreEqual(new[] { "a.mp4" }, args);

        Assert.IsNull(UpdateLogic.StripWaitPid(["--wait-pid"]).WaitPid);
        Assert.IsNull(UpdateLogic.StripWaitPid(["--wait-pid", "x"]).WaitPid);
    }

    [TestMethod]
    public void ShouldShow_AfterHiddenRestart_StaysHidden()
    {
        Assert.IsFalse(Lifecycle.ShouldShow(0, trayLaunch: true, new AppSettings(), restarted: true));
        Assert.IsTrue(Lifecycle.ShouldShow(0, trayLaunch: false, new AppSettings(), restarted: true));
    }

    [TestMethod]
    public void Settings_CheckForUpdates_DefaultsOn_LastCheckRoundTrips()
    {
        Assert.IsTrue(SettingsJson.Parse("{}").CheckForUpdates);
        var when = new DateTimeOffset(2026, 6, 1, 12, 30, 0, TimeSpan.Zero);
        var s = SettingsJson.Parse(SettingsJson.Serialize(new() { CheckForUpdates = false, LastUpdateCheck = when }));
        Assert.IsFalse(s.CheckForUpdates);
        Assert.AreEqual(when, s.LastUpdateCheck);
    }

    [TestMethod]
    public async Task CopyCapped_StopsPastTheLimit()
    {
        var to = new MemoryStream();
        await Updater.CopyCappedAsync(new MemoryStream(new byte[100]), to, 100, default);
        Assert.AreEqual(100, to.Length);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            Updater.CopyCappedAsync(new MemoryStream(new byte[101]), new MemoryStream(), 100, default));
    }

    [TestMethod]
    public void Swap_ReplacesKeepingOld_CleanUpRemovesIt()
    {
        InTemp(exe =>
        {
            File.WriteAllText(exe, "one");
            File.WriteAllText(exe + ".old", "leftover");
            File.WriteAllText(exe + ".new", "two");
            Updater.Swap(exe, exe + ".new");
            Assert.AreEqual("two", File.ReadAllText(exe));
            Assert.AreEqual("one", File.ReadAllText(exe + ".old"));
            Updater.CleanUp(exe);
            Assert.IsFalse(File.Exists(exe + ".old"));
            Assert.IsTrue(File.Exists(exe));
        });
    }

    [TestMethod]
    public void Swap_Failure_PutsTheOldExeBack()
    {
        InTemp(exe =>
        {
            File.WriteAllText(exe, "one");
            Assert.ThrowsExactly<FileNotFoundException>(() => Updater.Swap(exe, exe + ".new"));
            Assert.AreEqual("one", File.ReadAllText(exe));
            Assert.IsFalse(File.Exists(exe + ".old"));
        });
    }

    private static void InTemp(Action<string> test)
    {
        var folder = Directory.CreateTempSubdirectory("qe-test-");
        try { test(Path.Combine(folder.FullName, "QuickEncode.exe")); }
        finally { folder.Delete(recursive: true); }
    }
}
