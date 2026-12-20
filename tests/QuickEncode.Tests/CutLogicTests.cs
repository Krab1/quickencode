using QuickEncode;

namespace QuickEncode.Tests;

[TestClass]
public sealed class TimecodeTests
{
    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    [TestMethod]
    [DataRow("5", 5.0)]
    [DataRow("5.5", 5.5)]
    [DataRow("5,5", 5.5)]
    [DataRow("90", 90.0)]
    [DataRow("1:05", 65.0)]
    [DataRow("1:05.25", 65.25)]
    [DataRow("1:05,250", 65.25)]
    [DataRow("0:00.001", 0.001)]
    [DataRow("1:02:03", 3723.0)]
    [DataRow("01:02:03.5", 3723.5)]
    [DataRow("75:00", 4500.0)]
    [DataRow("  2:00  ", 120.0)]
    [DataRow("0", 0.0)]
    public void Parses(string text, double seconds)
    {
        Assert.IsTrue(CutLogic.TryParse(text, out var t), text);
        Assert.AreEqual(S(seconds), t);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("  ")]
    [DataRow("abc")]
    [DataRow("-5")]
    [DataRow("+5")]
    [DataRow("1:60")]
    [DataRow("1:2:60")]
    [DataRow("1:60:00")]
    [DataRow("1:2:3:4")]
    [DataRow("1.5:00")]
    [DataRow(":30")]
    [DataRow("1:")]
    [DataRow(".5")]
    [DataRow("5.")]
    [DataRow("1 2")]
    [DataRow("1e3")]
    [DataRow("0x10")]
    [DataRow("1.2.3")]
    [DataRow("99999999")]
    [DataRow("1000:00:00")]
    [DataRow("١٢")] // Arabic-Indic digits
    public void Rejects(string text) => Assert.IsFalse(CutLogic.TryParse(text, out _), text);

    [TestMethod]
    public void Null_IsRejected() => Assert.IsFalse(CutLogic.TryParse(null, out _));

    [TestMethod]
    [DataRow(0.0, "0:00")]
    [DataRow(5.0, "0:05")]
    [DataRow(65.0, "1:05")]
    [DataRow(11.4, "0:11.4")]
    [DataRow(65.25, "1:05.25")]
    [DataRow(0.001, "0:00.001")]
    [DataRow(3723.0, "1:02:03")]
    [DataRow(3600.0, "1:00:00")]
    [DataRow(-3.0, "0:00")]
    [DataRow(59.9996, "1:00")] // rounds to the millisecond, then carries
    public void Formats(double seconds, string expected) => Assert.AreEqual(expected, CutLogic.Format(S(seconds)));

    [TestMethod]
    public void FormatThenParse_RoundTrips()
    {
        foreach (var ms in new[] { 0, 1, 999, 1000, 11_400, 65_250, 3_599_999, 3_600_000, 86_399_500 })
        {
            var t = TimeSpan.FromMilliseconds(ms);
            Assert.IsTrue(CutLogic.TryParse(CutLogic.Format(t), out var back));
            Assert.AreEqual(t, back, $"{ms} ms");
        }
    }
}

[TestClass]
public sealed class CutRequestTests
{
    private static readonly ProbeInfo Info = new(
        TimeSpan.FromSeconds(100), 0, false, false, [new AudioStream(1, "aac", 2, 128_000)], 1920, 1080, 30, "mov,mp4,m4a");

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static CutChoice Choice(double start = 0, double end = 100, CropRect? crop = null,
        OutputMode mode = OutputMode.Encode, int? height = null, int? mb = null) =>
        new(S(start), S(end), crop, mode, Preset.Compatible, height, mb);

    [TestMethod]
    public void Untouched_IsAllNulls() =>
        Assert.AreEqual(new EncodeRequest("a.mp4", Preset.Compatible), CutLogic.Request("a.mp4", Choice(), Info));

    [TestMethod]
    public void RangeCropHeightSize_AreCarried()
    {
        var crop = new CropRect(10, 20, 800, 600);
        var r = CutLogic.Request("a.mp4", Choice(12, 54.5, crop, height: 720, mb: 200), Info);
        Assert.AreEqual(S(12), r.Start);
        Assert.AreEqual(S(54.5), r.End);
        Assert.AreEqual(crop, r.Crop);
        Assert.AreEqual(720, r.MaxHeight);
        Assert.AreEqual(200L * 1024 * 1024, r.TargetBytes);
        Assert.AreEqual(OutputMode.Encode, r.Mode);
        Assert.AreEqual(Preset.Compatible, r.Preset);
    }

    [TestMethod]
    public void EndAtOrPastTheEnd_AndStartAtZero_AreNull()
    {
        Assert.IsNull(CutLogic.Request("a", Choice(0, 100), Info).End);
        Assert.IsNull(CutLogic.Request("a", Choice(0, 250), Info).End);
        Assert.AreEqual(S(99.9), CutLogic.Request("a", Choice(0, 99.9), Info).End);
        Assert.IsNull(CutLogic.Request("a", Choice(0, 50), Info).Start);
        Assert.IsNull(CutLogic.Request("a", Choice(-1, 50), Info).Start);
    }

