using System;
using System.Linq;
using OpenFreqAudio;

namespace OpenFreqClient.Services.Audio;

/// <summary>
/// Tells speech from the quiet of the room by its level above the background noise. Rumble doesn't count, and
/// neither do short clicks. A constant noise that starts up, such as a fan, stops counting after a few seconds.
/// Not thread-safe.
/// </summary>
public sealed class VoiceDetector
{
    /// <summary>What one <see cref="Process"/> takes: 10 ms.</summary>
    public const int FrameSamples = AudioFormat.SampleRate / 100;

    // Mean squares above the background noise: 12 dB to start, 7 dB to go on.
    private const float StartRatio = 16;
    private const float KeepRatio = 5;
    private const float MinLevel = 3e-6f; // -55 dBFS

    private const int StartFrames = 3; // A key press is shorter.
    private const int HoldFrames = 50; // The pauses between words.

    /// <summary>
    /// Speech that ended can't start again before this. It leaves room for the audio from before a start, which
    /// would otherwise overlap the end of the speech before it.
    /// </summary>
    public const int MinSilentFrames = 12;

    // The background noise is the lowest level of the last 4 seconds: even fast talkers pause within that.
    private const int BucketFrames = 50;
    private readonly float[] _lowest = new float[8];
    private int _bucket;
    private int _bucketFrames;

    private readonly FirstOrderFilter _rumble = FirstOrderFilter.MakeFirstOrderFilter(0.001, AudioFormat.SampleRate, 0);
    private readonly FirstOrderFilter _level = FirstOrderFilter.MakeFirstOrderFilter(0.05, 100, 0);
    private int _framesSeen;
    private int _loudFrames;
    private int _hold;
    private int _silentFrames;

    public VoiceDetector()
    {
        Array.Fill(_lowest, float.PositiveInfinity);
    }

    /// <summary>Takes the next frame of microphone audio. True while someone speaks.</summary>
    public bool Process(ReadOnlySpan<short> frame)
    {
        float sum = 0;
        foreach (var sample in frame)
        {
            var x = sample / (float)short.MaxValue;
            x -= _rumble.Apply(x);
            sum += x * x;
        }

        var level = sum / frame.Length;
        var smooth = _level.Apply(level);
        _framesSeen++;

        // The smoothed level needs a moment to settle before it says anything about the room.
        const int settleFrames = 20;
        if (_framesSeen <= settleFrames) return false;

        var noise = Math.Min(_lowest.Min(), smooth);
        _lowest[_bucket] = Math.Min(_lowest[_bucket], smooth);
        if (++_bucketFrames == BucketFrames)
        {
            _bucketFrames = 0;
            _bucket = (_bucket + 1) % _lowest.Length;
            _lowest[_bucket] = float.PositiveInfinity;
        }

        if (_hold > 0)
        {
            if (level > Math.Max(noise * KeepRatio, MinLevel)) _hold = HoldFrames;
            else _hold--;
            if (_hold > 0) return true;
            _silentFrames = 0;
            _loudFrames = 0;
            return false;
        }

        _silentFrames++;
        _loudFrames = level > Math.Max(noise * StartRatio, MinLevel) ? _loudFrames + 1 : 0;
        if (_loudFrames < StartFrames || _silentFrames < MinSilentFrames) return false;
        _hold = HoldFrames;
        return true;
    }
}
