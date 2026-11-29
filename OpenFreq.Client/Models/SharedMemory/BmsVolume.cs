using System;

namespace FalconRadioService.Models;

/// <summary>
/// Converts the radio volumes that BMS writes to the RCC area into playback gain.
/// </summary>
public static class BmsVolume
{
    // BMS spaces its volume knob steps with this logarithm base.
    // Derived from g_fAudioLogBase, which is always™ left to the default.
    private const double KnobLogBase = 1.2;

    // Position 7 is the quietest knob position before OFF.
    private const double QuietestPosition = 7;
    private const double QuietestPositionDb = -40;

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
    /// Returns the knob position for a knob value: 0 is the loudest, and 7 is the quietest before OFF.
    /// Analog axes, G-LOC, and OFF give values above position 7.
    /// </summary>
    public static double KnobPosition(int knobValue)
    {
        // BMS sets knob position p to 4000 / b^8 * (b^p - 1). This is the inverse.
        var scale = Math.Pow(KnobLogBase, 8) / 4000;
        return Math.Log(1 + Math.Max(0, knobValue) * scale) / Math.Log(KnobLogBase);
    }

    /// <summary>
    /// Returns the playback gain for a knob value, with the same dB change for each knob step.
    /// </summary>
    public static float Gain(int knobValue)
    {
        var db = QuietestPositionDb / QuietestPosition * KnobPosition(knobValue);
        return (float)Math.Pow(10, db / 20);
    }
}