    [TestMethod]
    public void UnknownDuration_KeepsAPositiveEnd()
    {
        var unknown = Info with { Duration = TimeSpan.Zero };
        Assert.AreEqual(S(30), CutLogic.Request("a", Choice(0, 30), unknown).End);
        Assert.IsNull(CutLogic.Request("a", Choice(0, 0), unknown).End);
    }

    [TestMethod]
    public void FullFrameCrop_IsNull_ButAnyTrimIsKept()
    {
        Assert.IsNull(CutLogic.Request("a", Choice(crop: new CropRect(0, 0, 1920, 1080)), Info).Crop);
        Assert.IsNull(CutLogic.Request("a", Choice(crop: new CropRect(0, 0, 2000, 1100)), Info).Crop);
        Assert.IsNotNull(CutLogic.Request("a", Choice(crop: new CropRect(0, 0, 1918, 1080)), Info).Crop);
        Assert.IsNotNull(CutLogic.Request("a", Choice(crop: new CropRect(2, 0, 1918, 1080)), Info).Crop);
    }

    [TestMethod]
    public void HeightAtOrAboveTheSource_IsOriginal_AndNoSizeIsNull()
    {
        Assert.IsNull(CutLogic.Request("a", Choice(height: 1080), Info).MaxHeight);
        Assert.IsNull(CutLogic.Request("a", Choice(height: 2160), Info).MaxHeight);
        Assert.AreEqual(1079, CutLogic.Request("a", Choice(height: 1079), Info).MaxHeight);
        Assert.IsNull(CutLogic.Request("a", Choice(height: 0), Info).MaxHeight);
        Assert.IsNull(CutLogic.Request("a", Choice(mb: 0), Info).TargetBytes);
        Assert.IsNull(CutLogic.Request("a", Choice(mb: -5), Info).TargetBytes);
    }

    [TestMethod]
    public void InstantCut_DropsCropHeightAndSize()
    {
        var r = CutLogic.Request("a.mkv", Choice(5, 60, new CropRect(0, 0, 100, 100), OutputMode.InstantCut, 720, 50), Info);
        Assert.AreEqual(OutputMode.InstantCut, r.Mode);
        Assert.AreEqual(S(5), r.Start);
        Assert.AreEqual(S(60), r.End);
        Assert.IsNull(r.Crop);
        Assert.IsNull(r.MaxHeight);
        Assert.IsNull(r.TargetBytes);
        Assert.IsNull(CutLogic.Validate(r, Info));
    }

    [TestMethod]
    public void Validate_UsesTheEncodersRules()
    {
        var long3h = Info with { Duration = TimeSpan.FromHours(3) };
        Assert.IsNull(CutLogic.Validate(CutLogic.Request("a", Choice(10, 20), Info), Info));
        Assert.IsNotNull(CutLogic.Validate(CutLogic.Request("a", Choice(20, 10), Info), Info)); // end before start
        Assert.IsNotNull(CutLogic.Validate(CutLogic.Request("a", Choice(30, 30), Info), Info)); // empty
        Assert.IsNotNull(CutLogic.Validate(CutLogic.Request("a", Choice(0, 10800, mb: 1), long3h), long3h)); // too small
        Assert.IsNotNull(CutLogic.Validate(CutLogic.Request("a", Choice(height: 8), Info), Info));
        Assert.IsNotNull(CutLogic.Validate(
            new EncodeRequest("a", Preset.Small, Crop: new CropRect(0, 0, 8, 8), Mode: OutputMode.InstantCut), Info));
    }

    [TestMethod]
    public void Validate_ReturnsTheMessage() =>
        StringAssert.Contains(CutLogic.Validate(new EncodeRequest("a", Preset.Small, S(20), S(10)), Info), "trim range");
}

[TestClass]
public sealed class CropGeometryTests
{
    private const int W = 1920, H = 1080;
    private static readonly CropRect Full = new(0, 0, W, H);

    private static void Inside(CropRect r, int w = W, int h = H)
    {
        Assert.IsGreaterThanOrEqualTo(0, r.X, r.ToString());
        Assert.IsGreaterThanOrEqualTo(0, r.Y, r.ToString());
        Assert.IsLessThanOrEqualTo(w, r.X + r.Width, r.ToString());
        Assert.IsLessThanOrEqualTo(h, r.Y + r.Height, r.ToString());
        Assert.AreEqual(0, (r.X | r.Y | r.Width | r.Height) & 1, $"odd: {r}");
        Assert.IsGreaterThanOrEqualTo(CutLogic.MinCrop, r.Width, r.ToString());
        Assert.IsGreaterThanOrEqualTo(CutLogic.MinCrop, r.Height, r.ToString());
    }

