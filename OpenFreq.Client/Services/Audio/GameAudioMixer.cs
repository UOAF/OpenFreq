using System;
using System.Threading;
using OpenFreqAudio;

namespace OpenFreqClient.Services.Audio;

/// <summary>
/// Mixes captured game sound under the microphone. The capture thread writes, the BASS record thread mixes.
/// The two run on different clocks, so a short buffer sits between them: it starts again when it runs dry,
/// and drops the oldest audio when it gets too full.
/// </summary>
internal sealed class GameAudioMixer
{
    private const int Ms = AudioFormat.SampleRate / 1000;

    /// <summary>Audio to collect before playing any. Longer than the gap between two captured blocks.</summary>
    internal const int StartSamples = 60 * Ms;

    internal const int MaxSamples = 160 * Ms;

    // While somebody talks, the game sound is this much quieter (-6 dB).
    private const float DuckedGain = 0.5f;
    private const float VoiceThreshold = 0.03f; // about -30 dBFS
    private static readonly float VoiceRelease = Decay(0.3f);
    private static readonly float DuckSmoothing = 1 - Decay(0.03f);

    private readonly Lock _lock = new();
    private readonly float[] _ring = new float[MaxSamples];
    private int _start;
    private int _count;
    private bool _buffering = true;

    // Used on the record thread only.
    private readonly PeakLimiter _limiter = new(AudioFormat.SampleRate);
    private float[] _game = [];
    private float _voice;
    private float _duck = 1;

    /// <summary>How loud the game sound is. 1 is the standard level, 0 is silent.</summary>
    public float Level { get; set; } = 1;

    private static float Decay(float seconds) => MathF.Exp(-1f / (AudioFormat.SampleRate * seconds));

    public void Write(ReadOnlySpan<float> mono)
    {
        if (mono.Length > MaxSamples) mono = mono[^MaxSamples..];
        lock (_lock)
        {
            // Too full: keep only the newest, back at the starting amount.
            if (_count + mono.Length > MaxSamples)
                Drop(Math.Max(0, _count + mono.Length - Math.Max(StartSamples, mono.Length)));
            foreach (var sample in mono)
            {
                _ring[(_start + _count) % MaxSamples] = sample;
                _count++;
            }
        }
    }

    /// <summary>Call before the first <see cref="Mix"/> of a transmission. Drops sound from before the key press.</summary>
    public void BeginTalkspurt()
    {
        lock (_lock)
        {
            _count = 0;
            _buffering = true;
        }

        _limiter.Reset();
        _voice = 0;
        _duck = 1;
    }

    /// <summary>Adds the game sound to <paramref name="mic"/> in place. Without any, only the limiter's 2 ms delay applies.</summary>
    public void Mix(Span<short> mic)
    {
        if (_game.Length < mic.Length) _game = new float[mic.Length];
        var game = _game.AsSpan(0, mic.Length);
        Read(game);

        var level = Level;
        for (var i = 0; i < mic.Length; i++)
        {
            var voice = mic[i] / (float)short.MaxValue;
            _voice = Math.Max(Math.Abs(voice), _voice * VoiceRelease);
            var duck = _voice > VoiceThreshold ? DuckedGain : 1;
            _duck += DuckSmoothing * (duck - _duck);
            mic[i] = (short)(_limiter.Process(voice + game[i] * level * _duck) * short.MaxValue);
        }
    }

    private void Read(Span<float> output)
    {
        output.Clear();
        lock (_lock)
        {
            if (_buffering && _count < StartSamples) return;
            _buffering = false;

            var available = Math.Min(output.Length, _count);
            for (var i = 0; i < available; i++) output[i] = _ring[(_start + i) % MaxSamples];
            Drop(available);
            if (available < output.Length) _buffering = true;
        }
    }

    // Caller holds _lock.
    private void Drop(int samples)
    {
        samples = Math.Min(samples, _count);
        _start = (_start + samples) % MaxSamples;
        _count -= samples;
    }
}
