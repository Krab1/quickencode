using QuickEncode;

namespace QuickEncode.Tests;

[TestClass]
public sealed class AppLogicTests
{
    private static void AssertDefaults(AppSettings s)
    {
        Assert.IsFalse(s.StartWithWindows);
        Assert.IsFalse(s.StartHidden);
        Assert.IsFalse(s.Stealth);
        Assert.IsFalse(s.AutoInstallUpdates);
        Assert.AreEqual(AppTheme.System, s.Theme);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow("null")]
    [DataRow("{")]
    [DataRow("[]")]
    [DataRow("garbage \u0000")]
    [DataRow("{\"Theme\":\"Purple\"}")]
    [DataRow("{\"Theme\":2}")]
    [DataRow("{\"Stealth\":\"yes\"}")]
    public void Parse_UnreadableInput_GivesDefaults(string? json) => AssertDefaults(SettingsJson.Parse(json));

    [TestMethod]
    public void Defaults_AllOff_ThemeSystem() => AssertDefaults(new AppSettings());

    [TestMethod]
    public void Parse_UnknownProperty_IsIgnored()
    {
        var s = SettingsJson.Parse("{\"Future\":1,\"Stealth\":true}");
        Assert.IsTrue(s.Stealth);
    }

    [TestMethod]
    public void SingleDrop_DefaultsToAsk_RoundTripsAsName_AndBadValueFallsBack()
    {
        Assert.AreEqual(SingleDrop.Ask, new AppSettings().SingleDrop);
        var json = SettingsJson.Serialize(new AppSettings { SingleDrop = SingleDrop.Cut });
        StringAssert.Contains(json, "\"Cut\"");
        Assert.AreEqual(SingleDrop.Cut, SettingsJson.Parse(json).SingleDrop);
        Assert.AreEqual(SingleDrop.Ask, SettingsJson.Parse("{\"SingleDrop\":\"Sometimes\"}").SingleDrop);
    }

    [TestMethod]
    public void Serialize_Parse_RoundTrips()
    {
        var a = new AppSettings { StartWithWindows = true, StartHidden = true, Stealth = true, Theme = AppTheme.Dark, AutoInstallUpdates = true };
        var json = SettingsJson.Serialize(a);
        StringAssert.Contains(json, "\"Dark\"");
        var b = SettingsJson.Parse(json);
        Assert.AreEqual(json, SettingsJson.Serialize(b));
        Assert.IsTrue(b.StartWithWindows && b.StartHidden && b.Stealth && b.AutoInstallUpdates);
        Assert.AreEqual(AppTheme.Dark, b.Theme);
    }

    [TestMethod]
    [DataRow(3, false, false, false, true)]
    [DataRow(3, true, false, true, true)]   // StartHidden irrelevant when files given
    [DataRow(3, false, true, false, false)] // stealth hides
    [DataRow(1, true, true, true, false)]
    [DataRow(0, false, false, false, true)]
    [DataRow(0, false, true, true, true)]   // manual launch shows even with stealth + hidden
    [DataRow(0, true, false, false, true)]  // tray launch, not StartHidden
    [DataRow(0, true, false, true, false)]  // autostart hidden
    [DataRow(0, true, true, true, false)]
    public void ShouldShow_Table(int files, bool tray, bool stealth, bool startHidden, bool expected) =>
        Assert.AreEqual(expected, Lifecycle.ShouldShow(files, tray, new AppSettings { Stealth = stealth, StartHidden = startHidden }));

    [TestMethod]
    public void ShouldExitWhenIdle_OnlyWhenNothingHoldsIt()
    {
        foreach (var r in new[] { false, true })
        foreach (var run in new[] { false, true })
        foreach (var vis in new[] { false, true })
            Assert.AreEqual(!r && !run && !vis, Lifecycle.ShouldExitWhenIdle(r, run, vis), $"{r},{run},{vis}");
    }

    [TestMethod]
    [DataRow(0, 0, 50.0, 0.0)]
    [DataRow(0, -1, 50.0, 0.0)]
    [DataRow(0, 4, 0.0, 0.0)]
    [DataRow(1, 4, 50.0, 0.375)]
    [DataRow(4, 4, 0.0, 1.0)]
    [DataRow(4, 4, 100.0, 1.0)]   // clamped
    [DataRow(0, 2, -20.0, 0.0)]   // clamped
    public void Fraction_InRange(int finished, int total, double pct, double expected) =>
        Assert.AreEqual(expected, QueueProgress.Fraction(finished, total, pct), 1e-9);

    [TestMethod]
    public void Tooltip_Idle()
    {
        Assert.AreEqual("QuickEncode", TrayText.Tooltip(0, 3, 10, null));
        Assert.AreEqual("QuickEncode", TrayText.Tooltip(0, 0, 10, "a.mp4"));
    }

    [TestMethod]
    public void Tooltip_Short_ShowsCountPercentName()
    {
        var t = TrayText.Tooltip(1, 3, 42.9, "clip.mp4");
        StringAssert.Contains(t, "2/3");
        StringAssert.Contains(t, "42%");
        StringAssert.EndsWith(t, "clip.mp4");
    }

    [TestMethod]
    public void Tooltip_FinishedEqualsTotal_DoesNotOverCount() =>
        StringAssert.Contains(TrayText.Tooltip(3, 3, 0, "x"), "3/3");

    [TestMethod]
    public void Tooltip_VeryLongName_Max127()
    {
        var t = TrayText.Tooltip(0, 1, 5, new string('a', 10_000));
        Assert.IsLessThanOrEqualTo(127, t.Length, $"len {t.Length}");
        StringAssert.EndsWith(t, "…");
    }

    [TestMethod]
    public void Tooltip_NeverSplitsSurrogatePair_AnyOffset()
    {
        // Shift the emoji across every cut position.
        for (var pad = 0; pad < 140; pad++)
        {
            var name = new string('b', pad) + string.Concat(Enumerable.Repeat("\U0001F3AC", 80));
            var t = TrayText.Tooltip(0, 1, 5, name);
            Assert.IsLessThanOrEqualTo(127, t.Length, $"pad {pad}: len {t.Length}");
            for (var i = 0; i < t.Length; i++)
            {
                if (char.IsHighSurrogate(t[i]))
                    Assert.IsTrue(i + 1 < t.Length && char.IsLowSurrogate(t[i + 1]), $"pad {pad}: lone high at {i}");
                else if (char.IsLowSurrogate(t[i]))
                    Assert.IsTrue(i > 0 && char.IsHighSurrogate(t[i - 1]), $"pad {pad}: lone low at {i}");
            }
        }
    }

    [TestMethod]
    public void Tooltip_HugeCounts_Max127()
    {
        var t = TrayText.Tooltip(int.MaxValue - 1, int.MaxValue, 99.9, new string('z', 200));
        Assert.IsLessThanOrEqualTo(127, t.Length);
    }

    [TestMethod]
    [DataRow(AppTheme.Dark, true, true)]
    [DataRow(AppTheme.Dark, false, true)]
    [DataRow(AppTheme.Light, true, false)]
    [DataRow(AppTheme.Light, false, false)]
    [DataRow(AppTheme.System, true, false)]
    [DataRow(AppTheme.System, false, true)]
    public void IsDark_Table(AppTheme theme, bool sysLight, bool expected) =>
        Assert.AreEqual(expected, ThemeChoice.IsDark(theme, sysLight));
}