    // Even sizes can't hit the shape exactly: within two pixels of width.
    private static void Shape(CropRect r, double aspect) =>
        Assert.AreEqual(r.Height * aspect, r.Width, 2.0, $"not {aspect}: {r}");

    // ---- FitAspect ----

    [TestMethod]
    public void FitAspect_LargestInTheFrame_EvenAndRightShape()
    {
        Assert.AreEqual(new CropRect(0, 0, 1920, 1080), CutLogic.FitAspect(Full, 16 / 9.0, W, H));
        Assert.AreEqual(new CropRect(420, 0, 1080, 1080), CutLogic.FitAspect(Full, 1.0, W, H));
        var r = CutLogic.FitAspect(Full, 9 / 16.0, W, H);
        Assert.AreEqual((606, 1080), (r.Width, r.Height));
        Inside(r);
        r = CutLogic.FitAspect(Full, 4 / 5.0, W, H);
        Assert.AreEqual((864, 1080), (r.Width, r.Height));
    }

    [TestMethod]
    public void FitAspect_SitsAroundTheCurrentMiddle_AndStaysInside()
    {
        Assert.AreEqual(new CropRect(0, 0, 1080, 1080), CutLogic.FitAspect(new CropRect(0, 0, 200, 200), 1.0, W, H));
        Assert.AreEqual(new CropRect(840, 0, 1080, 1080), CutLogic.FitAspect(new CropRect(1700, 0, 220, 200), 1.0, W, H));
        Inside(CutLogic.FitAspect(new CropRect(900, 500, 100, 100), 1 / 3.0, W, H));
    }

    [TestMethod]
    public void FitAspect_Free_KeepsTheCurrentShape_Clamped()
    {
        Assert.AreEqual(new CropRect(100, 100, 300, 200), CutLogic.FitAspect(new CropRect(100, 100, 300, 200), null, W, H));
        Assert.AreEqual(new CropRect(1620, 880, 300, 200), CutLogic.FitAspect(new CropRect(1800, 1000, 300, 200), null, W, H));
        Assert.AreEqual(new CropRect(100, 100, 300, 200), CutLogic.FitAspect(new CropRect(101, 101, 301, 201), null, W, H));
    }

    [TestMethod]
    public void FitAspect_OddPicture_StaysInsideAndEven()
    {
        foreach (var aspect in new double?[] { 1.0, 16 / 9.0, 4 / 3.0, 9 / 16.0, null })
            Inside(CutLogic.FitAspect(new CropRect(0, 0, 1081, 719), aspect, 1081, 719), 1081, 719);
    }

    [TestMethod]
    public void FitAspect_BadAspect_IsFree()
    {
        var current = new CropRect(10, 10, 100, 100);
        foreach (var bad in new[] { 0, double.NaN, double.PositiveInfinity, -1 })
            Assert.AreEqual(current, CutLogic.FitAspect(current, bad, W, H));
    }

    // ---- Drag, free ----

    [TestMethod]
    public void Drag_Move_ClampsToThePicture()
    {
        var r = new CropRect(100, 100, 400, 300);
        Assert.AreEqual(new CropRect(150, 80, 400, 300), CutLogic.Drag(r, CropHandle.Move, 50, -20, null, W, H));
        Assert.AreEqual(new CropRect(0, 0, 400, 300), CutLogic.Drag(r, CropHandle.Move, -999, -999, null, W, H));
        Assert.AreEqual(new CropRect(1520, 780, 400, 300), CutLogic.Drag(r, CropHandle.Move, 9999, 9999, null, W, H));
    }

    [TestMethod]
    public void Drag_Move_OddMovesLandOnEvenCorners()
    {
        var r = CutLogic.Drag(new CropRect(100, 100, 400, 300), CropHandle.Move, 51, 33, null, W, H);
        Assert.AreEqual(0, (r.X | r.Y) & 1);
        Assert.AreEqual((400, 300), (r.Width, r.Height));
    }

    [TestMethod]
    public void Drag_Edges_MoveOnlyTheirSide()
    {
        var r = new CropRect(100, 100, 400, 300);
        Assert.AreEqual(new CropRect(60, 100, 440, 300), CutLogic.Drag(r, CropHandle.Left, -40, 77, null, W, H));
        Assert.AreEqual(new CropRect(100, 100, 440, 300), CutLogic.Drag(r, CropHandle.Right, 40, 77, null, W, H));
        Assert.AreEqual(new CropRect(100, 60, 400, 340), CutLogic.Drag(r, CropHandle.Top, 77, -40, null, W, H));
        Assert.AreEqual(new CropRect(100, 100, 400, 340), CutLogic.Drag(r, CropHandle.Bottom, 77, 40, null, W, H));
    }

