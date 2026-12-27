using PlutoLab.Core;

namespace PlutoLab.Tests;

public class EngineeringTests
{
    private static EngUnit Unit(Quantity q, string symbol) => Engineering.Units(q).Single(u => u.Symbol == symbol);

    [Theory]
    [InlineData(Quantity.Frequency, "2.4 GHz", "Hz", 2.4e9)]
    [InlineData(Quantity.Frequency, "100k", "Hz", 1e5)]
    [InlineData(Quantity.Frequency, "915", "MHz", 915e6)]
    [InlineData(Quantity.Frequency, "1.5mhz", "Hz", 1.5e6)]
    [InlineData(Quantity.Time, "10 us", "ms", 1e-5)]
    [InlineData(Quantity.Time, "250", "ns", 2.5e-7)]
    [InlineData(Quantity.Dbfs, "-6 dBFS", "dBFS", -6)]
    [InlineData(Quantity.Percent, "50%", "%", 50)]
    public void ParsesTypedValuesIntoCanonicalUnits(Quantity q, string text, string selected, double expected)
    {
        Assert.True(Engineering.TryParse(q, text, Unit(q, selected), out var v, out _));
        Assert.Equal(expected, v, Math.Abs(expected) * 1e-12);
    }

    [Theory]
    [InlineData("1,000")]
    [InlineData("2.4 Gz")]
    [InlineData("10 ms")]
    [InlineData("")]
    [InlineData("NaN")]
    public void RejectsAmbiguousOrWrongText(string text) =>
        Assert.False(Engineering.TryParse(Quantity.Frequency, text, Unit(Quantity.Frequency, "MHz"), out _, out _));

    [Fact]
    public void ConvertingUnitsKeepsTheValue()
    {
        Assert.Equal("2400", Engineering.Number(2.4e9, Unit(Quantity.Frequency, "MHz")));
        Assert.Equal("2.4", Engineering.Number(2.4e9, Unit(Quantity.Frequency, "GHz")));
        Assert.Equal("250", Engineering.Number(2.5e-7, Unit(Quantity.Time, "ns")));
        Assert.Equal("MHz", Engineering.Best(Quantity.Frequency, -500e6).Symbol);
    }

    private static readonly DeviceCaps Caps = new("t", "t", "t", true, 1, 1, 325e6, 3.8e9, 2_083_333, 61.44e6, 200e3, 56e6, -3, 71, 89.75);

    [Fact]
    public void LimitsFollowSampleRateModeAndBand()
    {
        var cw = new GenChannel { Kind = "CW", OffsetHz = 500e3, SpacingHz = 200e3 };
        Assert.Equal(1.8e6, InstrumentLimits.TxOffset(4e6, cw).Max);
        Assert.Equal(1.7e6, InstrumentLimits.TxOffset(4e6, cw with { Kind = "TTONE" }).Max);
        Assert.Equal(2.6e6, InstrumentLimits.Spacing(4e6, cw).Max);
        Assert.Equal(325.5e6, InstrumentLimits.TxFrequency(Caps, cw).Min);
        Assert.True(InstrumentLimits.Rbw(4e6, false, 0).Min < InstrumentLimits.Rbw(4e6, true, 0).Min);
        Assert.Equal(93750, InstrumentLimits.Rbw(4e6, false, 0).Max);
        Assert.Equal(73, InstrumentLimits.RxGain(Caps with { GainMaxDb = 73 }).Max);
    }

    [Fact]
    public void ValuesRoundToHardwareResolutionAndStayInRange()
    {
        var att = InstrumentLimits.TxAttenuation(Caps);
        Assert.Equal(10.25, att.Round(10.3));
        Assert.Equal(89.75, att.Clamp(200));
        Assert.False(att.Contains(-1));
        Assert.False(att.Contains(double.NaN));
    }
}
