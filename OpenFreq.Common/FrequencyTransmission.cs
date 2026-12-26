using System.Text.Json.Serialization;
using OpenFreqAudio;

namespace OpenFreq.Common;

/// <summary>
/// Represents transmission state for a single frequency
/// </summary>
public class FrequencyTransmission
{
    /// <summary>
    /// Frequency in KHz
    /// </summary>
    [JsonPropertyName("khz")]
    public int Khz { get; set; }
    [JsonPropertyName("txpower")]
    public double TxPowerWatts { get; set; }

    [JsonPropertyName("position")]
    public Vector3? Position { get; set; }

    [JsonPropertyName("velocity")]
    public Vector3? Velocity { get; set; }

    [JsonPropertyName("in3d")]
    public bool In3d { get; set; }

    [JsonPropertyName("ppm")]
    public double Ppm { get; set; }

    [JsonPropertyName("ambient")]
    public AmbientNoiseType AmbientNoiseType { get; set; }

    /// <summary>
    /// Clear voice only: the ID of the vehicle that the speaker sits in, or "" on foot. Null if not known, also
    /// because a server from before this field drops it.
    /// </summary>
    [JsonPropertyName("vehicle")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Vehicle { get; set; }

    /// <summary>Clear voice only: the speaker's head is outside the vehicle, in a roof hatch.</summary>
    [JsonPropertyName("hatch")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InHatch { get; set; }

    public FrequencyTransmission()
    {
    }

    public FrequencyTransmission(int khz, double txPowerWatts, double ppm, Vector3? position, Vector3? velocity, bool in3d,
        AmbientNoiseType ambientNoiseType = AmbientNoiseType.None)
    {
        Khz = khz;
        TxPowerWatts = txPowerWatts;
        Ppm = ppm;
        Position = position;
        Velocity = velocity;
        In3d = in3d;
        AmbientNoiseType = ambientNoiseType;
    }
}