    [TestMethod]
    public void Drag_Corners_MoveBothSides()
    {
        var r = new CropRect(100, 100, 400, 300);
        Assert.AreEqual(new CropRect(80, 90, 420, 310), CutLogic.Drag(r, CropHandle.TopLeft, -20, -10, null, W, H));
        Assert.AreEqual(new CropRect(100, 90, 420, 310), CutLogic.Drag(r, CropHandle.TopRight, 20, -10, null, W, H));
        Assert.AreEqual(new CropRect(80, 100, 420, 310), CutLogic.Drag(r, CropHandle.BottomLeft, -20, 10, null, W, H));
        Assert.AreEqual(new CropRect(100, 100, 420, 310), CutLogic.Drag(r, CropHandle.BottomRight, 20, 10, null, W, H));
    }

    [TestMethod]
    public void Drag_NeverBelowTheMinimum_AndNeverFlips()
    {
        var r = new CropRect(100, 100, 400, 300);
        Assert.AreEqual(new CropRect(100, 100, 16, 300), CutLogic.Drag(r, CropHandle.Right, -9999, 0, null, W, H));
        Assert.AreEqual(new CropRect(484, 100, 16, 300), CutLogic.Drag(r, CropHandle.Left, 9999, 0, null, W, H));
        Assert.AreEqual(new CropRect(100, 100, 16, 16), CutLogic.Drag(r, CropHandle.BottomRight, -9999, -9999, null, W, H));
        Assert.AreEqual(new CropRect(484, 384, 16, 16), CutLogic.Drag(r, CropHandle.TopLeft, 9999, 9999, null, W, H));
    }

    [TestMethod]
    public void Drag_NeverOutsideThePicture()
    {
        var r = new CropRect(100, 100, 400, 300);
        Assert.AreEqual(new CropRect(0, 100, 500, 300), CutLogic.Drag(r, CropHandle.Left, -9999, 0, null, W, H));
        Assert.AreEqual(new CropRect(100, 100, 1820, 300), CutLogic.Drag(r, CropHandle.Right, 9999, 0, null, W, H));
        Assert.AreEqual(new CropRect(100, 0, 400, 400), CutLogic.Drag(r, CropHandle.Top, 0, -9999, null, W, H));
        Assert.AreEqual(new CropRect(100, 100, 400, 980), CutLogic.Drag(r, CropHandle.Bottom, 0, 9999, null, W, H));
    }

    [TestMethod]
    public void Drag_OddDistances_StayEven()
    {
        var r = new CropRect(100, 100, 400, 300);
        foreach (var handle in Enum.GetValues<CropHandle>())
            foreach (var d in new[] { -37, -1, 1, 33, 501 })
                Inside(CutLogic.Drag(r, handle, d, d * 3 - 1, null, W, H));
    }

    [TestMethod]
    public void Drag_OddPicture_RightEdgeIsTheEvenPixel() =>
        Assert.AreEqual(new CropRect(0, 0, 1080, 718),
            CutLogic.Drag(new CropRect(0, 0, 100, 100), CropHandle.BottomRight, 5000, 5000, null, 1081, 719));

    [TestMethod]
    public void Drag_RepairsAnInvalidStartRect()
    {
        Inside(CutLogic.Drag(new CropRect(-50, -50, 5000, 5000), CropHandle.Move, 10, 10, null, W, H));
        Inside(CutLogic.Drag(new CropRect(1900, 1000, 3, 3), CropHandle.Right, 10, 10, null, W, H));
    }

    [TestMethod]
    public void Drag_TinyPicture_DoesNotThrow()
    {
        Assert.AreEqual(new CropRect(0, 0, 10, 10),
            CutLogic.Drag(new CropRect(0, 0, 8, 8), CropHandle.BottomRight, 100, 100, null, 10, 10));
        CutLogic.Drag(new CropRect(0, 0, 2, 2), CropHandle.TopLeft, 1, 1, 1.0, 3, 3);
        CutLogic.Drag(new CropRect(0, 0, 2, 2), CropHandle.Move, 1, 1, null, 0, 0);
        CutLogic.FitAspect(new CropRect(0, 0, 2, 2), 1.0, 0, 0);
    }

    // ---- Drag, locked aspect ----

    [TestMethod]
    public void Drag_LockedCorner_KeepsTheShapeAndTheOppositeCorner()
    {
        var r = new CropRect(200, 200, 640, 360);
        var a = CutLogic.Drag(r, CropHandle.BottomRight, 160, 5, 16 / 9.0, W, H);
        Assert.AreEqual((200, 200), (a.X, a.Y));
        Shape(a, 16 / 9.0);
        Inside(a);
        var b = CutLogic.Drag(r, CropHandle.TopLeft, -100, -100, 16 / 9.0, W, H);
        Assert.AreEqual((840, 560), (b.X + b.Width, b.Y + b.Height));
        Shape(b, 16 / 9.0);
        Assert.IsGreaterThan(640, b.Width);
    }

    [TestMethod]
    public void Drag_LockedCorner_LimitedByTheNearestEdge()
    {
        var a = CutLogic.Drag(new CropRect(1000, 600, 320, 180), CropHandle.BottomRight, 5000, 5000, 16 / 9.0, W, H);
        Inside(a);
        Shape(a, 16 / 9.0);
        Assert.AreEqual((1000, 600), (a.X, a.Y));
        Assert.AreEqual(1080, a.Y + a.Height);
    }

