using FalconRadioService.Models;

namespace OpenFreq.Client.Tests;

public class BmsVolumeTests
{
    // The values BMS writes for knob positions 0-7 with the default log base, truncated as BMS truncates them.
    public static TheoryData<int, int> KnobSteps => new()
    {
        { 0, 0 }, { 1, 186 }, { 2, 409 }, { 3, 677 }, { 4, 998 }, { 5, 1384 }, { 6, 1847 }, { 7, 2403 },
    };

    [Theory]
    [MemberData(nameof(KnobSteps))]
    public void KnobPosition_InvertsTheBmsKnobSteps(int position, int knobValue)
    {
        Assert.Equal(position, BmsVolume.KnobPosition(knobValue), 0.01);
    }

    [Theory]
    [MemberData(nameof(KnobSteps))]
    public void Gain_DropsTheSameDbForEachStep(int position, int knobValue)
    {
        var db = 20 * Math.Log10(BmsVolume.Gain(knobValue));
        Assert.Equal(-40.0 / 7 * position, db, 0.05);
    }

    [Fact]
    public void Gain_KeepsFallingPastTheQuietestPosition()
    {
        Assert.True(BmsVolume.Gain(4000) < BmsVolume.Gain(2403));
        Assert.True(BmsVolume.Gain(10000) < BmsVolume.Gain(4000));
    }

    [Theory]
    [InlineData(2603, 200, 2403)]   // Positive balance
    [InlineData(1403, 0, 1403)]     // Negative balance hides the offset
    [InlineData(100, 300, 0)]
    public void RadioKnobValue_In3d_SubtractsTheIntercomVolume(int rxVolume, int intercomVolume, int expected)
    {
        Assert.Equal(expected, BmsVolume.RadioKnobValue(rxVolume, intercomVolume, flightMode: true));
    }

    [Fact]
    public void RadioKnobValue_InTheUi_IgnoresTheIntercomVolume()
    {
        // BMS writes the intercom volume only in 3D, so in the UI it can hold the RCC default or an old 3D value.
        Assert.Equal(74, BmsVolume.RadioKnobValue(74, 1304, flightMode: false));
    }
}
