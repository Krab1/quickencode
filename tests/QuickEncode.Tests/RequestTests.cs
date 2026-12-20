using QuickEncode;

namespace QuickEncode.Tests;

[TestClass]
public sealed class RequestArgsTests
{
    private static readonly ProbeInfo Info = new(
        TimeSpan.FromSeconds(100), 0, false, false, [new AudioStream(1, "aac", 2, 128_000)], 1920, 1080, 30);

    private static readonly EncodeRequest Small = new("i", Preset.Small);

    private static IReadOnlyList<string> Build(EncodeRequest r, ProbeInfo? info = null, string output = "o.mp4") =>
        FfmpegArgs.Build(r, info ?? Info, output);

    private static string Value(IReadOnlyList<string> args, string key)
    {
        var i = args.ToList().IndexOf(key);
        Assert.IsGreaterThanOrEqualTo(0, i, $"{key} missing");
        return args[i + 1];
    }

    private static int At(IReadOnlyList<string> args, string key) => args.ToList().IndexOf(key);

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    [TestMethod]
    public void Plain_GpuDecode_LocalContainersOnly_NeverOverwrites()
    {
        var args = Build(Small);
        Assert.AreEqual("cuda", Value(args, "-hwaccel"));
        Assert.AreEqual("file", Value(args, "-protocol_whitelist"));
        Assert.AreEqual("mov,matroska,avi,asf,mpegts,flv,mpeg,mpegvideo", Value(args, "-format_whitelist"));
        foreach (var key in new[] { "-hwaccel", "-protocol_whitelist", "-format_whitelist" })
            Assert.IsLessThan(At(args, "-i"), At(args, key), $"{key} must come before -i");
        Assert.Contains("-n", args.ToList());
        Assert.DoesNotContain("-y", args.ToList());
        Assert.DoesNotContain("-ss", args.ToList());
        Assert.DoesNotContain("-t", args.ToList());
        Assert.AreEqual("0", Value(args, "-map_chapters"));
    }

    [TestMethod]
    public void Probe_IsRestrictedToo()
    {
        var args = FfmpegArgs.Probe(@"C:\v.mp4");
        Assert.AreEqual("file", Value(args, "-protocol_whitelist"));
        Assert.AreEqual(@"C:\v.mp4", Value(args, "-i"));
        Assert.IsLessThan(At(args, "-i"), At(args, "-format_whitelist"));
    }

    [TestMethod]
    public void Trim_SeeksAndLimitsTheInput_DropsChapters()
    {
        var r = Small with { Start = S(10.5), End = S(25) };
        var args = Build(r);
        Assert.AreEqual("10.5", Value(args, "-ss"));
        Assert.AreEqual("14.5", Value(args, "-t"));
        Assert.IsLessThan(At(args, "-i"), At(args, "-ss"));
        Assert.IsLessThan(At(args, "-i"), At(args, "-t"));
        Assert.AreEqual("-1", Value(args, "-map_chapters"));
        Assert.AreEqual(S(14.5), FfmpegArgs.Duration(r, Info));
    }

    [TestMethod]
    public void Duration_ClampsToTheSource()
    {
        Assert.AreEqual(S(90), FfmpegArgs.Duration(Small with { Start = S(10) }, Info));
        Assert.AreEqual(S(100), FfmpegArgs.Duration(Small with { End = S(500) }, Info));
        Assert.AreEqual(S(5), FfmpegArgs.Duration(Small with { End = S(5) }, Info with { Duration = TimeSpan.Zero }));
        Assert.AreEqual(TimeSpan.Zero, FfmpegArgs.Duration(Small, Info with { Duration = TimeSpan.Zero }));
    }

    [TestMethod]
    public void BadRequests_Throw()
    {
        foreach (var r in new[]
        {
            Small with { Start = S(-1) },
            Small with { Start = S(5), End = S(5) },
            Small with { Start = S(100) },
            Small with { End = TimeSpan.Zero },
            Small with { Crop = new(1920, 0, 100, 100) },
            Small with { Crop = new(0, 0, 1, 100) },
            Small with { MaxHeight = 2 },
            Small with { TargetBytes = 1000 },
            Small with { Mode = OutputMode.InstantCut, Crop = new(0, 0, 10, 10) },
            Small with { Mode = OutputMode.InstantCut, MaxHeight = 720 },
            Small with { Mode = OutputMode.InstantCut, TargetBytes = 1 << 30 },
        })
            Assert.ThrowsExactly<ArgumentException>(() => Build(r), r.ToString());
    }

    [TestMethod]
    [DataRow(Preset.Small)]
    [DataRow(Preset.Compatible)]
    public void CropThenMaxHeight_EvenSizes(Preset preset)
    {
        var vf = Value(Build(new EncodeRequest("i", preset, Crop: new(11, 21, 641, 481), MaxHeight: 361)), "-vf");
        StringAssert.StartsWith(vf, "crop=640:480:11:21,scale=-2:'min(360,ih)',");
    }

    [TestMethod]
    public void Crop_IsClampedToThePicture()
    {
        var vf = Value(Build(Small with { Crop = new(1800, 1000, 500, 500) }), "-vf");
        StringAssert.StartsWith(vf, "crop=120:80:1800:1000,");
    }