    [TestMethod]
    public void Drag_LockedSide_FollowsAroundTheMiddle()
    {
        var r = new CropRect(400, 300, 400, 400); // 1:1
        var right = CutLogic.Drag(r, CropHandle.Right, 100, 0, 1.0, W, H);
        Assert.AreEqual(new CropRect(400, 250, 500, 500), right); // grew around the vertical middle (500)
        var bottom = CutLogic.Drag(r, CropHandle.Bottom, 0, 100, 1.0, W, H);
        Assert.AreEqual(new CropRect(350, 300, 500, 500), bottom);
        var left = CutLogic.Drag(r, CropHandle.Left, -100, 0, 1.0, W, H);
        Assert.AreEqual(800, left.X + left.Width);
        Assert.AreEqual(500, left.Width);
    }

    [TestMethod]
    public void Drag_LockedSide_NeverLeavesThePicture()
    {
        foreach (var handle in new[] { CropHandle.Left, CropHandle.Right, CropHandle.Top, CropHandle.Bottom })
            foreach (var aspect in new[] { 1.0, 16 / 9.0, 9 / 16.0, 4 / 3.0 })
                foreach (var d in new[] { -5000, -77, 77, 5000 })
                {
                    var start = CutLogic.FitAspect(new CropRect(500, 300, 400, 400), aspect, 800, 600);
                    Inside(CutLogic.Drag(start, handle, d, d, aspect, W, H));
                }
    }

    [TestMethod]
    public void Drag_LockedAll_StayInsideAndEven_AndHoldTheShape()
    {
        var start = new CropRect(600, 300, 400, 300);
        foreach (var handle in Enum.GetValues<CropHandle>())
            foreach (var dx in new[] { -3000, -250, -1, 0, 1, 250, 3000 })
                foreach (var dy in new[] { -3000, -33, 0, 91, 3000 })
                {
                    var r = CutLogic.Drag(start, handle, dx, dy, 4 / 3.0, W, H);
                    Inside(r);
                    if (handle != CropHandle.Move) Shape(r, 4 / 3.0);
                }
    }

    [TestMethod]
    public void Drag_LockedMove_OnlyMoves() =>
        Assert.AreEqual(new CropRect(130, 140, 640, 360),
            CutLogic.Drag(new CropRect(100, 100, 640, 360), CropHandle.Move, 30, 40, 16 / 9.0, W, H));
}

[TestClass]
public sealed class EstimateTests
{
    private static readonly ProbeInfo Info = new(
        TimeSpan.FromSeconds(100), 0, false, false,
        [new AudioStream(1, "aac", 2, 128_000), new AudioStream(2, "aac", 2, 128_000)], 1920, 1080, 30);

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    [TestMethod]
    public void TargetSize_IsTheEstimate()
    {
        var e = CutLogic.Estimate(new EncodeRequest("a", Preset.Small, TargetBytes: 50L * 1024 * 1024), Info, 999_999_999);
        Assert.AreEqual(50L * 1024 * 1024, e.Bytes);
        Assert.AreEqual(S(100), e.Length);
        Assert.AreEqual((1920, 1080), (e.Width, e.Height));
    }

    [TestMethod]
    public void InstantCut_IsTheShareOfTheSource()
    {
        var e = CutLogic.Estimate(new EncodeRequest("a", Preset.Small, S(10), S(30), Mode: OutputMode.InstantCut), Info, 1_000_000);
        Assert.AreEqual(200_000, e.Bytes);
        Assert.AreEqual(S(20), e.Length);
        Assert.AreEqual((1920, 1080), (e.Width, e.Height));
        Assert.AreEqual(1_000_000,
            CutLogic.Estimate(new EncodeRequest("a", Preset.Small, Mode: OutputMode.InstantCut), Info, 1_000_000).Bytes);
    }

    [TestMethod]
    public void InstantCut_UnknownDuration_IsTheWholeSource()
    {
        var r = new EncodeRequest("a", Preset.Small, S(10), S(30), Mode: OutputMode.InstantCut);
        var e = CutLogic.Estimate(r, Info with { Duration = TimeSpan.Zero }, 1_000_000);
        Assert.AreEqual(1_000_000, e.Bytes);
        Assert.AreEqual(S(20), e.Length);
    }

    [TestMethod]
    public void Encode_RuleOfThumb_ByPresetAndLength()
    {
        var small = CutLogic.Estimate(new EncodeRequest("a", Preset.Small), Info, 0);
        // 1920*1080*30*0.05 video + 2*128_000 audio, bits per second, 100 s
        Assert.AreEqual((long)((3_110_400 + 256_000) * 100 / 8), small.Bytes);
        var compat = CutLogic.Estimate(new EncodeRequest("a", Preset.Compatible), Info, 0);
        Assert.AreEqual((long)((6_220_800 + 384_000) * 100 / 8), compat.Bytes);
        var half = CutLogic.Estimate(new EncodeRequest("a", Preset.Small, S(0), S(50)), Info, 0);
        Assert.AreEqual(small.Bytes / 2, half.Bytes, 1);
    }

