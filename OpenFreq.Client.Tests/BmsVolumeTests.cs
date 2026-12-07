using FalconRadioService.Models;

namespace OpenFreq.Client.Tests;

public class BmsVolumeTests
{
    private static double Db(int knobValue) => 20 * Math.Log10(BmsVolume.Gain(knobValue));

    [Fact]
    public void Gain_IsFullVolumeAtTheLoudestPosition()
    {
        Assert.Equal(1.0f, BmsVolume.Gain(0));
    }

    [Fact]
    public void Gain_IsMinus40DbAtTheQuietestPositionBeforeOff()
    {
        // BMS writes 2403 for knob position 7 with the default log base.
        Assert.Equal(-40.0, Db(2403), 0.01);
    }

    // BMS maps an analog axis to values from 0 to 4000 in a straight line.
    [Theory]
    [InlineData(0, 1000)]
    [InlineData(1000, 2000)]
    [InlineData(3000, 4000)]
    public void Gain_DropsTheSameDbForEachEqualAxisMovement(int from, int to)
    {
        Assert.Equal(Db(1000), Db(to) - Db(from), 0.01);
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