    [TestMethod]
    public void TargetSize_BitrateFromDurationMinusAudio_WithMaxrate()
    {
        // 50 MB over 100 s = 4,000,000 b/s; 3% off, minus the copied 128k track.
        var args = Build(Small with { TargetBytes = 50_000_000 });
        Assert.AreEqual("3752000", Value(args, "-b:v"));
        Assert.AreEqual("5628000", Value(args, "-maxrate"));
        Assert.AreEqual("7504000", Value(args, "-bufsize"));
        Assert.AreEqual("copy", Value(args, "-c:a:0"));
        Assert.DoesNotContain("-cq", args.ToList());

        var lower = FfmpegArgs.Build(Small with { TargetBytes = 50_000_000 }, Info, "o", 0.5);
        Assert.AreEqual("1876000", Value(lower, "-b:v"));
    }

    [TestMethod]
    public void TargetSize_UsesTheTrimmedLength()
    {
        var args = Build(Small with { TargetBytes = 5_000_000, End = S(10) });
        Assert.AreEqual("3752000", Value(args, "-b:v"));
    }

    [TestMethod]
    public void TargetSize_UnknownOrBigAudioIsReencoded_AndShrinksForSmallTargets()
    {
        var info = Info with { Audio = [new(1, "aac", 2), new(2, "eac3", 6, 640_000)] };
        var args = Build(Small with { TargetBytes = 100_000_000 }, info);
        Assert.AreEqual("aac", Value(args, "-c:a:0"));
        Assert.AreEqual("128k", Value(args, "-b:a:0"));
        Assert.AreEqual("256k", Value(args, "-b:a:1"));

        // 10 MB over 100 s = 800k: a quarter for two tracks is 100k each.
        args = Build(Small with { TargetBytes = 10_000_000 }, info);
        Assert.AreEqual("100k", Value(args, "-b:a:0"));
        Assert.AreEqual("100k", Value(args, "-b:a:1"));

        args = Build(new EncodeRequest("i", Preset.Compatible, TargetBytes: 100_000_000), info);
        Assert.AreEqual("128k", Value(args, "-b:a"));
        Assert.AreEqual("7504000", Value(args, "-b:v")); // 8M less 3%, less two 128k tracks
    }

    [TestMethod]
    public void TargetSize_UnknownLength_Throws() => Assert.ThrowsExactly<ArgumentException>(
        () => Build(Small with { TargetBytes = 1 << 20 }, Info with { Duration = TimeSpan.Zero }));

    [TestMethod]
    public void InstantCut_CopiesEverything_NoGpuNoFilters()
    {
        var args = Build(new EncodeRequest("i.mkv", Preset.Small, Start: S(3), Mode: OutputMode.InstantCut), output: "o.mkv");
        Assert.AreEqual("copy", Value(args, "-c"));
        Assert.AreEqual("3", Value(args, "-ss"));
        Assert.AreEqual("file", Value(args, "-protocol_whitelist"));
        foreach (var key in new[] { "-hwaccel", "-vf", "-c:v", "-movflags", "-t" })
            Assert.DoesNotContain(key, args.ToList());
        Assert.AreEqual("+faststart", Value(Build(Small with { Mode = OutputMode.InstantCut }), "-movflags"));
    }

    [TestMethod]
    public void InstantCut_KeepsTheSourceContainer()
    {
        Assert.AreEqual(@"D:\v\a_cut.mkv",
            OutputNaming.Candidates(@"D:\v\a.mkv", Preset.Small, OutputMode.InstantCut).First());
        Assert.AreEqual(".ts", OutputNaming.Extension(@"D:\v\a.ts", OutputMode.InstantCut));
        Assert.AreEqual(".mp4", OutputNaming.Extension(@"D:\v\a.ts", OutputMode.Encode));
        Assert.AreEqual(".mkv", OutputNaming.Extension(@"D:\v\a", OutputMode.InstantCut));
    }

    [TestMethod]
    [DataRow("[x] Cannot load nvcuda.dll")]
    [DataRow("OpenEncodeSessionEx failed: No capable devices found")]
    [DataRow("Unknown encoder 'hevc_nvenc'")]
    public void Reason_NoNvidia(string errors) =>
        Assert.AreEqual("NVIDIA encoder not available", FfmpegArgs.Reason(errors, 1, Info));

    [TestMethod]
    public void Reason_Others()
    {
        Assert.AreEqual("HDR source: use Small", FfmpegArgs.Reason("No such filter: 'zscale'", 1, Info with { IsHdr = true }));
        Assert.AreEqual("boom", FfmpegArgs.Reason("boom", 1, Info));
        Assert.AreEqual("ffmpeg exit code 7", FfmpegArgs.Reason("", 7, Info));
    }

