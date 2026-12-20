using Microsoft.Win32;
using QuickEncode;

namespace QuickEncode.Tests;

[TestClass]
public sealed class SizeAndTimeTests
{
    [TestMethod]
    [DataRow(0L, "0 KB")]
    [DataRow(1L, "1 KB")]
    [DataRow(512L * 1024, "512 KB")]
    [DataRow(612L << 20, "612 MB")]
    [DataRow(4_400_000_000L, "4.1 GB")]
    public void SizeText_UsesExplorersUnits(long bytes, string expected) => Assert.AreEqual(expected, SizeText.Of(bytes));

    [TestMethod]
    public void Change_ShowsBeforeThenAfter()
    {
        Assert.AreEqual("", SizeText.Change(null, 5));
        Assert.AreEqual("612 MB", SizeText.Change(612L << 20, null));
        Assert.AreEqual("612 MB → 100 MB", SizeText.Change(612L << 20, 100L << 20));
    }

    [TestMethod]
    [DataRow(10, "<1 min")]
    [DataRow(60, "~1 min")]
    [DataRow(240, "~4 min")]
    [DataRow(3600 + 5 * 60, "~1 h 5 min")]
    public void TimeText(int seconds, string expected) =>
        Assert.AreEqual(expected, QueueProgress.TimeText(TimeSpan.FromSeconds(seconds)));

    [TestMethod]
    public void Remaining_ScalesWaitingFilesByTheCurrentPace()
    {
        // Half of a 100-byte file left takes 60 s; 100 more bytes waiting take twice as long again.
        Assert.AreEqual(TimeSpan.FromSeconds(180), QueueProgress.Remaining(TimeSpan.FromSeconds(60), 50, 100, 100));
        Assert.AreEqual(TimeSpan.FromSeconds(60), QueueProgress.Remaining(TimeSpan.FromSeconds(60), 50, 100, 0));
        // Sizes unknown: only the current file is counted.
        Assert.AreEqual(TimeSpan.FromSeconds(60), QueueProgress.Remaining(TimeSpan.FromSeconds(60), 50, 0, 500));
    }

    [TestMethod]
    public async Task QueueRecordsSizesAndOutput()
    {
        var sizes = new Dictionary<string, long> { [@"C:\v\a.mp4"] = 1000, [@"C:\v\a_small.mp4"] = 100 };
        var drained = new TaskCompletionSource();
        var queue = new EncodeQueue(
            (_, _, _) => Task.FromResult((Outcome.Done, @"C:\v\a_small.mp4")), null,
            path => sizes.TryGetValue(path, out var size) ? size : null);
        queue.Drained += () => drained.TrySetResult();
        queue.Add([new EncodeRequest(@"C:\v\a.mp4", Preset.Small)]);
        await drained.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var job = queue.Jobs.Single();
        Assert.AreEqual(@"C:\v\a_small.mp4", job.Output);
        Assert.AreEqual(SizeText.Change(1000, 100), job.Sizes);
    }
}

[TestClass]
public sealed class VerbTests
{
    [TestMethod]
    public void EveryVerbIsAcceptedByTheCommandLine()
    {
        foreach (var verb in Verbs.All)
        {
            var (preset, _, files) = Cli.Parse(["--preset", verb.Argument.ToUpperInvariant(), "a.mkv"]);
            Assert.AreEqual(verb.Preset, preset);
            CollectionAssert.AreEqual(new[] { "a.mkv" }, files);
        }
    }

    [TestMethod]
    public void VerbsAreDistinct()
    {
        Assert.HasCount(Verbs.All.Count, Verbs.All.Select(v => v.Argument).Distinct());
        Assert.HasCount(Verbs.All.Count, Verbs.All.Select(v => v.Preset).Distinct());
    }
}

/// <summary>The registry code runs against a scratch key, never against the real Explorer keys.</summary>
[TestClass]
public sealed class ShellMenuTests
{
    private const string Exe = @"C:\Apps\QuickEncode.exe";
    private RegistryKey _scratch = null!;
    private string _path = null!;

