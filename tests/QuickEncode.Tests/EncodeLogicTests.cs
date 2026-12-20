using QuickEncode;

namespace QuickEncode.Tests;

[TestClass]
public sealed class ProbeTests
{
    private const string Hdr10Mkv = """
    {
      "streams": [
        { "index": 0, "codec_type": "video", "codec_name": "mjpeg", "disposition": { "attached_pic": 1 } },
        { "index": 1, "codec_type": "video", "codec_name": "hevc", "pix_fmt": "yuv420p10le",
          "color_transfer": "smpte2084", "disposition": { "attached_pic": 0 } },
        { "index": 2, "codec_type": "audio", "codec_name": "truehd", "channels": 8 },
        { "index": 3, "codec_type": "subtitle", "codec_name": "subrip" },
        { "index": 4, "codec_type": "audio", "codec_name": "aac", "channels": 2 },
        { "index": 5, "codec_type": "data" }
      ],
      "format": { "duration": "12.500000" }
    }
    """;

    [TestMethod]
    public void SkipsCoverArt_KeepsOnlyAudio_ReadsHdrAndDuration()
    {
        var info = Probe.Parse(Hdr10Mkv)!;
        Assert.AreEqual(1, info.VideoIndex, "cover art must not be picked as the video stream");
        Assert.IsTrue(info.HighBitDepth);
        Assert.IsTrue(info.IsHdr);
        Assert.AreEqual(TimeSpan.FromSeconds(12.5), info.Duration);
        CollectionAssert.AreEqual(
            new[] { new AudioStream(2, "truehd", 8), new AudioStream(4, "aac", 2) }, info.Audio.ToArray());
    }

    [TestMethod]
    public void OnlyCoverArt_IsNotAVideo() => Assert.IsNull(Probe.Parse("""
        { "streams": [
            { "index": 0, "codec_type": "audio", "codec_name": "mp3", "channels": 2 },
            { "index": 1, "codec_type": "video", "codec_name": "png", "disposition": { "attached_pic": 1 } } ] }
        """));

    [TestMethod]
    [DataRow("")]
    [DataRow("not json")]
    [DataRow("{}")]
    [DataRow("""{ "streams": [] }""")]
    [DataRow("""{ "streams": [ { "index": 0, "codec_type": "audio", "codec_name": "aac" } ] }""")]
    public void UnusableJson_ReturnsNull(string json) => Assert.IsNull(Probe.Parse(json));

    [TestMethod]
    [DataRow("yuv420p", false)]
    [DataRow("nv12", false)]
    [DataRow("yuvj420p", false)]
    [DataRow("yuv420p10le", true)]
    [DataRow("yuv422p10le", true)]
    [DataRow("yuv420p12le", true)]
    [DataRow("p010le", true)]
    [DataRow("gbrp10le", true)]
    public void HighBitDepth_FromPixFmt(string pixFmt, bool expected) =>
        Assert.AreEqual(expected, Probe.Parse(Video($"\"pix_fmt\": \"{pixFmt}\""))!.HighBitDepth);

    [TestMethod]
    [DataRow("smpte2084", true)]
    [DataRow("arib-std-b67", true)]
    [DataRow("bt709", false)]
    public void Hdr_FromTransfer(string trc, bool expected) =>
        Assert.AreEqual(expected, Probe.Parse(Video($"\"color_transfer\": \"{trc}\""))!.IsHdr);

    [TestMethod]
    [DataRow("""{ "duration": "N/A" }""")]
    [DataRow("""{ }""")]
    public void MissingDuration_IsZero(string format) =>
        Assert.AreEqual(TimeSpan.Zero, Probe.Parse(Video("\"pix_fmt\": \"yuv420p\"", format))!.Duration);

    private static string Video(string extra, string format = """{ "duration": "1.0" }""") =>
        $$"""{ "streams": [ { "index": 0, "codec_type": "video", "codec_name": "h264", {{extra}} } ], "format": {{format}} }""";
}

[TestClass]
public sealed class FfmpegArgsTests
{
    private static ProbeInfo Info(bool tenBit = false, bool hdr = false, params AudioStream[] audio) =>
        new(TimeSpan.FromSeconds(10), 1, tenBit, hdr, audio);

    private static IReadOnlyList<string> Build(Preset p, ProbeInfo info, string input = "i", string output = "o") =>
        FfmpegArgs.Build(new EncodeRequest(input, p), info, output);