    [TestMethod]
    public void Encode_CropAndHeight_ChangeThePicture()
    {
        var crop = CutLogic.Estimate(new EncodeRequest("a", Preset.Small, Crop: new CropRect(100, 100, 1000, 500)), Info, 0);
        Assert.AreEqual((1000, 500), (crop.Width, crop.Height));
        var edge = CutLogic.Estimate(new EncodeRequest("a", Preset.Small, Crop: new CropRect(1000, 600, 2000, 1001)), Info, 0);
        Assert.AreEqual((920, 480), (edge.Width, edge.Height)); // clamped to the picture, even
        var scaled = CutLogic.Estimate(new EncodeRequest("a", Preset.Small, MaxHeight: 720), Info, 0);
        Assert.AreEqual((1280, 720), (scaled.Width, scaled.Height));
        var both = CutLogic.Estimate(new EncodeRequest("a", Preset.Small, Crop: new CropRect(0, 0, 1000, 500), MaxHeight: 250), Info, 0);
        Assert.AreEqual((500, 250), (both.Width, both.Height));
        var bigger = CutLogic.Estimate(new EncodeRequest("a", Preset.Small, MaxHeight: 4000), Info, 0);
        Assert.AreEqual((1920, 1080), (bigger.Width, bigger.Height)); // ffmpeg's min(): never upscales
    }

    [TestMethod]
    public void Encode_Unknowns_GiveZeroBytes_NotAGuess()
    {
        Assert.AreEqual(0, CutLogic.Estimate(new EncodeRequest("a", Preset.Small), Info with { Duration = TimeSpan.Zero }, 5).Bytes);
        Assert.AreEqual(0, CutLogic.Estimate(new EncodeRequest("a", Preset.Small), Info with { Width = 0, Height = 0 }, 5).Bytes);
    }

    [TestMethod]
    public void Encode_NoFps_Assumes30_NoAudio_NoAudioBits()
    {
        var e = CutLogic.Estimate(new EncodeRequest("a", Preset.Small), Info with { Fps = 0, Audio = [] }, 0);
        Assert.AreEqual(3_110_400L * 100 / 8, e.Bytes);
    }

    [TestMethod]
    public void Range_PastTheEnd_IsClamped() =>
        Assert.AreEqual(S(10), CutLogic.Estimate(new EncodeRequest("a", Preset.Small, S(90), S(500)), Info, 0).Length);
}

[TestClass]
public sealed class CutFormatTests
{
    [TestMethod]
    [DataRow("mov,mp4,m4a,3gp,3g2,mj2", "mov")]
    [DataRow("matroska,webm", "matroska")]
    [DataRow("avi", "avi")]
    [DataRow("asf", "asf")]
    [DataRow("mpegts", "mpegts")]
    [DataRow("flv", "flv")]
    [DataRow("mpeg", "mpeg")]
    [DataRow("mpegvideo", "mpegvideo")]
    [DataRow("MATROSKA,webm", "matroska")]
    [DataRow(" mp4 , mov ", "mov")]
    [DataRow("webm,matroska", "matroska")] // the first one the tools may use
    public void MapsToTheFirstAllowedName(string formatName, string expected) =>
        Assert.AreEqual(expected, CutLogic.LavfFormat(formatName));

    [TestMethod]
    [DataRow("")]
    [DataRow(null)]
    [DataRow("hls,applehttp")]
    [DataRow("concat")]
    [DataRow("image2")]
    [DataRow("rtsp")]
    [DataRow("mp4")]
    [DataRow("movie")]
    [DataRow("mov;--script=x")]
    public void Refuses_EverythingElse(string? formatName) => Assert.IsNull(CutLogic.LavfFormat(formatName));

    [TestMethod]
    public void EveryWhitelistedName_MapsToItself()
    {
        foreach (var name in FfmpegArgs.FormatWhitelist.Split(','))
            Assert.AreEqual(name, CutLogic.LavfFormat(name));
    }

    [TestMethod]
    public void ProbeReadsTheFormatName()
    {
        var info = Probe.Parse("""
            { "streams": [ { "index": 0, "codec_type": "video", "width": 10, "height": 10 } ],
              "format": { "duration": "5", "format_name": "matroska,webm" } }
            """)!;
        Assert.AreEqual("matroska,webm", info.FormatName);
        Assert.AreEqual("", Probe.Parse("""{ "streams": [ { "index": 0, "codec_type": "video" } ] }""")!.FormatName);
    }

