namespace QuickEncode.Tests;

[TestClass]
public sealed class KeyframeProbeTests
{
    [TestMethod]
    public void EmptyProbeDoesNotConfirmEvenAZeroStart()
    {
        Assert.IsNull(CutLogic.FindKeyframe([], TimeSpan.Zero));
    }

    [TestMethod]
    public void NonKeyframeAtStartAndLaterKeyframeDoNotConfirmStart()
    {
        string[] packets = ["N/A,K__", "5.125000,___", "5.126000,K__"];
        Assert.IsNull(CutLogic.FindKeyframe(packets, TimeSpan.FromMilliseconds(5125)));
    }

    [TestMethod]
    public void ExactKeyframeIsConfirmedEvenWhenEarlierPacketsFollowIt()
    {
        var start = TimeSpan.FromMilliseconds(5125);
        string[] packets = ["5.125000,K__", "4.000000,K__", "5.126000,K__"];
        Assert.AreEqual<TimeSpan?>(start, CutLogic.FindKeyframe(packets, start));
    }
}
