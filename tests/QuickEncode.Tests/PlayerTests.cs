using System.Text;
using System.Text.Json;
using QuickEncode;

namespace QuickEncode.Tests;

[TestClass]
public sealed class MpvIpcTests
{
    private const string Pipe = "qe-mpv-0123456789abcdef";

    // ---- launch ----

    [TestMethod]
    public void Args_AreTheHardenedSet_AndNothingElse()
    {
        var args = MpvIpc.Args(0x1A2B, "matroska", Pipe);
        string[] expected =
        [
            "--no-config", "--load-scripts=no", "--ytdl=no", "--demuxer=lavf", "--demuxer-lavf-format=matroska",
            "--demuxer-lavf-o=protocol_whitelist=file", "--load-unsafe-playlists=no", "--idle=yes", "--keep-open=always",
            "--no-terminal", "--osc=no", "--hwdec=auto", "--wid=6699", @"--input-ipc-server=\\.\pipe\" + Pipe,
            "--input-default-bindings=no", "--input-vo-keyboard=no", "--input-cursor=no", "--pause", "--osd-level=0",
        ];
        CollectionAssert.AreEqual(expected, args.ToArray());
        Assert.IsFalse(args.Any(a => !a.StartsWith("--")), "no file or other positional argument on the command line");
    }

    [TestMethod]
    public void Args_WidIsDecimal_AndLargeHandlesSurvive() =>
        CollectionAssert.Contains(MpvIpc.Args(unchecked((nint)0x7FFF_FFFF_FFFF), "mov", Pipe).ToArray(), "--wid=140737488355327");

    [TestMethod]
    [DataRow("")]
    [DataRow("mp4")]
    [DataRow("mov,mp4")]
    [DataRow("mov --script=x")]
    [DataRow("mov\n--ytdl=yes")]
    [DataRow("hls")]
    public void Args_RefuseAContainerThatIsNotOnTheList(string format) =>
        Assert.Throws<ArgumentException>(() => MpvIpc.Args(1, format, Pipe));

    // ---- commands ----

    [TestMethod]
    public void Command_IsOneJsonLine()
    {
        var line = MpvIpc.Command(7, "set_property", "pause", true);
        Assert.AreEqual("{\"command\":[\"set_property\",\"pause\",true],\"request_id\":7}\n", line);
        Assert.AreEqual(1, line.Count(c => c == '\n'));
    }

    [TestMethod]
    public void Command_ValuesCannotBreakOut()
    {
        var path = "C:\\v\\a \"b\"\\c,]}\n{\"command\":[\"quit\"]}.mkv";
        var line = MpvIpc.Command(3, "loadfile", path, "replace");
        Assert.AreEqual(1, line.Count(c => c == '\n'), "a newline in a value is escaped, not sent");
        using var doc = JsonDocument.Parse(line);
        var command = doc.RootElement.GetProperty("command");
        Assert.AreEqual(3, command.GetArrayLength());
        Assert.AreEqual("loadfile", command[0].GetString());
        Assert.AreEqual(path, command[1].GetString());
        Assert.AreEqual("replace", command[2].GetString());
        Assert.AreEqual(3, doc.RootElement.GetProperty("request_id").GetInt32());
    }

    [TestMethod]
    public void Command_NumbersAreNumbers_UsingAPoint()
    {
        using var doc = JsonDocument.Parse(MpvIpc.Command(1, "seek", 12.5, "absolute+exact"));
        var command = doc.RootElement.GetProperty("command");
        Assert.AreEqual(JsonValueKind.Number, command[1].ValueKind);
        Assert.AreEqual(12.5, command[1].GetDouble());
        Assert.AreEqual("absolute+exact", command[2].GetString());
        StringAssert.Contains(MpvIpc.Command(1, "set_property", "volume", 80), "\"volume\",80]");
    }

    [TestMethod]
    public void Seek_ExactOnRelease_KeyframesWhileDragging()
    {
        Assert.AreEqual("absolute+exact", MpvIpc.SeekMode(true));
        Assert.AreEqual("absolute+keyframes", MpvIpc.SeekMode(false));
    }

    [TestMethod]
    public void CropValue_IsWidthHeightOffset_EmptyForNone()
    {
        Assert.AreEqual("1280x720+100+50", MpvIpc.CropValue(new CropRect(100, 50, 1280, 720)));
        Assert.AreEqual("", MpvIpc.CropValue(null));
    }

    // ---- replies and events ----

    [TestMethod]
    public void Parse_PositionAndPause()
    {
        var position = MpvIpc.Parse("{\"event\":\"property-change\",\"id\":1,\"name\":\"time-pos\",\"data\":12.345}");
        Assert.AreEqual(new MpvIpc.Message(MpvIpc.Kind.Position, 12.345), position);
        Assert.AreEqual(new MpvIpc.Message(MpvIpc.Kind.Position, 3), MpvIpc.Parse("{\"event\":\"property-change\",\"id\":1,\"data\":3}"));
        Assert.AreEqual(new MpvIpc.Message(MpvIpc.Kind.Paused, Flag: true),
            MpvIpc.Parse("{\"event\":\"property-change\",\"id\":2,\"name\":\"pause\",\"data\":true}"));
        Assert.AreEqual(new MpvIpc.Message(MpvIpc.Kind.Paused, Flag: false),
            MpvIpc.Parse("{\"event\":\"property-change\",\"id\":2,\"data\":false}"));
    }