    [TestMethod]
    public void Probe_SizeFpsRotationAndAudioBitRate()
    {
        const string json = """
        { "streams": [
            { "index": 0, "codec_type": "video", "width": 1920, "height": 1080, "avg_frame_rate": "30000/1001",
              "side_data_list": [ { "side_data_type": "Display Matrix", "rotation": -90 } ] },
            { "index": 1, "codec_type": "audio", "codec_name": "aac", "channels": 2, "bit_rate": "129000" },
            { "index": 2, "codec_type": "audio", "codec_name": "ac3", "channels": 6, "tags": { "BPS-eng": "448000" } },
            { "index": 3, "codec_type": "audio", "codec_name": "opus", "channels": 2 } ],
          "format": { "duration": "2.0" } }
        """;
        var info = Probe.Parse(json)!;
        Assert.AreEqual(1080, info.Width);
        Assert.AreEqual(1920, info.Height);
        Assert.AreEqual(29.97, info.Fps, 0.001);
        CollectionAssert.AreEqual(new long[] { 129_000, 448_000, 0 }, info.Audio.Select(a => a.BitRate).ToArray());
    }
}

[TestClass]
public sealed class ToolTests
{
    [TestMethod]
    [DataRow(@"C:\tools\ffmpeg.exe", true)]
    [DataRow(@"d:\a b\FFMPEG.EXE", true)]
    [DataRow(null, false)]
    [DataRow("", false)]
    [DataRow("ffmpeg.exe", false)]
    [DataRow(@"C:ffmpeg.exe", false)]
    [DataRow(@"\tools\ffmpeg.exe", false)]
    [DataRow(@"\\server\share\ffmpeg.exe", false)]
    [DataRow("//server/share/ffmpeg.exe", false)]
    [DataRow(@"\\?\C:\tools\ffmpeg.exe", false)]
    [DataRow(@"C:\tools\evil.exe", false)]
    [DataRow(@"C:\tools\evil.exe:ffmpeg.exe", false)]
    public void Override_OnlyALocalFullPathToTheExpectedName(string? path, bool valid) =>
        Assert.AreEqual(valid, ToolPath.IsValidOverride(path, "ffmpeg.exe"));

    [TestMethod]
    public void Settings_BadToolPathsAreDroppedOnLoad()
    {
        var s = SettingsJson.Parse("""
            { "FfmpegPath": "\\\\server\\x\\ffmpeg.exe", "MpvPath": "C:\\mpv\\mpv.exe", "LastPreset": "Compatible" }
            """);
        Assert.IsNull(s.FfmpegPath);
        Assert.AreEqual(@"C:\mpv\mpv.exe", s.MpvPath);
        Assert.AreEqual(Preset.Compatible, s.LastPreset);
    }

    [TestMethod]
    public void Find_AValidOverrideWins()
    {
        // Any file that surely exists, standing in for the tool.
        var here = typeof(ToolTests).Assembly.Location;
        Assert.AreEqual(here, ToolLocator.Find(Path.GetFileName(here), here));
        Assert.IsNull(ToolLocator.Find("no-such-tool-qe.exe", here, "No.Such.Package_*"));
    }

    [TestMethod]
    [DataRow("ffmpeg version 7.1-essentials_build-www.gyan.dev Copyright", "7.1-essentials_build-www.gyan.dev")]
    [DataRow("mpv v0.40.0-12-gabc Copyright", "v0.40.0-12-gabc")]
    [DataRow("nonsense here", null)]
    [DataRow(null, null)]
    public void ParseVersion(string? line, string? expected) => Assert.AreEqual(expected, ToolLocator.ParseVersion(line));

    [TestMethod]
    public void Winget_ExactIdFromWinget_OnlyOursAndOnlyWhenIdle()
    {
        CollectionAssert.AreEqual(
            new[] { "upgrade", "--id", "Gyan.FFmpeg.Essentials", "--exact", "--source", "winget" },
            ToolUpdater.Arguments(upgrade: true, ToolLocator.FfmpegPackage));
        Assert.AreEqual("install", ToolUpdater.Arguments(false, ToolLocator.MpvPackage)[0]);
        Assert.IsTrue(Path.IsPathFullyQualified(ToolUpdater.Winget));
        // Isolated previews must never install or update tools, even with an idle queue.
        bool allowInstall = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("QUICKENCODE_PROFILE"));
        Assert.AreEqual(allowInstall, ToolUpdater.MayRun(queueBusy: false, ToolLocator.MpvPackage));
        Assert.AreEqual(allowInstall, ToolUpdater.MayRun(queueBusy: false, ToolLocator.FfmpegPackage));
        Assert.IsFalse(ToolUpdater.MayRun(queueBusy: true, ToolLocator.MpvPackage));
        Assert.IsFalse(ToolUpdater.MayRun(queueBusy: false, "Some.Other.Package"));
    }

    [TestMethod]
    [DataRow(10.0, 50.0, 10.0)]
    [DataRow(10.0, 100.0, 0.0)]
    [DataRow(30.0, 75.0, 10.0)]
    [DataRow(0.5, 50.0, null)]
    [DataRow(10.0, 0.5, null)]
    public void Eta(double elapsed, double percent, double? expected) => Assert.AreEqual(
        expected, QueueProgress.Eta(TimeSpan.FromSeconds(elapsed), percent)?.TotalSeconds);
}