    [TestInitialize]
    public void Init()
    {
        _path = "Software\\QuickEncode-tests-" + Guid.NewGuid().ToString("N"); // parallel tests: one root each
        _scratch = Registry.CurrentUser.CreateSubKey(_path);
    }

    [TestCleanup]
    public void Clean()
    {
        _scratch.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_path, throwOnMissingSubKey: false);
    }

    private string? Value(string subKey, string? name = "")
    {
        using var key = _scratch.OpenSubKey(@"Software\Classes\SystemFileAssociations\" + subKey);
        return key?.GetValue(name) as string;
    }

    [TestMethod]
    public void Add_WritesOneCascadingMenuPerExtension()
    {
        ShellMenu.Add(_scratch, Exe);

        foreach (var extension in ShellMenu.Extensions)
        {
            var menu = $@"{extension}\shell\QuickEncode";
            Assert.AreEqual("QuickEncode", Value(menu, "MUIVerb"));
            Assert.AreEqual("", Value(menu, "SubCommands")); // present and empty: the items are the shell\ keys
            Assert.AreEqual("Player", Value(menu, "MultiSelectModel"));
            Assert.AreEqual(Exe + ",0", Value(menu, "Icon"));
            Assert.AreEqual("Small (H.265)", Value(menu + @"\shell\1small", "MUIVerb"));
            Assert.AreEqual("Compatible (H.264)", Value(menu + @"\shell\2compatible", "MUIVerb"));
            Assert.AreEqual($"\"{Exe}\" --preset small \"%1\"", Value(menu + @"\shell\1small\command"));
            Assert.AreEqual($"\"{Exe}\" --preset compatible \"%1\"", Value(menu + @"\shell\2compatible\command"));
        }
        Assert.IsNull(Value(@".ts\shell\QuickEncode", "MUIVerb")); // TypeScript files stay clean
    }

    [TestMethod]
    public void Add_RemovesTheOldFlatEntries()
    {
        foreach (var extension in new[] { ".mp4", ".ts" })
            foreach (var name in new[] { "QuickEncode.Small", "QuickEncode.Compatible" })
                using (var old = _scratch.CreateSubKey($@"Software\Classes\SystemFileAssociations\{extension}\shell\{name}"))
                    old.SetValue("MUIVerb", "Encode: old");

        Assert.IsTrue(ShellMenu.IsInstalled(_scratch)); // the old layout counts as installed
        ShellMenu.Refresh(_scratch, Exe);

        Assert.IsNull(Value(@".mp4\shell\QuickEncode.Small", "MUIVerb"));
        Assert.IsNull(Value(@".mp4\shell\QuickEncode.Compatible", "MUIVerb"));
        Assert.IsNull(Value(@".ts\shell\QuickEncode.Small", "MUIVerb"));
        Assert.AreEqual("QuickEncode", Value(@".mp4\shell\QuickEncode", "MUIVerb"));
    }

    [TestMethod]
    public void Refresh_RepointsAnInstalledMenuAndLeavesAnAbsentOneAlone()
    {
        ShellMenu.Refresh(_scratch, Exe);
        Assert.IsFalse(ShellMenu.IsInstalled(_scratch));

        ShellMenu.Add(_scratch, Exe);
        ShellMenu.Refresh(_scratch, @"D:\Moved\QuickEncode.exe");
        Assert.AreEqual("\"D:\\Moved\\QuickEncode.exe\" --preset small \"%1\"",
            Value(@".mkv\shell\QuickEncode\shell\1small\command"));
    }

    [TestMethod]
    public void Remove_DeletesEverythingItWrote()
    {
        ShellMenu.Add(_scratch, Exe);
        Assert.IsTrue(ShellMenu.IsInstalled(_scratch));

        ShellMenu.Remove(_scratch);

        Assert.IsFalse(ShellMenu.IsInstalled(_scratch));
        Assert.IsNull(Value(@".mp4\shell\QuickEncode", "MUIVerb"));
    }
}