    [TestMethod]
    public void Parse_NegativeTime_BecomesZero() =>
        Assert.AreEqual(new MpvIpc.Message(MpvIpc.Kind.Position, 0), MpvIpc.Parse("{\"event\":\"property-change\",\"id\":1,\"data\":-0.04}"));

    [TestMethod]
    public void Parse_FileLoaded_AndFailedEnd()
    {
        Assert.AreEqual(new MpvIpc.Message(MpvIpc.Kind.FileLoaded), MpvIpc.Parse("{\"event\":\"file-loaded\"}"));
        Assert.AreEqual(new MpvIpc.Message(MpvIpc.Kind.Failed),
            MpvIpc.Parse("{\"event\":\"end-file\",\"reason\":\"error\",\"file_error\":\"loading failed\"}"));
    }

    [TestMethod]
    [DataRow("{\"event\":\"end-file\",\"reason\":\"eof\"}")]
    [DataRow("{\"event\":\"end-file\",\"reason\":\"stop\"}")]
    [DataRow("{\"event\":\"end-file\"}")]
    [DataRow("{\"event\":\"end-file\",\"reason\":5}")]
    [DataRow("{\"event\":\"idle\"}")]
    [DataRow("{\"event\":\"seek\"}")]
    [DataRow("{\"event\":\"playback-restart\"}")]
    [DataRow("{\"event\":\"client-message\",\"args\":[\"x\"]}")]
    [DataRow("{\"event\":5}")]
    [DataRow("{\"request_id\":3,\"error\":\"success\"}")]
    [DataRow("{\"request_id\":3,\"error\":\"property unavailable\",\"data\":null}")]
    [DataRow("{\"event\":\"property-change\",\"id\":1,\"data\":null}")]
    [DataRow("{\"event\":\"property-change\",\"id\":1,\"data\":\"12\"}")]
    [DataRow("{\"event\":\"property-change\",\"id\":1,\"data\":true}")]
    [DataRow("{\"event\":\"property-change\",\"id\":2,\"data\":1}")]
    [DataRow("{\"event\":\"property-change\",\"id\":2,\"data\":\"yes\"}")]
    [DataRow("{\"event\":\"property-change\",\"id\":9,\"data\":1}")]
    [DataRow("{\"event\":\"property-change\",\"id\":\"1\",\"data\":1}")]
    [DataRow("{\"event\":\"property-change\",\"data\":1}")]
    [DataRow("{\"event\":\"property-change\",\"id\":1}")]
    [DataRow("[1,2,3]")]
    [DataRow("\"event\"")]
    [DataRow("42")]
    [DataRow("null")]
    [DataRow("{\"event\":")]
    [DataRow("not json")]
    [DataRow("")]
    [DataRow("{\"event\":\"property-change\",\"id\":1,\"data\":1e999}")]
    public void Parse_IgnoresEverythingElse(string line) => Assert.IsNull(MpvIpc.Parse(line), line);

    [TestMethod]
    public void Parse_DeepOrHugeInput_IsIgnoredNotThrown()
    {
        Assert.IsNull(MpvIpc.Parse(new string('[', 5000)));
        Assert.IsNull(MpvIpc.Parse("{\"event\":\"file-loaded\",\"x\":" + string.Concat(Enumerable.Repeat("[", 50)) + "}"));
        Assert.IsNull(MpvIpc.Parse("{\"event\":\"file-loaded\",\"x\":\"" + new string('a', MpvIpc.MaxLine) + "\"}"));
    }

    [TestMethod]
    public void Parse_ExtraFieldsAreFine() =>
        Assert.AreEqual(new MpvIpc.Message(MpvIpc.Kind.FileLoaded), MpvIpc.Parse("{\"event\":\"file-loaded\",\"junk\":{\"a\":[1,2]}}"));

    // ---- reader ----

    private static async Task<List<string>> Read(byte[] bytes, int max = MpvIpc.MaxLine, int chunk = int.MaxValue)
    {
        var lines = new List<string>();
        await foreach (var line in MpvIpc.Lines(new Chunked(bytes, chunk), max, CancellationToken.None)) lines.Add(line);
        return lines;
    }

    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    [TestMethod]
    public async Task Lines_SplitOnNewline_AndDropTheReturn()
    {
        CollectionAssert.AreEqual(new[] { "a", "bb", "", "c" }, await Read(B("a\nbb\r\n\nc\n")));
    }

    [TestMethod]
    public async Task Lines_AnUnfinishedLastLine_IsNotAMessage() =>
        CollectionAssert.AreEqual(new[] { "a" }, await Read(B("a\nhalf")));

    [TestMethod]
    public async Task Lines_AreJoinedAcrossReads()
    {
        var text = "{\"event\":\"file-loaded\"}\n{\"event\":\"idle\"}\n";
        foreach (var chunk in new[] { 1, 2, 3, 7, 4096 })
            CollectionAssert.AreEqual(new[] { "{\"event\":\"file-loaded\"}", "{\"event\":\"idle\"}" }, await Read(B(text), chunk: chunk), $"chunk {chunk}");
    }

