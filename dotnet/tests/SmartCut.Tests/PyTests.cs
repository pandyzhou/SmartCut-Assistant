using SmartCut.Core;
using SmartCut.Core.Premiere;

namespace SmartCut.Tests;

/// <summary>
/// A few known Python results written out by hand, so a broken golden run can't hide a
/// regression in the basics. The golden tests cover the full range.
/// </summary>
public class PyTests
{
    [Theory]
    [InlineData(1.0, "1.0")]
    [InlineData(0.1, "0.1")]
    [InlineData(100.0, "100.0")]
    [InlineData(1e16, "1e+16")]
    [InlineData(9999999999999998.0, "9999999999999998.0")]
    [InlineData(0.0001, "0.0001")]
    [InlineData(0.00001, "1e-05")]
    [InlineData(-2.5, "-2.5")]
    [InlineData(5e-324, "5e-324")]
    [InlineData(0.30000000000000004, "0.30000000000000004")]
    public void ReprLikePython(double x, string expected) => Assert.Equal(expected, Py.Repr(x));

    [Fact]
    public void NegativeZeroKeepsItsSign() => Assert.Equal("-0.0", Py.Repr(-0.0));

    [Theory]
    [InlineData(2.675, 2, 2.67)] // 2.675 is really 2.67499999…
    [InlineData(0.125, 2, 0.12)] // an exact half goes to even
    [InlineData(0.375, 2, 0.38)]
    [InlineData(1e20, 3, 1e20)]
    public void RoundLikePython(double x, int digits, double expected) => Assert.Equal(expected, Py.Round(x, digits));

    [Fact]
    public void SplitLinesLikePython()
    {
        Assert.Equal(new[] { "a", "", "b" }, Py.SplitLines("a\r\n\nb\n"));
        Assert.Equal(new[] { "a", "b", "c" }, Py.SplitLines("a\u2028b\vc"));
        Assert.Empty(Py.SplitLines(""));
    }

    [Fact]
    public void JsonLikePython()
    {
        var payload = new Dictionary<string, object?> { ["b"] = 1.0, ["a"] = new object?[] { "中", null, true, 2L } };
        Assert.Equal("{\"a\":[\"\\u4e2d\",null,true,2],\"b\":1.0}", PyJson.Dumps(payload));
    }

    [Fact]
    public void CanonicalKeepSpansDropsOneFrameResidual()
    {
        var spans = PrWorkflow.CanonicalKeepSpans(new[] { new Interval(0, 4), new Interval(5, 5.033), new Interval(6, 10) });
        Assert.Equal(new[] { new Interval(0, 4), new Interval(6, 10) }, spans);
    }

    [Fact]
    public void DeleteRangesArePerClipAndBackToFront()
    {
        var clips = new[]
        {
            new PrClip("V", 1, 0, 10, 0, 10, "", ""),
            new PrClip("V", 1, 10, 20, 15, 25, "", ""),
        };
        var rows = PrWorkflow.DeleteRangesFromKeep(clips, new[] { new Interval(0, 4), new Interval(6, 18), new Interval(20, 25) });
        Assert.Equal(new[] { (13.0, 15.0, 1), (4.0, 6.0, 0) }, rows.Select(r => (r.Start, r.End, r.Clip)));
    }
}