    private static string Value(IReadOnlyList<string> args, string key)
    {
        var i = args.ToList().IndexOf(key);
        Assert.IsGreaterThanOrEqualTo(0, i, $"{key} missing");
        return args[i + 1];
    }

    [TestMethod]
    public void InputAndOutputPassedVerbatim_OutputLast()
    {
        const string input = @"C:\a b\it's ünï.mkv", output = @"C:\a b\it's ünï_small.mp4";
        var args = Build(Preset.Small, Info(), input, output);
        Assert.AreEqual(input, Value(args, "-i"));
        Assert.AreEqual(output, args[^1]);
        Assert.AreEqual(1, args.Count(a => a == output));
    }

    [TestMethod]
    public void MapsOnlyVideoAndAudio_SoSubtitlesAndDataAreDropped()
    {
        var args = Build(Preset.Small, Info(audio: [new(2, "aac", 2), new(4, "dts", 6)]));
        var maps = args.Select((a, i) => (a, i)).Where(x => x.a == "-map").Select(x => args[x.i + 1]).ToArray();
        CollectionAssert.AreEqual(new[] { "0:1", "0:2", "0:4" }, maps);
    }

    [TestMethod]
    public void Small_IsHevcNvencCq28_8bit()
    {
        var args = Build(Preset.Small, Info());
        Assert.AreEqual("hevc_nvenc", Value(args, "-c:v"));
        Assert.AreEqual("28", Value(args, "-cq"));
        Assert.AreEqual("main", Value(args, "-profile:v"));
        StringAssert.EndsWith(Value(args, "-vf"), "format=yuv420p");
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void Small_KeepsTenBitAndHdrInTenBit(bool tenBit, bool hdr)
    {
        var args = Build(Preset.Small, Info(tenBit, hdr));
        Assert.AreEqual("main10", Value(args, "-profile:v"));
        StringAssert.EndsWith(Value(args, "-vf"), "format=p010le");
        Assert.DoesNotContain("tonemap", Value(args, "-vf"));
    }

    [TestMethod]
    [DataRow("aac", 2, "copy", null)]
    [DataRow("mp3", 2, "copy", null)]
    [DataRow("ac3", 6, "copy", null)]
    [DataRow("eac3", 6, "copy", null)]
    [DataRow("opus", 2, "copy", null)]
    [DataRow("alac", 2, "copy", null)]
    [DataRow("flac", 2, "aac", "192k")]
    [DataRow("pcm_s16le", 1, "aac", "192k")]
    [DataRow("dts", 6, "aac", "384k")]
    [DataRow("truehd", 3, "aac", "384k")]
    public void Small_AudioCopyOrAac(string codec, int channels, string expectedCodec, string? bitrate)
    {
        // The stream under test is the second audio output stream, so per-stream indexes are checked too.
        var args = Build(Preset.Small, Info(audio: [new(1, "aac", 2), new(2, codec, channels)]));
        Assert.AreEqual("copy", Value(args, "-c:a:0"));
        Assert.AreEqual(expectedCodec, Value(args, "-c:a:1"));
        if (bitrate is null) Assert.DoesNotContain("-b:a:1", args.ToList());
        else Assert.AreEqual(bitrate, Value(args, "-b:a:1"));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    public void Compatible_H264Yuv420pStereoAacFaststart_NoToneMapForSdr(bool tenBit, bool hdr)
    {
        var args = Build(Preset.Compatible, Info(tenBit, hdr, new AudioStream(1, "dts", 6)));
        Assert.AreEqual("h264_nvenc", Value(args, "-c:v"));
        Assert.AreEqual("aac", Value(args, "-c:a"));
        Assert.AreEqual("2", Value(args, "-ac"));
        Assert.AreEqual("+faststart", Value(args, "-movflags"));
        StringAssert.EndsWith(Value(args, "-vf"), "format=yuv420p");
        Assert.DoesNotContain("tonemap", Value(args, "-vf"));
        Assert.DoesNotContain("-color_trc", args.ToList());
        Assert.DoesNotContain("copy", args.ToList());
    }

    [TestMethod]
    public void Compatible_Hdr_ToneMapsToBt709BeforeYuv420p()
    {
        var args = Build(Preset.Compatible, Info(true, true));
        var vf = Value(args, "-vf");
        Assert.IsLessThan(vf.LastIndexOf("format=yuv420p", StringComparison.Ordinal), vf.IndexOf("tonemap=", StringComparison.Ordinal));
        Assert.AreEqual("bt709", Value(args, "-color_trc"));
        Assert.AreEqual("bt709", Value(args, "-color_primaries"));
        Assert.AreEqual("bt709", Value(args, "-colorspace"));
    }
}

[TestClass]
public sealed class OutputNamingTests
{
    [TestMethod]
    [DataRow(Preset.Small, "_small")]
    [DataRow(Preset.Compatible, "_compat")]
    public void Candidates_NameThenNumbered(Preset p, string suffix)
    {
        var src = Path.Combine(@"D:\Vids", "it's a ünï clip.mkv");
        CollectionAssert.AreEqual(
            new[]
            {
                $@"D:\Vids\it's a ünï clip{suffix}.mp4",
                $@"D:\Vids\it's a ünï clip{suffix} (2).mp4",
                $@"D:\Vids\it's a ünï clip{suffix} (3).mp4",
            },
            OutputNaming.Candidates(src, p).Take(3).ToArray());
    }

    [TestMethod]
    [DataRow(@"D:\v\x_small.mp4")]
    [DataRow(@"D:\v\x.mp4")]
    [DataRow(@"D:\v\noext")]
    [DataRow(@"D:\v\.mp4")]
    public void Candidates_NeverTheSource(string src)
    {
        foreach (var p in new[] { Preset.Small, Preset.Compatible })
            foreach (var c in OutputNaming.Candidates(src, p).Take(50))
                Assert.IsFalse(string.Equals(c, src, StringComparison.OrdinalIgnoreCase), c);
    }

    [TestMethod]
    public void Candidates_StayInSourceFolder()
    {
        foreach (var c in OutputNaming.Candidates(@"D:\a\b c\v.mov", Preset.Small).Take(5))
            Assert.AreEqual(@"D:\a\b c", Path.GetDirectoryName(c));
    }
}

[TestClass]
public sealed class ProgressTests
{
    private static readonly TimeSpan Ten = TimeSpan.FromSeconds(10);

    [TestMethod]
    [DataRow("out_time_us=5000000", 50.0)]
    [DataRow("out_time_us=0", 0.0)]
    [DataRow("out_time_us=-23220", 0.0)]
    [DataRow("out_time_us=99000000", 100.0)]
    [DataRow("progress=end", 100.0)]
    public void Percent_Parses(string line, double expected) =>
        Assert.AreEqual(expected, Progress.Percent(line, Ten)!.Value, 1e-9);

    [TestMethod]
    [DataRow("out_time_us=N/A")]
    [DataRow("out_time_ms=5000000")]
    [DataRow("progress=continue")]
    [DataRow("")]
    [DataRow("frame=12")]
    public void Percent_IgnoresOtherLines(string line) => Assert.IsNull(Progress.Percent(line, Ten));

    [TestMethod]
    public void Percent_UnknownDuration_OnlyEndCounts()
    {
        Assert.IsNull(Progress.Percent("out_time_us=5000000", TimeSpan.Zero));
        Assert.AreEqual(100.0, Progress.Percent("progress=end", TimeSpan.Zero));
    }
}

[TestClass]
public sealed class CliTests
{
    [TestMethod]
    [DataRow("small", Preset.Small)]
    [DataRow("compatible", Preset.Compatible)]
    [DataRow("Compatible", Preset.Compatible)]
    public void PresetAndPath(string value, Preset expected)
    {
        var (preset, _, files) = Cli.Parse(["--preset", value, @"C:\a b\it's ü.mkv"]);
        Assert.AreEqual(expected, preset);
        CollectionAssert.AreEqual(new[] { @"C:\a b\it's ü.mkv" }, files);
    }

    [TestMethod]
    public void NoPreset_AllFiles()
    {
        var (preset, _, files) = Cli.Parse(["a.mkv", "b.mp4"]);
        Assert.IsNull(preset);
        CollectionAssert.AreEqual(new[] { "a.mkv", "b.mp4" }, files);
    }

    [TestMethod]
    public void UnknownPresetValue_IsConsumedNotAFile()
    {
        var (preset, _, files) = Cli.Parse(["--preset", "huge", "a.mkv"]);
        Assert.IsNull(preset);
        CollectionAssert.AreEqual(new[] { "a.mkv" }, files);
    }

    [TestMethod]
    public void DanglingPreset_Ignored()
    {
        var (preset, _, files) = Cli.Parse(["a.mkv", "--preset"]);
        Assert.IsNull(preset);
        CollectionAssert.AreEqual(new[] { "a.mkv" }, files);
    }

    [TestMethod]
    public void Empty() => Assert.IsEmpty(Cli.Parse([]).Files);
}