    [TestMethod]
    public void ProbeFlagsRotatedVideoAndSwapsTheSides()
    {
        var info = Probe.Parse("""
            { "streams": [ { "index": 0, "codec_type": "video", "width": 1920, "height": 1080, "side_data_list": [ { "rotation": -90 } ] } ],
              "format": { "duration": "5" } }
            """)!;
        Assert.IsTrue(info.Sideways);
        Assert.AreEqual((1080, 1920), (info.Width, info.Height));
        Assert.IsFalse(Probe.Parse("""{ "streams": [ { "index": 0, "codec_type": "video", "width": 4, "height": 2 } ], "format": { "duration": "5" } }""")!.Sideways);
    }
}

[TestClass]
public sealed class KeyframeTests
{
    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    [TestMethod]
    public void LastKeyframeAtOrBeforeTheStart()
    {
        string[] lines = ["8.000000,K__", "9.000000,___", "10.000000,K__", "10.500000,___", "12.000000,K__"];
        Assert.AreEqual(S(10), CutLogic.SnapToKeyframe(lines, S(11.4)));
        Assert.AreEqual(S(10), CutLogic.SnapToKeyframe(lines, S(10)));
        Assert.AreEqual(S(8), CutLogic.SnapToKeyframe(lines, S(9.99)));
        Assert.AreEqual(S(12), CutLogic.SnapToKeyframe(lines, S(500)));
    }

    [TestMethod]
    public void DecodingOrder_TakesTheGreatestNotTheLast()
    {
        Assert.AreEqual(S(11), CutLogic.SnapToKeyframe(["10.000000,K__", "11.000000,K__", "10.400000,___"], S(11.2)));
        Assert.AreEqual(S(11), CutLogic.SnapToKeyframe(["12.0,K__", "10.0,K__", "11.0,K__"], S(11.9)));
    }

    [TestMethod]
    public void NoneAtOrBefore_KeepsTheStart()
    {
        Assert.AreEqual(S(5), CutLogic.SnapToKeyframe(["6.0,K__"], S(5)));
        Assert.AreEqual(S(5), CutLogic.SnapToKeyframe([], S(5)));
        Assert.AreEqual(S(5), CutLogic.SnapToKeyframe(["6.0,___", "3.0,___"], S(5))); // no K flag
    }

    [TestMethod]
    public void Garbage_IsSkipped()
    {
        string[] lines = ["", ",", "N/A,K__", "abc,K__", "NaN,K__", "-3,K__", "7.0", "7.0,K_,extra", "4.0,K_"];
        Assert.AreEqual(S(7), CutLogic.SnapToKeyframe(lines, S(8)));
        Assert.AreEqual(S(4), CutLogic.SnapToKeyframe(lines, S(6)));
        Assert.AreEqual(S(3), CutLogic.SnapToKeyframe(["Infinity,K__", "-Infinity,K__"], S(3)));
    }

    [TestMethod]
    public void FlagsInAnyPosition()
    {
        Assert.AreEqual(S(2), CutLogic.SnapToKeyframe(["2.000000,_K_"], S(3)));
        Assert.AreEqual(S(2), CutLogic.SnapToKeyframe(["2.000000,K_"], S(3)));
    }
}

[TestClass]
public sealed class DescribeTests
{
    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    [TestMethod]
    public void CropName_AspectOrSize()
    {
        Assert.AreEqual("16:9", CutLogic.CropName(new CropRect(0, 0, 1920, 1080)));
        Assert.AreEqual("16:9", CutLogic.CropName(new CropRect(0, 0, 1280, 720)));
        Assert.AreEqual("500×300", CutLogic.CropName(new CropRect(10, 10, 500, 300)));
    }

    [TestMethod]
    public void Everything()
    {
        var r = new EncodeRequest("a.mp4", Preset.Small, S(12), S(114), new CropRect(0, 0, 1920, 1080), 1080, 200L * 1024 * 1024);
        Assert.AreEqual("0:12 – 1:54 · crop 16:9 · 1080p · max 200 MB", CutLogic.Describe(r));
    }

    [TestMethod]
    public void NothingCut_IsThePath() =>
        Assert.AreEqual(@"C:\v\a.mp4", CutLogic.Describe(new EncodeRequest(@"C:\v\a.mp4", Preset.Compatible)));

    [TestMethod]
    public void OpenEnds()
    {
        Assert.AreEqual("0:00 – 0:30", CutLogic.Describe(new EncodeRequest("a", Preset.Small, End: S(30))));
        Assert.AreEqual("0:10 – end", CutLogic.Describe(new EncodeRequest("a", Preset.Small, S(10))));
        Assert.AreEqual("0:11.4 – 1:00", CutLogic.Describe(new EncodeRequest("a", Preset.Small, S(11.4), S(60))));
    }

    [TestMethod]
    public void InstantCut()
    {
        Assert.AreEqual("0:10 – 0:20 · instant cut",
            CutLogic.Describe(new EncodeRequest("a.mkv", Preset.Small, S(10), S(20), Mode: OutputMode.InstantCut)));
        Assert.AreEqual("instant cut", CutLogic.Describe(new EncodeRequest("a.mkv", Preset.Small, Mode: OutputMode.InstantCut)));
    }