    [TestMethod]
    public async Task Lines_AnOverlongLine_IsDroppedWhole_AndTheNextOneSurvives()
    {
        var huge = new string('x', 100);
        foreach (var chunk in new[] { 1, 5, 64, 4096 })
        {
            CollectionAssert.AreEqual(new[] { "ok", "after" }, await Read(B($"ok\n{huge}\nafter\n"), max: 50, chunk: chunk), $"chunk {chunk}");
        }
    }

    [TestMethod]
    public async Task Lines_ExactlyTheLimitPasses_OneMoreIsDropped()
    {
        CollectionAssert.AreEqual(new[] { new string('a', 10) }, await Read(B(new string('a', 10) + "\n"), max: 10));
        CollectionAssert.AreEqual(Array.Empty<string>(), await Read(B(new string('a', 11) + "\n"), max: 10));
        CollectionAssert.AreEqual(Array.Empty<string>(), await Read(B(new string('a', 11) + "\n"), max: 10, chunk: 3));
    }

    [TestMethod]
    public async Task Lines_AHugeLineWithoutANewline_NeverGrowsPastTheLimit()
    {
        // 50 MB with no newline: must be consumed and dropped without being held.
        var lines = new List<string>();
        await foreach (var line in MpvIpc.Lines(new Endless(50 * 1024 * 1024), MpvIpc.MaxLine, CancellationToken.None)) lines.Add(line);
        Assert.IsEmpty(lines);
    }

    [TestMethod]
    public async Task Lines_Cancel_Stops()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in MpvIpc.Lines(new Chunked(B("a\n"), 1), 10, cts.Token)) { }
        });
    }

    [TestMethod]
    public async Task Lines_MultibyteTextSplitAcrossReads_IsDecoded() =>
        CollectionAssert.AreEqual(new[] { "кино ✂" }, await Read(B("кино ✂\n"), chunk: 1));

    // A stream that hands out at most `chunk` bytes per read.
    private sealed class Chunked(byte[] data, int chunk) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, chunk)], cancel);
    }

    // A stream of `length` letters and no newline.
    private sealed class Endless(long length) : Stream
    {
        private long _left = length;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default)
        {
            var n = (int)Math.Min(buffer.Length, _left);
            buffer.Span[..n].Fill((byte)'z');
            _left -= n;
            return ValueTask.FromResult(n);
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

[TestClass]
public sealed class CutMenuTests
{
    private const string Exe = @"C:\Apps\QuickEncode.exe";
    private Microsoft.Win32.RegistryKey _scratch = null!;
    private string _path = null!;

    [TestInitialize]
    public void Init()
    {
        _path = "Software\\QuickEncode-tests-" + Guid.NewGuid().ToString("N");
        _scratch = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(_path);
    }

    [TestCleanup]
    public void Clean()
    {
        _scratch.Dispose();
        Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(_path, throwOnMissingSubKey: false);
    }

    private string? Value(string subKey, string name = "")
    {
        using var key = _scratch.OpenSubKey(@"Software\Classes\SystemFileAssociations\" + subKey);
        return key?.GetValue(name) as string;
    }

    [TestMethod]
    public void Add_WritesASingleSelectCutItem_AfterThePresets()
    {
        ShellMenu.Add(_scratch, Exe);
        foreach (var extension in ShellMenu.Extensions)
        {
            var cut = $@"{extension}\shell\QuickEncode\shell\3cut";
            Assert.AreEqual("Cut & encode…", Value(cut, "MUIVerb"));
            Assert.AreEqual("Single", Value(cut, "MultiSelectModel"));
            Assert.AreEqual($"\"{Exe}\" --cut \"%1\"", Value(cut + @"\command"));
            Assert.AreEqual("Player", Value($@"{extension}\shell\QuickEncode\shell\1small", "MultiSelectModel"));
            Assert.AreEqual("Player", Value($@"{extension}\shell\QuickEncode", "MultiSelectModel"));
        }
    }

    [TestMethod]
    public void AnInstallWithoutTheCutItem_IsRewrittenByRefresh()
    {
        var here = typeof(CutMenuTests).Assembly.Location; // an exe that exists, so only the layout is stale
        ShellMenu.Add(_scratch, here);
        foreach (var extension in ShellMenu.Extensions)
            using (var shell = _scratch.OpenSubKey($@"Software\Classes\SystemFileAssociations\{extension}\shell\QuickEncode\shell", writable: true))
                shell!.DeleteSubKeyTree("3cut");
        Assert.IsNull(Value(@".mp4\shell\QuickEncode\shell\3cut", "MUIVerb"));

        ShellMenu.Refresh(_scratch, here);

        Assert.AreEqual("Cut & encode…", Value(@".mp4\shell\QuickEncode\shell\3cut", "MUIVerb"));
        Assert.AreEqual("Cut & encode…", Value(@".mpeg\shell\QuickEncode\shell\3cut", "MUIVerb"));
    }
}
