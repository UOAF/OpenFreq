using System;

namespace FalconRadioService.Models;

/// <summary>
/// Converts the radio volumes that BMS writes to the RCC area into playback gain.
/// </summary>
public static class BmsVolume
{
    // BMS writes this value for knob position 7, the quietest position before OFF.
    // It comes from the default g_fAudioLogBase of 1.2, which is always™ left to the default.
    private const double QuietestKnobValue = 2403;
    private const double QuietestKnobDb = -40;

    /// <summary>
    /// Returns the radio volume knob value, where 0 is the loudest.
    /// </summary>
    /// <remarks>
    /// In 3D, BMS adds the intercom knob and the AI vs IVC balance to each radio volume.
    /// It writes the intercom knob plus the balance as the intercom volume, so subtracting it leaves the radio knob.
    /// BMS clamps both values at 0, so the result is exact only while the intercom volume is above 0.
    /// A negative balance can hide the loudest knob steps, and no RCC value can recover them.
    /// In the UI, BMS does not write the intercom volume.
    /// There, the radio volume is the UI sound setting plus the balance.
    /// </remarks>
    public static int RadioKnobValue(int rxVolume, int intercomVolume, bool flightMode) =>
        flightMode ? Math.Max(0, rxVolume - intercomVolume) : rxVolume;

    /// <summary>
    /// Returns the playback gain for a knob value, in dB proportional to the value.
    /// The quietest knob position before OFF is -40 dB.
    /// </summary>
    public static float Gain(int knobValue)
    {
        var db = QuietestKnobDb * Math.Max(0, knobValue) / QuietestKnobValue;
        return (float)Math.Pow(10, db / 20);
    }
}