    [TestMethod]
    [DataRow(1920, 1080, "crop 16:9")]
    [DataRow(1280, 720, "crop 16:9")]
    [DataRow(606, 1080, "crop 9:16")]
    [DataRow(1080, 1080, "crop 1:1")]
    [DataRow(864, 1080, "crop 4:5")]
    [DataRow(1440, 1080, "crop 4:3")]
    [DataRow(1280, 544, "crop 1280×544")]
    public void CropIsNamedByItsShape(int w, int h, string expected) =>
        Assert.AreEqual(expected, CutLogic.Describe(new EncodeRequest("a", Preset.Small, Crop: new CropRect(0, 0, w, h))));

    [TestMethod]
    public void SizeAndHeightAlone()
    {
        Assert.AreEqual("720p", CutLogic.Describe(new EncodeRequest("a", Preset.Small, MaxHeight: 720)));
        Assert.AreEqual("max 50 MB", CutLogic.Describe(new EncodeRequest("a", Preset.Small, TargetBytes: 50L * 1024 * 1024)));
    }
}

[TestClass]
public sealed class CutCommandTests
{
    [TestMethod]
    public void Cli_CutFlag()
    {
        var (preset, cut, files) = Cli.Parse(["--cut", @"C:\a b\x.mp4"]);
        Assert.IsNull(preset);
        Assert.IsTrue(cut);
        CollectionAssert.AreEqual(new[] { @"C:\a b\x.mp4" }, files);
        Assert.IsFalse(Cli.Parse(["--preset", "small", "x.mp4"]).Cut);
        Assert.IsTrue(Cli.Parse(["x.mp4", "--cut"]).Cut);
    }

    [TestMethod]
    public void MenuIsTheVerbsPlusCut_AllStaysPresets()
    {
        Assert.IsFalse(Verbs.All.Any(v => v.Cut));
        Assert.HasCount(Verbs.All.Count + 1, Verbs.Menu);
        Assert.AreSame(Verbs.Cut, Verbs.Menu[^1]);
        Assert.IsTrue(Verbs.Cut.Cut);
        Assert.AreEqual("cut", Verbs.Cut.Argument);
        Assert.HasCount(Verbs.Menu.Count, Verbs.Menu.Select(v => v.Argument).Distinct());
    }

    [TestMethod]
    public void Frame_SeeksBeforeInput_OneFrame_Scaled()
    {
        var args = FfmpegArgs.Frame(@"C:\v\a.mp4", "o.png", TimeSpan.FromSeconds(12.5), 160).ToList();
        Assert.IsLessThan(args.IndexOf("-i"), args.IndexOf("-ss"));
        Assert.AreEqual("12.5", args[args.IndexOf("-ss") + 1]);
        Assert.AreEqual("1", args[args.IndexOf("-frames:v") + 1]);
        Assert.AreEqual("scale=160:-2", args[args.IndexOf("-vf") + 1]);
        Assert.AreEqual("file", args[args.IndexOf("-protocol_whitelist") + 1]);
        Assert.AreEqual(FfmpegArgs.FormatWhitelist, args[args.IndexOf("-format_whitelist") + 1]);
        Assert.AreEqual(@"C:\v\a.mp4", args[args.IndexOf("-i") + 1]);
        Assert.AreEqual("o.png", args[^1]);
        Assert.AreEqual("0:V:0", args[args.IndexOf("-map") + 1]); // not cover art
    }

    [TestMethod]
    public void Frame_NegativeTimeAndTinyWidth_AreSafe()
    {
        var args = FfmpegArgs.Frame("a", "o.png", TimeSpan.FromSeconds(-5), 1).ToList();
        Assert.AreEqual("0", args[args.IndexOf("-ss") + 1]);
        Assert.AreEqual("scale=2:-2", args[args.IndexOf("-vf") + 1]);
    }

    [TestMethod]
    public void Keyframes_ReadAWindowAroundTheTime_WithTheSameWhitelists()
    {
        var args = FfmpegArgs.Keyframes(@"C:\v\a.mkv", TimeSpan.FromSeconds(60)).ToList();
        Assert.AreEqual("50%+12", args[args.IndexOf("-read_intervals") + 1]);
        Assert.AreEqual("v:0", args[args.IndexOf("-select_streams") + 1]);
        Assert.AreEqual("packet=pts_time,flags", args[args.IndexOf("-show_entries") + 1]);
        Assert.AreEqual("csv=p=0", args[args.IndexOf("-of") + 1]);
        Assert.AreEqual("file", args[args.IndexOf("-protocol_whitelist") + 1]);
        Assert.AreEqual(FfmpegArgs.FormatWhitelist, args[args.IndexOf("-format_whitelist") + 1]);
        Assert.AreEqual(@"C:\v\a.mkv", args[args.IndexOf("-i") + 1]);
        var early = FfmpegArgs.Keyframes("a", TimeSpan.FromSeconds(4)).ToList();
        Assert.AreEqual("0%+12", early[early.IndexOf("-read_intervals") + 1]);
    }
}
