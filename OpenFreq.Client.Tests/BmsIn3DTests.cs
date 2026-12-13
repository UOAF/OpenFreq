using OpenFreq.Client.Services;

namespace OpenFreq.Client.Tests;

public class BmsIn3DTests
{
    [Theory]
    // Intellivibe In3D wins over the HSI Flying bit, either way round. A host whose client disconnected has the
    // Flying bit cleared while still in 3D.
    [InlineData((byte)1, 0u, true)]
    [InlineData((byte)1, BmsIn3D.HsiFlyingBit, true)]
    [InlineData((byte)0, BmsIn3D.HsiFlyingBit, false)]
    [InlineData((byte)0, 0u, false)]
    public void IntellivibeIn3DDecides(byte in3D, uint hsiBits, bool expected)
    {
        Assert.Equal(expected, BmsIn3D.IsIn3D(in3D, hsiBits));
    }

    [Theory]
    [InlineData(BmsIn3D.HsiFlyingBit, true)]
    [InlineData(BmsIn3D.HsiFlyingBit | 0x1u, true)]
    [InlineData(0x7FFFFFFFu, false)]
    [InlineData(0u, false)]
    public void FallsBackToHsiFlyingBitWithoutIntellivibe(uint hsiBits, bool expected)
    {
        Assert.Equal(expected, BmsIn3D.IsIn3D(null, hsiBits));
    }
}
